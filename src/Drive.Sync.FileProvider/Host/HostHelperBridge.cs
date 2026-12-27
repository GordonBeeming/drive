using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Drive.Sync.FileProvider.Wire;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Drive.Sync.FileProvider.Host;

/// <summary>Where the helper socket is and how the helper process is started.</summary>
public sealed class HostHelperOptions
{
    /// <summary>The Unix socket the daemon listens on for the helper.</summary>
    public string SocketPath { get; set; } = string.Empty;

    /// <summary>The host app's executable. Null means the helper is started by someone else (tests, development).</summary>
    public string? HostExecutable { get; set; }

    /// <summary>How long a request waits for the helper to connect before failing.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long one request waits for its reply.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Shortest wait before restarting a helper that exited.</summary>
    public TimeSpan RestartDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait before restarting a helper that keeps exiting.</summary>
    public TimeSpan RestartDelayCap { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Most items in one download or evict request.</summary>
    public int MaxBatch { get; set; } = 500;
}

/// <summary>
/// Talks to the host app's helper mode: the daemon listens on a socket, starts the helper and restarts it when it
/// exits, and sends it commands that only a process holding the app's identity can perform. Requests are
/// correlated by id, so any number can be in flight at once.
/// </summary>
public sealed class HostHelperBridge : IHostBridge
{
    private readonly HostHelperOptions _options;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private Socket? _listener;
    private Task? _acceptLoop;
    private Task? _supervisor;
    private Process? _process;
    private Connection? _current;
    private TaskCompletionSource<Connection> _connected = NewGate();
    private long _nextId;
    private bool _started;
    private int _disposed;

    /// <summary>Creates the bridge. Nothing is listening until <see cref="Start"/>.</summary>
    public HostHelperBridge(HostHelperOptions options, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _log = log ?? NullLogger.Instance;
    }

    private static TaskCompletionSource<Connection> NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts listening and, when a host executable is configured, supervising the helper process.</summary>
    public void Start()
    {
        if (_started)
        {
            throw new InvalidOperationException("The bridge is already started.");
        }

        // sockaddr_un.sun_path is 104 bytes on macOS including the terminator.
        if (Encoding.UTF8.GetByteCount(_options.SocketPath) > 100)
        {
            throw new InvalidOperationException(
                $"The helper socket path '{_options.SocketPath}' is longer than a Unix socket allows.");
        }

        File.Delete(_options.SocketPath);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(_options.SocketPath));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_options.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(4);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        _listener = listener;
        _started = true;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        if (_options.HostExecutable is { } executable)
        {
            _supervisor = Task.Run(() => SuperviseAsync(executable, _cts.Token));
        }
    }

    // ---- IHostBridge ----

    /// <inheritdoc />
    public async Task<string> AddDomainAsync(string domain, string displayName, CancellationToken cancellationToken)
    {
        var reply = await SendAsync(
            new HelperRequest { Op = HelperOps.AddDomain, Domain = domain, DisplayName = displayName }, cancellationToken)
            .ConfigureAwait(false);
        return reply.Path ?? throw new HostUnavailableException("The helper did not say where the domain lives.");
    }

    /// <inheritdoc />
    public async Task<string?> RemoveDomainAsync(string domain, CancellationToken cancellationToken) =>
        (await SendAsync(new HelperRequest { Op = HelperOps.RemoveDomain, Domain = domain }, cancellationToken).ConfigureAwait(false)).Path;

    /// <inheritdoc />
    public async Task<string?> GetDomainPathAsync(string domain, CancellationToken cancellationToken)
    {
        var reply = await SendAsync(new HelperRequest { Op = HelperOps.DomainPath, Domain = domain }, cancellationToken)
            .ConfigureAwait(false);
        return reply.Path;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<HostItemFailure>> RequestDownloadAsync(
        string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken) =>
        BatchAsync(HelperOps.Download, domain, itemIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<HostItemFailure>> EvictAsync(
        string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken) =>
        BatchAsync(HelperOps.Evict, domain, itemIds, cancellationToken);

    /// <inheritdoc />
    public async Task SignalWorkingSetAsync(string domain, CancellationToken cancellationToken) =>
        await SendAsync(
            new HelperRequest { Op = HelperOps.Signal, Domain = domain, Target = HelperSignalTargets.WorkingSet },
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task ResolveErrorsAsync(string domain, CancellationToken cancellationToken) =>
        await SendAsync(new HelperRequest { Op = HelperOps.ResolveErrors, Domain = domain }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<IReadOnlyList<HostItemFailure>> RequestModificationAsync(
        string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken) =>
        BatchAsync(HelperOps.RequestModification, domain, itemIds, cancellationToken);

    private async Task<IReadOnlyList<HostItemFailure>> BatchAsync(
        string op, string domain, IReadOnlyList<string> itemIds, CancellationToken ct)
    {
        var failures = new List<HostItemFailure>();
        foreach (var batch in itemIds.Chunk(_options.MaxBatch))
        {
            var reply = await SendAsync(new HelperRequest { Op = op, Domain = domain, Items = [.. batch] }, ct).ConfigureAwait(false);
            if (reply.Failed is not null)
            {
                failures.AddRange(reply.Failed.Select(f => new HostItemFailure(f.Item, f.Message)));
            }
        }

        return failures;
    }

    // ---- transport ----

    private async Task<HelperReply> SendAsync(HelperRequest request, CancellationToken ct)
    {
        var connection = await WaitForConnectionAsync(ct).ConfigureAwait(false);
        request.Id = (ulong)Interlocked.Increment(ref _nextId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.RequestTimeout);
        HelperReply reply;
        try
        {
            reply = await connection.RequestAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HostTransportException($"The helper did not answer '{request.Op}' in time.");
        }

        if (!reply.Ok)
        {
            var helperError = reply.Error;
            if (request.Op == HelperOps.AddDomain && helperError is not null &&
                HostHelperFailure.TryFileProviderCode(helperError, out var code))
            {
                throw new HostFileProviderException(code);
            }

            if (request.Op == HelperOps.AddDomain && request.Domain is { } domain && helperError is not null &&
                string.Equals(helperError, $"the folder of domain {domain} did not appear: not created", StringComparison.Ordinal))
            {
                throw new HostDomainFolderUnavailableException();
            }

            if (request.Op == HelperOps.AddDomain)
            {
                throw new HostUnavailableException("The helper could not add the File Provider domain.");
            }

            throw new HostUnavailableException(reply.Error ?? $"The helper refused '{request.Op}'.");
        }

        return reply;
    }

    private async Task<Connection> WaitForConnectionAsync(CancellationToken ct)
    {
        Task<Connection> gate;
        lock (_gate)
        {
            if (_current is { IsOpen: true } open)
            {
                return open;
            }

            gate = _connected.Task;
        }

        try
        {
            return await gate.WaitAsync(_options.ConnectTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new HostTransportException("The host app helper is not connected.", ex);
        }
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // A failed accept (out of descriptors, an aborted connection) must not end the loop for the life of the daemon.
                _log.LogWarning(ex, "Accepting a connection on the helper socket failed; trying again.");
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            if (!PeerCredentials.IsSameUser(client))
            {
                _log.LogWarning("Refused a connection from another user on the helper socket.");
                client.Dispose();
                continue;
            }

            if (!await IsTheHelperWeStartedAsync(client, ct).ConfigureAwait(false))
            {
                _log.LogWarning("Refused a connection on the helper socket from a process this daemon did not start.");
                client.Dispose();
                continue;
            }

            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    /// <summary>
    /// When this daemon starts the helper itself, the only process that may be the helper is the one it started: the
    /// daemon trusts the paths the helper returns, and any process of the same user could otherwise connect first and say
    /// hello. A helper started by hand (development, tests) is vouched for by the user check alone.
    /// </summary>
    private async Task<bool> IsTheHelperWeStartedAsync(Socket client, CancellationToken ct)
    {
        if (_options.HostExecutable is null)
        {
            return true;
        }

        var peer = PeerCredentials.ProcessId(client);
        for (var attempt = 0; attempt < 40; attempt++)
        {
            int? started;
            lock (_gate)
            {
                started = _process?.Id;
            }

            if (started is not null)
            {
                return peer == started;
            }

            // The process object is stored a moment after it starts, and a quick helper can connect in between.
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        var stream = new NetworkStream(client, ownsSocket: true);
        Connection? connection = null;
        try
        {
            var hello = await WireFraming.ReadHeaderAsync(stream, HelperJsonContext.Default.HelperRequest, ct).ConfigureAwait(false);
            if (hello is null || hello.Op != HelperOps.Hello)
            {
                _log.LogWarning("A client on the helper socket did not say hello; closing it.");
                await stream.DisposeAsync().ConfigureAwait(false);
                return;
            }

            await WireFraming.WriteHeaderAsync(
                stream, new HelperReply { Id = hello.Id }, HelperJsonContext.Default.HelperReply, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            connection = new Connection(stream, _log);
            Connection? replaced;
            TaskCompletionSource<Connection> gate;
            lock (_gate)
            {
                replaced = _current;
                _current = connection;
                gate = _connected;
            }

            replaced?.Close("replaced by a newer helper connection");
            gate.TrySetResult(connection);
            _log.LogInformation("The host app helper connected.");
            await connection.ReadLoopAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
        {
            _log.LogDebug(ex, "A helper connection ended.");
        }
        finally
        {
            if (connection is not null)
            {
                connection.Close("the helper disconnected");
                lock (_gate)
                {
                    if (ReferenceEquals(_current, connection))
                    {
                        _current = null;
                        _connected = NewGate();
                    }
                }

                _log.LogInformation("The host app helper disconnected.");
            }

            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task SuperviseAsync(string executable, CancellationToken ct)
    {
        var delay = _options.RestartDelay;
        while (!ct.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                var info = new ProcessStartInfo(executable) { UseShellExecute = false };
                info.ArgumentList.Add("helper");
                info.ArgumentList.Add("--socket");
                info.ArgumentList.Add(_options.SocketPath);
                var process = Process.Start(info) ?? throw new InvalidOperationException("The helper did not start.");
                lock (_gate)
                {
                    _process = process;
                }

                _log.LogInformation("Started the host app helper (pid {Pid}).", process.Id);
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                _log.LogWarning("The host app helper exited with code {Code}.", process.ExitCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _log.LogError(ex, "Could not run the host app helper at {Path}.", executable);
            }

            // A helper that ran for a while was healthy; only a quick exit means it is failing to start.
            delay = DateTime.UtcNow - started > TimeSpan.FromSeconds(30)
                ? _options.RestartDelay
                : TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.RestartDelayCap.Ticks));
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        Process? process;
        Connection? connection;
        lock (_gate)
        {
            process = _process;
            connection = _current;
        }

        connection?.Close("the daemon is stopping");
        if (process is { HasExited: false })
        {
            try
            {
                process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // It exited between the check and the kill.
            }
        }

        process?.Dispose();
        foreach (var task in new[] { _acceptLoop, _supervisor })
        {
            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopping.
                }
            }
        }

        if (_started)
        {
            File.Delete(_options.SocketPath);
        }

        _cts.Dispose();
    }

    /// <summary>One connected helper: serialises writes and matches replies to requests.</summary>
    private sealed class Connection(NetworkStream stream, ILogger log)
    {
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly Dictionary<ulong, TaskCompletionSource<HelperReply>> _pending = [];
        private bool _closed;

        public bool IsOpen
        {
            get
            {
                lock (_pending)
                {
                    return !_closed;
                }
            }
        }

        public async Task<HelperReply> RequestAsync(HelperRequest request, CancellationToken ct)
        {
            var waiter = new TaskCompletionSource<HelperReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pending)
            {
                if (_closed)
                {
                    throw new HostTransportException("The host app helper disconnected.");
                }

                _pending[request.Id] = waiter;
            }

            try
            {
                await _write.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await WireFraming.WriteHeaderAsync(stream, request, HelperJsonContext.Default.HelperRequest, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }

                return await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                throw new HostTransportException("The host app helper disconnected.", ex);
            }
            finally
            {
                lock (_pending)
                {
                    _pending.Remove(request.Id);
                }
            }
        }

        public async Task ReadLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var reply = await WireFraming.ReadHeaderAsync(stream, HelperJsonContext.Default.HelperReply, ct).ConfigureAwait(false);
                if (reply is null)
                {
                    return;
                }

                TaskCompletionSource<HelperReply>? waiter;
                lock (_pending)
                {
                    _pending.TryGetValue(reply.Id, out waiter);
                }

                if (waiter is null)
                {
                    log.LogDebug("The helper answered request {Id}, which nobody is waiting for.", reply.Id);
                    continue;
                }

                waiter.TrySetResult(reply);
            }
        }

        public void Close(string reason)
        {
            List<TaskCompletionSource<HelperReply>> waiting;
            lock (_pending)
            {
                _closed = true;
                waiting = [.. _pending.Values];
            }

            foreach (var waiter in waiting)
            {
                waiter.TrySetException(new HostTransportException($"The host app helper is gone: {reason}."));
            }

            try
            {
                stream.Close();
            }
            catch (IOException)
            {
                // Already closed by the peer.
            }
        }
    }
}

internal static class HostHelperFailure
{
    private static readonly int[] RetryableFileProviderCodes = [-2001, -2003, -2011, -2012, -2014];
    private static readonly int[] KnownFileProviderCodes = [.. RetryableFileProviderCodes, -2004];

    public static bool TryFileProviderCode(string message, out int code)
    {
        code = 0;
        if (!message.Contains("NSFileProviderErrorDomain", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var candidate in KnownFileProviderCodes)
        {
            var token = $"Code={candidate}";
            var index = message.IndexOf(token, StringComparison.Ordinal);
            if (index < 0)
            {
                continue;
            }

            var end = index + token.Length;
            if (end < message.Length && (char.IsLetterOrDigit(message[end]) || message[end] is '-' or '.'))
            {
                continue;
            }

            code = candidate;
            return true;
        }

        return false;
    }

    public static int? FindFileProviderCode(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HostFileProviderException providerFailure)
            {
                return providerFailure.Code;
            }

            if (TryFileProviderCode(current.Message, out var code))
            {
                return code;
            }
        }

        return null;
    }
}
