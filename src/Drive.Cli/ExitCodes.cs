namespace Drive.Cli;

/// <summary>Process exit codes. Scripts can rely on these staying put.</summary>
internal static class ExitCodes
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int Usage = 2;
    public const int NotSignedIn = 3;

    /// <summary>The shell convention for a process ended by Ctrl-C.</summary>
    public const int Interrupted = 130;
}
