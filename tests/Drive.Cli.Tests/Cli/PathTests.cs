using Drive.Cli.Paths;
using Drive.Cli.Tests.Support;
using Drive.Contracts.Nodes;

namespace Drive.Cli.Tests.Cli;

public sealed class PathTests
{
    [Theory]
    [InlineData("work", "work", "")]
    [InlineData("work:", "work", "")]
    [InlineData("work:/", "work", "")]
    [InlineData("work:/a", "work", "a")]
    [InlineData("work:/a/b/c.txt", "work", "a/b/c.txt")]
    [InlineData("work://a///b/", "work", "a/b")]
    [InlineData("work:/a/./b", "work", "a/b")]
    [InlineData("My Docs:/with space/x", "My Docs", "with space/x")]
    public void Parses_mount_and_segments(string text, string mount, string path)
    {
        var parsed = MountPath.Parse(text, requirePath: false);

        Assert.Equal(mount, parsed.Mount);
        Assert.Equal(path, string.Join('/', parsed.Segments));
        Assert.Equal(path.Length == 0, parsed.IsRoot);
    }

    [Theory]
    [InlineData("work/a", "work", "a")]
    [InlineData("work/a/b/c.txt", "work", "a/b/c.txt")]
    [InlineData("work/", "work", "")]
    [InlineData(":work", "work", "")]
    [InlineData(":work/a/b", "work", "a/b")]
    [InlineData(":work:/a/b", "work", "a/b")]
    [InlineData("work/a:b/c", "work", "a:b/c")]
    [InlineData("team/work:/file", "team/work", "file")]
    [InlineData("team/work:", "team/work", "")]
    [InlineData(":team/work:/a/b", "team/work", "a/b")]
    public void A_slash_or_a_leading_colon_names_the_mount_like_the_colon_form(string text, string mount, string path)
    {
        var parsed = MountPath.Parse(text, requirePath: false);

        Assert.Equal(mount, parsed.Mount);
        Assert.Equal(path, string.Join('/', parsed.Segments));
    }

    [Theory]
    [InlineData("work")]
    [InlineData("work:")]
    [InlineData("work:/")]
    [InlineData("work/")]
    [InlineData(":work")]
    public void Commands_that_change_things_refuse_a_bare_mount_or_root(string text) =>
        Assert.Throws<UsageException>(() => MountPath.Parse(text, requirePath: true));

    [Theory]
    [InlineData(":/a")]
    [InlineData(":")]
    [InlineData("work/a/../b")]
    [InlineData("work:a/b")]
    [InlineData("work:/a/../b")]
    public void Rejects_malformed_paths(string text) =>
        Assert.Throws<UsageException>(() => MountPath.Parse(text, requirePath: false));

    [Fact]
    public void Rejects_names_longer_than_the_limit() =>
        Assert.Throws<UsageException>(() => MountPath.Parse("m:/" + new string('x', 256), requirePath: false));

    [Fact]
    public void Splits_on_the_first_colon_only()
    {
        var parsed = MountPath.Parse("m:/a:b/c", requirePath: true);

        Assert.Equal("m", parsed.Mount);
        Assert.Equal(["a:b", "c"], parsed.Segments);
        Assert.Equal("m:/a:b/c", parsed.ToString());
    }

    private static (FakeDriveApi Api, Drive.Contracts.Mounts.MountInfo Mount, NodeInfo Src, NodeInfo File) Tree()
    {
        var api = new FakeDriveApi { PageSize = 2 };
        var mount = api.AddMount("work");
        var src = api.AddFolder(mount, api.Root(mount), "src");
        api.AddFolder(mount, src, "lib");
        var file = api.AddFile(mount, src, "main.cs");
        return (api, mount, src, file);
    }

    [Fact]
    public async Task Resolves_a_nested_file_and_the_root()
    {
        var (api, mount, _, file) = Tree();
        var resolver = new PathResolver(api);

        var found = await resolver.ResolveAsync(mount, MountPath.Parse("work:/src/main.cs", true), CancellationToken.None);
        var root = await resolver.ResolveAsync(mount, MountPath.Parse("work", false), CancellationToken.None);

        Assert.Equal(file.Id, found.Id);
        Assert.Equal(mount.RootNodeId, root.Id);
    }

    [Fact]
    public async Task Finds_a_name_that_is_on_a_later_page()
    {
        var (api, mount, src, _) = Tree();
        for (var i = 0; i < 7; i++)
        {
            api.AddFile(mount, src, $"z{i}.txt");
        }

        var found = await new PathResolver(api).ResolveAsync(mount, MountPath.Parse("work:/src/z6.txt", true), CancellationToken.None);

        Assert.Equal("z6.txt", found.Name);
        Assert.True(api.Calls.Count(c => c == "ListChildrenAsync") > 2);
    }

    [Fact]
    public async Task Names_are_matched_exactly()
    {
        var (api, mount, _, _) = Tree();

        var found = await new PathResolver(api).TryResolveAsync(mount, MountPath.Parse("work:/SRC", true), CancellationToken.None);

        Assert.Null(found);
    }

    [Fact]
    public async Task A_missing_leaf_is_null_for_try_and_an_error_for_resolve()
    {
        var (api, mount, _, _) = Tree();
        var resolver = new PathResolver(api);
        var path = MountPath.Parse("work:/src/nope.txt", true);

        Assert.Null(await resolver.TryResolveAsync(mount, path, CancellationToken.None));
        var ex = await Assert.ThrowsAsync<CommandFailedException>(() => resolver.ResolveAsync(mount, path, CancellationToken.None));
        Assert.Equal("work:/src/nope.txt was not found.", ex.Message);
    }

    [Fact]
    public async Task A_missing_ancestor_is_always_an_error()
    {
        var (api, mount, _, _) = Tree();

        var ex = await Assert.ThrowsAsync<CommandFailedException>(
            () => new PathResolver(api).TryResolveAsync(mount, MountPath.Parse("work:/nope/deeper/x", true), CancellationToken.None));

        Assert.Equal("work:/nope was not found.", ex.Message);
    }

    [Fact]
    public async Task Walking_through_a_file_is_an_error()
    {
        var (api, mount, _, _) = Tree();

        var ex = await Assert.ThrowsAsync<CommandFailedException>(
            () => new PathResolver(api).ResolveAsync(mount, MountPath.Parse("work:/src/main.cs/inside", true), CancellationToken.None));

        Assert.Contains("is a file, not a folder", ex.Message);
    }

    [Fact]
    public async Task Resolve_parent_returns_the_folder_and_the_new_name()
    {
        var (api, mount, src, _) = Tree();

        var (parent, name) = await new PathResolver(api).ResolveParentAsync(mount, MountPath.Parse("work:/src/new-dir", true), CancellationToken.None);

        Assert.Equal(src.Id, parent.Id);
        Assert.Equal("new-dir", name);
    }

    [Fact]
    public async Task Mount_resolution_prefers_exact_then_case_insensitive_and_reports_ambiguity()
    {
        var api = new FakeDriveApi();
        var work = api.AddMount("Work");
        api.AddMount("play");
        api.AddMount("Play");
        api.AddMount("dup");
        api.AddMount("dup");

        Assert.Equal(work.Id, (await MountResolver.ResolveAsync(api, "work", CancellationToken.None)).Id);
        Assert.Equal("play", (await MountResolver.ResolveAsync(api, "play", CancellationToken.None)).Name);
        Assert.Equal(work.Id, (await MountResolver.ResolveAsync(api, work.Id.ToString(), CancellationToken.None)).Id);

        var ambiguous = await Assert.ThrowsAsync<CommandFailedException>(() => MountResolver.ResolveAsync(api, "dup", CancellationToken.None));
        Assert.Contains("2 mounts are named 'dup'", ambiguous.Message);
        await Assert.ThrowsAsync<CommandFailedException>(() => MountResolver.ResolveAsync(api, "missing", CancellationToken.None));
    }

    [Fact]
    public async Task Resolves_a_composed_path_to_a_node_named_decomposed_and_the_reverse()
    {
        var api = new FakeDriveApi();
        var mount = api.AddMount("work");
        var decomposed = api.AddFile(mount, api.Root(mount), "cafe\u0301.txt");
        var composed = api.AddFile(mount, api.Root(mount), "na\u00EFve.txt");
        var resolver = new PathResolver(api);

        var first = await resolver.ResolveAsync(mount, MountPath.Parse("work:/caf\u00E9.txt", true), CancellationToken.None);
        var second = await resolver.ResolveAsync(mount, MountPath.Parse("work:/nai\u0308ve.txt", true), CancellationToken.None);

        Assert.Equal(decomposed.Id, first.Id);
        Assert.Equal(composed.Id, second.Id);
    }

    [Fact]
    public async Task A_name_that_differs_only_in_case_is_not_found()
    {
        var api = new FakeDriveApi();
        var mount = api.AddMount("work");
        api.AddFile(mount, api.Root(mount), "caf\u00E9.txt");
        var resolver = new PathResolver(api);

        await Assert.ThrowsAsync<CommandFailedException>(
            () => resolver.ResolveAsync(mount, MountPath.Parse("work:/CAF\u00C9.txt", true), CancellationToken.None));
    }

    [Fact]
    public async Task An_exact_match_on_a_later_page_beats_an_equivalent_one_on_an_earlier_page()
    {
        var api = new FakeDriveApi { PageSize = 1 };
        var mount = api.AddMount("work");
        api.AddFile(mount, api.Root(mount), "cafe\u0301.txt");
        var exact = api.AddFile(mount, api.Root(mount), "caf\u00E9.txt");
        var resolver = new PathResolver(api);

        var found = await resolver.ResolveAsync(mount, MountPath.Parse("work:/caf\u00E9.txt", true), CancellationToken.None);

        Assert.Equal(exact.Id, found.Id);
    }

    [Fact]
    public async Task Two_equivalent_names_and_no_exact_one_is_an_ambiguous_name()
    {
        var api = new FakeDriveApi { PageSize = 1 };
        var mount = api.AddMount("work");
        api.AddFile(mount, api.Root(mount), "caf\u00E9 na\u00EFve.txt");
        api.AddFile(mount, api.Root(mount), "cafe\u0301 nai\u0308ve.txt");
        var resolver = new PathResolver(api);

        var error = await Assert.ThrowsAsync<CommandFailedException>(
            () => resolver.ResolveAsync(mount, MountPath.Parse("work:/caf\u00E9 nai\u0308ve.txt", true), CancellationToken.None));

        Assert.Contains("ambiguous", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
