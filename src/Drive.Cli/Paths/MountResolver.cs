using Drive.Contracts;
using Drive.Contracts.Client;
using Drive.Contracts.Mounts;

namespace Drive.Cli.Paths;

/// <summary>Finds the mount a user means by its name or its id.</summary>
internal static class MountResolver
{
    public static async Task<MountInfo> ResolveAsync(IDriveApi api, string reference, CancellationToken cancellationToken)
    {
        var mounts = (await api.ListMountsAsync(cancellationToken).ConfigureAwait(false)).Items;

        if (MountId.TryParse(reference, null, out var id))
        {
            var byId = mounts.FirstOrDefault(m => m.Id == id);
            if (byId is not null)
            {
                return byId;
            }
        }

        // An exact name beats a case-insensitive one, so two mounts differing only in case stay reachable.
        var matches = mounts.Where(m => string.Equals(m.Name, reference, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0)
        {
            matches = mounts.Where(m => string.Equals(m.Name, reference, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new CommandFailedException($"No mount named '{reference}'. Run 'drive mount list' to see yours."),
            _ => throw new CommandFailedException(
                $"{matches.Count} mounts are named '{reference}'. Use an id instead: {string.Join(", ", matches.Select(m => m.Id))}."),
        };
    }
}
