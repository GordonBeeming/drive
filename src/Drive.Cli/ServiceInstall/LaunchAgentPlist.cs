using System.Security;
using System.Text;

namespace Drive.Cli;

/// <summary>Renders the launchd property list for the per-user LaunchAgent.</summary>
internal static class LaunchAgentPlist
{
    /// <summary>Seconds launchd waits before restarting a service that exited, so a crash loop cannot spin.</summary>
    public const int ThrottleSeconds = 10;

    public static string Render(
        string label,
        IReadOnlyList<string> programArguments,
        string logFile,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment)
    {
        // Escaping covers markup characters, but XML 1.0 cannot carry control characters at all.
        foreach (var value in programArguments.Concat([label, logFile, workingDirectory]).Concat(environment.Keys).Concat(environment.Values))
        {
            if (value.Any(char.IsControl))
            {
                throw new ServiceInstallException("A path or value for the service contains a control character, which a launchd property list cannot hold.");
            }
        }

        var plist = new StringBuilder();
        plist.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        plist.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        plist.Append("<plist version=\"1.0\">\n");
        plist.Append("<dict>\n");
        AppendString(plist, "Label", label);

        plist.Append("  <key>ProgramArguments</key>\n  <array>\n");
        foreach (var argument in programArguments)
        {
            plist.Append("    <string>").Append(SecurityElement.Escape(argument)).Append("</string>\n");
        }

        plist.Append("  </array>\n");
        plist.Append("  <key>RunAtLoad</key>\n  <true/>\n");
        plist.Append("  <key>KeepAlive</key>\n  <true/>\n");
        plist.Append("  <key>ThrottleInterval</key>\n  <integer>").Append(ThrottleSeconds).Append("</integer>\n");
        AppendString(plist, "WorkingDirectory", workingDirectory);

        if (environment.Count > 0)
        {
            plist.Append("  <key>EnvironmentVariables</key>\n  <dict>\n");
            foreach (var (name, value) in environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                plist.Append("    <key>").Append(SecurityElement.Escape(name)).Append("</key>\n");
                plist.Append("    <string>").Append(SecurityElement.Escape(value)).Append("</string>\n");
            }

            plist.Append("  </dict>\n");
        }

        // Both streams go to one file so a log tail shows output in the order it happened.
        AppendString(plist, "StandardOutPath", logFile);
        AppendString(plist, "StandardErrorPath", logFile);
        plist.Append("</dict>\n</plist>\n");
        return plist.ToString();
    }

    private static void AppendString(StringBuilder plist, string key, string value) =>
        plist.Append("  <key>").Append(key).Append("</key>\n  <string>").Append(SecurityElement.Escape(value)).Append("</string>\n");
}
