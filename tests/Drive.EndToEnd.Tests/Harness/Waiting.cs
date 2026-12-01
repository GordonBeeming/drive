namespace Drive.EndToEnd.Tests.Harness;

/// <summary>Polls for an expected state instead of sleeping for a guessed time.</summary>
public static class Waiting
{
    public static async Task UntilAsync(Func<bool> condition, string what, int seconds = 60, Func<string>? context = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Timed out after {seconds}s waiting for: {what}{Environment.NewLine}{context?.Invoke()}");
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 60, Func<string>? context = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Timed out after {seconds}s waiting for: {what}{Environment.NewLine}{context?.Invoke()}");
    }
}
