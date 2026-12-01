using Drive.Client.Storage;
using Drive.Contracts;
using Drive.Sync.Platform;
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
    ILoggerFactory? loggerFactory = null) : IPlatformAdapterFactory
{
    public const string FileProviderUnavailable = "File Provider adapter not available in this build";

    /// <summary>Whether this build can create a File Provider adapter. Flip this when <see cref="CreateFileProviderAdapter"/> is real.</summary>
    public static bool FileProviderAvailable => false;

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

    /// <summary>The File Provider adapter factory goes here once <c>Drive.Sync.FileProvider</c> provides one.</summary>
    private static IPlatformAdapter CreateFileProviderAdapter(PlatformAdapterContext context) =>
        throw new AdapterUnavailableException(
            $"{FileProviderUnavailable}, so mount '{context.MountName}' cannot be attached with it. Attach it with '--adapter folder'.");
}
