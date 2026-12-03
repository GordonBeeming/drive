using System.Diagnostics;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Drive.Contracts.Mounts;
using Drive.Sync.Engine;
using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.Tests;

public sealed class OrderingAndRetryTests : IAsyncLifetime
{
    private readonly FakeDriveServer _server = new();
    private MountInfo _mount = null!;
    private TestDevice _a = null!;

    public async Task InitializeAsync()
    {
        _mount = _server.CreateMount("work");
        _a = await TestDevice.StartAsync(_server, "a");
        await _a.AttachAsync(_mount);
    }

    public async Task DisposeAsync() => await _a.DisposeAsync();

    private long VersionOf(string path) => _server.Find(_mount.Id, path)?.Version?.Number ?? 0;

    private bool NoConflictNames() => !_server.AllPaths(_mount.Id).Any(p => p.Contains("(conflict", StringComparison.Ordinal))
        && Directory.GetFileSystemEntries(_a.Root, "*(conflict*", SearchOption.AllDirectories).Length == 0;

    // ---- tree operations arrive in order ----

    [Fact]
    public async Task A_folder_made_again_while_the_delete_of_the_old_one_is_still_on_its_way_keeps_its_name()
    {
        _a.Write("build/out.txt", TestDevice.Random(500));
        await TestDevice.EventuallyAsync(() => VersionOf("build/out.txt") == 1, "the first upload");
        var oldId = _server.Find(_mount.Id, "build")?.Id;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "DeleteNodeAsync")
            {
                Interlocked.Increment(ref held);
                await release.Task.WaitAsync(ct);
            }
        };

        Directory.Delete(_a.PathOf("build"), recursive: true);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref held) > 0, "the delete to be on its way");

        // The first delete to reach the server can be the file's, with the folder's own removal not yet seen by the
        // engine; the folder is made again only once the engine has recorded the whole removal.
        await TestDevice.EventuallyAsync(
            () => _a.StateOf("build") == "none" && _a.StateOf("build/out.txt") == "none", "the engine to have recorded the folder as removed");
        Directory.CreateDirectory(_a.PathOf("build"));
        _a.Write("build/new.txt", TestDevice.Random(300));
        await Task.Delay(1500);
        release.SetResult();

        await TestDevice.EventuallyAsync(() => VersionOf("build/new.txt") == 1, "the new file under the new folder");
        Assert.NotEqual(oldId, _server.Find(_mount.Id, "build")?.Id);
        Assert.Null(_server.Find(_mount.Id, "build/out.txt"));
        await Task.Delay(800);
        Assert.True(NoConflictNames(), string.Join(", ", _server.AllPaths(_mount.Id)));
    }

    [Fact]
    public async Task A_folder_removed_and_made_again_before_the_engine_looks_keeps_its_node_and_loses_nothing_the_user_has()
    {
        _a.Write("build/out.txt", TestDevice.Random(500));
        _a.Write("build/keep.txt", TestDevice.Random(400, seed: 7));
        await TestDevice.EventuallyAsync(() => VersionOf("build/out.txt") == 1 && VersionOf("build/keep.txt") == 1, "the first upload");
        var oldId = _server.Find(_mount.Id, "build")?.Id;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "DeleteNodeAsync")
            {
                Interlocked.Increment(ref held);
                await release.Task.WaitAsync(ct);
            }
        };

        // The state that matters: the engine has seen the file's removal and the folder is still there.
        File.Delete(_a.PathOf("build/out.txt"));
        await TestDevice.EventuallyAsync(
            () => _a.StateOf("build/out.txt") == "none" && _a.StateOf("build") != "none" && Volatile.Read(ref held) > 0,
            "the engine to have seen the file removed and not the folder");
        var keep = File.ReadAllBytes(_a.PathOf("build/keep.txt"));
        Directory.Delete(_a.PathOf("build"), recursive: true);
        Directory.CreateDirectory(_a.PathOf("build"));
        File.WriteAllBytes(_a.PathOf("build/keep.txt"), keep);
        _a.Write("build/new.txt", TestDevice.Random(300, seed: 8));
        release.SetResult();

        await TestDevice.EventuallyAsync(() => VersionOf("build/new.txt") == 1, "the new file under the folder", context: () => _a.Dump(_server, _mount.Id));
        Assert.Equal(oldId, _server.Find(_mount.Id, "build")?.Id);
        Assert.Null(_server.Find(_mount.Id, "build/out.txt"));
        Assert.Equal(keep, _server.ReadFile(_mount.Id, "build/keep.txt"));
        Assert.Equal(TestDevice.Random(300, seed: 8), _server.ReadFile(_mount.Id, "build/new.txt"));
        Assert.True(NoConflictNames(), string.Join(", ", _server.AllPaths(_mount.Id)));
    }

    [Fact]
    public async Task A_folder_made_again_while_the_delete_is_on_its_way_and_the_feed_is_behind_still_ends_with_the_new_content()
    {
        _server.FeedDelay = TimeSpan.FromSeconds(4);
        _a.Write("build/out.txt", TestDevice.Random(500));
        await TestDevice.EventuallyAsync(() => VersionOf("build/out.txt") == 1, "the first upload");
        var oldId = _server.Find(_mount.Id, "build")?.Id;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "DeleteNodeAsync")
            {
                Interlocked.Increment(ref held);
                await release.Task.WaitAsync(ct);
            }
        };

        Directory.Delete(_a.PathOf("build"), recursive: true);
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref held) > 0, "the delete to be on its way");

        // The first delete to reach the server can be the file's, with the folder's own removal not yet seen by the
        // engine; the folder is made again only once the engine has recorded the whole removal.
        await TestDevice.EventuallyAsync(
            () => _a.StateOf("build") == "none" && _a.StateOf("build/out.txt") == "none", "the engine to have recorded the folder as removed");
        Directory.CreateDirectory(_a.PathOf("build"));
        _a.Write("build/new.txt", TestDevice.Random(300));
        await Task.Delay(1500);
        release.SetResult();
        _server.FeedDelay = TimeSpan.Zero;

        await TestDevice.EventuallyAsync(() => VersionOf("build/new.txt") == 1, "the new file under the new folder");
        Assert.NotEqual(oldId, _server.Find(_mount.Id, "build")?.Id);
        Assert.Null(_server.Find(_mount.Id, "build/out.txt"));
        await Task.Delay(800);
        Assert.True(NoConflictNames(), string.Join(", ", _server.AllPaths(_mount.Id)));
    }

    [Fact]
    public async Task A_safe_save_by_renaming_the_old_file_away_and_the_new_one_into_place_keeps_both_names()
    {
        var original = TestDevice.Random(2000, seed: 1);
        _a.Write("doc.txt", original);
        await TestDevice.EventuallyAsync(() => VersionOf("doc.txt") == 1, "the first upload");
        var edited = TestDevice.Random(2500, seed: 2);

        File.Move(_a.PathOf("doc.txt"), _a.PathOf("doc.bak"));
        _a.Write("doc.tmp", edited);
        File.Move(_a.PathOf("doc.tmp"), _a.PathOf("doc.txt"));

        await TestDevice.EventuallyAsync(
            () => _server.ReadFile(_mount.Id, "doc.txt") is { } now && now.SequenceEqual(edited)
                && _server.ReadFile(_mount.Id, "doc.bak") is { } kept && kept.SequenceEqual(original),
            "the new content under doc.txt and the old content under doc.bak");
        await Task.Delay(800);
        Assert.True(NoConflictNames(), string.Join(", ", _server.AllPaths(_mount.Id)));
        Assert.Null(_server.Find(_mount.Id, "doc.tmp"));
    }

    // ---- answers that mean "not now" ----

    [Fact]
    public async Task Being_throttled_many_times_does_not_use_up_attempts_and_the_wait_the_server_asked_for_is_kept()
    {
        var calls = new List<DateTime>();
        var refusals = 0;
        _server.Hook = (_, call, _) =>
        {
            if (call == "DeclareIntentsAsync")
            {
                lock (calls)
                {
                    calls.Add(DateTime.UtcNow);
                }

                if (Interlocked.Increment(ref refusals) <= 12)
                {
                    var retryAfter = refusals == 1 ? 2 : (int?)null;
                    throw new DriveApiException(ApiProblem.For(ErrorCodes.RateLimited) with { RetryAfterSeconds = retryAfter });
                }
            }

            return Task.CompletedTask;
        };

        _a.Write("throttled.txt", TestDevice.Random(1000));

        await TestDevice.EventuallyAsync(() => VersionOf("throttled.txt") == 1, "the upload after thirteen tries", seconds: 60);
        Assert.Empty(_a.Daemon.GetStatus(null, null).Mounts[0].Failed);
        lock (calls)
        {
            Assert.True((calls[1] - calls[0]).TotalSeconds >= 1.8, $"retried after {(calls[1] - calls[0]).TotalSeconds:0.0}s, the server asked for 2");
        }
    }

    [Fact]
    public async Task While_the_session_is_signed_out_the_queue_waits_and_nothing_fails_then_it_resumes()
    {
        var signedOut = true;
        var declares = 0;
        _server.Hook = (_, call, _) =>
        {
            if (signedOut && call is "DeclareIntentsAsync" or "WhoAmIAsync")
            {
                if (call == "DeclareIntentsAsync")
                {
                    Interlocked.Increment(ref declares);
                }

                throw new DriveApiException(ApiProblem.For(ErrorCodes.Unauthorized));
            }

            return Task.CompletedTask;
        };
        for (var i = 0; i < 5; i++)
        {
            _a.Write($"s{i}.txt", TestDevice.Random(500, seed: i));
        }

        await TestDevice.EventuallyAsync(() => Volatile.Read(ref declares) > 0, "the first refusal");
        await Task.Delay(3000);
        Assert.Empty(_a.Daemon.GetStatus(null, null).Mounts[0].Failed);
        Assert.InRange(Volatile.Read(ref declares), 1, 4);

        signedOut = false;

        await TestDevice.EventuallyAsync(
            () => Enumerable.Range(0, 5).All(i => VersionOf($"s{i}.txt") == 1), "every queued file to upload after signing in", seconds: 30);
        Assert.Empty(_a.Daemon.GetStatus(null, null).Mounts[0].Failed);
    }

    [Fact]
    public void A_commit_that_is_missing_chunks_is_not_a_permanent_failure()
    {
        Assert.False(Failure.IsPermanent(new DriveApiException(ApiProblem.For(ErrorCodes.ChunksMissing))));
        Assert.False(Failure.IsPermanent(new DriveApiException(ApiProblem.For(ErrorCodes.RateLimited))));
        Assert.False(Failure.IsPermanent(new DriveApiException(ApiProblem.For(ErrorCodes.Unauthorized))));
        Assert.True(Failure.IsPermanent(new DriveApiException(ApiProblem.For(ErrorCodes.InvalidRequest))));
    }

    // ---- a device and its own commit ----

    [Fact]
    public async Task Saving_again_after_a_commit_whose_answer_was_lost_uploads_the_newest_edit_without_a_conflict()
    {
        await _a.StopDaemonAsync();
        await _a.DisposeAsync();
        var slow = await TestDevice.StartAsync(_server, "slow", tweak: o =>
        {
            o.BackoffInitial = TimeSpan.FromSeconds(3);
            o.BackoffCap = TimeSpan.FromSeconds(3);
        });
        await using var _ = slow;
        await slow.AttachAsync(_mount);
        _server.LoseNextCommitResponse = true;
        slow.Write("again.txt", TestDevice.Random(1000, seed: 1));
        await TestDevice.EventuallyAsync(() => VersionOf("again.txt") == 1, "the commit that the device never heard about");
        var newest = TestDevice.Random(1500, seed: 2);

        slow.Write("again.txt", newest);

        await TestDevice.EventuallyAsync(() => VersionOf("again.txt") == 2, "the newest edit as version 2", seconds: 30);
        Assert.Equal(newest, _server.ReadFile(_mount.Id, "again.txt"));
        Assert.DoesNotContain(_server.AllPaths(_mount.Id), p => p.Contains("(conflict", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(slow.Root, "*(conflict*"));
    }

    // ---- a lease taken before the declare ----

    [Fact]
    public async Task An_edit_whose_lease_was_taken_before_it_was_declared_is_kept_as_a_conflict_copy()
    {
        var original = TestDevice.Random(3000, seed: 1);
        _a.Write("held.txt", original);
        await TestDevice.EventuallyAsync(() => VersionOf("held.txt") == 1 && _a.StateOf("held.txt") == "hot", "the first upload");
        var node = _server.Find(_mount.Id, "held.txt") ?? throw new InvalidOperationException();
        var other = _server.CreateClient(DeviceId.New());
        var taken = false;
        _server.Hook = async (_, call, ct) =>
        {
            if (call == "DeclareIntentsAsync" && !taken)
            {
                taken = true;
                await other.RequestLeaseAsync(node.Id, ct);
            }
        };
        var edit = TestDevice.Random(3500, seed: 2);

        File.WriteAllBytes(_a.PathOf("held.txt"), edit);

        var copy = "";
        await TestDevice.EventuallyAsync(
            () =>
            {
                copy = Directory.GetFiles(_a.Root, "held (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault() ?? "";
                return copy.Length > 0;
            },
            "the conflict copy");
        Assert.Equal(edit, _a.Read(copy));
        await TestDevice.EventuallyAsync(() => VersionOf(copy) == 1, "the copy on the server");
        Assert.Equal(original, _server.ReadFile(_mount.Id, "held.txt"));
        Assert.Equal(1, VersionOf("held.txt"));
        await _a.EventuallyStateAsync("held.txt", "placeholder");
    }

    [Fact]
    public async Task Saving_again_after_a_lost_commit_answer_with_the_feed_behind_is_based_on_what_the_server_has()
    {
        await _a.StopDaemonAsync();
        await _a.DisposeAsync();
        var slow = await TestDevice.StartAsync(_server, "slow", tweak: o =>
        {
            o.BackoffInitial = TimeSpan.FromSeconds(1);
            o.BackoffCap = TimeSpan.FromSeconds(1);
        });
        await using var _ = slow;
        await slow.AttachAsync(_mount);
        _server.FeedDelay = TimeSpan.FromSeconds(20);
        _server.LoseNextCommitResponse = true;
        slow.Write("again.txt", TestDevice.Random(1000, seed: 1));
        await TestDevice.EventuallyAsync(() => VersionOf("again.txt") == 1, "the commit that the device never heard about");
        var newest = TestDevice.Random(1500, seed: 2);

        slow.Write("again.txt", newest);

        await TestDevice.EventuallyAsync(() => VersionOf("again.txt") == 2, "the newest edit as version 2", seconds: 30);
        Assert.Equal(newest, _server.ReadFile(_mount.Id, "again.txt"));
        Assert.DoesNotContain(_server.AllPaths(_mount.Id), p => p.Contains("(conflict", StringComparison.Ordinal));
        _server.FeedDelay = TimeSpan.Zero;
    }

    [Fact]
    public async Task A_rate_limited_sign_in_probe_does_not_stop_the_queue_for_good()
    {
        var signedOut = true;
        var probes = 0;
        _server.Hook = (_, call, _) =>
        {
            if (!signedOut)
            {
                return Task.CompletedTask;
            }

            if (call == "DeclareIntentsAsync")
            {
                throw new DriveApiException(ApiProblem.For(ErrorCodes.Unauthorized));
            }

            if (call == "WhoAmIAsync")
            {
                Interlocked.Increment(ref probes);
                throw new DriveApiException(ApiProblem.For(ErrorCodes.RateLimited) with { RetryAfterSeconds = 1 });
            }

            return Task.CompletedTask;
        };
        _a.Write("probe.txt", TestDevice.Random(500));
        await TestDevice.EventuallyAsync(() => Volatile.Read(ref probes) >= 2, "the sign-in probe to be throttled more than once", seconds: 30);

        signedOut = false;

        await TestDevice.EventuallyAsync(() => VersionOf("probe.txt") == 1, "the queue to resume", seconds: 30);
        Assert.Empty(_a.Daemon.GetStatus(null, null).Mounts[0].Failed);
        Assert.Equal("ready", _a.Daemon.GetStatus(null, null).Mounts[0].State);
    }

    [Fact]
    public async Task Two_renames_blocked_by_names_nothing_will_free_are_each_resolved_not_left_waiting_on_each_other()
    {
        var contentA = TestDevice.Random(700, seed: 1);
        var contentB = TestDevice.Random(800, seed: 2);
        _a.Write("a.txt", contentA);
        _a.Write("b.txt", contentB);
        await TestDevice.EventuallyAsync(() => VersionOf("a.txt") == 1 && VersionOf("b.txt") == 1 && _a.StateOf("a.txt") == "hot" && _a.StateOf("b.txt") == "hot", "both uploaded");
        _server.FeedDelay = TimeSpan.FromSeconds(30);
        await _server.SeedFileAsync(_mount.Id, "x.txt", TestDevice.Random(300, seed: 3));
        await _server.SeedFileAsync(_mount.Id, "y.txt", TestDevice.Random(300, seed: 4));

        File.Move(_a.PathOf("a.txt"), _a.PathOf("x.txt"));
        File.Move(_a.PathOf("b.txt"), _a.PathOf("y.txt"));

        await TestDevice.EventuallyAsync(
            () => _server.AllPaths(_mount.Id).Count(p => p.Contains("(conflict a", StringComparison.Ordinal)) == 2,
            "both renames to be resolved as conflict names",
            context: () => _a.Dump(_server, _mount.Id));
        _server.FeedDelay = TimeSpan.Zero;
        Assert.Equal(TestDevice.Random(300, seed: 3), _server.ReadFile(_mount.Id, "x.txt"));
        var movedA = _server.AllPaths(_mount.Id).Single(p => p.StartsWith("x (conflict a", StringComparison.Ordinal));
        Assert.Equal(contentA, _server.ReadFile(_mount.Id, movedA));
    }

    [Fact]
    public async Task A_lease_taken_while_the_edit_waits_is_found_from_the_feed_even_when_the_declare_does_not_name_the_old_holder()
    {
        _server.ReportPreviousHolder = false;
        var original = TestDevice.Random(3000, seed: 1);
        _a.Write("held.txt", original);
        await TestDevice.EventuallyAsync(() => VersionOf("held.txt") == 1 && _a.StateOf("held.txt") == "hot", "the first upload");
        var node = _server.Find(_mount.Id, "held.txt") ?? throw new InvalidOperationException();
        var other = _server.CreateClient(DeviceId.New());
        var taken = false;
        _server.Hook = async (_, call, ct) =>
        {
            // The batch makes the folder for the new file first: the lease is taken at that moment, and the feed is
            // given time to tell the engine before the declare is sent.
            if (call == "CreateNodesAsync" && !taken)
            {
                taken = true;
                await other.RequestLeaseAsync(node.Id, ct);
                await Task.Delay(1500, ct);
            }
        };
        var edit = TestDevice.Random(3500, seed: 2);

        File.WriteAllBytes(_a.PathOf("held.txt"), edit);
        _a.Write("newdir/new.txt", TestDevice.Random(400, seed: 3));

        // Under load the edit can be declared in a batch of its own before the lease is taken, and then it simply
        // becomes version 2; when it waits for the batch that makes the folder, the lease is gone by the time it is
        // declared and it goes up as a conflict copy. Either way the bytes reach the server and nothing is overwritten.
        await TestDevice.EventuallyAsync(
            () => _server.AllPaths(_mount.Id).Any(p => p.EndsWith(".txt", StringComparison.Ordinal) && TryRead(p)?.SequenceEqual(edit) == true)
                && VersionOf("newdir/new.txt") == 1,
            "the edit to reach the server",
            context: () => _a.Dump(_server, _mount.Id));
        var copy = Directory.GetFiles(_a.Root, "held (conflict a *).txt").Select(Path.GetFileName).FirstOrDefault();
        if (copy is not null)
        {
            Assert.Equal(edit, _a.Read(copy));
            Assert.Equal(original, _server.ReadFile(_mount.Id, "held.txt"));
            Assert.Equal(1, VersionOf("held.txt"));
        }
        else
        {
            Assert.Equal(edit, _server.ReadFile(_mount.Id, "held.txt"));
        }
    }

    private byte[]? TryRead(string path)
    {
        try
        {
            return _server.ReadFile(_mount.Id, path);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }
}
