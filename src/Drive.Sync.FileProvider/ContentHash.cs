using System.Security.Cryptography;
using Drive.Sync.Platform;

namespace Drive.Sync.FileProvider;

/// <summary>SHA-256 of local content, as lower-case hex. It tells identical bytes apart from a touched file.</summary>
internal static class ContentHash
{
    /// <exception cref="LocalContentUnreadableException">The platform refused the read; nothing is known about the content.</exception>
    public static async Task<string> OfFileAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (LocalContentUnreadableException.IsRefusal(ex))
        {
            throw new LocalContentUnreadableException(path, ex);
        }
    }

    /// <summary>Copies <paramref name="source"/> to <paramref name="destination"/> and returns the hash of what was copied.</summary>
    public static async Task<(string Hash, long Length)> CopyAsync(Stream source, Stream destination, CancellationToken ct)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            total += read;
        }

        return (Convert.ToHexStringLower(hasher.GetHashAndReset()), total);
    }
}
