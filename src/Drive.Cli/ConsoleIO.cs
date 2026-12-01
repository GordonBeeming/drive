using System.Text;

namespace Drive.Cli;

/// <summary>Everything a command needs from the terminal, so tests can drive it without one.</summary>
internal interface IConsoleIO
{
    /// <summary>Normal output: tables, ids, JSON. Pipes cleanly.</summary>
    TextWriter Out { get; }

    /// <summary>Errors and prompts, kept off <see cref="Out"/> so redirecting output never swallows a prompt.</summary>
    TextWriter Error { get; }

    /// <summary>Raw standard output, for commands that write file bytes.</summary>
    Stream OpenStandardOutput();

    /// <summary>True when a person is typing at a terminal rather than input being piped in.</summary>
    bool IsInputInteractive { get; }

    /// <summary>Asks for a line of visible input. Only meaningful when <see cref="IsInputInteractive"/>.</summary>
    string? Prompt(string prompt);

    /// <summary>
    /// Reads a secret: typed without echo at a terminal, or the next line of piped input otherwise.
    /// Returns null when the input has ended.
    /// </summary>
    string? ReadSecret(string prompt);
}

internal sealed class SystemConsoleIO : IConsoleIO
{
    public TextWriter Out => Console.Out;

    public TextWriter Error => Console.Error;

    public Stream OpenStandardOutput() => Console.OpenStandardOutput();

    public bool IsInputInteractive => !Console.IsInputRedirected;

    public string? Prompt(string prompt)
    {
        Error.Write(prompt);
        Error.Flush();
        return Console.In.ReadLine();
    }

    public string? ReadSecret(string prompt)
    {
        if (!IsInputInteractive)
        {
            return Console.In.ReadLine();
        }

        Error.Write(prompt);
        Error.Flush();
        var secret = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    Error.WriteLine();
                    return secret.ToString();
                case ConsoleKey.Backspace:
                    if (secret.Length > 0)
                    {
                        secret.Length--;
                    }

                    break;
                default:
                    if (!char.IsControl(key.KeyChar))
                    {
                        secret.Append(key.KeyChar);
                    }

                    break;
            }
        }
    }
}
