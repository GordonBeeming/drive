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

    public KeychainTokenStore(string service)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("The Keychain is only available on macOS.");
        }

        _service = service;
    }

    public StoredTokens? Load()
    {
        try
        {
            var bytes = MacOsKeychain.Read(_service, Account);
            return bytes is null ? null : JsonSerializer.Deserialize(bytes, ClientJsonContext.Default.StoredTokens);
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
            MacOsKeychain.Write(_service, Account, JsonSerializer.SerializeToUtf8Bytes(tokens, ClientJsonContext.Default.StoredTokens));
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
