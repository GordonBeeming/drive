using Drive.Contracts;
using Drive.Sync.Rules;

namespace Drive.Sync.Control;

/// <summary>The operations a control request can ask for.</summary>
public static class ControlOps
{
    /// <summary>Daemon, mount and path status.</summary>
    public const string Status = "status";

    /// <summary>Pull a file or folder, and the project around it.</summary>
    public const string Pull = "pull";

    /// <summary>Evict clean local content back to placeholders.</summary>
    public const string Evict = "evict";

    /// <summary>Attach a mount at a local path.</summary>
    public const string Attach = "attach";

    /// <summary>Detach a mount.</summary>
    public const string Detach = "detach";

    /// <summary>Read a mount's rules.</summary>
    public const string ListRules = "rules.list";

    /// <summary>Change a mount's rules.</summary>
    public const string SetRules = "rules.set";

    /// <summary>Use a distinct operation so an older service rejects the entire update before writing.</summary>
    public const string SetCleanupRules = "rules.setWithCleanup";

    /// <summary>Append patterns without replacing the current lists.</summary>
    public const string AddRules = "rules.add";

    /// <summary>Drop a mount's local state and rebuild it from the server.</summary>
    public const string Reset = "reset";

    /// <summary>Re-queue the mount's failed transfers.</summary>
    public const string Retry = "retry";

    /// <summary>
    /// Apply the local deletions a mount is holding because they looked like a lost folder (see
    /// <see cref="MountStatus.State"/> "paused").
    /// </summary>
    public const string ConfirmDeletes = "deletes.confirm";
}

/// <summary>
/// One request to the daemon. <see cref="Path"/> is either an absolute local path (the mount is found by
/// its attach path) or relative to <see cref="Mount"/>, which is a mount id or name.
/// </summary>
/// <param name="Op">One of <see cref="ControlOps"/>.</param>
/// <param name="Mount">A mount id or name.</param>
/// <param name="Path">A path, absolute or relative to the mount.</param>
/// <param name="LocalPath">For attach: where to attach the mount.</param>
/// <param name="Wait">For pull: wait until the named file itself is local.</param>
/// <param name="Rules">For set-rules: the members to change.</param>
/// <param name="Force">For detach: detach even when files have edits that were never uploaded.</param>
/// <param name="Held">For confirm-deletes: the token of the held set being confirmed, as status showed it.</param>
public sealed record ControlRequest(
    string Op,
    string? Mount = null,
    string? Path = null,
    string? LocalPath = null,
    bool Wait = true,
    RuleSet? Rules = null,
    bool Force = false,
    string? Held = null);

/// <summary>The daemon's answer. <see cref="ErrorCode"/> is a <c>Drive.Contracts</c> error code or one of <see cref="ControlErrors"/>.</summary>
public sealed record ControlResponse(
    bool Ok,
    string? ErrorCode = null,
    string? Message = null,
    DaemonStatus? Status = null,
    RuleSet? Rules = null,
    PullResult? Pull = null,
    EvictResult? Evict = null,
    AttachResult? Attach = null,
    Platform.DetachResult? Detach = null);

/// <summary>Error codes the daemon adds to the API's.</summary>
public static class ControlErrors
{
    /// <summary>No attached mount matches the request.</summary>
    public const string NotAttached = "not_attached";

    /// <summary>The path is not in the mount.</summary>
    public const string PathNotFound = "path_not_found";

    /// <summary>The request cannot be honoured because a file has changes not yet uploaded.</summary>
    public const string Dirty = "dirty";

    /// <summary>The request is malformed.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>Another device is uploading the file.</summary>
    public const string PendingUpload = "pending_upload";

    /// <summary>A file asked for with wait could not be made local this time (a race lost to another device or write).</summary>
    public const string NotLocal = "not_local";

    /// <summary>No daemon answered on the control socket.</summary>
    public const string Unreachable = "daemon_unreachable";

    /// <summary>The control socket path cannot be made to fit, or its folder is not private.</summary>
    public const string SocketPathInvalid = "socket_path_invalid";

    /// <summary>The daemon failed in a way it cannot describe further.</summary>
    public const string Internal = "internal_error";
}

/// <summary>The status of the daemon.</summary>
public sealed record DaemonStatus(
    string DeviceName,
    DeviceId? DeviceId,
    IReadOnlyList<MountStatus> Mounts,
    PathStatus? Path);

/// <summary>The status of one attached mount.</summary>
/// <param name="MountId">The mount.</param>
/// <param name="Name">The mount's name.</param>
/// <param name="LocalPath">Where it is attached.</param>
/// <param name="State">starting, ready, paused (local deletions held for confirmation; <see cref="Error"/> says why), stopping or error.</param>
/// <param name="Error">Why the mount is in the error state.</param>
/// <param name="Cursor">The change feed position.</param>
/// <param name="FileStates">File counts by state: placeholder, hydrating, hot, dirty, uploading, conflict.</param>
/// <param name="QueueDepth">Transfers waiting or running.</param>
/// <param name="Failed">Transfers that gave up, with the reason.</param>
public sealed record MountStatus(
    MountId MountId,
    string Name,
    string LocalPath,
    string State,
    string? Error,
    long Cursor,
    long QueueDepth,
    IReadOnlyDictionary<string, long> FileStates,
    IReadOnlyList<FailedItem> Failed)
{
    /// <summary>Logical bytes held locally, including pending edits. Null until their sizes are known.</summary>
    public long? LocalBytes { get; init; }

    /// <summary>Logical bytes without complete local content. Older daemons omit both byte fields.</summary>
    public long? CloudOnlyBytes { get; init; }

    /// <summary>Progress while the startup scan is looking for changes made while the daemon was stopped.</summary>
    public LocalScanProgress? StartupScan { get; init; }
}

/// <summary>The number of files checked so far, and the inventory size before the scan found additions or deletions.</summary>
public sealed record LocalScanProgress(long FilesChecked, long FilesKnownAtStart)
{
    /// <summary>Whether the attempt is scanning, waiting to retry, or failed.</summary>
    public string State { get; init; } = "scanning";

    /// <summary>Why the previous attempt could not finish.</summary>
    public string? Error { get; init; }
}

/// <summary>A transfer that gave up.</summary>
public sealed record FailedItem(string Path, string Kind, string Reason, int Attempts);

/// <summary>The status of one path.</summary>
public sealed record PathStatus(
    string Mount,
    string Path,
    string Kind,
    string State,
    long Version,
    long Size,
    int QueuedTransfers,
    string? Failure);

/// <summary>What a pull did.</summary>
/// <param name="Path">The path that was pulled.</param>
/// <param name="Hydrated">Whether the named file is now local.</param>
/// <param name="Queued">Files queued for download, the rest of the project.</param>
/// <param name="AlreadyLocal">Files in the pulled scope that were already local.</param>
public sealed record PullResult(string Path, bool Hydrated, int Queued, int AlreadyLocal);

/// <summary>What an evict did.</summary>
/// <param name="Evicted">Files returned to placeholders.</param>
/// <param name="SkippedDirty">Files kept because they have changes not yet uploaded.</param>
public sealed record EvictResult(int Evicted, int SkippedDirty);

/// <summary>What an attach did.</summary>
public sealed record AttachResult(MountId MountId, string Name, string LocalPath);

/// <summary>A control request failed; <see cref="Code"/> says why.</summary>
public class ControlException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ControlException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    /// <summary>The error code, see <see cref="ControlErrors"/> and <c>ErrorCodes</c>.</summary>
    public string Code { get; }
}

/// <summary>The control socket path cannot be used; the message says why and what to change.</summary>
public sealed class ControlSocketPathException : ControlException
{
    /// <summary>Creates the exception.</summary>
    public ControlSocketPathException(string message, Exception? inner = null)
        : base(ControlErrors.SocketPathInvalid, message, inner)
    {
    }
}
