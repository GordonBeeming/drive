using Drive.Sync.Tests.Fakes;
using Microsoft.Data.Sqlite;

namespace Drive.Sync.Tests;

public sealed class BatchDiskFullTests
{
    [Fact]
    public async Task A_prepare_worker_recovers_its_claim_after_a_sibling_cancels_the_batch()
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("work");
        await using var device = await TestDevice.StartAsync(server, "a", tweak: options => options.TransferConcurrency = 2, adapterTweak: options =>
        {
            options.UseWatcher = false;
            options.ScanInterval = TimeSpan.FromHours(1);
        });

        var startBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string changedPath = "changed.bin";
        const string siblingPath = "sibling.bin";
        var changedBytes = TestDevice.Random(3100, seed: 2);
        var siblingBytes = TestDevice.Random(2600, seed: 3);
        var writesFailed = 0;
        var changedReads = 0;
        var siblingReads = 0;
        device.Daemon.EngineSteps = (step, ct) =>
            step == "transfers:claim" ? startBatch.Task.WaitAsync(ct) : Task.CompletedTask;
        device.BeforeAdapterCall = async (method, path, ct) =>
        {
            if (method != nameof(ScriptedAdapter.OpenReadAsync))
            {
                return;
            }

            if (path == siblingPath && Interlocked.Increment(ref siblingReads) == 1)
            {
                // The sibling encounters FULL as the failed retry write cancels parallel preparation.
                using var registration = ct.Register(() => siblingCancelled.TrySetResult());
                siblingReading.TrySetResult();
                await siblingCancelled.Task;
                throw new SqliteException("database or disk is full", 13);
            }

            if (path == changedPath && Interlocked.Increment(ref changedReads) == 1)
            {
                await siblingReading.Task.WaitAsync(ct);
                device.Write(changedPath, changedBytes);
            }
        };
        device.Daemon.StoreForTests.BeforeWrite = sql =>
        {
            if (sql.StartsWith("UPDATE transfers SET state = 0, not_before = @nb", StringComparison.Ordinal)
                && Interlocked.Increment(ref writesFailed) == 1)
            {
                throw new SqliteException("database or disk is full", 13);
            }
        };

        device.Write(changedPath, TestDevice.Random(2100, seed: 1));
        device.Write(siblingPath, siblingBytes);
        await device.AttachAsync(mount);
        Assert.Equal(2, Assert.Single(device.Daemon.GetStatus(null, null).Mounts).QueueDepth);
        device.Clock.Advance(TimeSpan.FromSeconds(1));
        startBatch.SetResult();

        await siblingCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await TestDevice.EventuallyAsync(() =>
        {
            var status = Assert.Single(device.Daemon.GetStatus(null, null).Mounts);
            return status.State == "ready" && status.QueueDepth == 0 && server.Commits == 2;
        }, "both claimed uploads to finish after the failed prepare batch", seconds: 10, context: () => device.Dump(server, mount.Id));

        Assert.Equal(changedBytes, server.ReadFile(mount.Id, changedPath));
        Assert.Equal(siblingBytes, server.ReadFile(mount.Id, siblingPath));
    }
}
