namespace Drive.Client.Storage;

/// <summary>
/// Where the signed-in device keeps its tokens. Calls are synchronous because every implementation is a
/// small local read or write, and the API client calls them from inside its refresh lock.
/// </summary>
public interface ITokenStore
{
    /// <summary>The stored tokens, or null when nobody is signed in.</summary>
    /// <exception cref="TokenStoreException">The store exists but cannot be read safely.</exception>
    StoredTokens? Load();

    /// <summary>Replaces any stored tokens.</summary>
    void Save(StoredTokens tokens);

    /// <summary>Removes the stored tokens. Succeeds when there are none.</summary>
    void Clear();

    /// <summary>
    /// Takes the lock that serialises token refreshes across every process sharing this store. Refresh tokens
    /// rotate and a spent one revokes the whole session, so two processes (the CLI and the service) must
    /// never refresh at once; whoever holds the lock reads the store again, and refreshes only if nobody else
    /// has. Stores that only one process can use need no lock, which is the default.
    /// </summary>
    /// <exception cref="TimeoutException">Another process held the lock for the whole <paramref name="timeout"/>.</exception>
    ValueTask<IAsyncDisposable> LockRefreshAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IAsyncDisposable>(NoRefreshLock.Instance);
}

/// <summary>A token store is present but unreadable, or the platform refused to write to it.</summary>
public sealed class TokenStoreException : Exception
{
    public TokenStoreException(string message)
        : base(message)
    {
    }

    public TokenStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The lock for a store that has nothing to share.</summary>
internal sealed class NoRefreshLock : IAsyncDisposable
{
    public static NoRefreshLock Instance { get; } = new();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
