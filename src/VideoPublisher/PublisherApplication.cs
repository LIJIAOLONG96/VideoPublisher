using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using VideoPublisher.TikTok;

namespace VideoPublisher;

public static class PublisherApplication
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default);
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            options.SerializerOptions.PropertyNameCaseInsensitive = false;
            options.SerializerOptions.AllowDuplicateProperties = false;
        });
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<AuthorizationStore>();
        builder.Services.AddHostedService<AuthorizationCleanupService>();
        builder.Services.AddSingleton<PublishRegistry>();
        builder.Services.AddHttpClient<ITikTokClient, TikTokClient>(client =>
        {
            client.BaseAddress = new Uri("https://open.tiktokapis.com/");
            client.Timeout = TimeSpan.FromSeconds(60);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }).RemoveAllLoggers();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 120,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await ApiErrors.WriteAsync(context.HttpContext, 429, "rate_limited",
                    "Too many requests. Wait before trying again.", cancellationToken);
            };
        });
        configure?.Invoke(builder);
        var settings = PublisherSettings.Read(builder.Configuration);
        builder.Services.AddSingleton(settings);
        var expectedKeyHash = SHA256.HashData(Encoding.UTF8.GetBytes(settings.ApiKey));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            try
            {
                var path = context.Request.Path;
                if (path != "/health" && path != "/oauth/tiktok/callback")
                {
                    var authorization = context.Request.Headers.Authorization.ToString();
                    if (authorization.Length > 4096 ||
                        !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                        !CryptographicOperations.FixedTimeEquals(expectedKeyHash,
                            SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..]))))
                    {
                        context.Response.Headers.WWWAuthenticate = "Bearer";
                        await ApiErrors.WriteAsync(context, 401, "unauthorized", "A valid service API key is required.",
                            context.RequestAborted);
                        return;
                    }
                }
                await next(context);
                if (context.Response.StatusCode >= 400 && !context.Response.HasStarted)
                    await ApiErrors.WriteAsync(context, context.Response.StatusCode, "http_error",
                        "The request could not be processed.", context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
            }
            catch (Exception exception) when (!context.Response.HasStarted)
            {
                var (status, code, detail) = exception switch
                {
                    ApiFault fault => (fault.Status, fault.Code, fault.Message),
                    BadHttpRequestException badRequest => (badRequest.StatusCode, "invalid_request", "Invalid request body or parameters."),
                    OperationCanceledException => (504, "upstream_timeout", "TikTok did not respond in time. Do not blindly repeat a publish request."),
                    HttpRequestException => (502, "upstream_unavailable", "TikTok could not be reached. A publish result may be unknown."),
                    _ => (500, "internal_error", "The request failed. Use the trace identifier for diagnosis.")
                };
                app.Logger.LogWarning("Request failed: {Code}; exception type: {ExceptionType}; trace: {TraceId}",
                    code, exception.GetType().Name, context.TraceIdentifier);
                await ApiErrors.WriteAsync(context, status, code, detail, context.RequestAborted);
            }
        });
        app.UseRateLimiter();
        app.MapGet("/health", () => TypedResults.Ok(new HealthResponse("ok"))).WithSummary("Local liveness check");
        app.MapGet("/openapi/v1.json", () => TypedResults.PhysicalFile(
            Path.Combine(AppContext.BaseDirectory, "openapi.json"), "application/json"));
        app.MapTikTok();
        return app;
    }
}

public sealed record PublisherSettings(string ApiKey, Uri CallbackUri)
{
    public static PublisherSettings Read(IConfiguration configuration)
    {
        var apiKey = configuration["Publisher:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length is < 32 or > 4096)
            throw new InvalidOperationException("Set Publisher__ApiKey to a random secret of at least 32 characters.");
        if (!Uri.TryCreate(configuration["Publisher:CallbackUri"], UriKind.Absolute, out var callback) ||
            callback.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(callback.UserInfo) ||
            !string.IsNullOrEmpty(callback.Query) || !string.IsNullOrEmpty(callback.Fragment) ||
            callback.AbsolutePath != "/oauth/tiktok/callback")
            throw new InvalidOperationException("Set Publisher__CallbackUri to https://your-public-host/oauth/tiktok/callback.");
        return new PublisherSettings(apiKey, callback);
    }
}