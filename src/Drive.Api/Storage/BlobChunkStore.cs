using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Drive.Api.Infrastructure;
using Drive.Contracts;
using Microsoft.Extensions.Options;

namespace Drive.Api.Storage;

/// <summary>
/// Chunk storage on Azure Blob Storage. The SDK retries transient failures within the timeouts set
/// here; a failure that outlasts them surfaces as <see cref="ChunkStoreUnavailableException"/>, which the
/// API answers with 503.
/// </summary>
public sealed class BlobChunkStore : IChunkStore
{
    private readonly BlobContainerClient _container;
    private readonly SemaphoreSlim _ensureLock = new(1, 1);
    private bool _containerReady;

    public BlobChunkStore(BlobContainerClient container) => _container = container;

    /// <summary>
    /// Builds the client from the <c>blobs</c> connection string. Locally that is the Azurite connection
    /// string Aspire provides; in Azure it is the account's blob endpoint, reached with the app's managed identity.
    /// </summary>
    public static BlobContainerClient CreateContainer(string connection, StorageOptions options)
    {
        var clientOptions = new BlobClientOptions();
        clientOptions.Retry.MaxRetries = options.MaxRetries;
        clientOptions.Retry.Mode = RetryMode.Exponential;
        clientOptions.Retry.Delay = TimeSpan.FromMilliseconds(500);
        clientOptions.Retry.MaxDelay = TimeSpan.FromSeconds(5);
        clientOptions.Retry.NetworkTimeout = TimeSpan.FromSeconds(options.NetworkTimeoutSeconds);

        var service = Uri.TryCreate(connection, UriKind.Absolute, out var endpoint)
            && endpoint.Scheme is "https" or "http"
            && !connection.Contains("AccountName=", StringComparison.OrdinalIgnoreCase)
            ? new BlobServiceClient(endpoint, new DefaultAzureCredential(), clientOptions)
            : new BlobServiceClient(connection, clientOptions);

        return service.GetBlobContainerClient(options.Container);
    }

    /// <summary>Creates the container on first write, so a fresh storage account needs no setup step.</summary>
    private async Task EnsureContainerAsync(CancellationToken cancellationToken)
    {
        if (_containerReady)
        {
            return;
        }

        await _ensureLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_containerReady)
            {
                await _container.CreateIfNotExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                _containerReady = true;
            }
        }
        finally
        {
            _ensureLock.Release();
        }
    }

    public async Task PutAsync(Guid mountId, ContentHash hash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureContainerAsync(cancellationToken).ConfigureAwait(false);
            await _container.GetBlobClient(BlobName(mountId, hash))
                .UploadAsync(BinaryData.FromBytes(content), overwrite: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnavailable(ex, cancellationToken))
        {
            throw new ChunkStoreUnavailableException(ex);
        }
    }

    public async Task<ChunkDownload> OpenAsync(Guid mountId, ContentHash hash, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _container.GetBlobClient(BlobName(mountId, hash))
                .DownloadStreamingAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return new ChunkDownload(response.Value.Content, response.Value.Details.ContentLength);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new ChunkBlobMissingException(mountId, hash);
        }
        catch (Exception ex) when (IsUnavailable(ex, cancellationToken))
        {
            throw new ChunkStoreUnavailableException(ex);
        }
    }

    public async Task<bool> DeleteIfOlderThanAsync(
        Guid mountId,
        ContentHash hash,
        DateTimeOffset unmodifiedSince,
        CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await _container.GetBlobClient(BlobName(mountId, hash))
                .DeleteIfExistsAsync(
                    DeleteSnapshotsOption.IncludeSnapshots,
                    new BlobRequestConditions { IfUnmodifiedSince = unmodifiedSince },
                    cancellationToken)
                .ConfigureAwait(false);
            return deleted.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            return false;
        }
        catch (Exception ex) when (IsUnavailable(ex, cancellationToken))
        {
            throw new ChunkStoreUnavailableException(ex);
        }
    }

    public async IAsyncEnumerable<StoredChunkBlob> ListOlderThanAsync(
        DateTimeOffset cutoff,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var pages = _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, "chunks/", cancellationToken).AsPages().GetAsyncEnumerator(cancellationToken);
        try
        {
            while (await NextPageAsync(pages, cancellationToken).ConfigureAwait(false) is { } page)
            {
                foreach (var blob in page.Values)
                {
                    if (blob.Properties.LastModified is { } modified && modified < cutoff && ParseName(blob.Name) is { } found)
                    {
                        yield return found;
                    }
                }
            }
        }
        finally
        {
            await pages.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The next page of the listing, or null at the end (or when the container does not exist, so nothing was ever stored).</summary>
    private static async Task<Page<BlobItem>?> NextPageAsync(IAsyncEnumerator<Page<BlobItem>> pages, CancellationToken cancellationToken)
    {
        try
        {
            return await pages.MoveNextAsync().ConfigureAwait(false) ? pages.Current : null;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (Exception ex) when (IsUnavailable(ex, cancellationToken))
        {
            throw new ChunkStoreUnavailableException(ex);
        }
    }

    /// <summary>Reads <c>chunks/{mountId}/{sha256}</c>; anything else under the prefix is not ours and is left alone.</summary>
    private static StoredChunkBlob? ParseName(string name)
    {
        var parts = name.Split('/');
        return parts.Length == 3 && parts[0] == "chunks" && Guid.TryParseExact(parts[1], "D", out var mount) && ContentHash.TryFromHex(parts[2], out var hash)
            ? new StoredChunkBlob(mount, hash)
            : null;
    }

    private static string BlobName(Guid mountId, ContentHash hash) =>
        $"chunks/{mountId:D}/{hash.Hex}";

    private static bool IsUnavailable(Exception ex, CancellationToken cancellationToken) =>
        ex switch
        {
            OperationCanceledException => !cancellationToken.IsCancellationRequested,
            RequestFailedException or HttpRequestException or TimeoutException or AuthenticationFailedException
                or AggregateException => true,
            _ => false,
        };
}

public static class StorageSetup
{
    public static IServiceCollection AddBlobChunkStore(this IServiceCollection services)
    {
        services.AddSingleton<IChunkStore>(provider =>
        {
            var connection = provider.GetRequiredService<IConfiguration>().GetConnectionString("blobs")
                ?? throw new InvalidOperationException("The blobs connection string is not configured.");
            var storage = provider.GetRequiredService<IOptions<DriveOptions>>().Value.Storage;
            return new BlobChunkStore(BlobChunkStore.CreateContainer(connection, storage));
        });
        return services;
    }
}
