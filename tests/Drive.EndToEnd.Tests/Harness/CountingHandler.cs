using System.Collections.Concurrent;

namespace Drive.EndToEnd.Tests.Harness;

/// <summary>One request the daemon's client made, as the test harness saw it.</summary>
public sealed record RequestRecord(string Method, string Path, int Status, long RequestBytes, double Seconds = 0)
{
    // A chunk pack goes to a session or, for batches, to the mount.
    public bool IsChunkUpload => Method == "PUT" && Path.EndsWith("/chunks", StringComparison.Ordinal)
        && (Path.Contains("/uploads/", StringComparison.Ordinal) || Path.Contains("/mounts/", StringComparison.Ordinal));

    public bool IsIntent => Method == "POST" && Path.EndsWith("/intent", StringComparison.Ordinal);

    public bool IsCommit => Method == "POST" && Path.EndsWith("/commit", StringComparison.Ordinal);

    public bool IsIntentBatch => Method == "POST" && Path.EndsWith("/uploads/batch", StringComparison.Ordinal);

    public bool IsCommitBatch => Method == "POST" && Path.EndsWith("/uploads/commit-batch", StringComparison.Ordinal);

    public bool IsLease => Path.Contains("/lease", StringComparison.Ordinal);

    public bool IsChunkDownload => Method == "GET" && Path.Contains("/chunks/", StringComparison.Ordinal);

    public bool IsFeed => Method == "GET" && Path.EndsWith("/changes", StringComparison.Ordinal);
}

/// <summary>
/// Sits under a daemon's HTTP client. It records every request and its outcome, and can hold requests back
/// so a test can freeze an upload at a chosen point.
/// </summary>
public sealed class CountingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly ConcurrentQueue<RequestRecord> _records = new();

    /// <summary>Runs before each request is sent; a test awaits inside it to hold the request.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task>? BeforeSend { get; set; }

    public IReadOnlyList<RequestRecord> Records => [.. _records];

    public int Count(Func<RequestRecord, bool> where) => _records.Count(where);

    public long Bytes(Func<RequestRecord, bool> where) => _records.Where(where).Sum(r => r.RequestBytes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (BeforeSend is { } hook)
        {
            await hook(request, cancellationToken).ConfigureAwait(false);
        }

        var bytes = request.Content?.Headers.ContentLength ?? 0;
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            _records.Enqueue(new RequestRecord(
                request.Method.Method, path, (int)response.StatusCode, bytes, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds));
            return response;
        }
        catch (Exception)
        {
            _records.Enqueue(new RequestRecord(
                request.Method.Method, path, 0, bytes, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds));
            throw;
        }
    }
}
