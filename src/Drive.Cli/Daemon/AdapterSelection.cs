using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Sync.Platform;
using Drive.Sync.FileProvider;
using Drive.Sync.Folder;
using Microsoft.Extensions.Logging;

namespace Drive.Cli;

/// <summary>Raised when a mount needs an adapter this build does not have.</summary>
internal sealed class AdapterUnavailableException(string message) : Exception(message);

/// <summary>
/// Picks the platform adapter for each mount the daemon starts. This is the one place that knows which
/// adapters exist: <see cref="CreateFileProviderAdapter"/> is where the File Provider adapter plugs in.
/// </summary>
internal sealed class AdapterSelection(
    AdapterChoices choices,
    string? syncFolderOverride,
    HostPlatform platform,
    ILoggerFactory? loggerFactory = null) : IPlatformAdapterFactory, IAsyncDisposable
{
    public const string FileProviderUnavailable = "File Provider adapter not available in this build";

    // The factory owns the extension's socket and the helper process, so it lives and dies with this selection: the
    // host disposes the selection whenever it stops a daemon, and the replacement daemon builds its own.
    private readonly Lazy<FileProviderAdapterFactory> _fileProvider = new(
        () => new FileProviderAdapterFactory(FileProviderOptions.FromEnvironment(), loggerFactory));

    /// <summary>Whether this build can create a File Provider adapter: only on macOS, where the host app provides the extension.</summary>
    public static bool FileProviderAvailable => OperatingSystem.IsMacOS();

    public IPlatformAdapter Create(PlatformAdapterContext context) =>
        Decide(choices.Get(context.MountId), syncFolderOverride, platform) switch
        {
            AdapterKind.FileProvider => CreateFileProviderAdapter(context),
            _ => new FolderAdapterFactory(loggerFactory: loggerFactory).Create(context),
        };

    /// <summary>
    /// An explicit choice wins. Without one, a configured sync folder (the development devices) means the folder
    /// adapter, and macOS otherwise means File Provider; every other platform has only the folder adapter.
    /// </summary>
    public static AdapterKind Decide(AdapterKind? chosen, string? syncFolderOverride, HostPlatform platform)
    {
        if (chosen is { } kind)
        {
            return kind;
        }

        if (!string.IsNullOrWhiteSpace(syncFolderOverride))
        {
            return AdapterKind.Folder;
        }

        return platform == HostPlatform.MacOs ? AdapterKind.FileProvider : AdapterKind.Folder;
    }

    /// <summary>Stops the helper process and closes the socket, if a File Provider adapter was ever made.</summary>
    public ValueTask DisposeAsync() => _fileProvider.IsValueCreated ? _fileProvider.Value.DisposeAsync() : ValueTask.CompletedTask;

    private IPlatformAdapter CreateFileProviderAdapter(PlatformAdapterContext context) =>
        FileProviderAvailable
            ? _fileProvider.Value.Create(context)
            : throw new AdapterUnavailableException(
                $"{FileProviderUnavailable}, so mount '{context.MountName}' cannot be attached with it. Attach it with '--adapter folder'.");
}
