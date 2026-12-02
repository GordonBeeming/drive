using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Errors;
using Drive.Sync;
using Drive.Sync.Control;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Drive.Cli;

/// <summary>
/// Runs the sync daemon for <c>drive service run</c>. The daemon needs a device id and a signed-in client to
/// start, but the service is installed before anyone has signed in, so this host starts it either way:
/// without credentials it runs idle (control socket up, no mounts able to sync) and restarts it with the
/// real session the moment <c>drive login</c> stores one. Logging out does the reverse.
/// </summary>
internal sealed class DaemonHost : BackgroundService
{
    // The address a signed-out daemon's client is built for. With no stored tokens the client fails before
    // any request is made, so this name is never looked up.
    private static readonly Uri SignedOutAddress = new("https://not-signed-in.invalid");

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long a failed step waits before the next attempt. Tests shorten it.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    private readonly CliContext _context;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly DevDeviceSettings? _dev;
    private readonly SessionStatusFile _sessionFile;
    private readonly AdapterChoices _choices;
    private RunningDaemon? _running;

    public DaemonHost(CliContext context, ILoggerFactory loggerFactory)
    {
        _context = context;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<DaemonHost>();
        _sessionFile = new SessionStatusFile(Path.Combine(context.Paths.StateDirectory, "session.json"));
        _choices = new AdapterChoices(Path.Combine(context.Paths.StateDirectory, "adapters.json"));
        _dev = DevDeviceSettings.Read(context.Environment, context.Config.Load().ApiUrl, context.MachineName);
    }

    /// <summary>What the host is doing now, for tests and logs: <c>idle</c>, <c>signed-in</c> or <c>starting</c>.</summary>
    public string Mode => _running?.Plan.SignedIn switch
    {
        true => "signed-in",
        false => "signed-out",
        null => "starting",
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = PollInterval;
                try
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (DaemonAlreadyRunningException)
                {
                    throw;
                }
                catch (ControlSocketPathException ex)
                {
                    // No retry can shorten the path. Say so once and idle, rather than repeat the same
                    // failure every few seconds or exit and have the service manager restart into it.
                    _log.LogError("The control socket cannot be created: {Message} Set a shorter DRIVE_STATE_DIR and restart the service.", ex.Message);
                    await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DriveApiException or DriveConnectionException or TokenStoreException
                    or UsageException or InvalidDataException or IOException or DaemonNotRunningException
                    or AdapterUnavailableException or ControlException or Drive.Sync.Engine.SyncRequestException
                    or InvalidOperationException)
                {
                    // Anything the next attempt could fix: the API not answering yet, a stale device id, a bad
                    // attachment. Stopping the service would only make launchd restart it into the same state.
                    _log.LogWarning("Service step failed: {Message}", ex.Message);
                    delay = RetryDelay;
                }

                TrimLog();
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await StopRunningAsync().ConfigureAwait(false);
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        if (_dev is not null && _context.Tokens.Load() is null)
        {
            await LoginFlow.SignInAsync(_context, _dev.Api, _dev.Email, _dev.Password, _dev.DeviceName, cancellationToken).ConfigureAwait(false);
            _log.LogInformation("Signed in the development user on device {Device}.", _dev.DeviceName);
        }

        var plan = ReadPlan();
        if (_running is null || _running.Plan != plan)
        {
            await StopRunningAsync().ConfigureAwait(false);
            _running = await StartAsync(plan, cancellationToken).ConfigureAwait(false);
        }

        if (_dev is not null && _running.Plan.SignedIn && !_running.DevAttached)
        {
            await using var daemon = await _context.ConnectDaemon(_context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
            await DevDeviceBootstrap.AttachAsync(_dev, _running.Api, _choices, daemon, cancellationToken).ConfigureAwait(false);
            _running.DevAttached = true;
            _log.LogInformation("The dev mount is attached at {Folder}.", _dev.SyncFolder);
        }
    }

    private DateTimeOffset _nextLogCheck;

    /// <summary>
    /// Keeps the service log bounded while the service runs. launchd owns the file, so it is copied and
    /// truncated in place; the check runs about once a minute because it only needs to catch slow growth.
    /// </summary>
    private void TrimLog()
    {
        var now = _context.Clock.GetUtcNow();
        if (now < _nextLogCheck)
        {
            return;
        }

        _nextLogCheck = now.AddMinutes(1);
        try
        {
            LogRotation.CopyTruncateIfNeeded(_context.Paths.ServiceLogFile);
        }
        catch (IOException ex)
        {
            _log.LogWarning("Could not rotate the service log: {Message}", ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            _log.LogWarning("Could not rotate the service log: {Message}", ex.Message);
        }
    }

    private RunPlan ReadPlan()
    {
        var config = _context.Config.Load();
        var apiText = _context.Environment(DriveEnvironment.ApiUrl) ?? config.ApiUrl;
        var apiUrl = string.IsNullOrWhiteSpace(apiText) ? null : ApiUrl.Parse(apiText);
        var signedIn = apiUrl is not null && _context.Tokens.Load() is not null;
        return new RunPlan(signedIn ? apiUrl : null, signedIn, signedIn ? config.DeviceId : null, config.DeviceName);
    }

    private async Task<RunningDaemon> StartAsync(RunPlan plan, CancellationToken cancellationToken)
    {
        // A signed-out client has no tokens to read, so it reports "not signed in" itself on every call.
        ITokenStore tokens = plan.SignedIn ? _context.Tokens : new InMemoryTokenStore();
        var api = _context.CreateApi(plan.ApiUrl ?? SignedOutAddress, tokens, ObserveSession);
        if (!plan.SignedIn)
        {
            ObserveSession(SessionState.SignedOut, null);
        }

        var deviceName = _context.Environment(DriveEnvironment.DeviceName) ?? plan.DeviceName ?? _context.MachineName;
        var adapters = new AdapterSelection(
            _choices, _context.Environment(DriveEnvironment.SyncFolder), _context.Paths.Platform, _loggerFactory);

        // An idle daemon has no real device id yet. It is never used: with no session no request can be made,
        // and the daemon is replaced as soon as login stores one.
        var daemon = new SyncDaemon(api, adapters, new DriveSyncOptions
        {
            StateDirectory = _context.Paths.StateDirectory,
            DeviceName = deviceName,
            DeviceId = plan.DeviceId ?? (plan.SignedIn ? null : DeviceId.New()),
        }, _loggerFactory);

        try
        {
            await daemon.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await daemon.DisposeAsync().ConfigureAwait(false);
            await adapters.DisposeAsync().ConfigureAwait(false);
            (api as IDisposable)?.Dispose();
            throw;
        }

        _log.LogInformation(
            plan.SignedIn ? "Sync daemon started for device {Device}." : "Sync daemon started, not signed in. Run 'drive login'.",
            deviceName);
        return new RunningDaemon(plan, daemon, api, adapters);
    }

    private async Task StopRunningAsync()
    {
        var running = _running;
        _running = null;
        if (running is null)
        {
            return;
        }

        await running.Daemon.StopAsync().ConfigureAwait(false);
        await running.Daemon.DisposeAsync().ConfigureAwait(false);
        await running.Adapters.DisposeAsync().ConfigureAwait(false);
        (running.Api as IDisposable)?.Dispose();
    }

    private void ObserveSession(SessionState state, string? detail)
    {
        try
        {
            _sessionFile.Write(new SessionStatus(
                SessionStatus.NameOf(state),
                state == SessionState.Expired ? detail ?? "The session has expired." : null,
                _context.Clock.GetUtcNow()));
        }
        catch (IOException ex)
        {
            // Status is a courtesy; failing to write it must never take a sync call down with it.
            _log.LogWarning("Could not record the session state: {Message}", ex.Message);
        }
    }

    internal sealed record RunPlan(Uri? ApiUrl, bool SignedIn, DeviceId? DeviceId, string? DeviceName);

    private sealed class RunningDaemon(RunPlan plan, SyncDaemon daemon, IDriveApi api, AdapterSelection adapters)
    {
        public RunPlan Plan { get; } = plan;

        public SyncDaemon Daemon { get; } = daemon;

        public IDriveApi Api { get; } = api;

        public AdapterSelection Adapters { get; } = adapters;

        public bool DevAttached { get; set; }
    }
}
