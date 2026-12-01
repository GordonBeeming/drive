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
public sealed record LocalState(
    bool Exists,
    NodeKind Kind,
    bool IsMaterialized,
    bool IsDirty,
    long Size,
    DateTimeOffset ModifiedAt,
    string? MovedFrom = null,
    string? MovedTo = null)
{
    /// <summary>The state of a path with nothing at it.</summary>
    public static LocalState Missing { get; } = new(false, NodeKind.File, false, false, 0, default);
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

    /// <summary>A materialised file was read. Optional; it keeps the file from being evicted as cold.</summary>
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
    /// ignored folders. Ignored paths are never uploaded and never touched by the engine.
    /// </summary>
    bool IsIgnored(string path);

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
    /// Makes <paramref name="spec"/> visible as a placeholder (a folder as a real folder) without any content.
    /// Creates missing parent folders. Updates the placeholder when one exists. Never replaces a materialised file.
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
    /// calls this for files that are clean.
    /// </summary>
    Task EvictAsync(PlaceholderSpec placeholder, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a file, a placeholder or an empty folder. Returns false, leaving everything in place, when the path
    /// is a folder that still has children. A missing path is not an error.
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

    /// <summary>The direct children of a folder. A missing folder has none.</summary>
    IAsyncEnumerable<LocalEntry> EnumerateAsync(string folderPath, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the file's current content is what the server has, so it stops being dirty. The engine calls it
    /// after a commit.
    /// </summary>
    Task MarkCleanAsync(string path, CancellationToken cancellationToken);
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
    /// discards its own state when it is disposed.
    /// </summary>
    Task DetachAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Paths of files with changes that were never uploaded, found by looking at the platform now. A detach is refused
    /// while any exist, so this must see what the adapter's own watching has not reported yet.
    /// </summary>
    Task<IReadOnlyList<string>> FindUnsyncedAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Thrown by <see cref="IPlatformAdapter.HydrateAsync"/> when the file at the path was changed by someone else after
/// the engine last looked, so replacing it would destroy an edit. Nothing was replaced.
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
