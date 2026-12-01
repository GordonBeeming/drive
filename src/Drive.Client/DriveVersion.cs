using System.Reflection;

namespace Drive.Client;

/// <summary>The product version this build reports to the API and to <c>drive --version</c>.</summary>
public static class DriveVersion
{
    public static string Current { get; } = Read();

    private static string Read()
    {
        var informational = typeof(DriveVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return typeof(DriveVersion).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        // Build metadata after '+' is a commit hash; the API compares the numeric part only.
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }
}
