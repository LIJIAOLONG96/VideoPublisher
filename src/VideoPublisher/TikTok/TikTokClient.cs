using System.Net.Http.Headers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace VideoPublisher.TikTok;

public interface ITikTokClient
{
    Task<TokenResponse> ExchangeCodeAsync(AuthorizationRequest credentials, string code, CancellationToken cancellationToken);
    Task<TokenResponse> RefreshAsync(RefreshTokenRequest request, CancellationToken cancellationToken);
    Task<UserInfoResponse> GetAccountAsync(string accessToken, CancellationToken cancellationToken);
    Task<CreatorInfoResponse> GetCreatorAsync(string accessToken, CancellationToken cancellationToken);
    Task<VideoUploadResponse> InitializeVideoAsync(VideoInitRequest request, CancellationToken cancellationToken);
    Task<PublishStatusResponse> GetStatusAsync(PublishStatusRequest request, CancellationToken cancellationToken);
}

public sealed class TikTokClient(HttpClient httpClient, TimeProvider clock) : ITikTokClient
{
    public Task<TokenResponse> ExchangeCodeAsync(AuthorizationRequest credentials, string code, CancellationToken cancellationToken) =>
        SendTokenAsync(new Dictionary<string, string>
        {
            ["client_key"] = credentials.ClientKey,
            ["client_secret"] = credentials.ClientSecret,
            ["redirect_uri"] = credentials.RedirectUri,
            ["grant_type"] = "authorization_code",
            ["code"] = ApiErrors.Required(code, "code")
        }, cancellationToken);

    public Task<TokenResponse> RefreshAsync(RefreshTokenRequest request, CancellationToken cancellationToken) =>
        SendTokenAsync(new Dictionary<string, string>
        {
            ["client_key"] = ApiErrors.Required(request.ClientKey, "client_key", 256),
            ["client_secret"] = ApiErrors.Required(request.ClientSecret, "client_secret"),
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = ApiErrors.Required(request.RefreshToken, "refresh_token")
        }, cancellationToken);

    public async Task<UserInfoResponse> GetAccountAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Get,
            "v2/user/info/?fields=open_id,display_name,avatar_url", accessToken);
        var data = await SendAsync(request, ApiJsonContext.Default.TikTokEnvelopeUserInfoData, cancellationToken);
        return data.User ?? throw InvalidResponse();
    }

    public async Task<CreatorInfoResponse> GetCreatorAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Post, "v2/post/publish/creator_info/query/", accessToken);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return await SendAsync(request, ApiJsonContext.Default.TikTokEnvelopeCreatorInfoResponse, cancellationToken);
    }

    public async Task<VideoUploadResponse> InitializeVideoAsync(VideoInitRequest input, CancellationToken cancellationToken)
    {
        ValidateVideo(input);
        var creator = await GetCreatorAsync(input.AccessToken, cancellationToken);
        var post = input.PostInfo;
        if (creator.PrivacyLevelOptions is null || !creator.PrivacyLevelOptions.Contains(post.PrivacyLevel, StringComparer.Ordinal))
            throw new ApiFault(400, "privacy_not_allowed", "Select a privacy level from the latest creator-info response.");
        if (creator.MaxVideoPostDurationSec <= 0 || input.VideoDurationSeconds > creator.MaxVideoPostDurationSec)
            throw new ApiFault(400, "duration_not_allowed", "The video exceeds this creator's current duration capability.");
        if ((creator.CommentDisabled && post.DisableComment != true) ||
            (creator.DuetDisabled && post.DisableDuet != true) ||
            (creator.StitchDisabled && post.DisableStitch != true))
            throw new ApiFault(400, "interaction_not_allowed", "An interaction is disabled by this creator's settings.");
        var (chunkSize, count) = ResolveChunks(input.VideoSize);
        using var request = Authorized(HttpMethod.Post, "v2/post/publish/video/init/", input.AccessToken);
        request.Content = JsonContent.Create(new VideoInitPayload(post,
            new SourceInfo("FILE_UPLOAD", input.VideoSize, chunkSize, count)), ApiJsonContext.Default.VideoInitPayload);
        var data = await SendAsync(request, ApiJsonContext.Default.TikTokEnvelopeVideoInitData, cancellationToken);
        if (string.IsNullOrWhiteSpace(data.PublishId) || !Uri.TryCreate(data.UploadUrl, UriKind.Absolute, out var upload) ||
            upload.Scheme != "https" || !string.IsNullOrEmpty(upload.UserInfo))
            throw InvalidResponse();
        return new VideoUploadResponse(input.RequestId, data.PublishId, upload.AbsoluteUri, input.VideoSize, chunkSize, count);
    }

    public async Task<PublishStatusResponse> GetStatusAsync(PublishStatusRequest input, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Post, "v2/post/publish/status/fetch/", input.AccessToken);
        request.Content = JsonContent.Create(new PublishStatusPayload(ApiErrors.Required(input.PublishId, "publish_id")),
            ApiJsonContext.Default.PublishStatusPayload);
        var data = await SendAsync(request, ApiJsonContext.Default.TikTokEnvelopeTikTokPublishStatus, cancellationToken);
        if (string.IsNullOrWhiteSpace(data.Status)) throw InvalidResponse();
        return new PublishStatusResponse(data.Status, data.FailReason, data.UploadedBytes,
            data.PubliclyAvailablePostId?.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray());
    }

    public static (long ChunkSize, int Count) ResolveChunks(long size)
    {
        if (size is <= 0 or > 4_000_000_000L)
            throw new ApiFault(400, "invalid_video_size", "video_size must be between 1 and 4000000000 bytes.");
        const long chunk = 10 * 1024 * 1024;
        return size <= 64 * 1024 * 1024 ? (size, 1) : (chunk, checked((int)(size / chunk)));
    }

    public static void ValidateVideo(VideoInitRequest input)
    {
        ApiErrors.Required(input.AccessToken, "access_token");
        if (!Guid.TryParseExact(input.RequestId, "D", out _))
            throw new ApiFault(400, "invalid_request_id", "request_id must be a UUID in dashed D format.");
        ResolveChunks(input.VideoSize);
        if (!input.UserConfirmed)
            throw new ApiFault(400, "confirmation_required", "The user must explicitly review and confirm this publication.");
        if (!double.IsFinite(input.VideoDurationSeconds) || input.VideoDurationSeconds <= 0)
            throw new ApiFault(400, "invalid_duration", "video_duration_seconds must be a positive finite number.");
        var post = input.PostInfo ?? throw new ApiFault(400, "missing_post_info", "post_info is required.");
        if (post.Title is null || post.Title.Length > 2200)
            throw new ApiFault(400, "invalid_title", "title is required and must not exceed 2200 UTF-16 characters.");
        ApiErrors.Required(post.PrivacyLevel, "privacy_level", 64);
        if (post.DisableComment is null || post.DisableDuet is null || post.DisableStitch is null)
            throw new ApiFault(400, "choices_required", "Explicit disable_comment, disable_duet and disable_stitch choices are required.");
        if (post.VideoCoverTimestampMs is < 0 || post.VideoCoverTimestampMs > input.VideoDurationSeconds * 1000)
            throw new ApiFault(400, "invalid_cover", "video_cover_timestamp_ms must be within the video duration.");
        if (post.BrandContentToggle && post.PrivacyLevel == "SELF_ONLY")
            throw new ApiFault(400, "branded_content_privacy", "Branded content cannot use SELF_ONLY privacy.");
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiErrors.Required(token, "access_token"));
        return request;
    }

    private async Task<TokenResponse> SendTokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v2/oauth/token/")
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var data = await ReadAsync(response, ApiJsonContext.Default.TikTokTokenResponse, cancellationToken);
        if (!response.IsSuccessStatusCode || !string.IsNullOrEmpty(data.Error))
            throw UpstreamError(data.Error);
        if (string.IsNullOrWhiteSpace(data.AccessToken) || string.IsNullOrWhiteSpace(data.OpenId) ||
            data.ExpiresIn is <= 0 or > 315_360_000 || data.RefreshExpiresIn is < 0 or > 315_360_000)
            throw InvalidResponse();
        var now = clock.GetUtcNow();
        return new TokenResponse(data.AccessToken, data.RefreshToken, data.OpenId, data.Scope ?? "",
            now.AddSeconds(data.ExpiresIn), data.RefreshExpiresIn > 0 ? now.AddSeconds(data.RefreshExpiresIn) : null);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, JsonTypeInfo<TikTokEnvelope<T>> type,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var envelope = await ReadAsync(response, type, cancellationToken);
        if (!response.IsSuccessStatusCode || envelope.Error?.Code != "ok")
            throw UpstreamError(envelope.Error?.Code);
        return envelope.Data ?? throw InvalidResponse();
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        try
        {
            await response.Content.LoadIntoBufferAsync(1024 * 1024, cancellationToken);
            return await response.Content.ReadFromJsonAsync(type, cancellationToken) ?? throw InvalidResponse();
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private static ApiFault InvalidResponse() => new(502, "invalid_tiktok_response", "TikTok returned an incomplete or invalid response.");

    private static ApiFault UpstreamError(string? code)
    {
        var safe = code is { Length: > 0 and <= 100 } && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? code : "upstream_error";
        return new ApiFault(502, safe, "TikTok rejected the request. Check app permissions, token validity and publishing restrictions.");
    }
}