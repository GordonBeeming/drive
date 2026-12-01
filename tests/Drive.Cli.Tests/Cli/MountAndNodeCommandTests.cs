using Drive.Cli.Tests.Support;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;

namespace Drive.Cli.Tests.Cli;

public sealed class MountAndNodeCommandTests
{
    [Fact]
    public async Task Mount_create_sends_a_client_minted_id_and_the_name()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("mount", "create", "Photos"));

        var mount = Assert.Single(cli.Api.Mounts);
        Assert.Equal("Photos", mount.Name);
        Assert.Contains($"Created mount 'Photos' ({mount.Id})", cli.Console.StdOut);
    }

    [Theory]
    [InlineData("a:b")]
    [InlineData("   ")]
    public async Task Mount_create_rejects_names_that_cannot_be_addressed(string name)
    {
        using var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mount", "create", name));
        Assert.Empty(cli.Api.Calls);
    }

    [Fact]
    public async Task Mount_list_prints_a_table_sorted_by_name_and_supports_json()
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("zeta", MountRole.Reader);
        var alpha = cli.Api.AddMount("alpha");

        Assert.Equal(0, await cli.RunAsync("mount", "list"));
        var lines = cli.Console.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("NAME", lines[0]);
        Assert.StartsWith("alpha  owner   " + alpha.Id, lines[1]);
        Assert.StartsWith("zeta   reader  ", lines[2]);

        using var json = new CliHarness();
        json.Api.AddMount("alpha");
        Assert.Equal(0, await json.RunAsync("mount", "list", "--json"));
        Assert.Contains("\"role\": \"Owner\"", json.Console.StdOut);
        Assert.Contains("\"name\": \"alpha\"", json.Console.StdOut);
    }

    [Fact]
    public async Task Mount_list_says_what_to_do_when_there_are_none()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("mount", "list"));
        Assert.Contains("drive mount create", cli.Console.StdOut);
    }

    [Theory]
    [InlineData("reader", MountRole.Reader)]
    [InlineData("WRITER", MountRole.Writer)]
    [InlineData("Owner", MountRole.Owner)]
    public async Task Mount_share_sends_the_role(string role, MountRole expected)
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work");

        Assert.Equal(0, await cli.RunAsync("mount", "share", "work", "friend@example.com", "--role", role));

        Assert.Contains($"ShareMountAsync:friend@example.com:{expected}", cli.Api.Calls);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("")]
    public async Task Mount_share_rejects_an_unknown_role_at_the_parser(string role)
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mount", "share", "work", "friend@example.com", "--role", role));
        Assert.DoesNotContain(cli.Api.Calls, c => c.StartsWith("ShareMountAsync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Mount_share_requires_a_role_and_an_email_that_looks_like_one()
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mount", "share", "work", "friend@example.com"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mount", "share", "work", "not-an-email", "--role", "reader"));
    }

    [Fact]
    public async Task Mount_members_lists_owners_first_and_unshare_removes_by_email()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        cli.Api.Members[mount.Id] =
        [
            new MemberInfo(Drive.Contracts.UserId.New(), "reader@example.com", MountRole.Reader),
            new MemberInfo(Drive.Contracts.UserId.New(), "boss@example.com", MountRole.Owner),
        ];

        Assert.Equal(0, await cli.RunAsync("mount", "members", "work"));
        var lines = cli.Console.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("boss@example.com", lines[1]);

        Assert.Equal(0, await cli.RunAsync("mount", "unshare", "work", "READER@example.com"));
        Assert.Single(cli.Api.Members[mount.Id]);

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mount", "unshare", "work", "ghost@example.com"));
        Assert.Contains("ghost@example.com is not a member", cli.Console.StdErr);
    }

    [Fact]
    public async Task Ls_pages_through_to_the_end_and_requests_full_pages()
    {
        using var cli = new CliHarness();
        cli.Api.PageSize = 3;
        var mount = cli.Api.AddMount("work");
        for (var i = 0; i < 8; i++)
        {
            cli.Api.AddFile(mount, cli.Api.Root(mount), $"f{i}.txt", size: 2048);
        }

        Assert.Equal(0, await cli.RunAsync("ls", "work"));

        var rows = cli.Console.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(9, rows.Length);
        Assert.Contains("2 KiB", rows[1]);
        Assert.EndsWith("f7.txt", rows[8]);
        Assert.Equal(3, cli.Api.Calls.Count(c => c == "ListChildrenAsync"));
    }

    [Fact]
    public async Task Ls_stops_at_the_limit_and_asks_for_no_more_than_it_needs()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        for (var i = 0; i < 8; i++)
        {
            cli.Api.AddFile(mount, cli.Api.Root(mount), $"f{i}.txt");
        }

        Assert.Equal(0, await cli.RunAsync("ls", "work", "--limit", "3"));

        Assert.Equal(4, cli.Console.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(3, cli.Api.RequestedLimits[^1]);
    }

    [Fact]
    public async Task Ls_limit_spanning_several_pages_stops_exactly_at_the_limit()
    {
        using var cli = new CliHarness();
        cli.Api.PageSize = 2;
        var mount = cli.Api.AddMount("work");
        for (var i = 0; i < 8; i++)
        {
            cli.Api.AddFile(mount, cli.Api.Root(mount), $"f{i}.txt");
        }

        Assert.Equal(0, await cli.RunAsync("ls", "work", "--limit", "5"));

        Assert.Equal(6, cli.Console.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Ls_rejects_a_limit_below_one()
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("ls", "work", "--limit", "0"));
    }

    [Fact]
    public async Task Ls_marks_folders_and_describes_a_single_file_and_writes_json()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var src = cli.Api.AddFolder(mount, cli.Api.Root(mount), "src");
        cli.Api.AddFile(mount, src, "main.cs", size: 1536);

        Assert.Equal(0, await cli.RunAsync("ls", "work:/"));
        Assert.Contains("src/", cli.Console.StdOut);
        Assert.Contains("2026-12-01 03:00", cli.Console.StdOut);

        using var file = new CliHarness();
        var m2 = file.Api.AddMount("work");
        file.Api.AddFile(m2, file.Api.Root(m2), "a.bin", size: 1_572_864);
        Assert.Equal(0, await file.RunAsync("ls", "work:/a.bin"));
        Assert.Contains("1.5 MiB", file.Console.StdOut);

        Assert.Equal(0, await cli.RunAsync("ls", "work:/src", "--json"));
        Assert.Contains("\"name\": \"main.cs\"", cli.Console.StdOut);
    }

    [Fact]
    public async Task Ls_on_a_missing_path_exits_1_and_names_the_path()
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("ls", "work:/missing"));
        Assert.Contains("work:/missing was not found.", cli.Console.StdErr);
    }

    [Fact]
    public async Task Rm_deletes_the_resolved_node_and_refuses_the_root()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var file = cli.Api.AddFile(mount, cli.Api.Root(mount), "old.txt");

        Assert.Equal(0, await cli.RunAsync("rm", "work:/old.txt"));
        Assert.DoesNotContain(file.Id, cli.Api.Nodes.Keys);

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("rm", "work:/"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("rm", "work"));
    }

    [Fact]
    public async Task Mkdir_creates_a_folder_under_an_existing_parent_only()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var src = cli.Api.AddFolder(mount, cli.Api.Root(mount), "src");

        Assert.Equal(0, await cli.RunAsync("mkdir", "work:/src/new"));
        Assert.Contains(cli.Api.Nodes.Values, n => n.Name == "new" && n.ParentId == src.Id && n.Kind == NodeKind.Folder);

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mkdir", "work:/nope/new"));
        Assert.Contains("work:/nope was not found.", cli.Console.StdErr);
    }

    [Fact]
    public async Task Mv_renames_in_place_by_changing_only_the_name()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        cli.Api.AddFile(mount, cli.Api.Root(mount), "a.txt");

        Assert.Equal(0, await cli.RunAsync("mv", "work:/a.txt", "work:/b.txt"));

        Assert.Equal("b.txt", cli.Api.LastUpdate?.Name);
        Assert.Null(cli.Api.LastUpdate?.ParentId);
    }

    [Fact]
    public async Task Mv_into_an_existing_folder_keeps_the_name_and_changes_only_the_parent()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var dest = cli.Api.AddFolder(mount, cli.Api.Root(mount), "dest");
        cli.Api.AddFile(mount, cli.Api.Root(mount), "a.txt");

        Assert.Equal(0, await cli.RunAsync("mv", "work:/a.txt", "work:/dest"));

        Assert.Null(cli.Api.LastUpdate?.Name);
        Assert.Equal(dest.Id, cli.Api.LastUpdate?.ParentId);
    }

    [Fact]
    public async Task Mv_can_move_and_rename_at_once()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var dest = cli.Api.AddFolder(mount, cli.Api.Root(mount), "dest");
        cli.Api.AddFile(mount, cli.Api.Root(mount), "a.txt");

        Assert.Equal(0, await cli.RunAsync("mv", "work:/a.txt", "work:/dest/z.txt"));

        Assert.Equal("z.txt", cli.Api.LastUpdate?.Name);
        Assert.Equal(dest.Id, cli.Api.LastUpdate?.ParentId);
    }

    [Fact]
    public async Task Mv_refuses_to_overwrite_a_file_and_to_cross_mounts()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        cli.Api.AddMount("other");
        cli.Api.AddFile(mount, cli.Api.Root(mount), "a.txt");
        cli.Api.AddFile(mount, cli.Api.Root(mount), "b.txt");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mv", "work:/a.txt", "work:/b.txt"));
        Assert.Contains("already exists", cli.Console.StdErr);
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mv", "work:/a.txt", "other:/a.txt"));
        Assert.DoesNotContain("UpdateNodeAsync", cli.Api.Calls);
    }

    [Fact]
    public async Task Mv_to_where_it_already_is_does_nothing()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        cli.Api.AddFile(mount, cli.Api.Root(mount), "a.txt");

        Assert.Equal(0, await cli.RunAsync("mv", "work:/a.txt", "work:/a.txt"));
        Assert.DoesNotContain("UpdateNodeAsync", cli.Api.Calls);
    }

    [Fact]
    public async Task Unlock_resolves_the_path_and_calls_unlock_on_that_node()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var file = cli.Api.AddFile(mount, cli.Api.Root(mount), "locked.psd");

        Assert.Equal(0, await cli.RunAsync("unlock", "work:/locked.psd"));
        Assert.Contains($"UnlockAsync:{file.Id}", cli.Api.Calls);
    }

    [Fact]
    public async Task Parser_errors_exit_2_and_point_at_help()
    {
        using var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("frobnicate"));
        Assert.Contains("drive --help", cli.Console.StdErr);
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("ls"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mv", "only-one"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("ls", "work", "--limit", "many"));
        Assert.Empty(cli.Api.Calls);
    }

    [Fact]
    public async Task Help_and_version_exit_0()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("--help"));
        Assert.Contains("mount", cli.Console.StdOut);
        Assert.Equal(0, await cli.RunAsync("version"));
        Assert.Matches(@"^\d+\.\d+\.\d+", cli.Console.StdOut.Split('\n').Last(l => l.Length > 0));
        Assert.DoesNotContain("+", cli.Console.StdOut.Split('\n').Last(l => l.Length > 0));
    }

    [Theory]
    [InlineData(409)]
    [InlineData(403)]
    public async Task An_insufficient_role_reads_the_same_whatever_status_the_api_sends_it_with(int status)
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work", MountRole.Reader);
        cli.Api.FailEverythingWith = new Drive.Contracts.Errors.DriveApiException(
            Drive.Contracts.Errors.ApiProblem.For(Drive.Contracts.Errors.ErrorCodes.InsufficientRole, "Your role in this mount does not allow this.")
                with { Status = status });

        var code = await cli.RunAsync("mount", "share", "work", "friend@example.com", "--role", "reader");

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Equal("error: insufficient_role: Your role in this mount does not allow this.\n", cli.Console.StdErr.ReplaceLineEndings("\n"));
    }
}
