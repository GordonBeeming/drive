using Drive.Client.Storage;

namespace Drive.Cli;

/// <summary>
/// Writes to the shared credential store (sign in, sign out) take the same cross-process lock a token refresh
/// holds, so a refresh that finishes late can never land on top of them.
/// </summary>
internal static class CredentialLock
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);

    public static async Task<IAsyncDisposable> AcquireAsync(ITokenStore tokens, CancellationToken cancellationToken)
    {
        try
        {
            return await tokens.LockRefreshAsync(Timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new CommandFailedException("Another drive process is updating the session and did not finish in time. Try again.", ex);
        }
    }
}
