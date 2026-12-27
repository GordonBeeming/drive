using System.CommandLine;
using Drive.Cli.Output;
using Drive.Sync.Control;
using Drive.Sync.Rules;

namespace Drive.Cli.Commands;

/// <summary>Commands answered by the running sync service over its control socket.</summary>
internal static class DaemonCommands
{
    public static IEnumerable<Command> Create(CliContext context)
    {
        yield return CreateStatus(context);
        yield return CreatePull(context);
        yield return CreateEvict(context);
        yield return CreateRetry(context);
        yield return CreateConfirmDeletes(context);
        yield return CreateRule(context);
    }

    private static Argument<string> PathArgument(string description) => new("path") { Description = description };

    private static Command CreateStatus(CliContext context)
    {
        var path = new Argument<string?>("path") { Description = "A file or folder: <mount>, <mount>/path or a local path. A mount is looked for first; ./name means a local folder, :name always a mount.", Arity = ArgumentArity.ZeroOrOne };
        var json = CommandHelpers.JsonOption();
        var status = new Command("status", "Show sign-in and sync status, file counts and local and cloud-only sizes for each mount.") { path, json };
        status.SetHandler(context, (parse, ct) => StatusAsync(context, parse.GetValue(path), parse.GetValue(json), ct));
        return status;
    }

    private static Command CreatePull(CliContext context)
    {
        var path = PathArgument("The file or folder to bring local: <mount>/path or a local path (a mount is looked for first; ./name means a local folder). The project around it comes too.");
        var pull = new Command("pull", "Download a file, or a folder, and the project it belongs to.") { path };
        pull.SetHandler(context, (parse, ct) => PullAsync(context, parse.GetRequiredValue(path), ct));
        return pull;
    }

    private static Command CreateEvict(CliContext context)
    {
        var path = PathArgument("The file or folder to send back to placeholders: <mount>/path or a local path (a mount is looked for first; ./name means a local folder).");
        var evict = new Command("evict", "Free the disk space of files that are already uploaded. Files with unsaved changes are kept.") { path };
        evict.SetHandler(context, (parse, ct) => EvictAsync(context, parse.GetRequiredValue(path), ct));
        return evict;
    }

    private static Command CreateRetry(CliContext context)
    {
        var mount = new Argument<string?>("mount") { Description = "Mount name or id. Every attached mount when omitted.", Arity = ArgumentArity.ZeroOrOne };
        var retry = new Command("retry", "Try the transfers that gave up again.") { mount };
        retry.SetHandler(context, (parse, ct) => RetryAsync(context, parse.GetValue(mount), ct));
        return retry;
    }

    private static Command CreateConfirmDeletes(CliContext context)
    {
        var mount = new Argument<string>("mount") { Description = "Mount name or id." };
        var held = new Argument<string>("held") { Description = "The held set's token, exactly as `drive status` shows it." };
        var confirm = new Command(
            "confirm-deletes",
            "Delete on the server the files a mount is holding back because so many went missing at once (status shows the mount as paused, with the token to pass here).")
        { mount, held };
        confirm.SetHandler(context, (parse, ct) => ConfirmDeletesAsync(context, parse.GetRequiredValue(mount), parse.GetRequiredValue(held), ct));
        return confirm;
    }

    private static Command CreateRule(CliContext context)
    {
        var rule = new Command("rule", "Read and change what a mount pulls, ignores and evicts.");

        var listMount = new Argument<string>("mount") { Description = "Mount name or id." };
        var listJson = CommandHelpers.JsonOption();
        var list = new Command("list", "Show a mount's rules.") { listMount, listJson };
        list.SetHandler(context, (parse, ct) => RuleListAsync(context, parse.GetRequiredValue(listMount), parse.GetValue(listJson), ct));

        rule.Subcommands.Add(list);
        rule.Subcommands.Add(CreateRuleUpdate(context, append: false));
        rule.Subcommands.Add(CreateRuleUpdate(context, append: true));
        return rule;
    }

    private static Command CreateRuleUpdate(CliContext context, bool append)
    {
        var action = append ? "Appends to the list." : "Replaces the list.";
        var setMount = new Argument<string>("mount") { Description = "Mount name or id." };
        var marker = new Option<string[]>("--marker") { Description = $"A file or folder name that marks a project root, such as .git. Repeat for several. {action}" };
        var ignore = new Option<string[]>("--ignore") { Description = $"A pattern for paths that are never synced, such as node_modules. Repeat for several. {action}" };
        var cold = new Option<int?>("--cold-after") { Description = "Days of project inactivity before clean local files become placeholders. 0 makes them eligible immediately." };
        var noPull = new Option<string[]>("--no-pull-marker") { Description = $"A file or folder name that marks a folder as never a project root, such as .drive-no-pull: opening a file in it brings down that file alone, and folders below it never pull it. Repeat for several. {action}" };
        var delete = new Option<int?>("--delete-ignored-after") { Description = "Permanently delete ignored items, even without a cloud copy, after this many days without writes or project activity. 0 disables cleanup." };
        var set = new Command(append ? "add" : "set", append
            ? "Append patterns to a mount's lists, skipping duplicates."
            : "Change a mount's rules. Anything you leave out stays as it is.") { setMount, marker, ignore, noPull };
        if (!append)
        {
            set.Options.Add(cold);
            set.Options.Add(delete);
        }

        set.SetHandler(context, (parse, ct) => RuleSetAsync(
            context,
            parse.GetRequiredValue(setMount),
            parse.GetValue(marker),
            parse.GetValue(ignore),
            append ? null : parse.GetValue(cold),
            parse.GetValue(noPull),
            append ? null : parse.GetValue(delete),
            append,
            ct));

        return set;
    }

    /// <summary>
    /// Reads a path argument. A text that names a mount, or might, costs a question to the service about which mounts are
    /// attached; a path that says it is local is read as it stands.
    /// </summary>
    private static async Task<DaemonPath> ParseTargetAsync(CliContext context, IDaemonClient daemon, string pathText, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<DaemonPath.Attached> attached = [];
        if (DaemonPath.NeedsAttachedMounts(pathText))
        {
            var known = await daemon.StatusAsync(null, null, cancellationToken).ConfigureAwait(false);
            attached = [.. known.Mounts.Select(m => new DaemonPath.Attached(m.Name, m.MountId.ToString()))];
        }

        return DaemonPath.Parse(pathText, Environment.CurrentDirectory, HomeDirectory(context), attached);
    }

    internal static async Task<int> StatusAsync(CliContext context, string? pathText, bool json, CancellationToken cancellationToken)
    {
        var session = ReadSession(context);
        DaemonStatus? status = null;
        DaemonNotRunningException? notRunning = null;
        try
        {
            await using var daemon = await ConnectWithRetryAsync(context, cancellationToken).ConfigureAwait(false);
            var target = pathText is null ? null : await ParseTargetAsync(context, daemon, pathText, cancellationToken).ConfigureAwait(false);
            status = await daemon.StatusAsync(target?.Path, target?.Mount, cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonNotRunningException ex)
        {
            notRunning = ex;
        }

        var report = new StatusReport(
            notRunning is null ? "running" : "stopped",
            session.SignedIn,
            session.Description,
            status);

        if (json)
        {
            CommandHelpers.WriteJson(context, report, CliJsonContext.Default.StatusReport);
        }
        else
        {
            context.Console.Out.Write(RenderStatus(report));
        }

        if (notRunning is not null)
        {
            context.Console.Error.WriteLine($"error: {notRunning.Message}");
            return ExitCodes.Failure;
        }

        return ExitCodes.Success;
    }

    /// <summary>
    /// Connects, and while the socket file is there but nothing answers (a service starting or restarting)
    /// tries again every 200 ms up to the context's window. No socket file means not running, which is final.
    /// </summary>
    private static async Task<IDaemonClient> ConnectWithRetryAsync(CliContext context, CancellationToken cancellationToken)
    {
        var deadline = context.Clock.GetUtcNow() + context.ConnectRetryWindow;
        while (true)
        {
            try
            {
                return await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
            }
            catch (DaemonNotRunningException ex) when (ex.SocketPresent && context.Clock.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static string RenderStatus(StatusReport report)
    {
        var text = new System.Text.StringBuilder();
        text.Append("Service:  ").Append(report.Service).Append('\n');
        text.Append("Account:  ").Append(report.Account).Append('\n');

        if (report.Daemon is not { } daemon)
        {
            return text.ToString();
        }

        text.Append("Device:   ").Append(daemon.DeviceName).Append('\n');
        if (daemon.Mounts.Count == 0)
        {
            text.Append("Mounts:   none attached. Attach one with 'drive mount attach <mount> --at <path>'.\n");
        }
        else
        {
            var rows = daemon.Mounts
                .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(m => (IReadOnlyList<string>)[m.Name, m.State, m.QueueDepth.ToString(System.Globalization.CultureInfo.InvariantCulture), FileCounts(m), m.LocalPath])
                .ToList();
            text.Append('\n').Append(Formatting.Table(["MOUNT", "STATE", "QUEUE", "FILES", "PATH"], rows));
            var storage = daemon.Mounts.Where(m => m.CloudOnlyBytes.HasValue)
                .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .Select(StorageRow).ToList();
            if (storage.Count > 0)
            {
                text.Append('\n').Append(Formatting.Table(["MOUNT", "LOCAL", "CLOUD ONLY", "TOTAL"], storage));
            }

            foreach (var mount in daemon.Mounts)
            {
                if (mount.StartupScan is { } scan)
                {
                    var label = scan.State switch
                    {
                        "retrying" => " retrying local scan: ",
                        "failed" => " local scan failed: ",
                        _ => " scanning local files: ",
                    };
                    text.Append('\n').Append(mount.Name).Append(label)
                        .Append(scan.FilesChecked).Append(" checked (").Append(scan.FilesKnownAtStart).Append(" known at start)\n");
                    if (scan.Error is { } scanError)
                    {
                        text.Append(scanError).Append('\n');
                    }
                }
            }

            foreach (var mount in daemon.Mounts.Where(m => m.Error is not null))
            {
                // A paused mount is holding local deletions for confirmation; its message says how many and the command.
                var label = mount.State == "paused" ? " paused: " : " error: ";
                text.Append("\n").Append(mount.Name).Append(label).Append(mount.Error).Append('\n');
            }

            foreach (var failed in daemon.Mounts.SelectMany(m => m.Failed.Select(f => (Mount: m.Name, Item: f))))
            {
                text.Append("\nFailed ").Append(failed.Mount).Append(":/").Append(failed.Item.Path)
                    .Append(" (").Append(failed.Item.Kind).Append(", ").Append(failed.Item.Attempts)
                    .Append(" tries): ").Append(failed.Item.Reason).Append('\n');
            }
        }

        if (daemon.Path is { } path)
        {
            text.Append('\n').Append(path.Mount).Append(":/").Append(path.Path).Append(" is ").Append(path.State)
                .Append(" (").Append(path.Kind).Append(", ").Append(Formatting.Size(path.Size)).Append(", version ")
                .Append(path.Version).Append(')');
            if (path.QueuedTransfers > 0)
            {
                text.Append(", ").Append(path.QueuedTransfers).Append(" transfer(s) queued");
            }

            if (path.Failure is not null)
            {
                text.Append("\nFailure: ").Append(path.Failure);
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    private static IReadOnlyList<string> StorageRow(MountStatus mount)
    {
        var cloud = mount.CloudOnlyBytes.GetValueOrDefault();
        if (mount.LocalBytes is not { } local)
        {
            return [mount.Name, "pending", Formatting.Size(cloud), "pending"];
        }

        var total = checked(local + cloud);
        string Share(long bytes)
        {
            var size = Formatting.Size(bytes);
            if (total == 0)
            {
                return size;
            }

            var percent = Math.Round(100m * bytes / total, 1);
            return percent switch
            {
                0 when bytes > 0 => $"{size} (<0.1%)",
                100 when bytes < total => $"{size} (>99.9%)",
                _ => FormattableString.Invariant($"{size} ({percent:0.#}%)"),
            };
        }

        return [mount.Name, Share(local), Share(cloud), Formatting.Size(total)];
    }

    private static string FileCounts(MountStatus mount) =>
        mount.FileStates.Count == 0
            ? "-"
            : string.Join(", ", mount.FileStates.Where(p => p.Value > 0).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key} {p.Value}"));

    internal static async Task<int> PullAsync(CliContext context, string pathText, CancellationToken cancellationToken)
    {
        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var target = await ParseTargetAsync(context, daemon, pathText, cancellationToken).ConfigureAwait(false);
        var result = await daemon.PullAsync(target.Path, target.Mount, wait: true, cancellationToken).ConfigureAwait(false);

        context.Console.Out.WriteLine(result.Hydrated
            ? $"Pulled {pathText}. {result.Queued} more file(s) of its project are downloading; {result.AlreadyLocal} already local."
            : $"Queued {result.Queued} file(s) from {pathText}; {result.AlreadyLocal} already local.");
        return ExitCodes.Success;
    }

    internal static async Task<int> EvictAsync(CliContext context, string pathText, CancellationToken cancellationToken)
    {
        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var target = await ParseTargetAsync(context, daemon, pathText, cancellationToken).ConfigureAwait(false);
        var result = await daemon.EvictAsync(target.Path, target.Mount, cancellationToken).ConfigureAwait(false);

        context.Console.Out.WriteLine($"Evicted {result.Evicted} file(s).");
        if (result.SkippedDirty > 0)
        {
            context.Console.Error.WriteLine($"warning: kept {result.SkippedDirty} file(s) that have changes not uploaded yet.");
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> RetryAsync(CliContext context, string? mount, CancellationToken cancellationToken)
    {
        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var mounts = await MountNamesAsync(daemon, mount, cancellationToken).ConfigureAwait(false);
        foreach (var name in mounts)
        {
            await daemon.RetryFailedAsync(name, cancellationToken).ConfigureAwait(false);
        }

        context.Console.Out.WriteLine(mounts.Count == 0 ? "No mounts are attached." : $"Re-queued failed transfers for {string.Join(", ", mounts)}.");
        return ExitCodes.Success;
    }

    internal static async Task<int> ConfirmDeletesAsync(CliContext context, string mount, string held, CancellationToken cancellationToken)
    {
        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var message = await daemon.ConfirmDeletesAsync(mount, held, cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine(message ?? "Done.");
        return ExitCodes.Success;
    }

    internal static async Task<int> RuleListAsync(CliContext context, string mount, bool json, CancellationToken cancellationToken)
    {
        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var rules = await daemon.GetRulesAsync(mount, cancellationToken).ConfigureAwait(false);

        if (json)
        {
            CommandHelpers.WriteJson(context, rules, CliJsonContext.Default.RuleSet);
            return ExitCodes.Success;
        }

        context.Console.Out.Write(RenderRules(rules));
        return ExitCodes.Success;
    }

    private const int MaxColdAfterDays = RuleSet.MaxColdAfterDays;

    internal static async Task<int> RuleSetAsync(
        CliContext context,
        string mount,
        string[]? markers,
        string[]? ignores,
        int? coldAfterDays,
        string[]? noPullMarkers,
        int? deleteIgnoredAfterDays,
        bool append,
        CancellationToken cancellationToken)
    {
        if (markers is not { Length: > 0 } && ignores is not { Length: > 0 } && coldAfterDays is null && deleteIgnoredAfterDays is null && noPullMarkers is not { Length: > 0 })
        {
            throw new UsageException(append
                ? "Nothing to add. Pass --marker, --ignore or --no-pull-marker."
                : "Nothing to change. Pass --marker, --ignore, --cold-after, --delete-ignored-after or --no-pull-marker.");
        }

        if (deleteIgnoredAfterDays is < 0 or > MaxColdAfterDays)
        {
            throw new UsageException($"--delete-ignored-after must be between 0 and {MaxColdAfterDays} days.");
        }

        // Large enough to mean "never", small enough that the service can turn it into a time span.
        if (coldAfterDays is < 0 or > MaxColdAfterDays)
        {
            throw new UsageException($"--cold-after must be between 0 and {MaxColdAfterDays} days.");
        }

        if ((markers ?? []).Concat(ignores ?? []).Concat(noPullMarkers ?? []).Any(string.IsNullOrWhiteSpace))
        {
            throw new UsageException("Markers and ignore patterns cannot be empty.");
        }

        var update = new RuleSet(
            markers is { Length: > 0 } ? markers : null,
            ignores is { Length: > 0 } ? ignores : null,
            coldAfterDays,
            noPullMarkers is { Length: > 0 } ? noPullMarkers : null,
            deleteIgnoredAfterDays);

        await using var daemon = await context.ConnectDaemon(context.Paths.StateDirectory, cancellationToken).ConfigureAwait(false);
        var now = append
            ? await daemon.AddRulesAsync(mount, update, cancellationToken).ConfigureAwait(false)
            : await daemon.SetRulesAsync(mount, update, cancellationToken).ConfigureAwait(false);
        if (deleteIgnoredAfterDays.HasValue && now.DeleteIgnoredAfterDays != deleteIgnoredAfterDays)
        {
            throw new UsageException("The running service did not apply --delete-ignored-after. Update the service and try again.");
        }

        context.Console.Out.Write(RenderRules(now));
        return ExitCodes.Success;
    }

    internal static string RenderRules(RuleSet rules) =>
        $"markers:    {string.Join(", ", rules.RootMarkers ?? [])}\n"
        + $"ignore:     {string.Join(", ", rules.IgnoreGlobs ?? [])}\n"
        + $"cold after: {rules.ColdAfterDays?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "never"} days\n"
        + $"no pull:    {(rules.NoPullMarkers is { Count: > 0 } none ? string.Join(", ", none) : "-")}\n"
        + $"delete ignored after: {(rules.DeleteIgnoredAfterDays is > 0 ? $"{rules.DeleteIgnoredAfterDays} days (permanent)" : "off")}\n";

    /// <summary>The named mount, or every attached mount when none is named.</summary>
    internal static async Task<IReadOnlyList<string>> MountNamesAsync(IDaemonClient daemon, string? mount, CancellationToken cancellationToken)
    {
        if (mount is not null)
        {
            return [mount];
        }

        var status = await daemon.StatusAsync(null, null, cancellationToken).ConfigureAwait(false);
        return status.Mounts.Select(m => m.MountId.ToString()).ToList();
    }

    private static string HomeDirectory(CliContext context) =>
        context.Environment("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static (bool SignedIn, string Description) ReadSession(CliContext context)
    {
        if (context.Tokens.Load() is null)
        {
            return (false, "not signed in. Run 'drive login'.");
        }

        var file = new SessionStatusFile(Path.Combine(context.Paths.StateDirectory, "session.json")).Read();
        return file is { State: SessionStatus.Expired }
            ? (false, $"signed out: {file.Message} Run 'drive login'.")
            : (true, "signed in");
    }
}

/// <summary>What <c>drive status</c> reports: the service, the account, and the daemon's own status when it is running.</summary>
internal sealed record StatusReport(string Service, bool SignedIn, string Account, DaemonStatus? Daemon);
