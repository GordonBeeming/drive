using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Drive.Cli.Commands;

internal static class CommandHelpers
{
    public static Option<bool> JsonOption() => new("--json")
    {
        Description = "Write the result as JSON.",
    };

    /// <summary>Wires a handler so every exception it throws is turned into an exit code in one place.</summary>
    public static void SetHandler(this Command command, CliContext context, Func<ParseResult, CancellationToken, Task<int>> handler) =>
        command.SetAction((parse, cancellationToken) => CommandRunner.RunAsync(context, () => handler(parse, cancellationToken)));

    public static void WriteJson<T>(CliContext context, T value, JsonTypeInfo<T> typeInfo) =>
        context.Console.Out.WriteLine(JsonSerializer.Serialize(value, typeInfo));

    /// <summary>Requires a non-empty value with no surrounding whitespace noise, or fails as a usage error.</summary>
    public static string RequireText(string? value, string what, int maxLength)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new UsageException($"{what} cannot be empty.");
        }

        if (trimmed.Length > maxLength)
        {
            throw new UsageException($"{what} is longer than {maxLength} characters.");
        }

        return trimmed;
    }

    public static string RequireEmail(string? value)
    {
        var email = value?.Trim();
        if (string.IsNullOrEmpty(email) || !email.Contains('@', StringComparison.Ordinal) || email.Any(char.IsWhiteSpace))
        {
            throw new UsageException($"'{value}' is not an email address.");
        }

        return email;
    }
}
