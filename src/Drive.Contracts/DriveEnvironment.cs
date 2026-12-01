namespace Drive.Contracts;

/// <summary>
/// Environment variable names the daemon and CLI read. The Aspire AppHost sets them for the two
/// local development devices; a real install uses the CLI's own configuration instead, so every
/// value here has a default or a command-line equivalent.
/// </summary>
public static class DriveEnvironment
{
    /// <summary>Base URL of the API, without the <c>/v1</c> prefix.</summary>
    public const string ApiUrl = "DRIVE_API_URL";

    /// <summary>Directory for the daemon's SQLite state, logs, lock file and staged blocks.</summary>
    public const string StateDirectory = "DRIVE_STATE_DIR";

    /// <summary>Folder the plain-folder adapter syncs, standing in for the File Provider domain.</summary>
    public const string SyncFolder = "DRIVE_SYNC_FOLDER";

    /// <summary>Display name registered for the device.</summary>
    public const string DeviceName = "DRIVE_DEVICE_NAME";

    /// <summary>Development only: email the daemon signs in with without prompting.</summary>
    public const string DevUserEmail = "DRIVE_DEV_USER_EMAIL";

    /// <summary>Development only: password for <see cref="DevUserEmail"/>.</summary>
    public const string DevUserPassword = "DRIVE_DEV_USER_PASSWORD";

    /// <summary>Migrator only: email of the first admin to create when the database has no users.</summary>
    public const string BootstrapAdminEmail = "DRIVE_BOOTSTRAP_ADMIN_EMAIL";

    /// <summary>Migrator only: password of the first admin. In Azure this comes from Key Vault.</summary>
    public const string BootstrapAdminPassword = "DRIVE_BOOTSTRAP_ADMIN_PASSWORD";

    /// <summary>Every name defined here.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        ApiUrl,
        StateDirectory,
        SyncFolder,
        DeviceName,
        DevUserEmail,
        DevUserPassword,
        BootstrapAdminEmail,
        BootstrapAdminPassword,
    ];
}
