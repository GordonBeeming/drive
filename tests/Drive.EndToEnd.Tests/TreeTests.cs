using Drive.Contracts;
using Drive.EndToEnd.Tests.Harness;

namespace Drive.EndToEnd.Tests;

[Collection(E2ECollection.Name)]
public sealed class TreeTests(E2EHost host)
{
    [Fact]
    public async Task A_project_pull_hydrates_the_whole_tree_and_nothing_outside_it_and_ignored_folders_never_upload()
    {
        await using var s = await Scenario.StartAsync(host);
        var files = new Dictionary<string, byte[]>
        {
            ["proj/.git/HEAD"] = Machine.Random(40),
            ["proj/src/a.cs"] = Machine.Random(3000),
            ["proj/src/b.cs"] = Machine.Random(3000),
            ["other/readme.txt"] = Machine.Random(500),
        };
        foreach (var (rel, content) in files)
        {
            s.A.Write(rel, content);
        }

        s.A.Write("proj/node_modules/lib/index.js", Machine.Random(100));
        s.A.Write("proj/bin/app.dll", Machine.Random(100));

        await Waiting.UntilAsync(
            async () => (await s.FilesUnderAsync()) is { } found && found.Count == files.Count && found.All(f => f.Node.Version is not null),
            "the four files committed on the server",
            context: s.A.Context);
        var onServer = (await s.FilesUnderAsync()).Select(f => f.Path).Order().ToList();
        Assert.Equal(files.Keys.Order(), onServer);
        Assert.Null(await s.FindAsync("proj/node_modules"));
        Assert.Null(await s.FindAsync("proj/bin"));
        await Waiting.UntilAsync(() => files.Keys.All(s.B.Exists), "placeholders for all four on b", context: s.B.Context);
        Assert.False(s.B.Exists("proj/node_modules"));

        await s.B.PullAsync("proj/src/a.cs");

        await Waiting.UntilAsync(
            () => new[] { "proj/.git/HEAD", "proj/src/a.cs", "proj/src/b.cs" }.All(p => s.B.StateOf(p) == "hot"),
            "the whole project on b",
            context: s.B.Context);
        foreach (var rel in new[] { "proj/.git/HEAD", "proj/src/a.cs", "proj/src/b.cs" })
        {
            Assert.Equal(files[rel], s.B.Read(rel));
        }

        await Waiting.UntilAsync(() => s.B.Status().QueueDepth == 0, "the download queue to drain", context: s.B.Context);
        Assert.Equal("placeholder", s.B.StateOf("other/readme.txt"));
        Assert.Equal(0, s.B.LengthOf("other/readme.txt"));
    }

    [Fact]
    public async Task Rename_move_and_delete_on_one_machine_reach_the_other()
    {
        await using var s = await Scenario.StartAsync(host);
        var c = Machine.Random(2000);
        foreach (var rel in new[] { "dir1/a.txt", "dir1/b.txt", "d.txt", "dir2/x.txt", "dir2/inner/y.txt" })
        {
            s.A.Write(rel, Machine.Random(800));
        }

        s.A.Write("c.txt", c);
        await Waiting.UntilAsync(
            async () => (await s.FilesUnderAsync()) is { } found && found.Count == 6 && found.All(f => f.Node.Version is not null),
            "six files committed on the server",
            context: s.A.Context);
        await Waiting.UntilAsync(() => s.B.Exists("dir2/inner/y.txt") && s.B.Exists("c.txt"), "placeholders on b", context: s.B.Context);

        // b holds c.txt for real; a keeps a placeholder of it. Everything else is clean and local on a.
        await s.B.PullAsync("c.txt");
        await Waiting.UntilAsync(() => s.A.StateOf("c.txt") == "placeholder", "a to give c.txt up", context: s.A.Context);
        Directory.CreateDirectory(s.A.PathOf("sub"));
        await Waiting.UntilAsync(async () => await s.FindAsync("sub") is not null, "the sub folder on the server", context: s.A.Context);

        File.Move(s.A.PathOf("dir1/a.txt"), s.A.PathOf("dir1/a2.txt"));
        File.Move(s.A.PathOf("dir1/b.txt"), s.A.PathOf("sub/b.txt"));
        File.Delete(s.A.PathOf("d.txt"));
        Directory.Delete(s.A.PathOf("dir2"), recursive: true);
        File.Move(s.B.PathOf("c.txt"), s.B.PathOf("c2.txt"));

        await Waiting.UntilAsync(
            async () => (await s.FilesUnderAsync()).Select(f => f.Path).Order().SequenceEqual(["c2.txt", "dir1/a2.txt", "sub/b.txt"]),
            "the server tree to match both machines' changes",
            context: () => s.A.Context() + string.Join(", ", s.FilesUnderAsync().Result.Select(f => f.Path)));
        await Waiting.UntilAsync(
            () => s.B.Exists("dir1/a2.txt") && s.B.Exists("sub/b.txt")
                && !s.B.Exists("dir1/a.txt") && !s.B.Exists("dir1/b.txt") && !s.B.Exists("c.txt")
                && !s.B.Exists("d.txt") && !s.B.Exists("dir2"),
            "b to follow a's rename, move and deletes",
            context: s.B.Context);
        await Waiting.UntilAsync(
            () => s.A.Exists("c2.txt") && !s.A.Exists("c.txt"), "a to follow b's rename", context: s.A.Context);

        Assert.True(s.B.StateOf("c2.txt") == "hot", $"b c2.txt is {s.B.StateOf("c2.txt")}");
        Assert.Equal(c, s.B.Read("c2.txt"));
        Assert.True(s.B.StateOf("dir1/a2.txt") == "placeholder", $"b dir1/a2.txt is {s.B.StateOf("dir1/a2.txt")}");
        Assert.True(s.A.StateOf("c2.txt") == "placeholder", $"a c2.txt is {s.A.StateOf("c2.txt")}");
        Assert.Equal(c, await s.ServerContentAsync("c2.txt"));
    }

    [KnownBugFact("Drive.Sync.Folder: moving a placeholder is reported as delete + create, so the original node is deleted and an EMPTY file is uploaded in its place.")]
    public async Task Renaming_a_placeholder_keeps_the_node_and_its_content()
    {
        await using var s = await Scenario.StartAsync(host);
        var content = Machine.Random(2000);
        s.A.Write("c.txt", content);
        await Waiting.UntilAsync(async () => await s.VersionOfAsync("c.txt") == 1, "the file on the server", context: s.A.Context);
        await Waiting.UntilAsync(() => s.B.Exists("c.txt"), "the placeholder on b", context: s.B.Context);
        var original = (await s.FindAsync("c.txt"))!;
        await s.B.PullAsync("c.txt");
        await Waiting.UntilAsync(() => s.A.StateOf("c.txt") == "placeholder", "a to give c.txt up", context: s.A.Context);

        File.Move(s.A.PathOf("c.txt"), s.A.PathOf("c2.txt"));

        await Waiting.UntilAsync(async () => await s.FindAsync("c2.txt") is not null, "the new name on the server", context: s.A.Context);
        var renamed = (await s.FindAsync("c2.txt"))!;
        Assert.Equal(original.Id, renamed.Id);
        Assert.Equal(content, await s.ServerContentAsync("c2.txt"));
    }
}
