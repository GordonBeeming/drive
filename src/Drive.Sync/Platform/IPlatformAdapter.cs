using System.Text;
using Drive.Contracts;
using Drive.Contracts.Nodes;

namespace Drive.Sync.Platform;

/// <summary>
/// What an adapter needs to build itself for one attached mount.
/// </summary>
/// <param name="MountId">The mount.</param>
/// <param name="MountName">The mount's name.</param>
/// <param name="LocalPath">Where the user sees the mount: a plain folder for the folder adapter, the domain
/// path for a File Provider adapter. Adapters may ignore it when the platform decides the location.</param>
/// <param name="StateDirectory">A directory the adapter owns for its own bookkeeping.</param>
public sealed record PlatformAdapterContext(MountId MountId, string MountName, string LocalPath, string StateDirectory);

/// <summary>Creates the adapter for a mount. One implementation per platform.</summary>
public interface IPlatformAdapterFactory
{
    /// <summary>Builds an adapter. It does nothing until <see cref="IPlatformAdapter.StartAsync"/>.</summary>
    IPlatformAdapter Create(PlatformAdapterContext context);
}

/// <summary>What a placeholder shows the user without holding any content.</summary>
/// <param name="Path">Mount-relative, '/' separated, no leading slash. The last segment is the name.</param>
/// <param name="Kind">File or folder. A folder is a real directory, never a placeholder.</param>
/// <param name="Size">The size of the content a hydrated file would have, in bytes.</param>
/// <param name="Version">The version number of that content, 0 for a file with none.</param>
/// <param name="NodeId">The engine's id for the node, when it has one. Adapters whose platform needs stable item
/// identifiers use it as theirs.</param>
public sealed record PlaceholderSpec(string Path, NodeKind Kind, long Size, long Version, NodeId? NodeId = null);

/// <summary>One child found by <see cref="IPlatformAdapter.EnumerateAsync"/>.</summary>
/// <param name="Path">Mount-relative path of the entry.</param>
/// <param name="Kind">File or folder.</param>
/// <param name="IsMaterialized">False for a placeholder, true for a file whose content is on disk and for folders.</param>
public sealed record LocalEntry(string Path, NodeKind Kind, bool IsMaterialized);

/// <summary>What an adapter knows about one path right now.</summary>
/// <param name="Exists">Whether anything is at the path, placeholder or not.</param>
/// <param name="Kind">File or folder.</param>
/// <param name="IsMaterialized">False for a placeholder. Always true for a folder.</param>
/// <param name="IsDirty">True for a materialised file whose content differs from what was last hydrated or
/// marked clean. A placeholder is never dirty.</param>
/// <param name="Size">The content length for a materialised file, or the placeholder's logical size.</param>
/// <param name="ModifiedAt">Last modification time, UTC.</param>
/// <param name="MovedFrom">Set when this path holds a file the adapter recognises, by its own mark and not by timing, as
/// the one that was at this earlier path: the file was moved or renamed here. The adapter has already carried its
/// bookkeeping over, so the engine's job is to rename the node, never to treat this as a new file.</param>
/// <param name="MovedTo">Set on a missing path when the file that was there has been found at this other path.</param>
/// <param name="Generation">An opaque token naming exactly which content is at the path now: equal tokens mean the same
/// bytes. Null when the adapter cannot say. The engine hands it back to <see cref="IPlatformAdapter.MarkCleanAsync(string, ContentHash, string?, CancellationToken)"/>.</param>
/// <param name="AccessedAt">When the platform last recorded the file's content being used, UTC. Null when the adapter cannot
/// say for this file. Only read from an adapter that declares <see cref="IPlatformAdapter.ReportsAccess"/>: the cold sweep
/// asks for it immediately before evicting and evicts only a file whose time is known and older than the cutoff, so a file
/// in use is never taken for a cold one by the engine's own timestamp.</param>
/// <param name="Unavailable">Set on a path that was not seen because something on the way cannot be read right now
/// (permissions, an I/O error, a volume going away). Such a path is unknown, never absent: nothing is deleted for it.</param>
public sealed record LocalState(
    bool Exists,
    NodeKind Kind,
    bool IsMaterialized,
    bool IsDirty,
    long Size,
    DateTimeOffset ModifiedAt,
    string? MovedFrom = null,
    string? MovedTo = null,
    string? Generation = null,
    bool Unavailable = false,
    DateTimeOffset? AccessedAt = null)
{
    /// <summary>The state of a path with nothing at it.</summary>
    public static LocalState Missing { get; } = new(false, NodeKind.File, false, false, 0, default);

    /// <summary>The engine node this adapter associates with the item, even after a local move.</summary>
    public NodeId? NodeId { get; init; }
}

/// <summary>Whether an adapter's view of the mount can be trusted to say what exists locally.</summary>
public enum LocalRootStatus
{
    /// <summary>The mount's local root is there, carries this mount's identity, and the adapter's records belong to it.</summary>
    Ready = 0,

    /// <summary>
    /// The root is this mount's, but the adapter's own records were lost or rebuilt (its state directory was cleared, a
    /// catalog was recreated empty), so what it reports as missing or as a plain file may only be forgotten. The engine
    /// re-reads the server and puts missing paths back as placeholders instead of deleting them, then calls
    /// <see cref="IPlatformAdapter.EstablishRootAsync"/>.
    /// </summary>
    Reset = 1,

    /// <summary>The root cannot be reached: an unmounted volume, a folder that was moved or deleted, no permission.</summary>
    Missing = 2,

    /// <summary>Something is at the root but it does not carry this mount's identity (replaced, or restored from elsewhere).</summary>
    Unmarked = 3,

    /// <summary>The root carries another mount's identity.</summary>
    Foreign = 4,
}

/// <summary>The result of <see cref="IPlatformAdapter.CheckRootAsync"/>.</summary>
/// <param name="Status">What the adapter found.</param>
/// <param name="Detail">A sentence for the user when the status is not <see cref="LocalRootStatus.Ready"/>.</param>
public sealed record LocalRootState(LocalRootStatus Status, string? Detail = null)
{
    /// <summary>A root that can be trusted.</summary>
    public static LocalRootState ReadyState { get; } = new(LocalRootStatus.Ready);
}

/// <summary>What happened locally.</summary>
public enum LocalEventKind
{
    /// <summary>A file or folder appeared.</summary>
    Created = 0,

    /// <summary>A materialised file's content changed.</summary>
    Modified = 1,

    /// <summary>A file or folder went away.</summary>
    Deleted = 2,

    /// <summary>A file or folder moved. <see cref="LocalEvent.OldPath"/> is where it was.</summary>
    Renamed = 3,

    /// <summary>
    /// Something opened a placeholder and needs its content. <see cref="ILocalEventSink.ReportAsync"/> completes
    /// when the file is hydrated and throws <see cref="PendingUploadException"/> when another device is
    /// uploading it, which the adapter surfaces to whatever tried to open the file.
    /// </summary>
    OpenedCold = 4,

    /// <summary>
    /// A materialised file was read. Optional: it moves the engine's own record of the file's use forward, which only
    /// decides which files the cold sweep looks at. What decides eviction is <see cref="LocalState.AccessedAt"/>.
    /// </summary>
    Accessed = 5,
}

/// <summary>One thing that happened locally.</summary>
public readonly record struct LocalEvent(LocalEventKind Kind, string Path, string? OldPath = null);

/// <summary>
/// The engine's side of the seam, handed to the adapter at start. Events may be reported from any thread, in
/// any quantity, and may be duplicated or reported for the engine's own writes: the engine decides what to do by
/// comparing the path's current state with what it knows, so an event is a hint to look, never an instruction.
/// </summary>
public interface ILocalEventSink
{
    /// <summary>
    /// Whether the mount's rules ignore <paramref name="path"/>. Adapters use it to skip watching or scanning
    /// ignored folders for sync. Opt-in maintenance can remove ignored paths.
    /// </summary>
    bool IsIgnored(string path);

    /// <summary>Reports a filesystem change before the adapter filters or delays sync events for that path.</summary>
    void NoteRetentionChange(string path) { }

    /// <summary>Invalidates a maintenance snapshot when the watcher cannot account for all changes.</summary>
    void RetentionEventsLost() { }

    /// <summary>Reports disk pressure for an adapter operation, or null once that operation succeeds on retry.</summary>
    void ReportDiskPressure(string operation, Exception? failure) { }

    /// <summary>Reports an event. See <see cref="LocalEventKind.OpenedCold"/> for the one that waits.</summary>
    Task ReportAsync(LocalEvent localEvent, CancellationToken cancellationToken);
}

/// <summary>
/// The platform seam: everything the sync engine needs from a place where files live, and nothing about how it
/// stores them. The engine drives it; a File Provider adapter on macOS, a Cloud Files adapter on Windows and a
/// FUSE adapter on Linux each implement it. All paths are mount-relative, '/' separated, without a leading
/// slash; the empty string is the mount root.
/// </summary>
/// <remarks>
/// Every method is idempotent, because the engine replays work after a crash: removing a missing path succeeds,
/// moving a path that is already at its destination succeeds, materialising a placeholder that exists updates it.
/// </remarks>
public interface IPlatformAdapter : IAsyncDisposable
{
    /// <summary>
    /// Starts reporting local events to <paramref name="sink"/>. The adapter must not report anything before
    /// this is called and must stop when it is disposed.
    /// </summary>
    Task StartAsync(ILocalEventSink sink, CancellationToken cancellationToken);

    /// <summary>
    /// Says whether the local view of the mount can be trusted before the engine reads anything from it. The engine
    /// never infers that the user deleted something from absence alone: while this is not
    /// <see cref="LocalRootStatus.Ready"/> or <see cref="LocalRootStatus.Reset"/>, nothing is scanned, uploaded or deleted.
    /// The default is for adapters whose platform guarantees the root (it always reports ready).
    /// </summary>
    Task<LocalRootState> CheckRootAsync(CancellationToken cancellationToken) => Task.FromResult(LocalRootState.ReadyState);

    /// <summary>
    /// Records that the local root belongs to this mount: creates it when needed and marks it, and marks the adapter's
    /// own records as belonging to it. Called when a mount is first attached, after a reset, and after a
    /// <see cref="LocalRootStatus.Reset"/> view has been rebuilt. Fails when the root carries another mount's identity.
    /// </summary>
    Task EstablishRootAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The key under which this platform's file system treats a name as the same file: two names with equal keys in
    /// one folder are one file here. The default folds case and Unicode normalisation, as macOS does; an adapter on a
    /// file system that tells them apart returns the name unchanged.
    /// </summary>
    string NameKey(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    /// <summary>
    /// Whether the file system treats a composed and a decomposed spelling of a name as one file, so the engine finds a
    /// node by either. An adapter on a file system that keeps them apart (two files) returns false, and the engine then
    /// matches names exactly. The default is macOS's behaviour.
    /// </summary>
    bool FoldsNormalization => true;

    /// <summary>
    /// Whether this adapter fills <see cref="LocalState.AccessedAt"/> for materialised files with when they were last
    /// used. Without reliable reads, only marked projects are eligible for automatic eviction.
    /// </summary>
    bool ReportsAccess => false;

    /// <summary>On explicit pull, request local retention and report whether a hot file needs downloading again.
    /// Only a confirmed dataless file without local edits or staged content needs a fresh download.</summary>
    bool PrepareLocalPull(string path) => false;

    /// <summary>Whether reads can be observed, or null if the platform could not determine this yet.</summary>
    bool? MaintenanceAccessTimes => ReportsAccess;

    /// <summary>The adapter-owned directory to inspect for maintenance. Null disables filesystem cleanup.</summary>
    string? IgnoredCleanupRoot => null;

    /// <summary>Whether the on-disk entry can be inspected without materialising a placeholder.</summary>
    bool? CanInspectMaintenanceEntry(string fullPath) => true;

    /// <summary>Observes a file for project retention without reading its contents or materialising placeholders.</summary>
    Task<LocalState> GetMaintenanceFileStateAsync(string path, CancellationToken cancellationToken) =>
        GetStateAsync(path, cancellationToken);

    /// <summary>
    /// Makes <paramref name="spec"/> visible as a placeholder (a folder as a real folder) without any content.
    /// Creates missing parent folders. Updates the placeholder when one exists. Never replaces a materialised file, and
    /// never empties a placeholder that something has written into: that fails with
    /// <see cref="ConcurrentEditException"/>, changing nothing.
    /// </summary>
    Task MaterializePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken);

    /// <summary>
    /// Updates what an existing placeholder shows (its size and version) and does nothing when there is none: it never
    /// creates one. The engine uses it for a new version of a file that may have been moved or deleted since it last
    /// looked, where creating a placeholder would bring the file back or leave a second one behind. Adapters that can
    /// do this atomically should override it; the default checks first and then materialises.
    /// </summary>
    async Task UpdatePlaceholderAsync(PlaceholderSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if ((await GetStateAsync(spec.Path, cancellationToken).ConfigureAwait(false)).Exists)
        {
            await MaterializePlaceholderAsync(spec, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Turns the placeholder at <paramref name="path"/> into a file with the bytes of <paramref name="content"/>,
    /// atomically: a reader sees the placeholder or the whole file, never part of it. Afterwards the file counts
    /// as clean. Fails with <see cref="ConcurrentEditException"/>, replacing nothing, when the file at the path holds
    /// edits that are not yet recorded as uploaded.
    /// </summary>
    Task HydrateAsync(string path, Stream content, long version, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the materialised file at <paramref name="placeholder"/>'s path with a placeholder. The engine only
    /// calls this for files it found clean; the adapter checks again at the last moment and fails with
    /// <see cref="ConcurrentEditException"/>, replacing nothing, when the file holds edits not recorded as uploaded. The
    /// change is atomic and crash-safe: a crash at any point leaves either the clean file or the placeholder, never a
    /// missing path and never a file that reads as edited.
    /// </summary>
    Task EvictAsync(PlaceholderSpec placeholder, CancellationToken cancellationToken);

    /// <summary>Evicts within the verified maintenance root when the adapter makes descriptor-relative changes.</summary>
    Task EvictForMaintenanceAsync(PlaceholderSpec placeholder, (string Path, long Device, long Inode)? rootIdentity,
        CancellationToken cancellationToken) => EvictAsync(placeholder, cancellationToken);

    /// <summary>
    /// Removes a file, a placeholder or an empty folder. Returns false, leaving everything in place, when the path
    /// is a folder that still has children. A missing path is not an error. Fails with
    /// <see cref="ConcurrentEditException"/>, removing nothing, when the path holds a file with edits not recorded as
    /// uploaded, including a placeholder that has been written into.
    /// </summary>
    Task<bool> RemoveAsync(string path, CancellationToken cancellationToken);

    /// <summary>Moves or renames a file or folder, creating the destination's parent folders.</summary>
    Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a materialised file for reading, shared with writers. The engine uses it to chunk and upload local
    /// content. Fails for a placeholder.
    /// </summary>
    Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken);

    /// <summary>Whether the path exists, is materialised and is dirty.</summary>
    Task<LocalState> GetStateAsync(string path, CancellationToken cancellationToken);

    /// <summary>The current path of a node when the adapter tracks its identity independently of its name.</summary>
    string? GetPathForNode(NodeId nodeId) => null;

    /// <summary>Associates a local item with its engine node on adapters that track a stable identity.</summary>
    void RecordNodeId(string path, NodeId nodeId) { }

    /// <summary>The direct children of a folder. A missing folder has none.</summary>
    IAsyncEnumerable<LocalEntry> EnumerateAsync(string folderPath, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the file's current content is what the server has, so it stops being dirty. Unconditional: the
    /// engine no longer calls it, because a save that lands after the engine looked would be recorded as clean. Use
    /// <see cref="MarkCleanAsync(string, ContentHash, string?, CancellationToken)"/>.
    /// </summary>
    Task MarkCleanAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the content at <paramref name="path"/> is what the server has (<paramref name="committedHash"/>),
    /// but only if it is still the content the engine hashed: the generation it saw (<see cref="LocalState.Generation"/>)
    /// before and after hashing. If the file has changed since, nothing is recorded and the result is false, so a newer
    /// save is never marked clean and is uploaded in its turn. Adapters should make the check and the record one step;
    /// the default checks and then records, which leaves a short window, and an adapter that reports no generation gets
    /// no protection from it.
    /// </summary>
    async Task<bool> MarkCleanAsync(string path, ContentHash committedHash, string? observedGeneration, CancellationToken cancellationToken)
    {
        var now = await GetStateAsync(path, cancellationToken).ConfigureAwait(false);
        if (!now.Exists || !now.IsMaterialized || !string.Equals(now.Generation, observedGeneration, StringComparison.Ordinal))
        {
            return false;
        }

        await MarkCleanAsync(path, cancellationToken).ConfigureAwait(false);
        return true;
    }
}

/// <summary>Optional startup recovery behaviour for adapters backed by a user controlled platform service.</summary>
public interface IPlatformAdapterStartupRecovery
{
    /// <summary>Whether the adapter recognises this failure as one with platform-specific user guidance.</summary>
    bool IsKnownStartupFailure(Exception exception);

    /// <summary>Whether a startup error can clear without changing the mount or its data.</summary>
    bool IsRetryableStartupFailure(Exception exception);

    /// <summary>Whether a person needs to act before another retry can succeed.</summary>
    bool IsUserActionRequired(Exception exception);

    /// <summary>Actionable status text for a startup failure that is waiting for the platform or user.</summary>
    string StartupFailureMessage(Exception exception, bool initialAttach);

    /// <summary>Safe status text when a bounded request expires before a provider startup call returns.</summary>
    string StartupTimeoutMessage(bool initialAttach);
}

/// <summary>What a detach left for the user to know about.</summary>
/// <param name="PreservedPath">Where the platform kept changes it had not uploaded when the mount's folder went away
/// (a File Provider domain removed with its unsynced data preserved), or null when nothing was kept.</param>
public sealed record DetachResult(string? PreservedPath)
{
    /// <summary>A detach that left nothing behind.</summary>
    public static DetachResult None { get; } = new((string?)null);
}

/// <summary>
/// Implemented by an adapter that creates things outside its own state when a mount is attached (a File Provider
/// domain and the link to it) and has to take them away again when the mount is detached or an attach fails.
/// </summary>
public interface IDetachableAdapter
{
    /// <summary>
    /// Removes what the adapter made for the mount: never a real folder or file of the user's, only the links and
    /// registrations it created. Called with the engine stopped, before the adapter is disposed; the adapter then
    /// discards its own state when it is disposed. Says where anything the platform kept back was put.
    /// </summary>
    Task<DetachResult> DetachAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Paths of files with changes that were never uploaded, found by looking at the platform now. A detach is refused
    /// while any exist, so this must see what the adapter's own watching has not reported yet.
    /// </summary>
    Task<IReadOnlyList<string>> FindUnsyncedAsync(CancellationToken cancellationToken);
}

/// <summary>Adapter cleanup specific to an attach that never became ready.</summary>
public interface IAttachRollbackAdapter
{
    /// <summary>Undoes domain creation requested during a failed attach, even if the reply never arrived.</summary>
    Task RollbackAttachAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Thrown by <see cref="IPlatformAdapter.HydrateAsync"/>, <see cref="IPlatformAdapter.EvictAsync"/>,
/// <see cref="IPlatformAdapter.RemoveAsync"/> and <see cref="IPlatformAdapter.MaterializePlaceholderAsync"/> when the
/// file at the path holds content that was never recorded as uploaded (it changed after the engine last looked), so
/// going on would destroy an edit. Nothing was changed.
/// </summary>
public sealed class ConcurrentEditException : IOException
{
    /// <summary>Creates the exception for <paramref name="path"/>.</summary>
    public ConcurrentEditException(string path)
        : base($"'{path}' was changed while its new content was being prepared.")
    {
        Path = path;
    }

    /// <summary>The mount-relative path.</summary>
    public string Path { get; }
}

/// <summary>
/// Thrown when the platform refuses to let a local file be read (the system can refuse the daemon a domain's folder for
/// minutes at a time). It says nothing about the content: the file is neither edited nor unchanged, so the caller must
/// not decide anything from it, only look again later.
/// </summary>
public sealed class LocalContentUnreadableException : IOException
{
    /// <summary>Creates the exception for <paramref name="path"/>.</summary>
    public LocalContentUnreadableException(string path, Exception inner)
        : base($"'{path}' cannot be read right now: {inner.Message}", inner)
    {
        Path = path;
    }

    /// <summary>The path as the caller named it.</summary>
    public string Path { get; }

    /// <summary>
    /// Whether <paramref name="ex"/> is the platform refusing access, as opposed to a file that is missing or busy. On Unix
    /// the refusal arrives as <see cref="UnauthorizedAccessException"/>, or as an <see cref="IOException"/> carrying
    /// EPERM (1) or EACCES (13).
    /// </summary>
    public static bool IsRefusal(Exception ex) =>
        ex is UnauthorizedAccessException
        || (ex is IOException and not (FileNotFoundException or DirectoryNotFoundException or ConcurrentEditException) && ex.HResult is 1 or 13);
}

/// <summary>
/// Thrown when a cold file is opened while another device has declared an upload for it. The placeholder stays
/// cold; the adapter should fail the open with a clear message and the user can retry once the upload commits.
/// </summary>
public sealed class PendingUploadException : Exception
{
    /// <summary>Creates the exception for <paramref name="path"/>.</summary>
    public PendingUploadException(string path)
        : base($"Another device is uploading a new version of '{path}'. Try again once it has finished.")
    {
        Path = path;
    }

    /// <summary>The mount-relative path that could not be opened.</summary>
    public string Path { get; }
}
