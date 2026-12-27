using System.Collections.Concurrent;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.FileProvider.Tests.Support;
using Drive.Sync.FileProvider.Wire;
using Drive.Sync.Platform;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.FileProvider.Tests;

public sealed class CatalogRecoveryTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fr" + Guid.NewGuid().ToString("N")[..8]);
    private readonly RecoveryClock _clock = new();
    private readonly RecordingSink _sink = new();
    private readonly FakeSystem _system;
    private readonly FileProviderAdapterFactory _factory;
    private readonly FileProviderAdapter _adapter;
    private int _diskFull;
    private int _writeFailures;

    public CatalogRecoveryTests()
    {
        Directory.CreateDirectory(_root);
        _system = new FakeSystem(_root) { AutoDownload = false };
        _factory = FileProviderAdapterFactory.ForTesting(
            new FileProviderOptions
            {
                GroupContainer = _system.SocketDirectory,
                WatchDomainFolder = false,
                PollInterval = TimeSpan.FromMilliseconds(20),
                CreateSettle = TimeSpan.FromMilliseconds(20),
            },
            _system, _system, null, _clock);
        _adapter = (FileProviderAdapter)_factory.Create(
            new PlatformAdapterContext(MountId.New(), "m", Path.Combine(_root, "link"), Path.Combine(_root, "state")));
    }

    public Task InitializeAsync() => _adapter.StartAsync(_sink, CancellationToken.None);

    public async Task DisposeAsync()
    {
        await _adapter.DisposeAsync();
        await _factory.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Catalog_full_during_registration_and_edit_does_not_stop_the_poll()
    {
        const string name = "local.txt";
        var path = _system.FullPath(name);
        // Fail after the insert to also exercise atomicity between saving the row and clearing its tombstone.
        BlockCatalogWrites("DELETE FROM tombstones ");
        File.WriteAllText(path, "created outside the extension");

        await Wait.UntilAsync(() => Volatile.Read(ref _writeFailures) >= 2, "the poll to retry a failed insert");
        Assert.Null(_adapter.CatalogForTest.FindByPath(name));
        Assert.Empty(_sink.Events);
        AssertReportedDiskFull("file provider scan");
        Volatile.Write(ref _diskFull, 0);

        await Wait.UntilAsync(() => _sink.Has(LocalEventKind.Created, name), "the poll to rediscover the file");
        await AssertDiskPressureClearedAsync("file provider scan");

        BlockCatalogWrites("INSERT INTO items ");
        File.WriteAllText(path, "an edit with a different length");
        await Wait.UntilAsync(() => Volatile.Read(ref _writeFailures) >= 2, "the poll to retry observing the edit");
        Assert.False(_sink.Has(LocalEventKind.Modified, name));
        Volatile.Write(ref _diskFull, 0);

        await Wait.UntilAsync(() => _sink.Has(LocalEventKind.Modified, name), "the poll to report the edit");
    }

    [Fact]
    public async Task Catalog_full_during_cleanup_keeps_the_staged_file_until_a_later_sweep()
    {
        const string name = "expired.bin";
        await _adapter.MaterializePlaceholderAsync(new PlaceholderSpec(name, NodeKind.File, 3, 1), CancellationToken.None);
        await _adapter.HydrateAsync(name, new MemoryStream([1, 2, 3]), 1, CancellationToken.None);
        var staged = Assert.IsType<string>(_adapter.CatalogForTest.FindByPath(name)?.StagedPath);

        BlockCatalogWrites("INSERT INTO items ");
        _clock.ExpireStagedFiles();
        await Wait.UntilAsync(() => Volatile.Read(ref _writeFailures) >= 2, "the sweep to retry a failed catalog update");
        Assert.Equal(staged, _adapter.CatalogForTest.FindByPath(name)?.StagedPath);
        Assert.True(File.Exists(staged));
        AssertReportedDiskFull("file provider staged cleanup");

        Volatile.Write(ref _diskFull, 0);
        await Wait.UntilAsync(() => !File.Exists(staged), "the sweep to remove the staged file");
        Assert.Null(_adapter.CatalogForTest.FindByPath(name)?.StagedPath);
        await AssertDiskPressureClearedAsync("file provider staged cleanup");
    }

    [Fact]
    public async Task Extension_create_does_not_treat_catalog_full_as_a_duplicate_name()
    {
        const string name = "new-folder";
        BlockCatalogWrites("INSERT INTO items ");
        var request = new WireRequest { Op = WireOps.Create, Parent = WireIds.Root, Name = name, Kind = WireKinds.Dir };

        var error = await Assert.ThrowsAsync<SqliteException>(() => _adapter.HandleAsync(request, Stream.Null, CancellationToken.None));
        Assert.Equal(13, error.SqliteErrorCode);
        Assert.Null(_adapter.CatalogForTest.FindByPath(name));

        Volatile.Write(ref _diskFull, 0);
        var reply = await _adapter.HandleAsync(request, Stream.Null, CancellationToken.None);
        try
        {
            Assert.True(reply.Header.Ok, reply.Header.Error?.Message);
        }
        finally
        {
            reply.Finished?.Invoke();
        }
    }

    private void AssertReportedDiskFull(string operation)
    {
        var report = Assert.Single(_sink.Pressure);
        Assert.Equal(operation, report.Operation);
        Assert.Equal(13, Assert.IsType<SqliteException>(report.Failure).SqliteErrorCode);
    }

    private async Task AssertDiskPressureClearedAsync(string operation)
    {
        await Wait.UntilAsync(() => _sink.Pressure.Count == 2, "the adapter to report recovery once");
        Assert.Equal((operation, (Exception?)null), _sink.Pressure.Last());
    }

    private void BlockCatalogWrites(string statementPrefix)
    {
        Volatile.Write(ref _writeFailures, 0);
        Volatile.Write(ref _diskFull, 1);
        _adapter.CatalogForTest.BeforeWrite = sql =>
        {
            if (sql.StartsWith(statementPrefix, StringComparison.Ordinal) && Volatile.Read(ref _diskFull) == 1)
            {
                Interlocked.Increment(ref _writeFailures);
                throw new SqliteException("database or disk is full", 13);
            }
        };
    }

    private sealed class RecordingSink : ILocalEventSink
    {
        public ConcurrentQueue<LocalEvent> Events { get; } = new();

        public ConcurrentQueue<(string Operation, Exception? Failure)> Pressure { get; } = new();

        public void ReportDiskPressure(string operation, Exception? failure) => Pressure.Enqueue((operation, failure));

        public bool Has(LocalEventKind kind, string path) => Events.Any(e => e.Kind == kind && e.Path == path);

        public bool IsIgnored(string path) => false;

        public Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken)
        {
            Events.Enqueue(localEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class RecoveryClock : TimeProvider
    {
        private int _expired;

        public void ExpireStagedFiles() => Volatile.Write(ref _expired, 1);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddHours(Volatile.Read(ref _expired));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == TimeSpan.FromSeconds(30) ? TimeSpan.FromMilliseconds(50) : dueTime, period);
    }
}
