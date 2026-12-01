using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Control;

/// <summary>
/// Listens on a Unix domain socket in the state directory and answers <see cref="ControlRequest"/> frames. The
/// socket file is readable and writable by its owner only, and the state directory is created owner-only too, so
/// no other user can reach the daemon.
/// </summary>
internal sealed class DaemonControlServer : IAsyncDisposable
{
    // sockaddr_un.sun_path is 104 bytes on macOS and 108 on Linux, including the terminator.
    private const int MaxSocketPathBytes = 100;

    private readonly string _socketPath;
    private readonly Func<ControlRequest, CancellationToken, Task<ControlResponse>> _handler;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _connections = [];
    private Socket? _listener;
    private Task? _acceptLoop;

    public DaemonControlServer(
        string socketPath, Func<ControlRequest, CancellationToken, Task<ControlResponse>> handler, ILogger log)
    {
        _socketPath = socketPath;
        _handler = handler;
        _log = log;
    }

    public void Start()
    {
        if (Encoding.UTF8.GetByteCount(_socketPath) > MaxSocketPathBytes)
        {
            throw new InvalidOperationException(
                $"The control socket path '{_socketPath}' is longer than a Unix socket allows; use a shorter state directory.");
        }

        // The single-instance lock is held by now, so a socket file left here is from a daemon that died.
        File.Delete(_socketPath);

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(16);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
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
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var connection = Task.Run(() => ServeAsync(client, ct), ct);
            lock (_connections)
            {
                _connections.RemoveAll(t => t.IsCompleted);
                _connections.Add(connection);
            }
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        await using var stream = new NetworkStream(client, ownsSocket: true);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                ControlRequest? request;
                try
                {
                    request = await ControlFraming.ReadAsync(stream, SyncJsonContext.Default.ControlRequest, ct).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    _log.LogWarning(ex, "A control client sent a request that is not valid JSON.");
                    await ControlFraming.WriteAsync(
                        stream,
                        new ControlResponse(false, ControlErrors.BadRequest, "The request is not valid."),
                        SyncJsonContext.Default.ControlResponse,
                        ct).ConfigureAwait(false);
                    continue;
                }

                if (request is null)
                {
                    return;
                }

                var response = await _handler(request, ct).ConfigureAwait(false);
                await ControlFraming.WriteAsync(stream, response, SyncJsonContext.Default.ControlResponse, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or ObjectDisposedException)
        {
            _log.LogDebug(ex, "A control connection ended.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();
        if (_acceptLoop is not null)
        {
            await _acceptLoop.ConfigureAwait(false);
        }

        Task[] pending;
        lock (_connections)
        {
            pending = [.. _connections];
        }

        await Task.WhenAll(pending).ConfigureAwait(false);
        File.Delete(_socketPath);
        _cts.Dispose();
    }
}
