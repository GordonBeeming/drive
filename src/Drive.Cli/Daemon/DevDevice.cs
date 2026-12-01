using System.Security.Cryptography;
using System.Text;
using Drive.Contracts;
using Drive.Contracts.Client;

namespace Drive.Cli;

/// <summary>
/// The development-only way a device gets going without a person: the Aspire AppHost sets a user, a password
/// and a sync folder, and the service signs in, finds or creates a mount named <see cref="MountName"/> and
/// attaches it to the folder with the folder adapter. Nothing here is reachable on a real install, because
/// it refuses to run unless the API is on this machine.
/// </summary>
internal sealed record DevDeviceSettings(string Email, string Password, string SyncFolder, string DeviceName, Uri Api)
{
    public const string MountName = "dev";

    /// <summary>
    /// Reads the settings, or returns null when the development variables are not set. Throws
    /// <see cref="UsageException"/> for a half-set or unsafe configuration instead of quietly ignoring it.
    /// </summary>
    public static DevDeviceSettings? Read(Func<string, string?> environment, string? configuredApiUrl, string machineName)
    {
        var email = Blank(environment(DriveEnvironment.DevUserEmail));
        var password = Blank(environment(DriveEnvironment.DevUserPassword));
        var folder = Blank(environment(DriveEnvironment.SyncFolder));

        if (email is null && password is null)
        {
            return null;
        }

        if (email is null || password is null)
        {
            throw new UsageException($"{DriveEnvironment.DevUserEmail} and {DriveEnvironment.DevUserPassword} must be set together.");
        }

        if (folder is null)
        {
            // The development sign-in has no use without a folder to attach, and silently skipping it would look like a hang.
            throw new UsageException($"{DriveEnvironment.DevUserEmail} is set but {DriveEnvironment.SyncFolder} is not.");
        }

        var apiText = Blank(environment(DriveEnvironment.ApiUrl)) ?? configuredApiUrl
            ?? throw new UsageException($"{DriveEnvironment.DevUserEmail} is set but there is no API address ({DriveEnvironment.ApiUrl}).");
        var apiUrl = Drive.Cli.ApiUrl.Parse(apiText);

        // The password is in the environment in clear text, which is only acceptable for a throwaway local stack.
        if (!apiUrl.IsLoopback)
        {
            throw new UsageException(
                $"Refusing to use {DriveEnvironment.DevUserEmail} and {DriveEnvironment.DevUserPassword} against '{apiUrl.Host}': they are for a local development API only.");
        }

        return new DevDeviceSettings(
            email,
            password,
            Path.GetFullPath(folder),
            Blank(environment(DriveEnvironment.DeviceName)) ?? machineName,
            apiUrl);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

internal static class DevDeviceBootstrap
{
    /// <summary>
    /// The id every development device uses when it has to create the dev mount. Two devices starting together
    /// would otherwise each create one; with a shared id the second create returns the first.
    /// </summary>
    public static MountId MountIdForDevelopment { get; } = new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("drive-dev-mount"))[..16]));

    /// <summary>Finds the mount named <see cref="DevDeviceSettings.MountName"/> or creates it.</summary>
    public static async Task<Drive.Contracts.Mounts.MountInfo> EnsureMountAsync(IDriveApi api, CancellationToken cancellationToken)
    {
        var mounts = await api.ListMountsAsync(cancellationToken).ConfigureAwait(false);
        var existing = mounts.Items.FirstOrDefault(m => string.Equals(m.Name, DevDeviceSettings.MountName, StringComparison.Ordinal));
        return existing ?? await api.CreateMountAsync(
            new Drive.Contracts.Mounts.CreateMountRequest(MountIdForDevelopment, DevDeviceSettings.MountName),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Attaches the dev mount to the sync folder with the folder adapter, unless the daemon already has it.</summary>
    public static async Task<bool> AttachAsync(
        DevDeviceSettings settings,
        IDriveApi api,
        AdapterChoices choices,
        IDaemonClient daemon,
        CancellationToken cancellationToken)
    {
        var mount = await EnsureMountAsync(api, cancellationToken).ConfigureAwait(false);
        var status = await daemon.StatusAsync(null, null, cancellationToken).ConfigureAwait(false);
        if (status.Mounts.Any(m => m.MountId == mount.Id))
        {
            return false;
        }

        Directory.CreateDirectory(settings.SyncFolder);
        choices.Set(mount.Id, AdapterKind.Folder);
        await daemon.AttachAsync(mount.Id.ToString(), settings.SyncFolder, null, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
