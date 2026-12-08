using System.Text.Json.Serialization;
using VideoPublisher.TikTok;

namespace VideoPublisher;

/// <summary>Service liveness, without external API calls.</summary>
public sealed record HealthResponse(string Status);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
	DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(ApiProblem))]
[JsonSerializable(typeof(AuthorizationRequest))]
[JsonSerializable(typeof(AuthorizationResponse))]
[JsonSerializable(typeof(AuthorizationResultRequest))]
[JsonSerializable(typeof(AuthorizationResultResponse))]
[JsonSerializable(typeof(RefreshTokenRequest))]
[JsonSerializable(typeof(AccessTokenRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(UserInfoResponse))]
[JsonSerializable(typeof(CreatorInfoResponse))]
[JsonSerializable(typeof(VideoInitRequest))]
[JsonSerializable(typeof(VideoUploadResponse))]
[JsonSerializable(typeof(PublishStatusRequest))]
[JsonSerializable(typeof(PublishStatusResponse))]
[JsonSerializable(typeof(TikTokEnvelope<UserInfoData>))]
[JsonSerializable(typeof(TikTokEnvelope<CreatorInfoResponse>))]
[JsonSerializable(typeof(TikTokEnvelope<VideoInitData>))]
[JsonSerializable(typeof(TikTokEnvelope<TikTokPublishStatus>))]
[JsonSerializable(typeof(TikTokTokenResponse))]
[JsonSerializable(typeof(VideoInitPayload))]
[JsonSerializable(typeof(PublishStatusPayload))]
internal partial class ApiJsonContext : JsonSerializerContext;