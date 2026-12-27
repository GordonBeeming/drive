using System.Collections.Concurrent;
using Drive.Contracts;
using Drive.Contracts.Nodes;
using Drive.Sync.FileProvider.Host;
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
    public async Task Non_full_catalog_error_leaves_the_folder_unsettled_and_polling_continues()
    {
        var failOnce = 1;
        _adapter.CatalogForTest.BeforeWrite = sql =>
        {
            if (sql.StartsWith("INSERT INTO items ", StringComparison.Ordinal) && Interlocked.Exchange(ref failOnce, 0) == 1)
            {
                throw new SqliteException("database is busy", 5);
            }
        };

        File.WriteAllText(_system.FullPath("first.txt"), "first");
        File.WriteAllText(_system.FullPath("second.txt"), "second");

        await Wait.UntilAsync(() => _sink.Has(LocalEventKind.Created, "first.txt") && _sink.Has(LocalEventKind.Created, "second.txt"),
            "the poll to register both files after one save failed");
        Assert.Equal(0, Volatile.Read(ref failOnce));
        Assert.Empty(_sink.Pressure);
    }

    [Theory]
    [InlineData(WireOps.Create)]
    [InlineData(WireOps.Modify)]
    public async Task Rejected_extension_write_cleans_up_its_payload_and_wakes_the_system_after_recovery(string operation)
    {
        const string name = "new.txt";
        byte[] content = [1, 2, 3];
        await Wait.UntilAsync(() => _system.ResolvedErrors == 1, "the startup recovery signal");
        var probeWrites = 0;
        var hostAttempts = 0;
        _system.BeforeResolveErrors = () =>
        {
            if (Interlocked.Increment(ref hostAttempts) == 1)
            {
                throw new HostUnavailableException("The system could not resolve errors yet.");
            }
        };
        Volatile.Write(ref _diskFull, 1);
        _adapter.CatalogForTest.BeforeWrite = sql =>
        {
            var isSequenceWrite = sql.StartsWith("INSERT INTO meta ", StringComparison.Ordinal);
            // The first staging attempt reaches the item save. Subsequent probe writes also fail until space is freed.
            if (Volatile.Read(ref _diskFull) == 1 && (sql.StartsWith("INSERT INTO items ", StringComparison.Ordinal)
                || (Volatile.Read(ref _writeFailures) > 0 && isSequenceWrite)))
            {
                Interlocked.Increment(ref _writeFailures);
                throw new SqliteException("database or disk is full", 13);
            }

            if (Volatile.Read(ref _diskFull) == 0 && isSequenceWrite)
            {
                Interlocked.Increment(ref probeWrites);
            }
        };
        var request = new WireRequest
        {
            Op = operation,
            Item = "removed-item",
            Parent = WireIds.Root,
            Name = name,
            Kind = WireKinds.File,
            Fields = [WireFields.Contents],
        };

        using (var payload = new MemoryStream(content))
        {
            var rejected = await _adapter.HandleAsync(request, payload, CancellationToken.None);
            try
            {
                Assert.Equal(WireErrorCodes.Unavailable, rejected.Header.Error?.Code);
            }
            finally
            {
                rejected.Finished?.Invoke();
            }
        }

        Assert.Null(_adapter.CatalogForTest.FindByPath(name));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "state", "staging")));
        await Wait.UntilAsync(() => Volatile.Read(ref _writeFailures) >= 3, "the extension recovery probe to retry");
        AssertReportedDiskFull("file provider extension writes");
        Assert.Equal(1, _system.ResolvedErrors);

        Volatile.Write(ref _diskFull, 0);
        await Wait.UntilAsync(() => _system.ResolvedErrors == 2, "the disk recovery signal");
        AssertReportedDiskFull("file provider extension writes");
        Assert.Equal(2, Volatile.Read(ref hostAttempts));
        Assert.Equal(1, Volatile.Read(ref probeWrites));

        using var retryPayload = new MemoryStream(content);
        var reply = await _adapter.HandleAsync(request, retryPayload, CancellationToken.None);
        try
        {
            Assert.True(reply.Header.Ok, reply.Header.Error?.Message);
            var staged = Assert.IsType<string>(_adapter.CatalogForTest.FindByPath(name)?.StagedPath);
            Assert.Equal(content, File.ReadAllBytes(staged));
            Assert.Equal(2, _system.ResolvedErrors);
        }
        finally
        {
            reply.Finished?.Invoke();
        }

        await AssertDiskPressureClearedAsync("file provider extension writes");
    }

    [Fact]
    public async Task Small_catalog_write_keeps_pressure_and_throttles_signals_until_the_request_expires()
    {
        const string name = "large.txt";
        var request = new WireRequest { Op = WireOps.Create, Name = name, Parent = WireIds.Root, Kind = WireKinds.File };
        await Wait.UntilAsync(() => _system.ResolvedErrors == 1, "the startup recovery signal");
        BlockCatalogWrites("INSERT INTO items ");

        async Task RejectWriteAsync()
        {
            using var payload = new MemoryStream([1, 2, 3]);
            var reply = await _adapter.HandleAsync(request, payload, CancellationToken.None);
            try
            {
                Assert.Equal(WireErrorCodes.Unavailable, reply.Header.Error?.Code);
            }
            finally
            {
                reply.Finished?.Invoke();
            }
        }

        await RejectWriteAsync();
        await Wait.UntilAsync(() => _system.ResolvedErrors == 2, "the first recovery signal after the small meta write");
        await RejectWriteAsync();
        await Wait.UntilAsync(() => _system.ResolvedErrors == 3, "a later recovery signal after backoff");
        await RejectWriteAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(150));
        Assert.Equal(3, _system.ResolvedErrors);
        AssertReportedDiskFull("file provider extension writes");

        Volatile.Write(ref _diskFull, 0);
        var unrelated = await _adapter.HandleAsync(
            new WireRequest { Op = WireOps.Create, Name = "other", Parent = WireIds.Root, Kind = WireKinds.Dir },
            Stream.Null, CancellationToken.None);
        try
        {
            Assert.True(unrelated.Header.Ok);
        }
        finally
        {
            unrelated.Finished?.Invoke();
        }

        AssertReportedDiskFull("file provider extension writes");

        // The latest delivery must be signaled even after a gap longer than the abandonment window.
        _clock.Advance(TimeSpan.FromMinutes(6));
        await Wait.UntilAsync(() => _system.ResolvedErrors == 4, "the recovery signal for the latest delivery");
        AssertReportedDiskFull("file provider extension writes");

        // A caller may then leave or cancel the rejected operation without telling the daemon.
        await Wait.UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromMinutes(6));
            return _sink.Pressure.Count == 2;
        }, "the signaled request's retry window to expire");
        await AssertDiskPressureClearedAsync("file provider extension writes");
        Assert.Equal(4, _system.ResolvedErrors);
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
        private long _offsetTicks;

        public void Advance(TimeSpan amount) => Interlocked.Add(ref _offsetTicks, amount.Ticks);

        public void ExpireStagedFiles() => Advance(TimeSpan.FromHours(1));

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == TimeSpan.FromSeconds(30) ? TimeSpan.FromMilliseconds(50) : dueTime, period);
    }
}
