namespace Drive.Cli.Tests.Support;

/// <summary>Runs the test on macOS only and reports it as skipped everywhere else.</summary>
public sealed class MacOsFactAttribute : FactAttribute
{
    public MacOsFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "Needs the macOS Keychain.";
        }
    }
}

/// <summary>Runs the test on platforms with Unix file modes only.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Needs Unix file modes.";
        }
    }
}
