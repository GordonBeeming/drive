using System.CommandLine;
using Drive.Client;

namespace Drive.Cli.Commands;

internal static class VersionCommand
{
    public static string Text => DriveVersion.Current;

    public static Command Create(CliContext context)
    {
        var version = new Command("version", "Show the drive version.");
        version.SetHandler(context, (_, _) =>
        {
            context.Console.Out.WriteLine(Text);
            return Task.FromResult(ExitCodes.Success);
        });
        return version;
    }
}
