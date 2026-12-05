namespace Drive.Client.Storage;

/// <summary>
/// Holds tokens for the life of the process. Login uses it to finish device registration before the
/// final, device-bound tokens are written to the real store, so a failed registration leaves nothing behind.
/// </summary>
public sealed class InMemoryTokenStore : ITokenStore
{
    private readonly Lock _gate = new();
    private StoredTokens? _tokens;

    public InMemoryTokenStore(StoredTokens? initial = null) => _tokens = initial;

    public StoredTokens? Load()
    {
        lock (_gate)
        {
            return _tokens;
        }
    }

    public void Save(StoredTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        lock (_gate)
        {
            _tokens = tokens;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _tokens = null;
        }
    }
}
