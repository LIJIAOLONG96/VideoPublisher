using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VideoPublisher.TikTok;

public sealed class PublishRegistry(TimeProvider clock)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<VideoUploadResponse> InitializeAsync(VideoInitRequest input, ITikTokClient client, CancellationToken cancellationToken)
    {
        TikTokClient.ValidateVideo(input);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input, ApiJsonContext.Default.VideoInitRequest)));
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input.AccessToken))) + ":" + Guid.Parse(input.RequestId).ToString("D");
        Entry entry;
        var owner = false;
        lock (_gate)
        {
            foreach (var expired in _entries.Where(pair => pair.Value.ExpiresAt <= clock.GetUtcNow() && pair.Value.Completion.Task.IsCompleted)
                .Select(pair => pair.Key).ToArray())
                _entries.Remove(expired);
            if (_entries.TryGetValue(key, out entry!))
            {
                if (entry.Fingerprint != fingerprint)
                    throw new ApiFault(409, "request_id_conflict", "This request_id was already used with different publishing parameters.");
            }
            else
            {
                if (_entries.Count >= 512)
                    throw new ApiFault(503, "publish_capacity", "The in-memory publication registry is full. Try again later.");
                entry = new Entry(fingerprint, clock.GetUtcNow().AddHours(24));
                _entries.Add(key, entry);
                owner = true;
            }
        }
        if (owner)
        {
            try
            {
                entry.Completion.SetResult(new Outcome(await client.InitializeVideoAsync(input, cancellationToken), null));
            }
            catch (Exception exception)
            {
                entry.Completion.SetResult(new Outcome(null, ExceptionDispatchInfo.Capture(exception)));
            }
        }
        var outcome = await entry.Completion.Task.WaitAsync(cancellationToken);
        outcome.Failure?.Throw();
        return outcome.Response!;
    }

    private sealed record Outcome(VideoUploadResponse? Response, ExceptionDispatchInfo? Failure);
    private sealed class Entry(string fingerprint, DateTimeOffset expiresAt)
    {
        public string Fingerprint { get; } = fingerprint;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public TaskCompletionSource<Outcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}