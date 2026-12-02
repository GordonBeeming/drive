namespace Drive.Sync.FileProvider.Host;

/// <summary>An item a batch operation could not process.</summary>
/// <param name="ItemId">The item identifier.</param>
/// <param name="Message">What went wrong.</param>
public sealed record HostItemFailure(string ItemId, string Message);

/// <summary>Thrown when the host app helper cannot be reached or refuses an operation.</summary>
public sealed class HostUnavailableException : Exception
{
    public HostUnavailableException(string message)
        : base(message)
    {
    }

    public HostUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// What only the macOS host app can do on the daemon's behalf: manage File Provider domains and ask the system to
/// download, evict or re-enumerate items. The production implementation talks to the helper process the daemon
/// supervises; tests substitute a fake.
/// </summary>
public interface IHostBridge : IAsyncDisposable
{
    /// <summary>Registers a domain and returns its user-visible folder (under ~/Library/CloudStorage).</summary>
    Task<string> AddDomainAsync(string domain, string displayName, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a domain and its on-disk folder, keeping what the user changed and the system had not uploaded: the folder
    /// holding it is returned, or null when there was nothing to keep. Removing a domain that is not there succeeds.
    /// </summary>
    Task<string?> RemoveDomainAsync(string domain, CancellationToken cancellationToken);

    /// <summary>The user-visible folder of a domain, or null when it is not registered.</summary>
    Task<string?> GetDomainPathAsync(string domain, CancellationToken cancellationToken);

    /// <summary>Asks the system to download items; returns the ones that failed. Completes when the downloads have.</summary>
    Task<IReadOnlyList<HostItemFailure>> RequestDownloadAsync(string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken);

    /// <summary>Asks the system to turn items back into placeholders; returns the ones that could not be.</summary>
    Task<IReadOnlyList<HostItemFailure>> EvictAsync(string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken);

    /// <summary>Tells the system to call the extension's change enumeration for the domain's working set.</summary>
    Task SignalWorkingSetAsync(string domain, CancellationToken cancellationToken);

    /// <summary>
    /// Tells the system that whatever stopped the extension from reaching the daemon is over, so it retries at once
    /// instead of waiting out its backoff.
    /// </summary>
    Task ResolveErrorsAsync(string domain, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the system to call modifyItem for items whose content changed on disk. Returns the items the system could not
    /// be asked about, which are asked again later.
    /// </summary>
    Task<IReadOnlyList<HostItemFailure>> RequestModificationAsync(string domain, IReadOnlyList<string> itemIds, CancellationToken cancellationToken);
}
