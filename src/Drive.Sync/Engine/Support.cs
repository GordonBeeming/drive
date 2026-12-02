using System.Net.Sockets;
using Drive.Sync.Chunking;
using Drive.Contracts.Errors;

namespace Drive.Sync.Engine;

/// <summary>Exponential backoff with jitter and a cap.</summary>
internal static class Backoff
{
    /// <summary>The delay before retry number <paramref name="attempt"/> (0 for the first retry).</summary>
    public static TimeSpan Delay(int attempt, TimeSpan initial, TimeSpan cap)
    {
        var exponent = Math.Min(Math.Max(attempt, 0), 30);
        var ticks = Math.Min(initial.Ticks * Math.Pow(2, exponent), cap.Ticks);
        // Spread retries over the upper half of the window so devices that failed together do not retry together.
        var jittered = ticks * (0.5 + (Random.Shared.NextDouble() * 0.5));
        return TimeSpan.FromTicks((long)jittered);
    }
}

/// <summary>How an exception from a transfer should be handled.</summary>
internal static class Failure
{
    /// <summary>The network or the server is unreachable. Retried forever without using up attempts.</summary>
    public static bool IsOffline(Exception ex) => ex switch
    {
        HttpRequestException => true,
        // The API client reports "unreachable" and "no answer in time" as its own exception type. This project depends
        // on the contracts only, so it is recognised by name; both mean the same as the network exceptions above.
        { } e when e.GetType().FullName == "Drive.Client.DriveConnectionException" => true,
        SocketException => true,
        TimeoutException => true,
        IOException { InnerException: SocketException } => true,
        DriveApiException api => api.Status is 502 or 503 or 504 || api.Code == ErrorCodes.StorageUnavailable,
        _ => false,
    };

    /// <summary>A retry cannot help: the request itself is wrong.</summary>
    public static bool IsPermanent(Exception ex) => ex switch
    {
        FileTooLargeException => true,
        DriveApiException api => api.Status is >= 400 and < 500
            && api.Code is not (ErrorCodes.PendingUpload or ErrorCodes.RateLimited or ErrorCodes.Unauthorized
                or ErrorCodes.LeaseNotHeld or ErrorCodes.UploadExpired or ErrorCodes.ChunksMissing),
        _ => false,
    };

    /// <summary>The server asked for the caller to slow down.</summary>
    public static bool IsRateLimited(Exception ex) => ex is DriveApiException { Code: ErrorCodes.RateLimited };

    /// <summary>The session is no longer signed in. Nothing queued can succeed until it is again.</summary>
    public static bool IsUnauthorized(Exception ex) => ex is DriveApiException { Code: ErrorCodes.Unauthorized };

    /// <summary>The wait the server asked for, if it said.</summary>
    public static TimeSpan? RetryAfter(Exception ex) =>
        ex is DriveApiException { Problem.RetryAfterSeconds: { } seconds and > 0 } ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>Answers that mean "not now" rather than "no": the same request is sent again later without counting a failure.</summary>
    public static bool IsTransientCode(string code) =>
        code is ErrorCodes.RateLimited or ErrorCodes.Unauthorized or ErrorCodes.StorageUnavailable or ErrorCodes.InternalError;

    /// <summary>A short reason for the failed-items list. Never includes file content.</summary>
    public static string Describe(Exception ex) => ex is DriveApiException api ? $"{api.Code}: {api.Message}" : $"{ex.GetType().Name}: {ex.Message}";
}

/// <summary>A wake-up call for a loop that sleeps until there is work.</summary>
internal sealed class Signal
{
    private readonly SemaphoreSlim _gate = new(0, 1);

    public void Set()
    {
        try
        {
            _gate.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; the waiter will see the work.
        }
    }

    /// <summary>Waits for <see cref="Set"/> or the timeout. Cancellation throws.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout < TimeSpan.Zero)
        {
            timeout = TimeSpan.Zero;
        }

        await _gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Raised when downloaded bytes do not hash to what the server said they would.</summary>
public sealed class ContentVerificationException(string message) : Exception(message);

/// <summary>An error the engine raises for a request it cannot honour; <see cref="Code"/> maps to a control error code.</summary>
public sealed class SyncRequestException(string code, string message) : Exception(message)
{
    /// <summary>One of <c>ControlErrors</c>.</summary>
    public string Code { get; } = code;
}

/// <summary>Mount-relative path helpers. Paths use '/' and have no leading or trailing slash.</summary>
internal static class RelPath
{
    public static string Combine(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    public static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    public static string Name(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    public static bool IsUnder(string path, string folder) =>
        folder.Length == 0 || path.StartsWith(folder + "/", StringComparison.Ordinal);
}

/// <summary>
/// A lock that is held for one API call at a time and hands over to urgent waiters first, so a lone edited file or
/// an open waits behind at most the call in flight, not behind a queue of large batches.
/// </summary>
internal sealed class WriteGate
{
    private readonly object _lock = new();
    private readonly LinkedList<TaskCompletionSource> _urgent = new();
    private readonly LinkedList<TaskCompletionSource> _normal = new();
    private bool _held;

    public async Task WaitAsync(bool urgent, CancellationToken cancellationToken)
    {
        TaskCompletionSource? waiter = null;
        LinkedListNode<TaskCompletionSource>? node = null;
        lock (_lock)
        {
            if (!_held)
            {
                _held = true;
                return;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            node = (urgent ? _urgent : _normal).AddLast(waiter);
        }

        using var registration = cancellationToken.Register(() =>
        {
            lock (_lock)
            {
                if (node.List is { } list)
                {
                    list.Remove(node);
                    waiter.TrySetCanceled(cancellationToken);
                }
            }
        });
        await waiter.Task.ConfigureAwait(false);
    }

    public void Release()
    {
        lock (_lock)
        {
            var next = _urgent.First ?? _normal.First;
            if (next is null)
            {
                _held = false;
                return;
            }

            next.List?.Remove(next);
            next.Value.TrySetResult();
        }
    }
}
