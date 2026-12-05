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

/// <summary>
/// Runs the test against the real login Keychain, only on macOS and only when <c>DRIVE_TEST_KEYCHAIN=1</c>. An
/// unattended run can stall in the Security framework behind an access prompt nobody can see, so it never touches
/// the Keychain unless someone at the machine asked for it. The file token store keeps its own tests either way; what
/// an unattended run gives up is the native Keychain read, write and delete calls.
/// </summary>
public sealed class KeychainFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "DRIVE_TEST_KEYCHAIN";

    public KeychainFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Skip = "Needs the macOS Keychain.";
        }
        else if (Environment.GetEnvironmentVariable(EnvironmentVariable) != "1")
        {
            Skip = $"Touches the real login Keychain, which can raise an access prompt. Set {EnvironmentVariable}=1 to run it.";
        }
    }
}
