namespace Drive.Contracts.Errors;

/// <summary>
/// Stable machine-readable error codes carried in the <c>code</c> member of every problem details
/// response. Clients branch on the code, never on the title or detail text. Codes are never reused
/// and never change meaning; new ones are added.
/// </summary>
public static class ErrorCodes
{
    /// <summary>400. The request is malformed or fails validation.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>400. A size, count or length limit from <see cref="DriveLimits"/> was exceeded.</summary>
    public const string LimitExceeded = "limit_exceeded";

    /// <summary>400. An uploaded chunk does not hash to the value it was declared with.</summary>
    public const string ChunkHashMismatch = "chunk_hash_mismatch";

    /// <summary>401. No token, an expired token, or a revoked refresh token.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>401. Email or password is wrong.</summary>
    public const string InvalidCredentials = "invalid_credentials";

    /// <summary>403. The caller is signed in but the route needs the admin role.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>
    /// 404. The id does not exist or the caller cannot see it. The two are indistinguishable on purpose,
    /// so ids in other users' mounts cannot be probed.
    /// </summary>
    public const string NotFound = "not_found";

    /// <summary>403. The caller is a member of the mount, so it already knows the mount exists, but its role does not allow this action.</summary>
    public const string InsufficientRole = "insufficient_role";

    /// <summary>
    /// 409. Another device has declared an upload intent for the node and has not committed it.
    /// Leave the placeholder cold and retry later.
    /// </summary>
    public const string PendingUpload = "pending_upload";

    /// <summary>409. The caller's device does not hold the lease for this operation.</summary>
    public const string LeaseNotHeld = "lease_not_held";

    /// <summary>
    /// 409. A renewal found the lease held by another device. The item carries the current holder and generation.
    /// Nothing was changed.
    /// </summary>
    public const string LeaseTaken = "lease_taken";

    /// <summary>
    /// 409. A renewal found the lease lapsed and not held by anyone. The device must request it again, and learns
    /// from the version it gets back whether the file moved on while it was lapsed.
    /// </summary>
    public const string LeaseLapsed = "lease_lapsed";

    /// <summary>
    /// 409. A renewal presented a generation that is not the lease's current one although this device still holds
    /// it, so another grant to this device superseded the one the caller is acting on. Nothing was changed.
    /// </summary>
    public const string LeaseStale = "lease_stale";

    /// <summary>409. A non-recursive delete of a folder that still has live children.</summary>
    public const string NotEmpty = "not_empty";

    /// <summary>
    /// 409. A recursive delete named a folder whose live contents are not the ones the caller saw (a node was added,
    /// removed or changed version beneath it). Nothing was deleted; look again and decide again.
    /// </summary>
    public const string SubtreeChanged = "subtree_changed";

    /// <summary>409. The base version of an intent or commit is no longer the node's current version.</summary>
    public const string VersionConflict = "version_conflict";

    /// <summary>409. A node with the same id already exists with different values.</summary>
    public const string AlreadyExists = "already_exists";

    /// <summary>409. A sibling with the same name exists in the target folder.</summary>
    public const string NameConflict = "name_conflict";

    /// <summary>409. A commit named chunks the server does not have; <c>missingChunks</c> lists them.</summary>
    public const string ChunksMissing = "chunks_missing";

    /// <summary>410. The upload session was committed, aborted or expired and can no longer take chunks.</summary>
    public const string UploadExpired = "upload_expired";

    /// <summary>
    /// 410. The change feed cursor is older than the pruned range. Re-list the tree and restart the
    /// feed from the mount's <c>headSeq</c>.
    /// </summary>
    public const string CursorTooOld = "cursor_too_old";

    /// <summary>426. The client version header is below the API's minimum; <c>minimumClientVersion</c> says which.</summary>
    public const string ClientTooOld = "client_too_old";

    /// <summary>429. Too many requests for this user and device; honour <c>retryAfterSeconds</c>.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>500. Something went wrong inside the API. The detail never says what.</summary>
    public const string InternalError = "internal_error";

    /// <summary>
    /// 503. Two requests touched the same record at once and this one lost. Nothing was applied; retry it. This is
    /// not <c>version_conflict</c>, which means the file really changed since its base version.
    /// </summary>
    public const string ConcurrentUpdate = "concurrent_update";

    /// <summary>503. Blob storage or the database is unavailable; retry with backoff.</summary>
    public const string StorageUnavailable = "storage_unavailable";
}

/// <summary>The HTTP status each error code is sent with, and a short title.</summary>
public static class ErrorCatalog
{
    private static readonly Dictionary<string, (int Status, string Title)> Entries = new(StringComparer.Ordinal)
    {
        [ErrorCodes.InvalidRequest] = (400, "The request is invalid."),
        [ErrorCodes.LimitExceeded] = (400, "A limit was exceeded."),
        [ErrorCodes.ChunkHashMismatch] = (400, "A chunk does not match its hash."),
        [ErrorCodes.Unauthorized] = (401, "Authentication is required."),
        [ErrorCodes.InvalidCredentials] = (401, "The credentials are not valid."),
        [ErrorCodes.Forbidden] = (403, "This action is not allowed."),
        [ErrorCodes.NotFound] = (404, "The resource was not found."),
        [ErrorCodes.InsufficientRole] = (403, "Your role in this mount does not allow this."),
        [ErrorCodes.PendingUpload] = (409, "Another device has an upload pending for this file."),
        [ErrorCodes.LeaseNotHeld] = (409, "This device does not hold the lease."),
        [ErrorCodes.LeaseTaken] = (409, "Another device holds the lease."),
        [ErrorCodes.LeaseLapsed] = (409, "The lease lapsed and nobody holds it."),
        [ErrorCodes.LeaseStale] = (409, "The lease was granted again since the generation presented."),
        [ErrorCodes.NotEmpty] = (409, "The folder is not empty."),
        [ErrorCodes.SubtreeChanged] = (409, "The folder's contents changed since they were last seen."),
        [ErrorCodes.VersionConflict] = (409, "The file changed since its base version."),
        [ErrorCodes.AlreadyExists] = (409, "The node already exists with different values."),
        [ErrorCodes.NameConflict] = (409, "A node with this name already exists in the folder."),
        [ErrorCodes.ChunksMissing] = (409, "Chunks are missing from the upload."),
        [ErrorCodes.UploadExpired] = (410, "The upload session is no longer open."),
        [ErrorCodes.CursorTooOld] = (410, "The change feed cursor is too old."),
        [ErrorCodes.ClientTooOld] = (426, "This client version is no longer supported."),
        [ErrorCodes.RateLimited] = (429, "Too many requests."),
        [ErrorCodes.InternalError] = (500, "An internal error occurred."),
        [ErrorCodes.ConcurrentUpdate] = (503, "The record was changed by another request. Retry."),
        [ErrorCodes.StorageUnavailable] = (503, "A backing service is unavailable."),
    };

    /// <summary>Every defined code.</summary>
    public static IReadOnlyCollection<string> Codes => Entries.Keys;

    /// <summary>Looks up the status and title for a code.</summary>
    public static bool TryGet(string code, out int status, out string title)
    {
        if (Entries.TryGetValue(code, out var entry))
        {
            status = entry.Status;
            title = entry.Title;
            return true;
        }

        status = 0;
        title = string.Empty;
        return false;
    }

    /// <summary>The problem <c>type</c> URI for a code. It identifies the code and is not meant to be dereferenced.</summary>
    public static string TypeUri(string code) => $"urn:drive:error:{code}";
}
