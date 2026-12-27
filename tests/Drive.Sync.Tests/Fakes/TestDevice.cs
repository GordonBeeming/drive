using System.Security.Cryptography;
using Drive.Contracts;
using Drive.Contracts.Mounts;
using Drive.Sync.Folder;
using Drive.Sync.Rules;

namespace Drive.Sync.Tests.Fakes;

/// <summary>A clock that runs with real time plus an offset tests can push forward.</summary>
public sealed class SkewedTimeProvider : TimeProvider
{
    private long _offsetTicks;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));
}

/// <summary>One simulated machine: a daemon, its state directory, a synced folder and a fake API client.</summary>
public sealed class TestDevice : IAsyncDisposable
{
    private readonly FakeDriveServer _server;
    private readonly Action<DriveSyncOptions>? _tweak;
    private Action<FolderAdapterOptions>? _adapterTweak;
    private MountRole _role;

    private TestDevice(FakeDriveServer server, string name, string home, DeviceId id, SkewedTimeProvider clock, Action<DriveSyncOptions>? tweak)
    {
        _server = server;
        Name = name;
        Home = home;
        Id = id;
        Clock = clock;
        _tweak = tweak;
    }

    public string Name { get; }

    public string Home { get; }

    public DeviceId Id { get; }

    public SkewedTimeProvider Clock { get; }

    public string StateDirectory => Path.Combine(Home, "s");

    public string Root => Path.Combine(Home, "f");

    private FakeDriveApi? _api;
    private SyncDaemon? _daemon;

    public FakeDriveApi Api => _api ?? throw new InvalidOperationException("The device is not started.");

    /// <summary>Lets a test run something before chosen adapter calls; takes effect at the next daemon start.</summary>
    public Func<string, string, CancellationToken, Task>? BeforeAdapterCall { get; set; }

    /// <summary>Where the daemon logs; takes effect at the next daemon start.</summary>
    public Microsoft.Extensions.Logging.ILoggerFactory? LoggerFactory { get; set; }

    /// <summary>The adapter factory of the running daemon.</summary>
    public ScriptedAdapterFactory? Adapters { get; private set; }

    public SyncDaemon Daemon => _daemon ?? throw new InvalidOperationException("The device is not started.");

    public static string NewHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "dt" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(home);
        return home;
    }

    public static async Task<TestDevice> StartAsync(
        FakeDriveServer server, string name, string? home = null, DeviceId? id = null, SkewedTimeProvider? clock = null,
        Action<DriveSyncOptions>? tweak = null, Action<FolderAdapterOptions>? adapterTweak = null, MountRole role = MountRole.Owner,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null)
    {
        var device = new TestDevice(server, name, home ?? NewHome(), id ?? DeviceId.New(), clock ?? new SkewedTimeProvider(), tweak);
        device._adapterTweak = adapterTweak;
        device._role = role;
        device.LoggerFactory = loggerFactory;
        await device.StartDaemonAsync();
        return device;
    }

    /// <summary>Starts the daemon. <paramref name="createRoot"/> false leaves a missing mount folder missing.</summary>
    public async Task StartDaemonAsync(bool createRoot = true)
    {
        _api = _server.CreateClient(Id);
        _api.Role = _role;
        if (createRoot)
        {
            Directory.CreateDirectory(Root);
        }

        var options = new DriveSyncOptions
        {
            StateDirectory = StateDirectory,
            DeviceName = Name,
            QuietPeriod = TimeSpan.FromMilliseconds(150),
            BackoffInitial = TimeSpan.FromMilliseconds(40),
            BackoffCap = TimeSpan.FromMilliseconds(400),
            ColdSweepInterval = TimeSpan.FromHours(1),
            RootRecheckInterval = TimeSpan.FromMilliseconds(100),
            DeleteSettlePeriod = TimeSpan.FromMilliseconds(300),
            TimeProvider = Clock,
        };
        _tweak?.Invoke(options);
        // Access times are taken as usable everywhere so the cold-file tests run the same on every file system; the
        // probe that decides it for real has its own test.
        var adapterOptions = new FolderAdapterOptions { ScanInterval = TimeSpan.FromMilliseconds(250), AccessTimes = true };
        _adapterTweak?.Invoke(adapterOptions);
        Adapters = new ScriptedAdapterFactory(new FolderAdapterFactory(adapterOptions))
        {
            Before = (method, path, ct) => BeforeAdapterCall is { } before ? before(method, path, ct) : Task.CompletedTask,
        };
        _daemon = new SyncDaemon(
            Api,
            Adapters,
            options,
            LoggerFactory ?? FileLoggerFactory.FromEnvironment());
        await Daemon.StartAsync(CancellationToken.None);
    }

    public async Task StopDaemonAsync() => await Daemon.DisposeAsync();

    public async Task RestartAsync()
    {
        await StopDaemonAsync();
        await StartDaemonAsync();

        // A start that never becomes ready (catch-up retrying forever) fails the test instead of hanging the run.
        await Daemon.WaitUntilReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));
    }

    public Task AttachAsync(MountInfo mount, RuleSet? rules = null) =>
        Daemon.AttachAsync(mount.Id.ToString(), Root, rules, CancellationToken.None);

    /// <summary>The state of a path as the daemon sees it, or "none" while it knows nothing of it yet.</summary>
    public string StateOf(string rel)
    {
        try
        {
            return Daemon.GetStatus(null, PathOf(rel)).Path?.State ?? "none";
        }
        catch (Drive.Sync.Engine.SyncRequestException)
        {
            return "none";
        }
    }

    public string PathOf(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));

    public void Write(string rel, byte[] content)
    {
        var full = PathOf(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full) ?? Root);
        File.WriteAllBytes(full, content);
    }

    public byte[] Read(string rel) => File.ReadAllBytes(PathOf(rel));

    public bool Exists(string rel) => File.Exists(PathOf(rel)) || Directory.Exists(PathOf(rel));

    public long LengthOf(string rel) => new FileInfo(PathOf(rel)).Length;

    public async ValueTask DisposeAsync()
    {
        await Daemon.DisposeAsync();
        try
        {
            Directory.Delete(Home, recursive: true);
        }
        catch (IOException)
        {
            // A watcher or database handle that is still closing; the OS clears the temp folder.
        }
    }

    public static byte[] Random(int length, int? seed = null)
    {
        var data = new byte[length];
        if (seed is { } s)
        {
            new System.Random(s).NextBytes(data);
        }
        else
        {
            RandomNumberGenerator.Fill(data);
        }

        return data;
    }

    /// <summary>Waits for a path to reach a state, and says what state and queue it was stuck in when it does not.</summary>
    public async Task EventuallyStateAsync(string rel, string expected, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (StateOf(rel) == expected)
            {
                return;
            }

            await Task.Delay(50);
        }

        var status = Daemon.GetStatus(null, null).Mounts[0];
        var path = Daemon.GetStatus(null, PathOf(rel)).Path;
        Assert.Fail(
            $"{Name}: {rel} should be {expected} but is {StateOf(rel)} (version {path?.Version}, size {path?.Size}, file length {LengthOf(rel)}, queue {status.QueueDepth}, failed {status.Failed.Count}, "
            + $"states {string.Join(',', status.FileStates.Where(kv => kv.Value > 0).Select(kv => kv.Key + "=" + kv.Value))})");
    }

    public static async Task EventuallyAsync(Func<bool> condition, string what, int seconds = 30, Func<string>? context = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Timed out after {seconds}s waiting for: {what}{(context is null ? string.Empty : Environment.NewLine + context())}");
    }

    /// <summary>What the daemon, the folder and the server hold, for a failure message.</summary>
    public string Dump(FakeDriveServer server, MountId mount)
    {
        var status = Daemon.GetStatus(null, null).Mounts.FirstOrDefault();
        var local = Directory.Exists(Root)
            ? Directory.GetFileSystemEntries(Root, "*", SearchOption.AllDirectories)
                .Select(e => Path.GetRelativePath(Root, e) + (File.Exists(e) ? $"({new FileInfo(e).Length} {StateOf(Path.GetRelativePath(Root, e).Replace('\\', '/'))})" : "/"))
            : [];
        return $"[{Name}] server: {string.Join(", ", server.AllPaths(mount))} | local: {string.Join(", ", local)} | "
            + $"queue {status?.QueueDepth} failed {string.Join(";", status?.Failed.Select(f => f.Path + ":" + f.Reason) ?? [])} "
            + $"states {string.Join(",", status?.FileStates.Where(kv => kv.Value > 0).Select(kv => kv.Key + "=" + kv.Value) ?? [])}";
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Timed out after {seconds}s waiting for: {what}");
    }
}
