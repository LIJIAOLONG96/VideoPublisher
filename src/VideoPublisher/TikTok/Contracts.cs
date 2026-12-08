using System.Text.Json.Serialization;

namespace VideoPublisher.TikTok;

/// <summary>Credentials for this authorization only; redirect_uri must match this deployment.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthorizationRequest(string ClientKey, string ClientSecret, string RedirectUri);

/// <summary>Open authorization_url in a browser; keep receipt_token private.</summary>
public sealed record AuthorizationResponse(string AuthorizationId, string ReceiptToken, string AuthorizationUrl, DateTimeOffset ExpiresAt);

/// <summary>Private one-time receipt for an authorization result.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AuthorizationResultRequest(string AuthorizationId, string ReceiptToken);

/// <summary>Pending, completed, or failed authorization; completed tokens are returned once.</summary>
public sealed record AuthorizationResultResponse(string Status, TokenResponse? Tokens = null, string? Error = null);

/// <summary>Refresh using the caller's own app credentials and latest refresh token.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RefreshTokenRequest(string ClientKey, string ClientSecret, string RefreshToken);

/// <summary>Caller-owned TikTok access token, sent only in an HTTPS request body.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AccessTokenRequest(string AccessToken);

/// <summary>Tokens to store securely in the calling tool; refresh tokens may rotate.</summary>
public sealed record TokenResponse(string AccessToken, string? RefreshToken, string OpenId, string Scope,
    DateTimeOffset AccessTokenExpiresAt, DateTimeOffset? RefreshTokenExpiresAt);

/// <summary>TikTok account display information.</summary>
public sealed record UserInfoResponse(string OpenId, string? DisplayName, string? AvatarUrl);

/// <summary>Current creator capabilities, queried before each new publish initialization.</summary>
public sealed record CreatorInfoResponse(
    string? CreatorAvatarUrl, string? CreatorUsername, string? CreatorNickname,
    string[]? PrivacyLevelOptions, bool CommentDisabled, bool DuetDisabled, bool StitchDisabled,
    int MaxVideoPostDurationSec);

/// <summary>Explicit publishing choices from the user; no default privacy or interaction choices.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PostInfo(string Title, string PrivacyLevel, bool? DisableComment, bool? DisableDuet,
    bool? DisableStitch, bool BrandContentToggle = false, bool BrandOrganicToggle = false,
    bool IsAigc = false, long? VideoCoverTimestampMs = null);

/// <summary>Initialize direct publishing after the user reviews and confirms this exact video and choices.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VideoInitRequest(string RequestId, string AccessToken, long VideoSize,
    double VideoDurationSeconds, bool UserConfirmed, PostInfo PostInfo);

/// <summary>Upload bytes directly to upload_url; the final chunk includes the remainder.</summary>
public sealed record VideoUploadResponse(string RequestId, string PublishId, string UploadUrl,
    long VideoSize, long ChunkSize, int TotalChunkCount);

/// <summary>Query an existing publication without creating another publication.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PublishStatusRequest(string AccessToken, string PublishId);

/// <summary>TikTok's processing status, failure reason, and available published post identifiers.</summary>
public sealed record PublishStatusResponse(string Status, string? FailReason, long? UploadedBytes,
    [property: JsonPropertyName("publicaly_available_post_id")] string[]? PubliclyAvailablePostId);

internal sealed record TikTokError(string? Code, string? LogId);
internal sealed record TikTokEnvelope<T>(T? Data, TikTokError? Error);
internal sealed record TikTokTokenResponse(string? AccessToken, string? RefreshToken, string? OpenId,
    string? Scope, long ExpiresIn, long RefreshExpiresIn, string? Error);
internal sealed record UserInfoData(UserInfoResponse? User);
internal sealed record VideoInitData(string? PublishId, string? UploadUrl);
internal sealed record SourceInfo(string Source, long VideoSize, long ChunkSize, int TotalChunkCount);
internal sealed record VideoInitPayload(PostInfo PostInfo, SourceInfo SourceInfo);
internal sealed record PublishStatusPayload(string PublishId);
internal sealed record TikTokPublishStatus(string? Status, string? FailReason, long? UploadedBytes,
    [property: JsonPropertyName("publicaly_available_post_id")]
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long[]? PubliclyAvailablePostId);