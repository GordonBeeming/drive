using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.FileProvider.Wire;

/// <summary>The raw bytes that follow a request header. Reads stop at the announced length.</summary>
internal sealed class PayloadStream : Stream
{
    private readonly Stream _inner;
    private readonly ulong _length;
    private ulong _remaining;

    public PayloadStream(Stream inner, ulong length)
    {
        _inner = inner;
        _length = length;
        _remaining = length;
    }

    public ulong Remaining => _remaining;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => (long)_length;

    public override long Position
    {
        get => (long)(_length - _remaining);
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining == 0 || buffer.Length == 0)
        {
            return 0;
        }

        var want = (int)Math.Min((ulong)buffer.Length, _remaining);
        var read = await _inner.ReadAsync(buffer[..want], cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            throw new EndOfStreamException("The connection ended in the middle of a payload.");
        }

        _remaining -= (ulong)read;
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Discards whatever the handler did not read, so the next frame starts where it should.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        var scratch = new byte[WireProtocol.ChunkBytes];
        while (_remaining > 0)
        {
            await ReadAsync(scratch, ct).ConfigureAwait(false);
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>What a handler answers: the header and, optionally, the bytes that follow it.</summary>
internal sealed class ExtensionReply
{
    public required WireReply Header { get; init; }

    /// <summary>Writes exactly <c>Header.Payload</c> bytes.</summary>
    public Func<Stream, CancellationToken, Task>? WritePayload { get; init; }

    /// <summary>Runs after the reply was written completely.</summary>
    public Action? Delivered { get; init; }

    /// <summary>Runs once the server is done with the reply, whether or not it could be written.</summary>
    public Action? Finished { get; init; }

    public static ExtensionReply Of(WireReply header) => new() { Header = header };
}

/// <summary>Serves the requests of one domain.</summary>
internal interface IDomainRequestHandler
{
    Task<ExtensionReply> HandleAsync(WireRequest request, PayloadStream payload, CancellationToken cancellationToken);
}

/// <summary>
/// Listens on the Unix socket in the app group container, where the sandboxed extension can reach it, and hands
/// each request to the handler registered for its domain. A connection carries requests one after another.
/// </summary>
internal sealed class ExtensionServer : IAsyncDisposable
{
    // sockaddr_un.sun_path is 104 bytes on macOS including the terminator.
    private const int MaxSocketPathBytes = 100;

    private readonly string _socketPath;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, IDomainRequestHandler> _handlers = new(StringComparer.Ordinal);
    private readonly List<Task> _connections = [];
    private Socket? _listener;
    private Task? _acceptLoop;
    private int _disposed;

    public ExtensionServer(string socketPath, ILogger log)
    {
        _socketPath = socketPath;
        _log = log;
    }

    public void Register(string domain, IDomainRequestHandler handler)
    {
        lock (_handlers)
        {
            _handlers[domain] = handler;
        }
    }

    public void Unregister(string domain, IDomainRequestHandler handler)
    {
        lock (_handlers)
        {
            if (_handlers.TryGetValue(domain, out var current) && ReferenceEquals(current, handler))
            {
                _handlers.Remove(domain);
            }
        }
    }

    public void Start()
    {
        if (Encoding.UTF8.GetByteCount(_socketPath) > MaxSocketPathBytes)
        {
            throw new InvalidOperationException(
                $"The socket path '{_socketPath}' is too long for a Unix socket; the app group container sits in a deep folder.");
        }

        // The state directory lock is held by now, so a socket left here belongs to a daemon that died.
        File.Delete(_socketPath);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(64);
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
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // A failed accept (out of descriptors, an aborted connection) must not end the loop for the life of the daemon.
                _log.LogWarning(ex, "Accepting a connection on the extension socket failed; trying again.");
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
                _log.LogWarning("Refused a connection from another user on the extension socket.");
                client.Dispose();
                continue;
            }

            var connection = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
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
                var request = await WireFraming.ReadHeaderAsync(stream, WireJsonContext.Default.WireRequest, ct).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                var payload = new PayloadStream(stream, request.Payload);
                ExtensionReply reply;
                try
                {
                    reply = await DispatchAsync(request, payload, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or IOException or SocketException or EndOfStreamException))
                {
                    _log.LogError(ex, "Request {Op} failed.", request.Op);
                    await payload.DrainAsync(ct).ConfigureAwait(false);
                    reply = ExtensionReply.Of(WireReply.Failure(request.Id, WireErrorCodes.Internal, "The daemon could not handle the request."));
                }

                try
                {
                    await payload.DrainAsync(ct).ConfigureAwait(false);
                    reply.Header.Id = request.Id;
                    await WireFraming.WriteHeaderAsync(stream, reply.Header, WireJsonContext.Default.WireReply, ct).ConfigureAwait(false);
                    if (reply.WritePayload is not null && reply.Header.Payload > 0)
                    {
                        await reply.WritePayload(stream, ct).ConfigureAwait(false);
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    try
                    {
                        reply.Delivered?.Invoke();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException)
                    {
                        // What follows a delivery is housekeeping; the reply itself went out.
                        _log.LogWarning(ex, "Housekeeping after a {Op} reply failed.", request.Op);
                    }
                }
                finally
                {
                    reply.Finished?.Invoke();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or EndOfStreamException or InvalidDataException or ObjectDisposedException)
        {
            _log.LogDebug(ex, "An extension connection ended.");
        }
    }

    private async Task<ExtensionReply> DispatchAsync(WireRequest request, PayloadStream payload, CancellationToken ct)
    {
        if (request.V != WireProtocol.Version)
        {
            return ExtensionReply.Of(WireReply.Failure(
                request.Id, WireErrorCodes.Invalid, $"Protocol version {request.V} is not supported; this daemon speaks {WireProtocol.Version}."));
        }

        _log.LogDebug(
            "Request {Id} {Op} domain={Domain} item={Item} parent={Parent} name={Name} payload={Payload} fields={Fields} recursive={Recursive} base={BaseContent}/{BaseMeta}",
            request.Id, request.Op, request.Domain, request.Item, request.Parent, request.Name, request.Payload,
            request.Fields is null ? "-" : string.Join(',', request.Fields), request.Recursive, request.BaseContentVersion, request.BaseMetaVersion);
        IDomainRequestHandler? handler;
        lock (_handlers)
        {
            _handlers.TryGetValue(request.Domain ?? string.Empty, out handler);
        }

        if (handler is null)
        {
            return ExtensionReply.Of(WireReply.Failure(request.Id, WireErrorCodes.Unavailable, "No mount is attached for this domain."));
        }

        return await handler.HandleAsync(request, payload, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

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
