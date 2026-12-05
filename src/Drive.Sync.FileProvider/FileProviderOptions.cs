namespace Drive.Sync.FileProvider;

/// <summary>What a File Provider domain is identified by.</summary>
public enum DomainIdentifierSource
{
    /// <summary>The mount's id: unique, so two mounts that share a name never share a domain. The default.</summary>
    MountId = 0,

    /// <summary>
    /// The mount's name. Readable in logs and tools, and the system's per-domain file access consent then carries over
    /// between runs of a development machine, but two attached mounts with the same name would collide.
    /// </summary>
    MountName = 1,
}

/// <summary>Settings for the File Provider adapter. Nothing here is specific to one developer or team.</summary>
public sealed class FileProviderOptions
{
    /// <summary>Environment variable naming the host app bundle (default <see cref="DefaultHostApp"/>).</summary>
    public const string HostAppVariable = "DRIVE_HOST_APP";

    /// <summary>Environment variable choosing what domains are identified by: <c>id</c> (default) or <c>name</c>.</summary>
    public const string DomainIdentifiersVariable = "DRIVE_FILEPROVIDER_DOMAIN_IDS";

    /// <summary>Environment variable naming the app group container, for builds whose host app cannot be asked.</summary>
    public const string GroupContainerVariable = "DRIVE_GROUP_CONTAINER";

    /// <summary>Where the installed host app lives.</summary>
    public const string DefaultHostApp = "/Applications/Drive.app";

    // Short on purpose: sockaddr_un holds 104 bytes and the group container path already uses about 70.
    internal const string ExtensionSocketName = "d.sock";
    internal const string HelperSocketName = "h.sock";

    /// <summary>What a domain is identified by. The mount's name is only ever the display name unless this says otherwise.</summary>
    public DomainIdentifierSource DomainIdentifiers { get; set; } = DomainIdentifierSource.MountId;

    /// <summary>The host app bundle, whose executable also serves as the helper process.</summary>
    public string HostApp { get; set; } = DefaultHostApp;

    /// <summary>
    /// The app group container the extension and the daemon share. When null the daemon asks the host app, which
    /// is the one process that knows the team-prefixed group name without it being written in a file.
    /// </summary>
    public string? GroupContainer { get; set; }

    /// <summary>Whether the daemon starts and supervises the host app's helper mode. Off when something else runs it.</summary>
    public bool SuperviseHelper { get; set; } = true;

    /// <summary>How long a hydrated file may wait for the system to fetch it before the copy is dropped.</summary>
    public TimeSpan HydratedHold { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a delivered file keeps counting as content, so a fetch the system retries is not re-downloaded.</summary>
    public TimeSpan DeliveredGrace { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long changes wait before the system is told to look, so a burst becomes one signal.</summary>
    public TimeSpan SignalDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>How long a path must be quiet in the watcher before its content is looked at.</summary>
    public TimeSpan WatchQuiet { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>How often the size and modification time of every file the system holds are compared (more rarely for a big tree).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a new file in the folder must stay the same before the daemon takes it, so an editor's temporary file is not.</summary>
    public TimeSpan CreateSettle { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Most updated items in one answer to the system's change enumeration.</summary>
    public int ChangesPageSize { get; set; } = 1000;

    /// <summary>Whether to watch the domain's folder for edits the system has not reported yet.</summary>
    public bool WatchDomainFolder { get; set; } = true;

    /// <summary>Whether to ask the system to call <c>modifyItem</c> after the watcher finds an edit.</summary>
    public bool RequestModificationAfterWatch { get; set; } = true;

    /// <summary>The path of the host app's executable.</summary>
    public string HostExecutable => Path.Combine(HostApp, "Contents", "MacOS", "Drive");

    /// <summary>Reads <see cref="HostAppVariable"/> and <see cref="GroupContainerVariable"/>.</summary>
    public static FileProviderOptions FromEnvironment()
    {
        var options = new FileProviderOptions();
        if (Environment.GetEnvironmentVariable(HostAppVariable) is { Length: > 0 } app)
        {
            options.HostApp = app;
        }

        if (string.Equals(Environment.GetEnvironmentVariable(DomainIdentifiersVariable), "name", StringComparison.OrdinalIgnoreCase))
        {
            options.DomainIdentifiers = DomainIdentifierSource.MountName;
        }

        if (Environment.GetEnvironmentVariable(GroupContainerVariable) is { Length: > 0 } group)
        {
            options.GroupContainer = group;
        }

        return options;
    }
}
