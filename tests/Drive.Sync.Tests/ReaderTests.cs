using Drive.Contracts.Mounts;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class ReaderTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _reader = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("shared");
        _reader = await TestDevice.StartAsync(_server, "reader", role: MountRole.Reader);
    }

    public async Task DisposeAsync() => await _reader.DisposeAsync();

    [Fact]
    public async Task A_reader_pulls_without_taking_a_lease()
    {
        var content = TestDevice.Random(300_000);
        await _server.SeedFileAsync(_mount.Id, "proj/App.sln", TestDevice.Random(100));
        await _server.SeedFileAsync(_mount.Id, "proj/a.txt", content);
        await _reader.AttachAsync(_mount);

        await _reader.Daemon.PullAsync(null, _reader.PathOf("proj/a.txt"), true, CancellationToken.None);

        Assert.Equal(content, _reader.Read("proj/a.txt"));
        Assert.Equal("hot", _reader.StateOf("proj/a.txt"));
        await TestDevice.EventuallyAsync(() => _reader.StateOf("proj/App.sln") == "hot", "the rest of the project");
        Assert.Null(_server.LeaseHolder(_mount.Id, "proj/a.txt"));
        Assert.Equal(0, _server.BatchLeaseCalls);
    }

    [Fact]
    public async Task A_local_edit_is_refused_without_reaching_the_server_and_listed_as_failed()
    {
        var content = TestDevice.Random(5000);
        await _server.SeedFileAsync(_mount.Id, "shared.txt", content);
        await _reader.AttachAsync(_mount);
        await _reader.Daemon.PullAsync(null, _reader.PathOf("shared.txt"), true, CancellationToken.None);

        _reader.Write("shared.txt", TestDevice.Random(6000));
        _reader.Write("new.txt", TestDevice.Random(100));

        await TestDevice.EventuallyAsync(
            () => _reader.Daemon.GetStatus(null, null).Mounts[0].Failed.Count(f => f.Path is "shared.txt" or "new.txt") == 2,
            "both refused writes to be listed");
        Assert.All(
            _reader.Daemon.GetStatus(null, null).Mounts[0].Failed,
            f => Assert.Contains("insufficient_role", f.Reason, StringComparison.Ordinal));
        Assert.Equal(0, _server.IntentsDeclared);
        Assert.Equal(content, _server.ReadFile(_mount.Id, "shared.txt"));
        Assert.Null(_server.Find(_mount.Id, "new.txt"));
    }

    [Fact]
    public async Task A_newer_version_turns_a_clean_copy_back_into_a_placeholder_and_keeps_an_edited_one()
    {
        await _server.SeedFileAsync(_mount.Id, "clean.txt", TestDevice.Random(2000, seed: 1));
        await _server.SeedFileAsync(_mount.Id, "edited.txt", TestDevice.Random(2000, seed: 2));
        await _reader.AttachAsync(_mount);
        await _reader.Daemon.PullAsync(null, _reader.PathOf("clean.txt"), true, CancellationToken.None);
        await _reader.Daemon.PullAsync(null, _reader.PathOf("edited.txt"), true, CancellationToken.None);
        await TestDevice.EventuallyAsync(() => _reader.StateOf("clean.txt") == "hot" && _reader.StateOf("edited.txt") == "hot", "both pulled");
        var local = TestDevice.Random(2500, seed: 9);
        _reader.Write("edited.txt", local);
        await TestDevice.EventuallyAsync(() => _reader.StateOf("edited.txt") != "hot", "the edit to be noticed");

        await _server.SeedFileAsync(_mount.Id, "clean.txt", TestDevice.Random(2100, seed: 3));
        await _server.SeedFileAsync(_mount.Id, "edited.txt", TestDevice.Random(2100, seed: 4));

        await _reader.EventuallyStateAsync("clean.txt", "placeholder");
        Assert.Equal(0, _reader.LengthOf("clean.txt"));
        await _reader.Daemon.PullAsync(null, _reader.PathOf("clean.txt"), true, CancellationToken.None);
        Assert.Equal(TestDevice.Random(2100, seed: 3), _reader.Read("clean.txt"));
        await Task.Delay(600);
        Assert.Equal(local, _reader.Read("edited.txt"));
        Assert.Empty(Directory.GetFiles(_reader.Root, "edited (conflict*"));
    }

    [Fact]
    public async Task A_refused_change_stays_listed_through_later_looks_at_the_file_and_is_not_tried_again()
    {
        // The quiet period is long enough that a change queued again would still be waiting, off the failed list, when
        // the status is read right after the look.
        await using var reader = await TestDevice.StartAsync(_server, "slow-reader", role: MountRole.Reader, tweak: o => o.QuietPeriod = TimeSpan.FromSeconds(2));
        await reader.AttachAsync(_mount);
        reader.Write("new.txt", TestDevice.Random(100, seed: 7));
        await TestDevice.EventuallyAsync(
            () => reader.Daemon.GetStatus(null, null).Mounts[0].Failed.Any(f => f.Path == "new.txt"), "the refused write to be listed");
        var engine = reader.Daemon.EngineFor(_mount.Id.ToString());
        var adapter = reader.Adapters?.Latest ?? throw new InvalidOperationException("No adapter.");
        var listedAfterLook = new List<bool>();

        for (var look = 0; look < 3; look++)
        {
            var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.Steps = (step, _) =>
            {
                if (step == "reconciled:new.txt")
                {
                    lock (listedAfterLook)
                    {
                        listedAfterLook.Add(reader.Daemon.GetStatus(null, null).Mounts[0].Failed.Any(f => f.Path == "new.txt"));
                    }

                    looked.TrySetResult();
                }

                return Task.CompletedTask;
            };
            await adapter.Sink!.ReportAsync(new Drive.Sync.Platform.LocalEvent(Drive.Sync.Platform.LocalEventKind.Modified, "new.txt"), CancellationToken.None);
            await looked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        engine.Steps = null;
        Assert.Equal([true, true, true], listedAfterLook);
        var failed = Assert.Single(reader.Daemon.GetStatus(null, null).Mounts[0].Failed, f => f.Path == "new.txt");
        Assert.Contains("insufficient_role", failed.Reason, StringComparison.Ordinal);
        Assert.Equal(1, failed.Attempts);
        Assert.Equal(0, _server.IntentsDeclared);
    }
}
