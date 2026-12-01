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
