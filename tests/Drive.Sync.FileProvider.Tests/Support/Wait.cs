using Drive.Sync.Tests.Fakes;

namespace Drive.Sync.FileProvider.Tests.Support;

/// <summary>
/// Polls until something is true. The budget is large because it costs nothing when the machine is quiet (the poll ends
/// the moment the condition holds) and a loaded machine, as a build or another test run makes this one, can be many times
/// slower than the one the tests were written on.
/// </summary>
internal static class Wait
{
    /// <summary>The budget in seconds; <c>FP_TEST_WAIT_SECONDS</c> shortens it when a failure is being chased.</summary>
    public static readonly int Seconds = int.TryParse(Environment.GetEnvironmentVariable("FP_TEST_WAIT_SECONDS"), out var set) && set > 0 ? set : 180;

    public static Task UntilAsync(Func<bool> condition, string what) => TestDevice.EventuallyAsync(condition, what, Seconds);

    public static Task UntilAsync(Func<Task<bool>> condition, string what) => TestDevice.EventuallyAsync(condition, what, Seconds);
}
