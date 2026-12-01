using System.CommandLine;
using Drive.Cli.Commands;

var root = new RootCommand("drive: hot and cold file sync over Azure Blob Storage.");
root.Subcommands.Add(ServiceCommand.Create());

return await root.Parse(args).InvokeAsync();
