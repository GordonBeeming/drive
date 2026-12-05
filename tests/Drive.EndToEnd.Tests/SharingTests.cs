using Drive.Contracts;
using Drive.EndToEnd.Tests.Harness;
using Drive.Sync.Platform;

namespace Drive.EndToEnd.Tests;

/// <summary>Two daemons, one real API: files move between machines, and the lease follows the reader.</summary>
[Collection(E2ECollection.Name)]
public sealed class SharingTests(E2EHost host)
{
    private static async Task<byte[]> CreateOnAAsync(Scenario s, string rel, int length = 20_000)
    {
        var content = Machine.Random(length);
        s.A.Write(rel, content);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync(rel) == 1, $"{rel} on the server", context: s.A.Context);
        await Waiting.UntilAsync(() => s.A.StateOf(rel) == "hot", $"{rel} clean on a", context: s.A.Context);
        return content;
    }

    [Fact]
    public async Task A_file_created_on_a_uploads_and_shows_as_a_placeholder_on_b()
    {
        await using var s = await Scenario.StartAsync(host);

        var content = await CreateOnAAsync(s, "notes/today.txt");

        // The placeholder is on disk a moment before b's engine stores its node, so the engine's answer is waited for.
        await Waiting.UntilAsync(() => s.B.StateOf("notes/today.txt") == "placeholder", "the placeholder on b", context: s.B.Context);

        // The node is created by a's declare and its version comes with the commit, a later change on b's feed, so b
        // shows the placeholder without a size for a moment. Opening it then is refused as a pending upload (the node
        // and a's declared lease are made together), never answered with an empty file.
        await Waiting.UntilAsync(
            () => s.B.Daemon.GetStatus(null, s.B.PathOf("notes/today.txt")).Path?.Size == content.Length, "the version's size on b", context: s.B.Context);
        Assert.Equal("placeholder", s.B.StateOf("notes/today.txt"));
        Assert.Equal(0, s.B.LengthOf("notes/today.txt"));
        Assert.Equal(content.Length, s.B.Daemon.GetStatus(null, s.B.PathOf("notes/today.txt")).Path?.Size);
        Assert.Equal(content, await s.ServerContentAsync("notes/today.txt"));
    }

    [Fact]
    public async Task Pulling_on_b_brings_the_bytes_moves_the_lease_and_evicts_the_clean_copy_on_a()
    {
        await using var s = await Scenario.StartAsync(host);
        var content = await CreateOnAAsync(s, "f.bin", 300_000);
        await Waiting.UntilAsync(() => s.B.Exists("f.bin"), "the placeholder on b", context: s.B.Context);

        await s.B.PullAsync("f.bin");

        Assert.Equal(content, s.B.Read("f.bin"));
        await Waiting.UntilAsync(() => s.A.StateOf("f.bin") == "placeholder", "a to give the file up", context: s.A.Context);
        Assert.Equal(0, s.A.LengthOf("f.bin"));
        var lease = host.Api.WithDb(db => db.Leases.Single(l => l.NodeId == s.FindAsync("f.bin").Result!.Id.Value));
        Assert.Equal(s.B.Id.Value, lease.DeviceId);
        Assert.Equal(1, await s.VersionOfAsync("f.bin"));
    }

    [Fact]
    public async Task While_a_declares_an_edit_b_cannot_pull_and_once_it_commits_b_gets_the_new_content()
    {
        await using var s = await Scenario.StartAsync(host);
        await CreateOnAAsync(s, "doc.bin", 3 * 1024 * 1024);
        await Waiting.UntilAsync(() => s.B.Exists("doc.bin"), "the placeholder on b", context: s.B.Context);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.A.Handler.BeforeSend = async (request, ct) =>
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/chunks", StringComparison.Ordinal))
            {
                held.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };

        var edited = Machine.Random(3 * 1024 * 1024);
        s.A.Write("doc.bin", edited);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // The intent is declared and the chunks are held back: the server refuses b the lease.
        var refused = await Assert.ThrowsAsync<PendingUploadException>(() => s.B.PullAsync("doc.bin"));
        Assert.Equal("doc.bin", refused.Path);
        Assert.Equal("placeholder", s.B.StateOf("doc.bin"));
        Assert.Equal(1, await s.VersionOfAsync("doc.bin"));

        release.SetResult();
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("doc.bin") == 2, "a to commit version 2", context: s.A.Context);
        await Waiting.UntilAsync(
            async () =>
            {
                try
                {
                    await s.B.PullAsync("doc.bin");
                    return true;
                }
                catch (PendingUploadException)
                {
                    return false;
                }
            },
            "b to be able to pull",
            context: s.B.Context);
        Assert.Equal(edited, s.B.Read("doc.bin"));
    }

    [Fact]
    public async Task An_offline_edit_after_the_lease_moved_becomes_a_conflict_copy_and_nothing_is_lost()
    {
        await using var s = await Scenario.StartAsync(host);
        var original = await CreateOnAAsync(s, "f.txt");
        await Waiting.UntilAsync(() => s.B.Exists("f.txt"), "the placeholder on b", context: s.B.Context);
        await s.B.PullAsync("f.txt");
        await Waiting.UntilAsync(() => s.A.StateOf("f.txt") == "placeholder", "a to give the file up", context: s.A.Context);

        // b goes offline holding the file; a takes the lease while it is away; b then edits what it still has.
        await s.B.StopAsync();
        await s.A.PullAsync("f.txt");
        var edit = Machine.Random(4321);
        File.WriteAllBytes(s.B.PathOf("f.txt"), edit);

        await s.B.StartAsync();
        await s.B.Daemon.WaitUntilReadyAsync(CancellationToken.None);

        var conflictName = "";
        await Waiting.UntilAsync(
            () =>
            {
                conflictName = Directory.GetFiles(s.B.Root, "f (conflict b *).txt").Select(Path.GetFileName).FirstOrDefault() ?? "";
                return conflictName.Length > 0;
            },
            "the conflict copy beside the file",
            context: s.B.Context);

        Assert.Equal(edit, s.B.Read(conflictName));
        await Waiting.UntilAsync(async () => await s.VersionOfAsync(conflictName) == 1, "the conflict copy on the server", context: s.B.Context);
        Assert.Equal(edit, await s.ServerContentAsync(conflictName));
        Assert.Equal(original, await s.ServerContentAsync("f.txt"));
        Assert.Equal(1, await s.VersionOfAsync("f.txt"));
        await Waiting.UntilAsync(() => s.B.StateOf("f.txt") == "placeholder", "the original to be a placeholder on b", context: s.B.Context);
        Assert.Equal(0, s.B.LengthOf("f.txt"));
        await Waiting.UntilAsync(() => s.A.Exists(conflictName), "the conflict copy to reach a", context: s.A.Context);
    }
}
