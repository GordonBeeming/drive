using System.CommandLine;
using Drive.Cli.Output;
using Drive.Cli.Paths;
using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;

namespace Drive.Cli.Commands;

/// <summary>Commands that work on files and folders straight through the API, with no local mount needed.</summary>
internal static class NodeCommands
{
    public static IEnumerable<Command> Create(CliContext context)
    {
        yield return CreateLs(context);
        yield return CreateRm(context);
        yield return CreateMkdir(context);
        yield return CreateMv(context);
        yield return CreateUnlock(context);
    }

    private static Command CreateLs(CliContext context)
    {
        var target = new Argument<string>("path") { Description = "<mount> or <mount>/path. <mount>:/path means the same." };
        var limit = new Option<int?>("--limit") { Description = "Stop after this many entries. Without it, every entry is listed." };
        var json = CommandHelpers.JsonOption();
        var ls = new Command("ls", "List a folder, or describe a file.") { target, limit, json };
        ls.SetHandler(context, (parse, ct) => ListAsync(context, parse.GetRequiredValue(target), parse.GetValue(limit), parse.GetValue(json), ct));
        return ls;
    }

    private static Command CreateRm(CliContext context)
    {
        var target = new Argument<string>("path") { Description = "<mount>/path of the file or folder to delete." };
        var rm = new Command("rm", "Delete a file or folder.") { target };
        rm.SetHandler(context, (parse, ct) => RemoveAsync(context, parse.GetRequiredValue(target), ct));
        return rm;
    }

    private static Command CreateMkdir(CliContext context)
    {
        var target = new Argument<string>("path") { Description = "<mount>/path of the folder to create. Its parent must exist." };
        var mkdir = new Command("mkdir", "Create a folder.") { target };
        mkdir.SetHandler(context, (parse, ct) => MakeDirectoryAsync(context, parse.GetRequiredValue(target), ct));
        return mkdir;
    }

    private static Command CreateMv(CliContext context)
    {
        var source = new Argument<string>("source") { Description = "<mount>/path to move or rename." };
        var destination = new Argument<string>("destination") { Description = "<mount>/path to move it to. An existing folder receives it." };
        var mv = new Command("mv", "Move or rename a file or folder within a mount.") { source, destination };
        mv.SetHandler(context, (parse, ct) => MoveAsync(context, parse.GetRequiredValue(source), parse.GetRequiredValue(destination), ct));
        return mv;
    }

    private static Command CreateUnlock(CliContext context)
    {
        var target = new Argument<string>("path") { Description = "<mount>/path of the file to unlock." };
        var unlock = new Command("unlock", "Clear the lease and any pending upload on a file, so another machine can take it. Owners only.") { target };
        unlock.SetHandler(context, (parse, ct) => UnlockAsync(context, parse.GetRequiredValue(target), ct));
        return unlock;
    }

    internal static async Task<int> ListAsync(CliContext context, string targetText, int? limit, bool json, CancellationToken cancellationToken)
    {
        if (limit is < 1)
        {
            throw new UsageException("--limit must be at least 1.");
        }

        var path = MountPath.Parse(targetText, requirePath: false);
        using var session = ApiSession.Open(context);
        var mount = await MountResolver.ResolveAsync(session.Api, path.Mount, cancellationToken).ConfigureAwait(false);
        var node = await new PathResolver(session.Api).ResolveAsync(mount, path, cancellationToken).ConfigureAwait(false);

        var entries = new List<NodeInfo>();
        if (node.Kind == NodeKind.File)
        {
            entries.Add(node);
        }
        else
        {
            string? cursor = null;
            do
            {
                var remaining = limit is { } max ? max - entries.Count : DriveLimits.PageSize;
                var page = await session.Api.ListChildrenAsync(node.Id, cursor, Math.Min(remaining, DriveLimits.PageSize), cancellationToken)
                    .ConfigureAwait(false);
                entries.AddRange(limit is { } cap ? page.Items.Take(cap - entries.Count) : page.Items);
                cursor = page.NextCursor;
            }
            while (cursor is not null && (limit is null || entries.Count < limit));
        }

        if (json)
        {
            CommandHelpers.WriteJson<IReadOnlyList<NodeInfo>>(context, entries, CliJsonContext.Default.IReadOnlyListNodeInfo);
            return ExitCodes.Success;
        }

        var rows = entries
            .Select(e => (IReadOnlyList<string>)
            [
                e.Kind == NodeKind.Folder ? "d" : "-",
                e.Kind == NodeKind.Folder ? string.Empty : Formatting.Size(e.Version?.Size ?? 0),
                Formatting.Time(e.UpdatedAt, context.TimeZone),
                e.Kind == NodeKind.Folder ? e.Name + "/" : e.Name,
            ])
            .ToList();
        if (rows.Count > 0)
        {
            context.Console.Out.Write(Formatting.Table(["", "SIZE", "MODIFIED", "NAME"], rows));
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> RemoveAsync(CliContext context, string targetText, CancellationToken cancellationToken)
    {
        var path = MountPath.Parse(targetText, requirePath: true);
        using var session = ApiSession.Open(context);
        var (mount, node) = await ResolveAsync(session.Api, path, cancellationToken).ConfigureAwait(false);

        var request = await DeleteRequestAsync(session.Api, node, cancellationToken).ConfigureAwait(false);
        await session.Api.DeleteNodeAsync(node.Id, request, cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Removed {mount.Name}:/{string.Join('/', path.Segments)}.");
        return ExitCodes.Success;
    }

    /// <summary>
    /// What the user is about to remove, read now and sent with the delete: the server refuses if it has changed in the
    /// meantime, so a file added by another device between the listing and the delete is never removed unseen.
    /// </summary>
    private static async Task<DeleteNodeRequest> DeleteRequestAsync(IDriveApi api, NodeInfo node, CancellationToken cancellationToken)
    {
        if (node.Kind == NodeKind.File)
        {
            return new DeleteNodeRequest(false, ExpectedVersion: node.Version?.Number ?? 0);
        }

        var below = new List<(NodeId Id, long Version)>();
        var pending = new Queue<NodeId>();
        pending.Enqueue(node.Id);
        while (pending.Count > 0)
        {
            var folder = pending.Dequeue();
            string? cursor = null;
            do
            {
                var page = await api.ListChildrenAsync(folder, cursor, null, cancellationToken).ConfigureAwait(false);
                foreach (var child in page.Items)
                {
                    below.Add((child.Id, child.Kind == NodeKind.File ? child.Version?.Number ?? 0 : 0));
                    if (child.Kind == NodeKind.Folder)
                    {
                        pending.Enqueue(child.Id);
                    }
                }

                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }

        return new DeleteNodeRequest(true, ExpectedDescendantCount: below.Count, ExpectedSubtreeDigest: SubtreeDigest.Compute(below));
    }

    internal static async Task<int> MakeDirectoryAsync(CliContext context, string targetText, CancellationToken cancellationToken)
    {
        var path = MountPath.Parse(targetText, requirePath: true);
        using var session = ApiSession.Open(context);
        var mount = await MountResolver.ResolveAsync(session.Api, path.Mount, cancellationToken).ConfigureAwait(false);
        var (parent, name) = await new PathResolver(session.Api).ResolveParentAsync(mount, path, cancellationToken).ConfigureAwait(false);

        var created = await session.Api.CreateNodeAsync(
            mount.Id,
            new CreateNodeRequest(NodeId.New(), parent.Id, name, NodeKind.Folder),
            cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Created folder {mount.Name}:/{string.Join('/', path.Segments)} ({created.Id}).");
        return ExitCodes.Success;
    }

    internal static async Task<int> MoveAsync(CliContext context, string sourceText, string destinationText, CancellationToken cancellationToken)
    {
        var source = MountPath.Parse(sourceText, requirePath: true);
        var destination = MountPath.Parse(destinationText, requirePath: true);

        using var session = ApiSession.Open(context);
        var sourceMount = await MountResolver.ResolveAsync(session.Api, source.Mount, cancellationToken).ConfigureAwait(false);
        var destinationMount = await MountResolver.ResolveAsync(session.Api, destination.Mount, cancellationToken).ConfigureAwait(false);
        if (sourceMount.Id != destinationMount.Id)
        {
            throw new UsageException("mv works within one mount. To move between mounts, copy the file and remove the original.");
        }

        var resolver = new PathResolver(session.Api);
        var node = await resolver.ResolveAsync(sourceMount, source, cancellationToken).ConfigureAwait(false);

        // Like mv(1): an existing folder receives the source under its own name; anything else is the new name.
        NodeId newParent;
        string newName;
        var existing = await resolver.TryResolveAsync(destinationMount, destination, cancellationToken).ConfigureAwait(false);
        if (existing is not null && existing.Id == node.Id)
        {
            context.Console.Out.WriteLine($"{source} is already there.");
            return ExitCodes.Success;
        }

        if (existing is { Kind: NodeKind.Folder })
        {
            newParent = existing.Id;
            newName = node.Name;
        }
        else if (existing is not null)
        {
            throw new CommandFailedException($"{destination} already exists.");
        }
        else
        {
            var (parent, name) = await resolver.ResolveParentAsync(destinationMount, destination, cancellationToken).ConfigureAwait(false);
            newParent = parent.Id;
            newName = name;
        }

        var request = new UpdateNodeRequest(
            string.Equals(newName, node.Name, StringComparison.Ordinal) ? null : newName,
            node.ParentId == newParent ? null : newParent);
        if (request.Name is null && request.ParentId is null)
        {
            context.Console.Out.WriteLine($"{source} is already there.");
            return ExitCodes.Success;
        }

        await session.Api.UpdateNodeAsync(node.Id, request, cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Moved {source} to {destination}.");
        return ExitCodes.Success;
    }

    internal static async Task<int> UnlockAsync(CliContext context, string targetText, CancellationToken cancellationToken)
    {
        var path = MountPath.Parse(targetText, requirePath: true);
        using var session = ApiSession.Open(context);
        var (_, node) = await ResolveAsync(session.Api, path, cancellationToken).ConfigureAwait(false);

        await session.Api.UnlockAsync(node.Id, cancellationToken).ConfigureAwait(false);
        context.Console.Out.WriteLine($"Unlocked {path}.");
        return ExitCodes.Success;
    }

    private static async Task<(MountInfo Mount, NodeInfo Node)> ResolveAsync(IDriveApi api, MountPath path, CancellationToken cancellationToken)
    {
        var mount = await MountResolver.ResolveAsync(api, path.Mount, cancellationToken).ConfigureAwait(false);
        var node = await new PathResolver(api).ResolveAsync(mount, path, cancellationToken).ConfigureAwait(false);
        return (mount, node);
    }
}
