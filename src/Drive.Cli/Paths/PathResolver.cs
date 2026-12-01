using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Mounts;
using Drive.Contracts.Nodes;

namespace Drive.Cli.Paths;

/// <summary>
/// Turns <c>&lt;mount&gt;:/a/b/c</c> into a node by listing each folder on the way down. The API is
/// addressed by node id only, so this is the one place paths exist.
/// </summary>
internal sealed class PathResolver(IDriveApi api)
{
    /// <summary>The node at the path. Throws <see cref="CommandFailedException"/> when any part is missing.</summary>
    public async Task<NodeInfo> ResolveAsync(MountInfo mount, MountPath path, CancellationToken cancellationToken)
    {
        return await TryResolveAsync(mount, path, cancellationToken).ConfigureAwait(false)
            ?? throw new CommandFailedException($"{path} was not found.");
    }

    /// <summary>
    /// The node at the path, or null when only the last name is missing. A missing or non-folder
    /// ancestor still throws, because there is nothing there that could be created into.
    /// </summary>
    public async Task<NodeInfo?> TryResolveAsync(MountInfo mount, MountPath path, CancellationToken cancellationToken)
    {
        if (path.IsRoot)
        {
            return await api.GetNodeAsync(mount.RootNodeId, cancellationToken).ConfigureAwait(false);
        }

        var parent = await ResolveFolderAsync(mount, path.Parent(), cancellationToken).ConfigureAwait(false);
        return await FindChildAsync(parent.Id, path.Segments[^1], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The folder that would hold the path's last name, and that name. Not valid for a root path.</summary>
    public async Task<(NodeInfo Parent, string Name)> ResolveParentAsync(
        MountInfo mount,
        MountPath path,
        CancellationToken cancellationToken)
    {
        if (path.IsRoot)
        {
            throw new CommandFailedException($"{path} is the mount's root and has no parent.");
        }

        var parent = await ResolveFolderAsync(mount, path.Parent(), cancellationToken).ConfigureAwait(false);
        return (parent, path.Segments[^1]);
    }

    private async Task<NodeInfo> ResolveFolderAsync(MountInfo mount, MountPath path, CancellationToken cancellationToken)
    {
        var current = await api.GetNodeAsync(mount.RootNodeId, cancellationToken).ConfigureAwait(false);
        var walked = new List<string>();
        foreach (var name in path.Segments)
        {
            walked.Add(name);
            var next = await FindChildAsync(current.Id, name, cancellationToken).ConfigureAwait(false);
            if (next is null)
            {
                throw new CommandFailedException($"{path with { Segments = walked }} was not found.");
            }

            current = next;
            if (current.Kind != NodeKind.Folder)
            {
                throw new CommandFailedException($"{path with { Segments = walked }} is a file, not a folder.");
            }
        }

        return current;
    }

    private async Task<NodeInfo?> FindChildAsync(NodeId folder, string name, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            var page = await api.ListChildrenAsync(folder, cursor, DriveLimits.PageSize, cancellationToken).ConfigureAwait(false);
            foreach (var item in page.Items)
            {
                if (string.Equals(item.Name, name, StringComparison.Ordinal))
                {
                    return item;
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return null;
    }
}
