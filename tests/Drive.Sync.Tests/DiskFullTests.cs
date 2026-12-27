using Drive.Sync.Control;
using Drive.Sync.Platform;
using Drive.Sync.State;
using Drive.Sync.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Drive.Sync.Tests;

public sealed class DiskFullTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claimed_upload_recovers_after_disk_full_prevents_settlement(bool loseCommitResponse)
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        using var logger = new CapturingLoggerFactory();
        await using var device = await TestDevice.StartAsync(server, "a", loggerFactory: logger);
        await device.AttachAsync(mount);
        await using var control = await DaemonControlClient.ConnectAsync(device.Daemon.ControlSocketPath, CancellationToken.None);

        var store = device.Daemon.StoreForTests;
        var diskFull = 0;
        var contentFailures = 0;
        var retryFailures = 0;
        var settlementFailures = 0;
        store.BeforeWrite = sql =>
        {
            if (Volatile.Read(ref diskFull) == 0)
            {
                return;
            }

            if (sql.StartsWith("UPDATE nodes SET state = @s, version_id", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref contentFailures);
            }
            else if (sql.StartsWith("UPDATE transfers SET state = 0", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref settlementFailures);
                if (sql.Contains("not_before = @nb", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref retryFailures);
                }
            }
            else
            {
                return;
            }

            throw new SqliteException("database or disk is full", 13);
        };

        var reachedCommit = 0;
        server.AfterHook = (_, call, _) =>
        {
            if (call == nameof(FakeDriveApi.CommitUploadsAsync) && Interlocked.Exchange(ref reachedCommit, 1) == 0)
            {
                Volatile.Write(ref diskFull, 1);
                if (loseCommitResponse)
                {
                    throw new IOException("The test dropped the commit response.");
                }
            }

            return Task.CompletedTask;
        };

        const string path = "upload.bin";
        var bytes = TestDevice.Random(200_000, seed: 18);
        device.Write(path, bytes);
        try
        {
            await TestDevice.EventuallyAsync(
                () => Volatile.Read(ref settlementFailures) >= 3,
                "multiple failed writes to put the claimed upload back in the queue",
                seconds: 10,
                context: () => device.Dump(server, mount.Id));

            Assert.Equal(loseCommitResponse ? 0 : 1, Volatile.Read(ref contentFailures));
            if (loseCommitResponse)
            {
                Assert.True(Volatile.Read(ref retryFailures) > 0);
            }

            var node = server.Find(mount.Id, path) ?? throw new InvalidOperationException("The upload never reached the server.");
            var transfer = Assert.Single(store.ListTransfersForNode(mount.Id, node.Id));
            Assert.Equal(TransferState.Running, transfer.State);
            Assert.Equal(0, transfer.Attempts);

            var status = Assert.Single((await control.StatusAsync(null, null, CancellationToken.None)).Mounts);
            Assert.Equal("disk-full", status.State);
            Assert.Contains("free disk space", status.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, status.QueueDepth);
            Assert.Empty(status.Failed);
            Assert.Single(logger.Entries, entry =>
                entry.Level == LogLevel.Warning && entry.Message.Contains("free disk space", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Volatile.Write(ref diskFull, 0);
        }

        await TestDevice.EventuallyAsync(async () =>
        {
            var status = Assert.Single((await control.StatusAsync(null, null, CancellationToken.None)).Mounts);
            return status.State == "ready" && status.QueueDepth == 0 && device.StateOf(path) == "hot";
        }, "the same daemon to reconcile the upload and clear disk-full");

        var recovered = Assert.Single((await control.StatusAsync(null, null, CancellationToken.None)).Mounts);
        Assert.Null(recovered.Error);
        Assert.Empty(recovered.Failed);
        Assert.Equal(bytes, device.Read(path));
        Assert.Equal(bytes, server.ReadFile(mount.Id, path));
        Assert.Equal(1, server.Find(mount.Id, path)?.Version?.Number);
        Assert.Equal(1, server.IntentsDeclared);
        Assert.Equal(1, server.Commits);
        Assert.Equal(bytes.Length, server.ChunkBytesReceived);
    }

    [Fact]
    public async Task A_successful_requeue_keeps_disk_full_until_the_transfer_is_settled()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        using var logger = new CapturingLoggerFactory();
        await using var device = await TestDevice.StartAsync(server, "a", loggerFactory: logger);
        await device.AttachAsync(mount);

        var store = device.Daemon.StoreForTests;
        var retryFailures = 0;
        store.BeforeWrite = sql =>
        {
            // The smaller guarded requeue succeeds while the normal retry update hits FULL.
            if (sql.StartsWith("UPDATE transfers SET state = 0, not_before = @nb", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref retryFailures);
                throw new SqliteException("database or disk is full", 13);
            }
        };

        var uploadCalls = 0;
        var reachedReplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishReplay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Hook = (_, call, ct) =>
        {
            if (call != nameof(FakeDriveApi.UploadMountChunksAsync))
            {
                return Task.CompletedTask;
            }

            if (Interlocked.Increment(ref uploadCalls) <= 3)
            {
                throw new HttpRequestException("The test interrupted the upload.");
            }

            reachedReplay.TrySetResult();
            return finishReplay.Task.WaitAsync(ct);
        };

        const string path = "interrupted.bin";
        var bytes = TestDevice.Random(200_000, seed: 19);
        device.Write(path, bytes);
        try
        {
            await reachedReplay.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(3, Volatile.Read(ref retryFailures));
            Assert.Equal("disk-full", Assert.Single(device.Daemon.GetStatus(null, null).Mounts).State);
            Assert.Single(logger.Entries, entry =>
                entry.Level == LogLevel.Warning && entry.Message.Contains("free disk space", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            finishReplay.TrySetResult();
        }

        await TestDevice.EventuallyAsync(() =>
        {
            var status = Assert.Single(device.Daemon.GetStatus(null, null).Mounts);
            return status.State == "ready" && status.QueueDepth == 0 && device.StateOf(path) == "hot";
        }, "the replay to settle the transfer and clear disk-full");

        Assert.Equal(bytes, server.ReadFile(mount.Id, path));
        Assert.Equal(1, server.Commits);
    }

    [Fact]
    public async Task A_single_local_create_event_survives_more_than_five_full_disk_writes()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        await using var device = await TestDevice.StartAsync(server, "a", adapterTweak: options =>
        {
            options.UseWatcher = false;
            options.ScanInterval = TimeSpan.FromHours(1);
        });
        await device.AttachAsync(mount);
        var sink = device.Adapters?.Latest?.Sink ?? throw new InvalidOperationException("The adapter has no event sink.");
        var diskFull = 1;
        var failedEnqueues = 0;
        device.Daemon.StoreForTests.BeforeWrite = sql =>
        {
            // The node insert has already run in the same transaction when its transfer enqueue fails.
            if (Volatile.Read(ref diskFull) == 1 && sql.StartsWith("INSERT INTO transfers", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref failedEnqueues);
                throw new SqliteException("database or disk is full", 13);
            }
        };

        const string path = "new.txt";
        var bytes = "one create event"u8.ToArray();
        device.Write(path, bytes);
        await sink.ReportAsync(new LocalEvent(LocalEventKind.Created, path), CancellationToken.None);
        try
        {
            await TestDevice.EventuallyAsync(
                () => Volatile.Read(ref failedEnqueues) > 5, "the one event to survive the normal retry limit", seconds: 10);

            var status = Assert.Single(device.Daemon.GetStatus(null, null).Mounts);
            Assert.Equal("disk-full", status.State);
            Assert.Equal(0, status.QueueDepth);
            Assert.Equal("none", device.StateOf(path));
            Assert.Null(server.Find(mount.Id, path));
        }
        finally
        {
            Volatile.Write(ref diskFull, 0);
        }

        await TestDevice.EventuallyAsync(() =>
        {
            var status = Assert.Single(device.Daemon.GetStatus(null, null).Mounts);
            return status.State == "ready" && status.QueueDepth == 0 && device.StateOf(path) == "hot";
        }, "the original create event to upload after writes recover");

        Assert.Equal(bytes, server.ReadFile(mount.Id, path));
        Assert.Equal(1, server.Commits);
    }
}
