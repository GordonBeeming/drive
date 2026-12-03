using System.Security.Cryptography;
using System.Text.Json;

namespace Drive.Client.Storage;

/// <summary>
/// Tokens as one generic password item in the user's login Keychain: service <c>service</c>, account
/// <see cref="Account"/>. The secret goes straight to the Security framework, never through a command line.
/// </summary>
public sealed class KeychainTokenStore : ITokenStore
{
    /// <summary>The account name of the one item holding the token pair.</summary>
    public const string Account = "session";

    private readonly string _service;
    private readonly string _lockPath;

    /// <param name="service">The Keychain service name of the item.</param>
    /// <param name="lockPath">A file the CLI and the service both lock around a refresh. The Keychain has no lock of its own.</param>
    public KeychainTokenStore(string service, string lockPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(lockPath);
        _lockPath = lockPath;
        ArgumentException.ThrowIfNullOrEmpty(service);
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("The Keychain is only available on macOS.");
        }

        _service = service;
    }

    public ValueTask<IAsyncDisposable> LockRefreshAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        AtomicFile.LockAsync(_lockPath, timeout, cancellationToken);

    public StoredTokens? Load()
    {
        try
        {
            var bytes = MacOsKeychain.Read(_service, Account);
            if (bytes is null)
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize(bytes, ClientJsonContext.Default.StoredTokens);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (KeychainException ex)
        {
            throw new TokenStoreException(ex.Message, ex);
        }
        catch (JsonException ex)
        {
            throw new TokenStoreException("The Keychain item holding the tokens is not valid. Sign in again.", ex);
        }
    }

    public void Save(StoredTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(tokens, ClientJsonContext.Default.StoredTokens);
            try
            {
                MacOsKeychain.Write(_service, Account, bytes);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (KeychainException ex)
        {
            throw new TokenStoreException(ex.Message, ex);
        }
    }

    public void Clear()
    {
        try
        {
            MacOsKeychain.Delete(_service, Account);
        }
        catch (KeychainException ex)
        {
            throw new TokenStoreException(ex.Message, ex);
        }
    }
}
