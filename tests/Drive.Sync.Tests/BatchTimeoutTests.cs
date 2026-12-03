using Drive.Contracts.Errors;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

/// <summary>How a batch call that gets no answer, or no connection, changes the size of the next one.</summary>
public sealed class BatchTimeoutTests
{
    private sealed class ConnectionFailure(bool timeout) : Exception("no answer"), IConnectionFailure
    {
        public string Reason => Message;

        public bool IsTimeout => timeout;
    }

    private static async Task<int> CapAfterOneFailedDeclareAsync(bool timeout)
    {
        var server = new FakeDriveServer();
        var mount = server.CreateMount("timeouts");
        await using var device = await TestDevice.StartAsync(server, "a");
        await device.AttachAsync(mount);
        var engine = device.Daemon.EngineFor(mount.Id.ToString());
        var before = engine.BatchCap;
        var failed = 0;
        server.Hook = (_, call, _) =>
            call == "DeclareIntentsAsync" && Interlocked.Exchange(ref failed, 1) == 0
                ? throw new ConnectionFailure(timeout)
                : Task.CompletedTask;

        for (var i = 0; i < 20; i++)
        {
            device.Write($"f{i}.txt", TestDevice.Random(100, seed: i));
        }

        await TestDevice.EventuallyAsync(
            () => Enumerable.Range(0, 20).All(i => server.Find(mount.Id, $"f{i}.txt")?.Version?.Number == 1), "every file to go up after the failure", 60);
        Assert.Equal(1, Volatile.Read(ref failed));
        return engine.BatchCap * 1000 / before;
    }

    [Fact]
    public async Task A_batch_that_timed_out_is_sent_again_at_half_the_size()
    {
        Assert.Equal(500, await CapAfterOneFailedDeclareAsync(timeout: true));
    }

    [Fact]
    public async Task A_batch_that_could_not_connect_keeps_its_size()
    {
        Assert.Equal(1000, await CapAfterOneFailedDeclareAsync(timeout: false));
    }
}
