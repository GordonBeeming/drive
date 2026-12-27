using System.Net.Sockets;
using Drive.Sync.Rules;

namespace Drive.Sync.Control;

/// <summary>
/// The CLI's way to talk to a running daemon over its control socket. Methods throw <see cref="ControlException"/>
/// carrying the daemon's error code when the daemon refuses a request.
/// </summary>
public sealed class DaemonControlClient : IAsyncDisposable
{
    /// <summary>The socket's file name inside the state directory.</summary>
    public const string SocketFileName = ControlSocketPath.FileName;

    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private DaemonControlClient(NetworkStream stream) => _stream = stream;

    /// <summary>The socket path for a daemon whose state directory is <paramref name="stateDirectory"/>.</summary>
    /// <exception cref="ControlSocketPathException">The path cannot fit a Unix socket.</exception>
    public static string SocketPathFor(string stateDirectory) => ControlSocketPath.For(stateDirectory);

    /// <summary>Connects to the daemon's socket.</summary>
    /// <exception cref="ControlException">No daemon answers there (<see cref="ControlErrors.Unreachable"/>) or the path is unusable.</exception>
    public static async Task<DaemonControlClient> ConnectAsync(string socketPath, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            socket.Dispose();
            throw new ControlSocketPathException($"The control socket path '{socketPath}' is too long for a Unix socket.", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            socket.Dispose();
            throw new ControlException(
                ControlErrors.Unreachable, $"No sync service is answering on '{socketPath}': {ex.Message}", ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new DaemonControlClient(new NetworkStream(socket, ownsSocket: true));
    }

    /// <summary>Connects to the daemon that owns <paramref name="stateDirectory"/>, checking a fallback socket folder is private first.</summary>
    public static Task<DaemonControlClient> ConnectToStateDirectoryAsync(string stateDirectory, CancellationToken cancellationToken)
    {
        ControlSocketPath.VerifyForClient(stateDirectory, Path.GetTempPath());
        return ConnectAsync(SocketPathFor(stateDirectory), cancellationToken);
    }

    /// <summary>Sends a request and returns the response, throwing when the daemon says it failed.</summary>
    public async Task<ControlResponse> SendAsync(ControlRequest request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ControlFraming.WriteAsync(_stream, request, SyncJsonContext.Default.ControlRequest, cancellationToken).ConfigureAwait(false);
            var response = await ControlFraming.ReadAsync(_stream, SyncJsonContext.Default.ControlResponse, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new IOException("The daemon closed the connection.");
            if (!response.Ok)
            {
                throw new ControlException(response.ErrorCode ?? ControlErrors.Internal, response.Message ?? "The daemon refused the request.");
            }

            return response;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Status of the daemon, its mounts, and optionally one path.</summary>
    public async Task<DaemonStatus> StatusAsync(string? path, string? mount, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.Status, mount, path), cancellationToken).ConfigureAwait(false)).Status
            ?? throw new IOException("The daemon sent no status.");

    /// <summary>Pulls a path. With <paramref name="wait"/> a file is local when this returns.</summary>
    public async Task<PullResult> PullAsync(string path, string? mount, bool wait, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.Pull, mount, path, Wait: wait), cancellationToken).ConfigureAwait(false)).Pull
            ?? throw new IOException("The daemon sent no pull result.");

    /// <summary>Evicts clean files at or under a path.</summary>
    public async Task<EvictResult> EvictAsync(string path, string? mount, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.Evict, mount, path), cancellationToken).ConfigureAwait(false)).Evict
            ?? throw new IOException("The daemon sent no evict result.");

    /// <summary>Attaches a mount (by id or name) at a local path.</summary>
    public async Task<AttachResult> AttachAsync(string mount, string localPath, RuleSet? rules, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.Attach, mount, LocalPath: localPath, Rules: rules), cancellationToken).ConfigureAwait(false)).Attach
            ?? throw new IOException("The daemon sent no attach result.");

    /// <summary>
    /// Detaches a mount. Refused while files have edits that were never uploaded, unless <paramref name="force"/> is set.
    /// Says where anything the platform kept back was put.
    /// </summary>
    public async Task<Platform.DetachResult> DetachAsync(string mount, CancellationToken cancellationToken, bool force = false) =>
        (await SendAsync(new ControlRequest(ControlOps.Detach, mount, Force: force), cancellationToken).ConfigureAwait(false)).Detach
            ?? Platform.DetachResult.None;

    /// <summary>The rules of an attached mount.</summary>
    public async Task<RuleSet> GetRulesAsync(string mount, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.ListRules, mount), cancellationToken).ConfigureAwait(false)).Rules
            ?? throw new IOException("The daemon sent no rules.");

    /// <summary>Changes the members of <paramref name="rules"/> that are set; returns the rules in force.</summary>
    public async Task<RuleSet> SetRulesAsync(string mount, RuleSet rules, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(
            rules.DeleteIgnoredAfterDays.HasValue ? ControlOps.SetCleanupRules : ControlOps.SetRules, mount, Rules: rules), cancellationToken).ConfigureAwait(false)).Rules
            ?? throw new IOException("The daemon sent no rules.");

    /// <summary>Appends patterns to the lists of an attached mount.</summary>
    public async Task<RuleSet> AddRulesAsync(string mount, RuleSet rules, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.AddRules, mount, Rules: rules), cancellationToken).ConfigureAwait(false)).Rules
            ?? throw new IOException("The daemon sent no rules.");

    /// <summary>Drops a mount's local state and rebuilds it from the server.</summary>
    public async Task<string?> ResetAsync(string mount, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.Reset, mount), cancellationToken).ConfigureAwait(false)).Message;

    /// <summary>Re-queues the failed transfers of a mount.</summary>
    public Task RetryFailedAsync(string mount, CancellationToken cancellationToken) =>
        SendAsync(new ControlRequest(ControlOps.Retry, mount), cancellationToken);

    /// <summary>Applies the local deletions a mount is holding for confirmation; returns the daemon's summary.</summary>
    public async Task<string?> ConfirmDeletesAsync(string mount, string held, CancellationToken cancellationToken) =>
        (await SendAsync(new ControlRequest(ControlOps.ConfirmDeletes, mount, Held: held), cancellationToken).ConfigureAwait(false)).Message;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
