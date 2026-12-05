using Drive.Client;
using Drive.Client.Storage;
using Drive.Contracts.Errors;

namespace Drive.Cli;

/// <summary>The command line was wrong in a way the parser cannot see. Exit code 2.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>The command understood its input and could not do what was asked. Exit code 1.</summary>
internal sealed class CommandFailedException : Exception
{
    public CommandFailedException(string message)
        : base(message)
    {
    }

    public CommandFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>There are no stored tokens, or the API says the session is over. Exit code 3.</summary>
internal sealed class NotSignedInException(string message) : Exception(message);

/// <summary>Turns the exceptions commands throw into a stderr line and an exit code, so no command prints its own failures.</summary>
internal static class CommandRunner
{
    public static async Task<int> RunAsync(CliContext context, Func<Task<int>> action)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (UsageException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Usage;
        }
        catch (NotSignedInException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.NotSignedIn;
        }
        catch (DriveApiException ex) when (ex.Code == ErrorCodes.Unauthorized)
        {
            context.Console.Error.WriteLine($"error: {ex.Code}: {Describe(ex)} Run 'drive login' to sign in again.");
            return ExitCodes.NotSignedIn;
        }
        catch (DriveApiException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Code}: {Describe(ex)}{Hint(ex)}");
            return ExitCodes.Failure;
        }
        catch (DriveConnectionException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (TokenStoreException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (CommandFailedException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (ServiceInstallException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (DaemonNotRunningException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (Drive.Sync.Control.ControlException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Code}: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (Drive.Sync.DaemonAlreadyRunningException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (AdapterUnavailableException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (IOException ex) when (ex is not FileNotFoundException)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (InvalidDataException ex)
        {
            context.Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.Failure;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Interrupted;
        }
    }

    private static string Describe(DriveApiException ex) => ex.Problem.Detail ?? ex.Problem.Title;

    private static string Hint(DriveApiException ex) => ex.Code switch
    {
        ErrorCodes.ClientTooOld => $" Update drive to {ex.Problem.MinimumClientVersion ?? "the latest version"} or newer.",
        ErrorCodes.RateLimited when ex.Problem.RetryAfterSeconds is { } seconds => $" Try again in {seconds} seconds.",
        _ => string.Empty,
    };
}
