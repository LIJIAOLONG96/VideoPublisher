using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VideoPublisher;
using VideoPublisher.TikTok;

const string apiKey = "offline-service-key-0123456789-abcdefgh";
const string secret = "offline-client-secret-do-not-log";
const string callback = "https://publisher.example.com/oauth/tiktok/callback";
var clock = new TestClock();
var upstream = new FakeTikTok();
var logs = new MemoryLogs();
await using var app = PublisherApplication.Build([
    "--Publisher:ApiKey=" + apiKey,
    "--Publisher:CallbackUri=" + callback
], builder =>
{
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Logging.AddProvider(logs);
    builder.Services.AddSingleton<TimeProvider>(clock);
    builder.Services.AddTransient<ITikTokClient>(_ => new TikTokClient(new HttpClient(upstream, false)
    {
        BaseAddress = new Uri("https://open.tiktokapis.com/")
    }, clock));
});
await app.StartAsync();
using var http = new HttpClient
{
    BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())
};
var json = CheckJsonContext.Default.Options;
var count = 0;
try
{
    await Check("health is public and makes no upstream call", async () =>
    {
        using var response = await http.GetAsync("/health");
        Equal(HttpStatusCode.OK, response.StatusCode);
        Equal(0, upstream.Calls);
        Equal("no-store", response.Headers.CacheControl!.ToString());
    });
    await Check("API rejects missing service key", async () =>
    {
        var result = await Post("/api/tiktok/account", new AccessTokenRequest("sensitive-access"), HttpStatusCode.Unauthorized);
        Equal("unauthorized", result.GetProperty("title").GetString());
        Equal(0, upstream.Calls);
    });
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

    await Check("protected OpenAPI matches registered routes and all schema references resolve", async () =>
    {
        using var response = await http.GetAsync("/openapi/v1.json");
        Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        var documented = root.GetProperty("paths").EnumerateObject().Select(path => path.Name).Order().ToArray();
        var actual = ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText!).Order().ToArray();
        Require(documented.SequenceEqual(actual), "OpenAPI routes drifted");
        ValidateReferences(root, root);
    });

    await Check("body parsing errors return safe problem details", async () =>
    {
        using var response = await http.PostAsync("/api/tiktok/account", new StringContent("{bad", Encoding.UTF8, "application/json"));
        Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        Require(!(await response.Content.ReadAsStringAsync()).Contains("{bad", StringComparison.Ordinal), "Body leaked");
    });
    await Check("duplicate and unknown input fields are rejected", async () =>
    {
        foreach (var text in new[]
        {
            "{\"access_token\":\"first\",\"access_token\":\"second\"}",
            "{\"access_token\":\"first\",\"unexpected\":true}"
        })
        {
            using var response = await http.PostAsync("/api/tiktok/account", new StringContent(text, Encoding.UTF8, "application/json"));
            Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    });
    await Check("redirects cannot move authorization to another service", async () =>
    {
        await Post("/api/tiktok/authorizations", new AuthorizationRequest("client", secret, "https://attacker.example/oauth/tiktok/callback"), HttpStatusCode.BadRequest);
        Equal(0, upstream.Calls);
    });

    var authorization = await Authorize();
    var state = authorization.GetProperty("authorization_id").GetString()!;
    var receipt = authorization.GetProperty("receipt_token").GetString()!;
    await Check("authorization uses video.publish and never includes client secret", () =>
    {
        var url = Uri.UnescapeDataString(authorization.GetProperty("authorization_url").GetString()!);
        Require(url.Contains("user.info.basic,video.publish", StringComparison.Ordinal), "Missing publish permission");
        Require(!url.Contains("video.upload", StringComparison.Ordinal), "Draft permission used");
        Require(!authorization.GetRawText().Contains(secret, StringComparison.Ordinal), "Secret leaked");
        return Task.CompletedTask;
    });
    await Check("pending receipt is private", async () =>
    {
        await Post("/api/tiktok/authorizations/result", new AuthorizationResultRequest(state, "wrong"), HttpStatusCode.Gone);
        var result = await Post("/api/tiktok/authorizations/result", new AuthorizationResultRequest(state, receipt), HttpStatusCode.Accepted);
        Equal("pending", result.GetProperty("status").GetString());
    });
    await Check("callback exchanges caller credentials but does not display tokens", async () =>
    {
        http.DefaultRequestHeaders.Authorization = null;
        using var response = await http.GetAsync("/oauth/tiktok/callback?state=" + state + "&code=private-authorization-code");
        Equal(HttpStatusCode.OK, response.StatusCode);
        Require(!(await response.Content.ReadAsStringAsync()).Contains("sensitive-access", StringComparison.Ordinal), "Token in browser");
        Require(upstream.LastTokenForm!.Contains("client_secret=" + secret, StringComparison.Ordinal), "Caller secret was not used");
        Require(upstream.LastTokenForm.Contains("grant_type=authorization_code", StringComparison.Ordinal), "Wrong grant");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    });
    await Check("callback cannot be replayed", async () =>
    {
        var calls = upstream.TokenCalls;
        using var response = await http.GetAsync("/oauth/tiktok/callback?state=" + state + "&code=private-authorization-code");
        Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Equal(calls, upstream.TokenCalls);
    });
    await Check("token receipt is consumed exactly once", async () =>
    {
        var input = new AuthorizationResultRequest(state, receipt);
        var result = await Post("/api/tiktok/authorizations/result", input, HttpStatusCode.OK);
        Equal("sensitive-access", result.GetProperty("tokens").GetProperty("access_token").GetString());
        await Post("/api/tiktok/authorizations/result", input, HttpStatusCode.Gone);
    });
    await Check("expired authorization makes no token call", async () =>
    {
        var expired = await Authorize();
        var calls = upstream.TokenCalls;
        clock.Advance(TimeSpan.FromMinutes(11));
        using var response = await http.GetAsync("/oauth/tiktok/callback?state=" + expired.GetProperty("authorization_id").GetString() + "&code=expired");
        Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Equal(calls, upstream.TokenCalls);
    });
    await Check("denied callback is recorded without reflecting provider content", async () =>
    {
        var denied = await Authorize();
        using var response = await http.GetAsync("/oauth/tiktok/callback?state=" + denied.GetProperty("authorization_id").GetString() + "&error=private-provider-text");
        Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Require(!(await response.Content.ReadAsStringAsync()).Contains("private-provider-text", StringComparison.Ordinal), "Provider text leaked");
        var result = await Post("/api/tiktok/authorizations/result", new AuthorizationResultRequest(
            denied.GetProperty("authorization_id").GetString()!, denied.GetProperty("receipt_token").GetString()!), HttpStatusCode.OK);
        Equal("failed", result.GetProperty("status").GetString());
    });
    await Check("draft-only scope cannot masquerade as direct-publish authorization", async () =>
    {
        upstream.Scope = "user.info.basic,video.upload";
        var denied = await Authorize();
        using var response = await http.GetAsync("/oauth/tiktok/callback?state=" + denied.GetProperty("authorization_id").GetString() + "&code=scope-test");
        Equal(HttpStatusCode.BadRequest, response.StatusCode);
        upstream.Scope = "user.info.basic,video.publish";
    });
    await Check("refresh uses request credentials and returns rotated tokens", async () =>
    {
        var result = await Post("/api/tiktok/tokens/refresh", new RefreshTokenRequest("other-client", secret, "old-refresh"), HttpStatusCode.OK);
        Equal("rotated-refresh", result.GetProperty("refresh_token").GetString());
        Require(upstream.LastTokenForm!.Contains("client_key=other-client", StringComparison.Ordinal), "Fixed platform app used");
        Require(upstream.LastTokenForm.Contains("grant_type=refresh_token", StringComparison.Ordinal), "Wrong refresh grant");
    });
    await Check("account and creator-info return provider data", async () =>
    {
        var account = await Post("/api/tiktok/account", new AccessTokenRequest("sensitive-access"), HttpStatusCode.OK);
        Equal("creator", account.GetProperty("display_name").GetString());
        var creator = await Post("/api/tiktok/creator-info", new AccessTokenRequest("sensitive-access"), HttpStatusCode.OK);
        Equal("SELF_ONLY", creator.GetProperty("privacy_level_options")[0].GetString());
    });

    var video = new VideoInitRequest(Guid.NewGuid().ToString("D"), "sensitive-access", 75 * 1024 * 1024 + 17, 15, true,
        new PostInfo("Product video", "SELF_ONLY", true, true, true));
    await Check("confirmation, size, duration, and explicit choices are mandatory", async () =>
    {
        var calls = upstream.InitCalls;
        await Post("/api/tiktok/videos/init", video with { UserConfirmed = false }, HttpStatusCode.BadRequest);
        await Post("/api/tiktok/videos/init", video with { VideoSize = 0 }, HttpStatusCode.BadRequest);
        await Post("/api/tiktok/videos/init", video with { VideoDurationSeconds = 0 }, HttpStatusCode.BadRequest);
        await Post("/api/tiktok/videos/init", video with { PostInfo = video.PostInfo with { DisableDuet = null } }, HttpStatusCode.BadRequest);
        Equal(calls, upstream.InitCalls);
    });
    await Check("creator privacy, duration, and interaction restrictions are enforced", async () =>
    {
        var calls = upstream.InitCalls;
        await Post("/api/tiktok/videos/init", video with { RequestId = Guid.NewGuid().ToString("D"), PostInfo = video.PostInfo with { PrivacyLevel = "PUBLIC_TO_EVERYONE" } }, HttpStatusCode.BadRequest);
        await Post("/api/tiktok/videos/init", video with { RequestId = Guid.NewGuid().ToString("D"), VideoDurationSeconds = 601 }, HttpStatusCode.BadRequest);
        upstream.CommentsDisabled = true;
        await Post("/api/tiktok/videos/init", video with { RequestId = Guid.NewGuid().ToString("D"), PostInfo = video.PostInfo with { DisableComment = false } }, HttpStatusCode.BadRequest);
        upstream.CommentsDisabled = false;
        Equal(calls, upstream.InitCalls);
    });
    await Check("direct publish uses the correct endpoint and source contract", async () =>
    {
        var result = await Post("/api/tiktok/videos/init", video, HttpStatusCode.OK);
        Equal("publish-1", result.GetProperty("publish_id").GetString());
        Equal(7, result.GetProperty("total_chunk_count").GetInt32());
        Equal(10L * 1024 * 1024, result.GetProperty("chunk_size").GetInt64());
        using var payload = JsonDocument.Parse(upstream.LastInitBody!);
        Equal("FILE_UPLOAD", payload.RootElement.GetProperty("source_info").GetProperty("source").GetString());
        Equal("SELF_ONLY", payload.RootElement.GetProperty("post_info").GetProperty("privacy_level").GetString());
        Require(!payload.RootElement.TryGetProperty("access_token", out _), "Token in TikTok publish payload");
    });
    await Check("duplicate publish IDs are deduplicated and changed parameters conflict", async () =>
    {
        var calls = upstream.InitCalls;
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Post("/api/tiktok/videos/init", video, HttpStatusCode.OK)));
        Equal(calls, upstream.InitCalls);
        Require(results.All(result => result.GetProperty("publish_id").GetString() == "publish-1"), "Repeated initialization");
        await Post("/api/tiktok/videos/init", video with { VideoSize = video.VideoSize + 1 }, HttpStatusCode.Conflict);
    });
    await Check("failed initialization is not automatically repeated", async () =>
    {
        upstream.FailInit = true;
        var failed = video with { RequestId = Guid.NewGuid().ToString("D") };
        var calls = upstream.InitCalls;
        var result = await Post("/api/tiktok/videos/init", failed, HttpStatusCode.BadGateway);
        Require(!result.GetRawText().Contains("private-provider-text", StringComparison.Ordinal), "Raw error leaked");
        upstream.FailInit = false;
        await Post("/api/tiktok/videos/init", failed, HttpStatusCode.BadGateway);
        Equal(calls + 1, upstream.InitCalls);
    });
    await Check("publication status distinguishes processing and completion", async () =>
    {
        var input = new PublishStatusRequest("sensitive-access", "publish-1");
        var pending = await Post("/api/tiktok/videos/status", input, HttpStatusCode.OK);
        Equal("PROCESSING_UPLOAD", pending.GetProperty("status").GetString());
        upstream.Published = true;
        var complete = await Post("/api/tiktok/videos/status", input, HttpStatusCode.OK);
        Equal("PUBLISH_COMPLETE", complete.GetProperty("status").GetString());
        Equal("7280364597616305409", complete.GetProperty("publicaly_available_post_id")[0].GetString());
    });
    await Check("chunk planning covers small, exact and remainder sizes without tiny trailing chunks", () =>
    {
        foreach (var size in new long[] { 1, 5 * 1024 * 1024 - 1, 64 * 1024 * 1024, 64 * 1024 * 1024 + 1,
                     70 * 1024 * 1024, 75 * 1024 * 1024 + 17, 4_000_000_000 })
        {
            var (chunk, chunks) = TikTokClient.ResolveChunks(size);
            var last = size - chunk * (chunks - 1);
            Require(last > 0 && last <= 128L * 1024 * 1024, "Invalid last chunk");
            Require(chunks == 1 || last >= 5L * 1024 * 1024, "Tiny trailing chunk");
            Equal(size, chunk * (chunks - 1) + last);
        }
        return Task.CompletedTask;
    });
    await Check("logs never contain app secrets, access tokens, receipts or callback codes", () =>
    {
        var text = string.Join('\n', logs.Messages);
        foreach (var sensitive in new[] { secret, apiKey, receipt, "sensitive-access", "private-authorization-code", "rotated-refresh" })
            Require(!text.Contains(sensitive, StringComparison.Ordinal), "Sensitive data appeared in logs");
        return Task.CompletedTask;
    });
    Console.WriteLine($"PASS: {count} offline checks. No real TikTok endpoints were contacted.");
}
finally
{
    await app.StopAsync();
}

async Task Check(string name, Func<Task> test)
{
    await test();
    count++;
    Console.WriteLine("PASS " + name);
}

async Task<JsonElement> Authorize() => await Post("/api/tiktok/authorizations",
    new AuthorizationRequest("client", secret, callback), HttpStatusCode.OK);

async Task<JsonElement> Post<T>(string path, T input, HttpStatusCode expected)
{
    using var response = await http.PostAsync(path, new StringContent(JsonSerializer.Serialize(input, json), Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == expected, $"{path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}");
    using var document = JsonDocument.Parse(text);
    return document.RootElement.Clone();
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Equal<T>(T expected, T actual) => Require(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, got {actual}");

static void ValidateReferences(JsonElement node, JsonElement root)
{
    if (node.ValueKind == JsonValueKind.Object)
    {
        foreach (var property in node.EnumerateObject())
        {
            if (property.Name == "$ref")
            {
                var target = root;
                foreach (var segment in property.Value.GetString()![2..].Split('/')) target = target.GetProperty(segment);
            }
            else ValidateReferences(property.Value, root);
        }
    }
    else if (node.ValueKind == JsonValueKind.Array)
        foreach (var element in node.EnumerateArray()) ValidateReferences(element, root);
}

sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan amount) => _now += amount;
}

sealed class FakeTikTok : HttpMessageHandler
{
    public int Calls { get; private set; }
    public int TokenCalls { get; private set; }
    public int InitCalls { get; private set; }
    public string Scope { get; set; } = "user.info.basic,video.publish";
    public bool CommentsDisabled { get; set; }
    public bool FailInit { get; set; }
    public bool Published { get; set; }
    public string? LastTokenForm { get; private set; }
    public string? LastInitBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        if (request.RequestUri?.Host != "open.tiktokapis.com") throw new InvalidOperationException("Unexpected upstream host");
        string body;
        switch (request.RequestUri.AbsolutePath)
        {
            case "/v2/oauth/token/":
                TokenCalls++;
                LastTokenForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                body = "{\"access_token\":\"sensitive-access\",\"refresh_token\":\"rotated-refresh\",\"open_id\":\"owner\",\"scope\":\"" + Scope + "\",\"expires_in\":86400,\"refresh_expires_in\":31536000}";
                break;
            case "/v2/user/info/":
                body = "{\"data\":{\"user\":{\"open_id\":\"owner\",\"display_name\":\"creator\",\"avatar_url\":\"https://example.com/avatar\"}},\"error\":{\"code\":\"ok\"}}";
                break;
            case "/v2/post/publish/creator_info/query/":
                body = "{\"data\":{\"creator_nickname\":\"creator\",\"privacy_level_options\":[\"SELF_ONLY\"],\"comment_disabled\":" + (CommentsDisabled ? "true" : "false") + ",\"duet_disabled\":false,\"stitch_disabled\":false,\"max_video_post_duration_sec\":600},\"error\":{\"code\":\"ok\"}}";
                break;
            case "/v2/post/publish/video/init/":
                InitCalls++;
                LastInitBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                body = FailInit ? "{\"error\":{\"code\":\"spam_risk_too_many_posts\",\"message\":\"private-provider-text\"}}" :
                    "{\"data\":{\"publish_id\":\"publish-1\",\"upload_url\":\"https://upload.example.com/video?signature=private\"},\"error\":{\"code\":\"ok\"}}";
                break;
            case "/v2/post/publish/status/fetch/":
                body = Published ? "{\"data\":{\"status\":\"PUBLISH_COMPLETE\",\"publicaly_available_post_id\":[7280364597616305409]},\"error\":{\"code\":\"ok\"}}" :
                    "{\"data\":{\"status\":\"PROCESSING_UPLOAD\",\"uploaded_bytes\":10},\"error\":{\"code\":\"ok\"}}";
                break;
            default:
                throw new InvalidOperationException("Unexpected TikTok endpoint: " + request.RequestUri.AbsolutePath);
        }
        if (request.RequestUri.AbsolutePath != "/v2/oauth/token/" && request.Headers.Authorization?.Parameter != "sensitive-access")
            throw new InvalidOperationException("Caller access token was not forwarded");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

sealed class MemoryLogs : ILoggerProvider
{
    public List<string> Messages { get; } = [];
    public ILogger CreateLogger(string categoryName) => new MemoryLogger(Messages);
    public void Dispose() { }

    private sealed class MemoryLogger(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AuthorizationRequest))]
[JsonSerializable(typeof(AuthorizationResultRequest))]
[JsonSerializable(typeof(RefreshTokenRequest))]
[JsonSerializable(typeof(AccessTokenRequest))]
[JsonSerializable(typeof(VideoInitRequest))]
[JsonSerializable(typeof(PublishStatusRequest))]
internal partial class CheckJsonContext : JsonSerializerContext;