using System.CommandLine;
using Drive.Cli.Commands;

namespace Drive.Cli;

internal static class DriveCli
{
    public static RootCommand Build(CliContext context)
    {
        var root = new RootCommand("drive: hot and cold file sync over Azure Blob Storage.");
        foreach (var command in AuthCommands.Create(context))
        {
            root.Subcommands.Add(command);
        }

        root.Subcommands.Add(MountCommands.Create(context));
        foreach (var command in NodeCommands.Create(context))
        {
            root.Subcommands.Add(command);
        }

        foreach (var command in DaemonCommands.Create(context))
        {
            root.Subcommands.Add(command);
        }

        foreach (var command in TransferCommands.Create(context))
        {
            root.Subcommands.Add(command);
        }

        root.Subcommands.Add(AdminCommands.Create(context));
        root.Subcommands.Add(ServiceCommand.Create(context));
        root.Subcommands.Add(VersionCommand.Create(context));
        return root;
    }

    /// <summary>
    /// Parses and runs one command line. A command line the parser rejects exits with 2 and a message on
    /// stderr; everything else is the command's own exit code.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, CliContext context, CancellationToken cancellationToken)
    {
        var root = Build(context);
        var parse = root.Parse(args);

        if (parse.Errors.Count > 0)
        {
            foreach (var error in parse.Errors)
            {
                context.Console.Error.WriteLine($"error: {error.Message}");
            }

            context.Console.Error.WriteLine("Run 'drive --help' for usage.");
            return ExitCodes.Usage;
        }

        var configuration = new InvocationConfiguration
        {
            Output = context.Console.Out,
            Error = context.Console.Error,
        };
        return await parse.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
    }
}
