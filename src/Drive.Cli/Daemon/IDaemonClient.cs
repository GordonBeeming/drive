using Drive.Sync.Control;
using Drive.Sync.Rules;

namespace Drive.Cli;

/// <summary>The daemon's control API as the commands use it, so tests can stand in for a running daemon.</summary>
internal interface IDaemonClient : IAsyncDisposable
{
    Task<DaemonStatus> StatusAsync(string? path, string? mount, CancellationToken cancellationToken);

    Task<PullResult> PullAsync(string path, string? mount, bool wait, CancellationToken cancellationToken);

    Task<EvictResult> EvictAsync(string path, string? mount, CancellationToken cancellationToken);

    Task<AttachResult> AttachAsync(string mount, string localPath, RuleSet? rules, CancellationToken cancellationToken);

    Task DetachAsync(string mount, bool force, CancellationToken cancellationToken);

    Task<RuleSet> GetRulesAsync(string mount, CancellationToken cancellationToken);

    Task<RuleSet> SetRulesAsync(string mount, RuleSet rules, CancellationToken cancellationToken);

    Task ResetAsync(string mount, CancellationToken cancellationToken);

    Task RetryFailedAsync(string mount, CancellationToken cancellationToken);
}

/// <summary>Connects to the daemon's socket and turns "nobody is listening" into a message that says what to do.</summary>
internal static class DaemonConnection
{
    public static async Task<IDaemonClient> ConnectAsync(string stateDirectory, CancellationToken cancellationToken)
    {
        try
        {
            return new SocketDaemonClient(await DaemonControlClient.ConnectToStateDirectoryAsync(stateDirectory, cancellationToken).ConfigureAwait(false));
        }
        catch (ControlSocketPathException ex)
        {
            throw new CommandFailedException(
                $"The state directory '{stateDirectory}' is too long for the sync service's control socket ({ex.Message}). Use a shorter state directory, for example by setting DRIVE_STATE_DIR.",
                ex);
        }
        catch (ControlException ex) when (ex.Code == ControlErrors.Unreachable)
        {
            throw new DaemonNotRunningException(stateDirectory, ex);
        }
    }
}

/// <summary>Nothing is listening on the control socket. The commands that need the daemon exit 1 with this message.</summary>
internal sealed class DaemonNotRunningException(string stateDirectory, Exception inner)
    : Exception("The sync service is not running. Start it with 'drive service start' (or 'drive service run' in a terminal), then try again.", inner)
{
    public string StateDirectory { get; } = stateDirectory;
}

internal sealed class SocketDaemonClient(DaemonControlClient inner) : IDaemonClient
{
    public Task<DaemonStatus> StatusAsync(string? path, string? mount, CancellationToken cancellationToken) =>
        inner.StatusAsync(path, mount, cancellationToken);

    public Task<PullResult> PullAsync(string path, string? mount, bool wait, CancellationToken cancellationToken) =>
        inner.PullAsync(path, mount, wait, cancellationToken);

    public Task<EvictResult> EvictAsync(string path, string? mount, CancellationToken cancellationToken) =>
        inner.EvictAsync(path, mount, cancellationToken);

    public Task<AttachResult> AttachAsync(string mount, string localPath, RuleSet? rules, CancellationToken cancellationToken) =>
        inner.AttachAsync(mount, localPath, rules, cancellationToken);

    public Task DetachAsync(string mount, bool force, CancellationToken cancellationToken) => inner.DetachAsync(mount, cancellationToken, force);

    public Task<RuleSet> GetRulesAsync(string mount, CancellationToken cancellationToken) => inner.GetRulesAsync(mount, cancellationToken);

    public Task<RuleSet> SetRulesAsync(string mount, RuleSet rules, CancellationToken cancellationToken) =>
        inner.SetRulesAsync(mount, rules, cancellationToken);

    public Task ResetAsync(string mount, CancellationToken cancellationToken) => inner.ResetAsync(mount, cancellationToken);

    public Task RetryFailedAsync(string mount, CancellationToken cancellationToken) => inner.RetryFailedAsync(mount, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
