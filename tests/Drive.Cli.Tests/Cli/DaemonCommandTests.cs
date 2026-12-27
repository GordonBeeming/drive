using Drive.Cli.Tests.Support;
using Drive.Contracts;
using Drive.Sync.Control;
using Drive.Sync.Rules;

namespace Drive.Cli.Tests.Cli;

public sealed class DaemonCommandTests
{
    private static MountStatus Mount(string name, string state = "ready", string? error = null, IReadOnlyList<FailedItem>? failed = null) =>
        new(MountId.New(), name, "/sync/" + name, state, error, 7, 2,
            new Dictionary<string, long> { ["hot"] = 3, ["placeholder"] = 40, ["dirty"] = 0 },
            failed ?? []);

    [Fact]
    public async Task Status_shows_the_service_the_account_and_each_mount()
    {
        using var cli = new CliHarness();
        cli.Daemon.Status = new DaemonStatus("test-mac", DeviceId.New(), [Mount("work", failed: [new FailedItem("a.txt", "upload", "too big", 8)])], null);

        Assert.Equal(0, await cli.RunAsync("status"));

        var text = cli.Console.StdOut;
        Assert.Contains("Service:  running", text);
        Assert.Contains("Account:  signed in", text);
        Assert.Contains("work", text);
        Assert.Contains("hot 3, placeholder 40", text);
        Assert.Contains("Failed work:/a.txt (upload, 8 tries): too big", text);
        Assert.DoesNotContain("dirty 0", text);
        Assert.DoesNotContain("CLOUD ONLY", text);
    }

    [Theory]
    [InlineData(1024L, 3072, "1 KiB (25%)", "3 KiB (75%)", "4 KiB")]
    [InlineData(1L, 99999, "1 B (<0.1%)", "97.7 KiB (>99.9%)", "97.7 KiB")]
    [InlineData(0L, 0, "0 B", "0 B", "0 B")]
    [InlineData(null, 100, "pending", "100 B", "pending")]
    public async Task Storage_shares_use_bytes_and_preserve_small_and_unknown_values(
        long? local, long cloud, string left, string right, string total)
    {
        using var cli = new CliHarness();
        var mount = Mount("work") with { LocalBytes = local, CloudOnlyBytes = cloud };
        cli.Daemon.Status = new DaemonStatus("test-mac", DeviceId.New(), [mount], null);
        Assert.Equal(0, await cli.RunAsync("status"));
        var table = cli.Console.StdOut.Split("CLOUD ONLY")[1];
        Assert.Contains(left, table);
        Assert.Contains(right, table);
        Assert.EndsWith(total, table.TrimEnd());
        if (local == 0 && cloud == 0)
        {
            Assert.DoesNotContain("%", table);
        }
    }

    [Fact]
    public async Task Status_when_signed_out_says_so_even_though_the_service_is_up()
    {
        using var cli = new CliHarness(signedIn: false);

        Assert.Equal(0, await cli.RunAsync("status"));

        Assert.Contains("Service:  running", cli.Console.StdOut);
        Assert.Contains("Account:  not signed in. Run 'drive login'.", cli.Console.StdOut);
    }

    [Fact]
    public async Task Status_reports_an_expired_session_from_the_services_own_file()
    {
        using var cli = new CliHarness();
        new SessionStatusFile(Path.Combine(cli.Paths.StateDirectory, "session.json"))
            .Write(new SessionStatus(SessionStatus.Expired, "The refresh token was revoked.", Samples.Now));

        Assert.Equal(0, await cli.RunAsync("status"));

        Assert.Contains("signed out: The refresh token was revoked. Run \'drive login\'.", cli.Console.StdOut);
    }

    [Fact]
    public async Task Status_without_a_running_service_still_prints_what_it_knows_and_exits_1()
    {
        using var cli = new CliHarness();
        cli.DaemonDown = new DaemonNotRunningException("/x", false, new IOException());

        var code = await cli.RunAsync("status");

        Assert.Equal(ExitCodes.Failure, code);
        Assert.Contains("Service:  stopped", cli.Console.StdOut);
        Assert.Contains("drive service start", cli.Console.StdErr);
    }

    [Fact]
    public async Task Status_json_includes_the_daemon_status()
    {
        using var cli = new CliHarness();
        cli.Daemon.Status = new DaemonStatus("test-mac", null,
            [Mount("work") with { StartupScan = new LocalScanProgress(10, 43), LocalBytes = 4294967296, CloudOnlyBytes = 0 }], null);

        Assert.Equal(0, await cli.RunAsync("status", "--json"));

        Assert.Contains("\"service\": \"running\"", cli.Console.StdOut);
        Assert.Contains("\"signedIn\": true", cli.Console.StdOut);
        Assert.Contains("\"name\": \"work\"", cli.Console.StdOut);
        Assert.Contains("\"localBytes\": 4294967296", cli.Console.StdOut);
        Assert.Contains("\"cloudOnlyBytes\": 0", cli.Console.StdOut);
        Assert.Contains("\"filesChecked\": 10", cli.Console.StdOut);
        Assert.Contains("\"filesKnownAtStart\": 43", cli.Console.StdOut);
    }

    [Fact]
    public async Task Status_prints_progress_for_a_ready_mount_that_is_still_scanning()
    {
        using var cli = new CliHarness();
        cli.Daemon.Status = new DaemonStatus("test-mac", null,
            [Mount("work") with { StartupScan = new LocalScanProgress(10, 43) }], null);

        Assert.Equal(0, await cli.RunAsync("status"));
        Assert.Contains("work scanning local files: 10 checked (43 known at start)", cli.Console.StdOut);
    }

    [Theory]
    [InlineData("retrying", "retrying local scan")]
    [InlineData("failed", "local scan failed")]
    public async Task Status_reports_an_incomplete_scan_even_when_the_mount_can_transfer(string state, string label)
    {
        using var cli = new CliHarness();
        var scan = new LocalScanProgress(10, 43) { State = state, Error = "Could not read the folder." };
        cli.Daemon.Status = new DaemonStatus("test-mac", null, [Mount("work") with { StartupScan = scan }], null);

        Assert.Equal(0, await cli.RunAsync("status"));
        Assert.Contains($"work {label}: 10 checked (43 known at start)", cli.Console.StdOut);
        Assert.Contains("Could not read the folder.", cli.Console.StdOut);
    }

    [Theory]
    [InlineData("/abs/path/file.txt", null, "/abs/path/file.txt")]
    [InlineData("work:/src/a.cs", "work", "src/a.cs")]
    [InlineData("work", null, "WORKDIR/work")]
    [InlineData("./a/b", null, "WORKDIR/a/b")]
    [InlineData("~/code", null, "/home/u/code")]
    [InlineData("./x:y", null, "WORKDIR/x:y")]
    public void Daemon_paths_are_understood_in_every_spelling(string text, string? mount, string path)
    {
        var parsed = DaemonPath.Parse(text, "/WORKDIR", "/home/u");

        Assert.Equal(mount, parsed.Mount);
        Assert.Equal(path.Replace("WORKDIR", "/WORKDIR", StringComparison.Ordinal).Replace("//", "/", StringComparison.Ordinal), parsed.Path);
    }

    [Fact]
    public async Task Status_passes_the_path_and_mount_to_the_daemon()
    {
        using var cli = new CliHarness();

        await cli.RunAsync("status", "work:/src");

        Assert.Equal(["status::", "status:work:src"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Pull_asks_the_daemon_to_wait_and_prints_the_counts()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("pull", "work:/proj/main.cs"));

        Assert.Equal(["status::", "pull:work:proj/main.cs:True"], cli.Daemon.Calls);
        Assert.Contains("3 more file(s)", cli.Console.StdOut);
        Assert.True(cli.Daemon.Disposed);
    }

    [Fact]
    public async Task Evict_warns_about_files_it_kept()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("evict", "work:/proj"));

        Assert.Contains("Evicted 2", cli.Console.StdOut);
        Assert.Contains("kept 1", cli.Console.StdErr);
    }

    [Theory]
    [InlineData("pull", "x")]
    [InlineData("evict", "x")]
    [InlineData("retry")]
    [InlineData("rule", "list", "work")]
    [InlineData("mount", "detach", "work")]
    public async Task Commands_that_need_the_service_exit_1_with_a_clear_message_when_it_is_down(params string[] args)
    {
        using var cli = new CliHarness();
        cli.DaemonDown = new DaemonNotRunningException("/x", false, new IOException());

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync(args));
        Assert.Contains("The sync service is not running", cli.Console.StdErr);
    }

    [Fact]
    public async Task A_daemon_refusal_shows_its_code_and_exits_1()
    {
        using var cli = new CliHarness();
        cli.Daemon.FailWith = new ControlException(ControlErrors.NotAttached, "No attached mount matches 'x'.");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("pull", "x:/a"));
        Assert.Contains("not_attached: No attached mount matches 'x'.", cli.Console.StdErr);
    }

    [Fact]
    public async Task Status_shows_a_paused_mount_with_its_held_deletes_and_the_command_to_apply_them()
    {
        using var cli = new CliHarness();
        const string held = "240 files and folders are missing from '/sync/work' (240 of the mount's 300). Nothing was deleted on the server. If you deleted them, run `drive confirm-deletes work 3f9a1c0b2d`; if not, put them back and they sync as before.";
        cli.Daemon.Status = new DaemonStatus("test-mac", null, [Mount("work", state: "paused", error: held)], null);

        Assert.Equal(0, await cli.RunAsync("status"));

        Assert.Contains("paused", cli.Console.StdOut, StringComparison.Ordinal);
        Assert.Contains("work paused: 240 files and folders are missing", cli.Console.StdOut, StringComparison.Ordinal);
        Assert.Contains("drive confirm-deletes work 3f9a1c0b2d", cli.Console.StdOut, StringComparison.Ordinal);
        Assert.DoesNotContain("work error:", cli.Console.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confirm_deletes_asks_the_daemon_for_the_named_mount_and_prints_what_it_did()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("confirm-deletes", "work", "3f9a1c0b2d"));

        Assert.Equal(["confirm-deletes:work:3f9a1c0b2d"], cli.Daemon.Calls);
        Assert.Contains("Deleted 0 files and folders.", cli.Console.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retry_without_a_mount_requeues_every_attached_mount()
    {
        using var cli = new CliHarness();
        var a = Mount("a");
        var b = Mount("b");
        cli.Daemon.Status = new DaemonStatus("t", null, [a, b], null);

        Assert.Equal(0, await cli.RunAsync("retry"));

        Assert.Equal(["status::", $"retry:{a.MountId}", $"retry:{b.MountId}"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Rule_list_prints_the_rules_and_json()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("rule", "list", "work"));
        Assert.Contains("markers:    .git, *.sln, *.slnx, package.json", cli.Console.StdOut);
        Assert.Contains("cold after: 30 days", cli.Console.StdOut);
        Assert.Contains("delete ignored after: off", cli.Console.StdOut);

        Assert.Equal(0, await cli.RunAsync("rule", "list", "work", "--json"));
        Assert.Contains("\"coldAfterDays\": 30", cli.Console.StdOut);
    }

    [Fact]
    public async Task Add_preserves_patterns_and_cleanup_age_and_skips_duplicates()
    {
        using var cli = new CliHarness();
        Assert.Equal(0, await cli.RunAsync("rule", "set", "work", "--delete-ignored-after", "7"));
        Assert.Contains("7 days (permanent)", cli.Console.StdOut);
        Assert.Equal(0, await cli.RunAsync("rule", "add", "work", "--ignore", "cache", "--ignore", "bin", "--marker", "*.html", "--no-pull-marker", ".stop"));
        Assert.Equal(["node_modules", "bin", "obj", ".DS_Store", "cache"], cli.Daemon.Rules.IgnoreGlobs);
        Assert.Contains("*.html", cli.Daemon.Rules.RootMarkers ?? []);
        Assert.Equal([".stop"], cli.Daemon.Rules.NoPullMarkers);
        Assert.Equal(7, cli.Daemon.Rules.DeleteIgnoredAfterDays);
    }

    [Fact]
    public async Task Rule_set_sends_only_what_was_given_and_accepts_repeats()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("rule", "set", "work", "--marker", ".git", "--marker", "go.mod", "--cold-after", "7"));

        Assert.Equal(["rules.set:work:.git|go.mod::7"], cli.Daemon.Calls);
        Assert.Contains("markers:    .git, go.mod", cli.Console.StdOut);

        cli.Daemon.Calls.Clear();
        Assert.Equal(0, await cli.RunAsync("rule", "set", "work", "--ignore", "target"));
        Assert.Equal(["rules.set:work::target:"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Rule_set_takes_no_pull_markers_and_rule_list_shows_them()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("rule", "list", "work"));
        Assert.Contains("no pull:    -", cli.Console.StdOut);

        cli.Daemon.Calls.Clear();
        Assert.Equal(0, await cli.RunAsync("rule", "set", "work", "--no-pull-marker", ".drive-no-pull", "--no-pull-marker", "*.big"));

        Assert.Equal(["rules.set:work::::.drive-no-pull|*.big"], cli.Daemon.Calls);
        Assert.Contains("no pull:    .drive-no-pull, *.big", cli.Console.StdOut);
        Assert.Contains("markers:    .git, *.sln, *.slnx, package.json", cli.Console.StdOut);
    }

    [Theory]
    [InlineData("rule", "add", "work")]
    [InlineData("rule", "set", "work", "--delete-ignored-after", "-1")]
    [InlineData("rule", "set", "work")]
    [InlineData("rule", "set", "work", "--cold-after", "-3")]
    [InlineData("rule", "set", "work", "--cold-after", "999999999")]
    public async Task Rule_set_refuses_an_empty_or_nonsense_change(params string[] args)
    {
        using var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));
        Assert.Empty(cli.Daemon.Calls);
    }

    [Fact]
    public async Task Service_reset_needs_confirmation_unless_yes()
    {
        using var cli = new CliHarness();
        cli.Daemon.Status = new DaemonStatus("t", null, [Mount("work")], null);

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("service", "reset"));
        Assert.Empty(cli.Daemon.Calls);

        Assert.Equal(0, await cli.RunAsync("service", "reset", "--yes"));
        Assert.Contains(cli.Daemon.Calls, c => c.StartsWith("reset:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reset_reports_a_pending_mount_and_continues_to_the_next()
    {
        using var cli = new CliHarness();
        var first = Mount("first");
        var second = Mount("second");
        cli.Daemon.Status = new DaemonStatus("t", null, [first, second], null);
        cli.Daemon.ResetProgress[first.MountId.ToString()] = "Waiting for File Provider.";
        Assert.Equal(0, await cli.RunAsync("service", "reset", "--yes"));
        Assert.Contains("Waiting for File Provider.", cli.Console.StdOut);
        Assert.Contains($"reset:{second.MountId}", cli.Daemon.Calls);
    }

    [Fact]
    public async Task Service_reset_prompts_at_a_terminal_and_does_nothing_on_no()
    {
        using var cli = new CliHarness();
        cli.Console.IsInputInteractive = true;
        cli.Console.WithPrompts("n");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("service", "reset", "work"));
        Assert.Empty(cli.Daemon.Calls);

        cli.Console.WithPrompts("y");
        Assert.Equal(0, await cli.RunAsync("service", "reset", "work"));
        Assert.Equal(["reset:work"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Mount_attach_records_the_adapter_choice_then_attaches_by_id()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");

        Assert.Equal(0, await cli.RunAsync("mount", "attach", "work", "--at", "/sync/work", "--adapter", "folder"));

        Assert.Equal([$"attach:{mount.Id}:/sync/work"], cli.Daemon.Calls);
        var choices = new AdapterChoices(Path.Combine(cli.Paths.StateDirectory, "adapters.json"));
        Assert.Equal(AdapterKind.Folder, choices.Get(mount.Id));
    }

    [Fact]
    public async Task Mount_attach_with_file_provider_is_refused_where_the_build_has_no_adapter_and_changes_nothing()
    {
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mount", "attach", "work", "--at", "/sync/work", "--adapter", "fileprovider"));

        Assert.Contains("File Provider adapter not available in this build", cli.Console.StdErr);
        Assert.Empty(cli.Daemon.Calls);
        Assert.Null(new AdapterChoices(Path.Combine(cli.Paths.StateDirectory, "adapters.json")).Get(mount.Id));
    }

    [Fact]
    public async Task Mount_attach_with_file_provider_records_the_choice_where_the_adapter_exists()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("mount", "attach", "work", "--at", "/sync/work", "--adapter", "fileprovider"));

        Assert.Equal(AdapterKind.FileProvider, new AdapterChoices(Path.Combine(cli.Paths.StateDirectory, "adapters.json")).Get(mount.Id));
        Assert.Single(cli.Daemon.Calls);
    }

    [Fact]
    public async Task A_failed_attach_puts_the_previous_adapter_choice_back()
    {
        using var cli = new CliHarness();
        var mount = cli.Api.AddMount("work");
        var choices = new AdapterChoices(Path.Combine(cli.Paths.StateDirectory, "adapters.json"));
        cli.Daemon.FailWith = new ControlException(ControlErrors.BadRequest, "already attached");

        Assert.Equal(ExitCodes.Failure, await cli.RunAsync("mount", "attach", "work", "--at", "/sync/work", "--adapter", "folder"));

        Assert.Null(choices.Get(mount.Id));
    }

    [Fact]
    public async Task Mount_attach_requires_at_and_a_known_adapter()
    {
        using var cli = new CliHarness();
        cli.Api.AddMount("work");

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mount", "attach", "work"));
        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("mount", "attach", "work", "--at", "/x", "--adapter", "nfs"));
    }

    [Fact]
    public async Task Mount_detach_with_force_tells_the_daemon_to_give_up_unsent_edits()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("mount", "detach", "work", "--force"));

        Assert.Equal(["detach:work:force"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Mount_detach_asks_the_daemon()
    {
        using var cli = new CliHarness();

        Assert.Equal(0, await cli.RunAsync("mount", "detach", "work"));
        Assert.Equal(["detach:work"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Mount_detach_says_where_changes_the_platform_kept_were_put()
    {
        using var cli = new CliHarness();
        cli.Daemon.DetachResult = new Drive.Sync.Platform.DetachResult("/Users/someone/Kept Changes");

        Assert.Equal(0, await cli.RunAsync("mount", "detach", "work"));

        Assert.Contains("Changes that were not uploaded were kept in /Users/someone/Kept Changes.", cli.Console.StdOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mount_detach_json_carries_the_kept_path()
    {
        using var cli = new CliHarness();
        cli.Daemon.DetachResult = new Drive.Sync.Platform.DetachResult("/Users/someone/Kept Changes");

        Assert.Equal(0, await cli.RunAsync("mount", "detach", "work", "--json"));

        using var doc = System.Text.Json.JsonDocument.Parse(cli.Console.StdOut);
        Assert.Equal("work", doc.RootElement.GetProperty("mount").GetString());
        Assert.Equal("/Users/someone/Kept Changes", doc.RootElement.GetProperty("preservedPath").GetString());
    }

    private static readonly DaemonPath.Attached[] Attached =
        [new("work", "id-work"), new("docs", "id-docs"), new("team", "id-team"), new("team/work", "id-team-work")];

    [Theory]
    [InlineData("work", "id-work", "")]
    [InlineData("work/src/a.cs", "id-work", "src/a.cs")]
    [InlineData("WORK/src", "id-work", "src")]
    [InlineData("team/src", "id-team", "src")]
    [InlineData("team/work", "id-team-work", "")]
    [InlineData("team/work/src", "id-team-work", "src")]
    [InlineData("team/workshop", "id-team", "workshop")]
    public void A_path_names_an_attached_mount_before_a_local_folder_and_says_which_by_its_id(string text, string mount, string path)
    {
        var parsed = DaemonPath.Parse(text, "/WORKDIR", "/home/u", Attached);

        Assert.Equal(mount, parsed.Mount);
        Assert.Equal(path, parsed.Path);
    }

    [Theory]
    [InlineData(":work", "id-work", "")]
    [InlineData(":work/src", "id-work", "src")]
    [InlineData(":WORK/src", "id-work", "src")]
    [InlineData("work:/src", "id-work", "src")]
    [InlineData("team/work:/reports", "id-team-work", "reports")]
    [InlineData("team/work:", "id-team-work", "")]
    [InlineData(":team/work:/reports", "id-team-work", "reports")]
    [InlineData(":other/src", "other", "src")]
    [InlineData("other:/src", "other", "src")]
    public void A_colon_names_a_mount_by_its_id_when_attached_and_as_typed_when_not(string text, string mount, string path)
    {
        var parsed = DaemonPath.Parse(text, "/WORKDIR", "/home/u", Attached);

        Assert.Equal(mount, parsed.Mount);
        Assert.Equal(path, parsed.Path);
    }

    [Theory]
    [InlineData("other", "/WORKDIR/other")]
    [InlineData("other/src", "/WORKDIR/other/src")]
    [InlineData("workshop/src", "/WORKDIR/workshop/src")]
    [InlineData("./work", "/WORKDIR/work")]
    [InlineData("./work/src", "/WORKDIR/work/src")]
    [InlineData("../work", "/work")]
    [InlineData(".", "/WORKDIR")]
    [InlineData("/abs/work", "/abs/work")]
    [InlineData("~/work", "/home/u/work")]
    public void A_path_that_names_no_attached_mount_or_says_it_is_local_is_a_local_path(string text, string expected)
    {
        var parsed = DaemonPath.Parse(text, "/WORKDIR", "/home/u", Attached);

        Assert.Null(parsed.Mount);
        Assert.Equal(expected, parsed.Path);
    }

    [Fact]
    public void An_exact_mount_name_wins_and_a_choice_that_stays_open_is_refused()
    {
        DaemonPath.Attached[] twoCases = [new("work", "id-lower"), new("Work", "id-upper")];
        Assert.Equal("id-upper", DaemonPath.Parse("Work/a", "/WORKDIR", "/home/u", twoCases).Mount);

        var byCase = Assert.Throws<UsageException>(() => DaemonPath.Parse("WORK/a", "/WORKDIR", "/home/u", twoCases));
        Assert.Contains("Work (id-upper), work (id-lower)", byCase.Message);

        DaemonPath.Attached[] sameName = [new("work", "id-1"), new("work", "id-2")];
        var byName = Assert.Throws<UsageException>(() => DaemonPath.Parse("work/a", "/WORKDIR", "/home/u", sameName));
        Assert.Contains("work (id-1), work (id-2)", byName.Message);

        // The same rules hold when the mount is named outright.
        Assert.Equal("id-upper", DaemonPath.Parse(":Work/a", "/WORKDIR", "/home/u", twoCases).Mount);
        Assert.Equal("id-lower", DaemonPath.Parse("work:/a", "/WORKDIR", "/home/u", twoCases).Mount);
        Assert.Throws<UsageException>(() => DaemonPath.Parse(":WORK/a", "/WORKDIR", "/home/u", twoCases));
        Assert.Throws<UsageException>(() => DaemonPath.Parse("work:/a", "/WORKDIR", "/home/u", sameName));
    }

    [Fact]
    public void The_longest_mount_name_wins_before_the_spelling_of_a_shorter_one_is_weighed()
    {
        DaemonPath.Attached[] mounts = [new("team", "id-team"), new("TEAM/work", "id-team-work")];

        Assert.Equal("id-team-work", DaemonPath.Parse("team/work/file", "/WORKDIR", "/home/u", mounts).Mount);
        Assert.Equal("file", DaemonPath.Parse("team/work/file", "/WORKDIR", "/home/u", mounts).Path);
        Assert.Equal("id-team", DaemonPath.Parse("team/other", "/WORKDIR", "/home/u", mounts).Mount);
    }

    [Fact]
    public void Where_a_mount_is_attached_is_always_read_as_a_local_path()
    {
        var parsed = DaemonPath.Parse("work", "/WORKDIR", "/home/u");

        Assert.Null(parsed.Mount);
        Assert.Equal("/WORKDIR/work", parsed.Path);
    }

    [Theory]
    [InlineData("work", "")]
    [InlineData("work/src", "src")]
    public async Task Status_takes_a_mount_name_without_a_colon_and_sends_the_mounts_id(string text, string path)
    {
        using var cli = new CliHarness();
        var work = Mount("work");
        cli.Daemon.Status = new DaemonStatus("test-mac", DeviceId.New(), [work, Mount("Work")], null);

        await cli.RunAsync("status", text);

        Assert.Equal($"status:{work.MountId}:{path}", cli.Daemon.Calls[^1]);
    }

    [Fact]
    public async Task Status_with_a_leading_colon_sends_the_exact_mounts_id_too()
    {
        using var cli = new CliHarness();
        var work = Mount("work");
        cli.Daemon.Status = new DaemonStatus("test-mac", DeviceId.New(), [work, Mount("Work")], null);

        await cli.RunAsync("status", ":work/src");

        Assert.Equal(["status::", $"status:{work.MountId}:src"], cli.Daemon.Calls);
    }

    [Fact]
    public async Task Pull_and_evict_take_a_mount_name_without_a_colon()
    {
        using var cli = new CliHarness();
        var work = Mount("work");
        cli.Daemon.Status = new DaemonStatus("test-mac", DeviceId.New(), [work], null);

        Assert.Equal(0, await cli.RunAsync("pull", "work/proj/main.cs"));
        Assert.Equal(0, await cli.RunAsync("evict", "work/proj"));

        Assert.Equal(["status::", $"pull:{work.MountId}:proj/main.cs:True", "status::", $"evict:{work.MountId}:proj"], cli.Daemon.Calls);
    }

    [Theory]
    [InlineData("/sync/work/src")]
    [InlineData("~/work/src")]
    [InlineData("./src")]
    [InlineData("../src")]
    public async Task A_path_that_says_it_is_local_asks_the_service_nothing_first(string text)
    {
        using var cli = new CliHarness();
        cli.Daemon.Status = new DaemonStatus("test-mac", DeviceId.New(), [Mount("work")], null);

        await cli.RunAsync("status", text);

        Assert.Single(cli.Daemon.Calls);
    }
}
