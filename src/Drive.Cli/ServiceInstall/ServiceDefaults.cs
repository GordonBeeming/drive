namespace Drive.Cli;

/// <summary>Names the installed service is known by. The label is the one place it is spelled out.</summary>
internal static class ServiceDefaults
{
    /// <summary>The launchd label, and the plist's file name without its extension.</summary>
    public const string Label = "dev.drivesync.service";

    /// <summary>
    /// Replaces <see cref="Label"/> when set. It exists so a test can install a throwaway service beside a
    /// real one; nothing else should set it.
    /// </summary>
    public const string LabelEnvironmentVariable = "DRIVE_SERVICE_LABEL";
}
