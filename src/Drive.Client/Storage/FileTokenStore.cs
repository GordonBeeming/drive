using System.Security.Cryptography;
using System.Text.Json;

namespace Drive.Client.Storage;

/// <summary>
/// Tokens in a JSON file only the owner can read. It backs Linux and headless machines, which have no
/// Keychain, and the development devices Aspire starts, which must not touch the real one.
/// </summary>
public sealed class FileTokenStore(string path) : ITokenStore
{
    private readonly Lock _gate = new();

    public string FilePath { get; } = path;

    public StoredTokens? Load()
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            // A file someone else can read has to be treated as already leaked, so refuse to use it.
            if (AtomicFile.IsAccessibleToOthers(FilePath))
            {
                throw new TokenStoreException(
                    $"The token file '{FilePath}' is readable by other users. Run 'chmod 600' on it or sign in again.");
            }

            byte[]? bytes = null;
            try
            {
                bytes = File.ReadAllBytes(FilePath);
                return JsonSerializer.Deserialize(bytes, ClientJsonContext.Default.StoredTokens)
                    ?? throw new TokenStoreException($"The token file '{FilePath}' is empty. Sign in again.");
            }
            catch (JsonException ex)
            {
                throw new TokenStoreException($"The token file '{FilePath}' is not valid. Sign in again.", ex);
            }
            catch (IOException ex)
            {
                throw new TokenStoreException($"The token file '{FilePath}' cannot be read.", ex);
            }
            finally
            {
                if (bytes is not null)
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }
        }
    }

    public void Save(StoredTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        lock (_gate)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(tokens, ClientJsonContext.Default.StoredTokens);
            try
            {
                AtomicFile.WritePrivate(FilePath, bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TokenStoreException($"The token file '{FilePath}' cannot be written.", ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    public ValueTask<IAsyncDisposable> LockRefreshAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        AtomicFile.LockAsync(FilePath + ".lock", timeout, cancellationToken);

    public void Clear()
    {
        lock (_gate)
        {
            try
            {
                File.Delete(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TokenStoreException($"The token file '{FilePath}' cannot be removed.", ex);
            }
        }
    }
}
