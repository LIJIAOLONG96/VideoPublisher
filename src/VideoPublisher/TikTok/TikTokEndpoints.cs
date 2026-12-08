using Microsoft.AspNetCore.Http.HttpResults;

namespace VideoPublisher.TikTok;

internal static class TikTokEndpoints
{
    public static void MapTikTok(this WebApplication app)
    {
        app.MapGet("/oauth/tiktok/callback", async Task<ContentHttpResult> (HttpContext context,
            AuthorizationStore store, ITikTokClient client, CancellationToken cancellationToken) =>
        {
            var query = context.Request.Query;
            if (query["state"].Count != 1 || query["code"].Count > 1 || query["error"].Count > 1)
                throw new ApiFault(400, "invalid_callback", "Invalid OAuth callback parameters.");
            var state = ApiErrors.Required(query["state"], "state", 64);
            await store.CompleteAsync(state, query["code"], query["error"], client, cancellationToken);
            return TypedResults.Text("Authorization completed. Return to your publishing tool. This page does not display tokens.", "text/plain");
        }).WithSummary("Public, one-time TikTok OAuth callback");

        var group = app.MapGroup("/api/tiktok");
        group.MapPost("/authorizations", (AuthorizationRequest request, AuthorizationStore store) =>
            TypedResults.Ok(store.Create(request))).WithSummary("Create an authorization URL using caller-provided app credentials");
        group.MapPost("/authorizations/result", Results<Ok<AuthorizationResultResponse>, Accepted<AuthorizationResultResponse>> (
            AuthorizationResultRequest request, AuthorizationStore store) =>
        {
            var result = store.Take(request);
            return result.Status == "pending" ? TypedResults.Accepted((string?)null, result) : TypedResults.Ok(result);
        }).WithSummary("Poll and consume a private authorization receipt");
        group.MapPost("/tokens/refresh", async (RefreshTokenRequest request, ITikTokClient client, CancellationToken cancellationToken) =>
            TypedResults.Ok(await client.RefreshAsync(request, cancellationToken))).WithSummary("Refresh caller-owned tokens");
        group.MapPost("/account", async (AccessTokenRequest request, ITikTokClient client, CancellationToken cancellationToken) =>
            TypedResults.Ok(await client.GetAccountAsync(request.AccessToken, cancellationToken))).WithSummary("Query TikTok account display information");
        group.MapPost("/creator-info", async (AccessTokenRequest request, ITikTokClient client, CancellationToken cancellationToken) =>
            TypedResults.Ok(await client.GetCreatorAsync(request.AccessToken, cancellationToken))).WithSummary("Query current creator publishing capabilities");
        group.MapPost("/videos/init", async (VideoInitRequest request, PublishRegistry registry,
            ITikTokClient client, CancellationToken cancellationToken) =>
            TypedResults.Ok(await registry.InitializeAsync(request, client, cancellationToken))).WithSummary("Initialize a user-confirmed direct video publication");
        group.MapPost("/videos/status", async (PublishStatusRequest request, ITikTokClient client, CancellationToken cancellationToken) =>
            TypedResults.Ok(await client.GetStatusAsync(request, cancellationToken))).WithSummary("Query processing and final publication status");
    }
}