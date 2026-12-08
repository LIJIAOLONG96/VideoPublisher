using System.Security.Cryptography;
using System.Text;

namespace VideoPublisher.TikTok;

public sealed class AuthorizationStore(TimeProvider clock, PublisherSettings settings)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private const int Capacity = 256;

    public AuthorizationResponse Create(AuthorizationRequest input)
    {
        ApiErrors.Required(input.ClientKey, "client_key", 256);
        ApiErrors.Required(input.ClientSecret, "client_secret");
        if (!string.Equals(input.RedirectUri, settings.CallbackUri.OriginalString, StringComparison.Ordinal))
            throw new ApiFault(400, "redirect_mismatch", "redirect_uri must exactly match this deployment's configured callback URI.");
        lock (_gate)
        {
            Prune();
            if (_sessions.Count >= Capacity)
                throw new ApiFault(503, "authorization_capacity", "Too many pending authorizations. Try again later.");
            var state = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var receipt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var expires = clock.GetUtcNow().AddMinutes(10);
            _sessions.Add(state, new Session(input, SHA256.HashData(Encoding.UTF8.GetBytes(receipt)), expires));
            var url = "https://www.tiktok.com/v2/auth/authorize/?" + string.Join("&",
                "client_key=" + Uri.EscapeDataString(input.ClientKey),
                "scope=" + Uri.EscapeDataString("user.info.basic,video.publish"),
                "response_type=code",
                "redirect_uri=" + Uri.EscapeDataString(input.RedirectUri),
                "state=" + state);
            return new AuthorizationResponse(state, receipt, url, expires);
        }
    }

    public async Task CompleteAsync(string state, string? code, string? error, ITikTokClient client, CancellationToken cancellationToken)
    {
        AuthorizationRequest credentials;
        Session session;
        lock (_gate)
        {
            Prune();
            if (!_sessions.TryGetValue(state, out session!) || session.Claimed || session.Credentials is null)
                throw new ApiFault(400, "invalid_state", "Authorization state is expired, invalid, or already used.");
            session.Claimed = true;
            credentials = session.Credentials;
            session.Credentials = null;
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(error))
                throw new ApiFault(400, "authorization_denied", "Authorization was not granted.");
            var token = await client.ExchangeCodeAsync(credentials, ApiErrors.Required(code, "code"), cancellationToken);
            if (!token.Scope.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains("video.publish", StringComparer.Ordinal))
                throw new ApiFault(400, "missing_publish_scope", "The account did not grant video.publish. Authorize again with the required permission.");
            lock (_gate)
            {
                session.Tokens = token;
                session.Finished = true;
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
            {
                session.Error = exception is ApiFault fault ? fault.Code : "token_exchange_failed";
                session.Finished = true;
            }
            throw;
        }
    }

    public AuthorizationResultResponse Take(AuthorizationResultRequest input)
    {
        ApiErrors.Required(input.AuthorizationId, "authorization_id", 64);
        ApiErrors.Required(input.ReceiptToken, "receipt_token", 64);
        lock (_gate)
        {
            Prune();
            if (!_sessions.TryGetValue(input.AuthorizationId, out var session) ||
                !CryptographicOperations.FixedTimeEquals(session.ReceiptHash,
                    SHA256.HashData(Encoding.UTF8.GetBytes(input.ReceiptToken))))
                throw new ApiFault(410, "authorization_unavailable", "The authorization receipt is invalid, expired or already consumed.");
            if (!session.Finished)
                return new AuthorizationResultResponse("pending");
            _sessions.Remove(input.AuthorizationId);
            return new AuthorizationResultResponse(session.Error is null ? "completed" : "failed", session.Tokens, session.Error);
        }
    }

    private void Prune()
    {
        foreach (var key in _sessions.Where(pair => pair.Value.ExpiresAt <= clock.GetUtcNow()).Select(pair => pair.Key).ToArray())
            _sessions.Remove(key);
    }

    internal void RemoveExpired()
    {
        lock (_gate) Prune();
    }

    private sealed class Session(AuthorizationRequest credentials, byte[] receiptHash, DateTimeOffset expiresAt)
    {
        public AuthorizationRequest? Credentials { get; set; } = credentials;
        public byte[] ReceiptHash { get; } = receiptHash;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public bool Claimed { get; set; }
        public bool Finished { get; set; }
        public TokenResponse? Tokens { get; set; }
        public string? Error { get; set; }
    }
}

internal sealed class AuthorizationCleanupService(AuthorizationStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken)) store.RemoveExpired();
    }
}