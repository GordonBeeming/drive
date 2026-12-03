namespace Drive.Cli.Tests.Support;

/// <summary>
/// Runs a Keychain call with a deadline. The Security framework blocks without end behind an access prompt, so a test
/// that calls it directly can hold a whole run; this fails the test with the likely cause instead.
/// </summary>
public static class KeychainCall
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    public static T Run<T>(Func<T> call) => Run(call, Deadline);

    public static T Run<T>(Func<T> call, TimeSpan deadline)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        // A background thread, so a call stuck in native code cannot keep the test host alive after the failure.
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(call());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "keychain-call",
        };
        thread.Start();

        if (Task.WhenAny(done.Task, Task.Delay(deadline)).GetAwaiter().GetResult() != done.Task)
        {
            throw new TimeoutException(
                $"The Keychain did not answer within {deadline.TotalSeconds:0.#} s. A macOS access prompt for the test binary is probably waiting on screen: approve it, or leave {KeychainFactAttribute.EnvironmentVariable} unset to skip the real-Keychain tests.");
        }

        return done.Task.GetAwaiter().GetResult();
    }

    public static void Run(Action call) => Run(() =>
    {
        call();
        return true;
    });
}
