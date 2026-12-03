namespace Drive.Cli.Tests.Support;

public sealed class KeychainCallTests
{
    [Fact]
    public void A_call_that_never_returns_fails_the_test_and_names_the_likely_prompt()
    {
        using var never = new ManualResetEventSlim();

        var failure = Assert.Throws<TimeoutException>(() => KeychainCall.Run(() =>
        {
            never.Wait();
            return 1;
        }, TimeSpan.FromMilliseconds(200)));

        Assert.Contains("access prompt", failure.Message, StringComparison.Ordinal);
        never.Set();
    }

    [Fact]
    public void A_call_that_throws_surfaces_its_own_exception()
    {
        Assert.Throws<InvalidOperationException>(() => KeychainCall.Run<int>(() => throw new InvalidOperationException("boom")));
    }
}
