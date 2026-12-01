namespace Drive.Client.Storage;

/// <summary>Chooses where tokens live on this machine.</summary>
public static class TokenStoreFactory
{
    /// <summary>The Keychain service name every Drive item uses, so they are easy to find and remove together.</summary>
    public const string KeychainService = "dev.drivesync.credentials";

    /// <summary>
    /// The Keychain on a Mac with a normal install; a 0600 file everywhere else, and whenever
    /// <c>DRIVE_STATE_DIR</c> is set so development devices never write to the real Keychain.
    /// </summary>
    public static ITokenStore Create(DrivePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return paths.Platform == HostPlatform.MacOs && !paths.StateDirectoryOverridden
            ? new KeychainTokenStore(KeychainService, Path.Combine(paths.StateDirectory, "refresh.lock"))
            : new FileTokenStore(paths.TokenFile);
    }
}
