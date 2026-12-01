using System.Text.Json;
using Drive.Api.Storage;
using Drive.Contracts;
using Drive.Contracts.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Drive.Api.Infrastructure;

/// <summary>Turns every failure into an RFC 9457 problem. What the caller sees is fixed text; the cause goes to the log.</summary>
public sealed class ProblemMiddleware(RequestDelegate next, ILogger<ProblemMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller went away; there is nobody to answer.
        }
        catch (Exception ex)
        {
            await Problems.WriteAsync(context, Map(context, ex)).ConfigureAwait(false);
        }
    }

    private ApiProblem Map(HttpContext context, Exception ex)
    {
        switch (ex)
        {
            case ApiException api:
                return Problems.From(context, api);

            case ChunkPackException pack:
                return Problems.Build(context, pack.ErrorCode, pack.Message);

            case BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }:
                return Problems.Build(context, ErrorCodes.LimitExceeded, "The request body is larger than the request limit.") with
                {
                    Limit = DriveLimits.RequestMaxBytes,
                };

            case BadHttpRequestException or JsonException:
                return Problems.Build(context, ErrorCodes.InvalidRequest, "The request could not be read.");

            case ChunkStoreUnavailableException:
                logger.LogError(ex, "Blob storage unavailable");
                return Problems.Build(context, ErrorCodes.StorageUnavailable, "A backing service is unavailable. Retry shortly.") with
                {
                    RetryAfterSeconds = 5,
                };

            case ChunkBlobMissingException missing:
                logger.LogError("Chunk blob missing for mount {MountId} hash {Hash}", missing.MountId, missing.Hash);
                return Problems.Build(context, ErrorCodes.InternalError, null);

            case DbUpdateConcurrencyException:
                // A race with another request (a sweep, a second device), not a stale base version: that is checked
                // explicitly, with its own code. The caller can simply try again.
                logger.LogWarning(ex, "Concurrent update rejected");
                return Problems.Build(context, ErrorCodes.ConcurrentUpdate, "Another request changed the same record. Retry.") with
                {
                    RetryAfterSeconds = 1,
                };

            case SqlException or RetryLimitExceededException or TimeoutException:
                logger.LogError(ex, "Database unavailable");
                return Problems.Build(context, ErrorCodes.StorageUnavailable, "A backing service is unavailable. Retry shortly.") with
                {
                    RetryAfterSeconds = 5,
                };

            default:
                logger.LogError(ex, "Unhandled exception");
                return Problems.Build(context, ErrorCodes.InternalError, null);
        }
    }
}
