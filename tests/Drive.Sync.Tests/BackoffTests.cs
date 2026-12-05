using Drive.Sync.Engine;

namespace Drive.Sync.Tests;

public sealed class BackoffTests
{
    private static readonly TimeSpan Initial = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Cap = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(10)]
    [InlineData(40)]
    [InlineData(-3)]
    public void The_delay_never_exceeds_the_cap_and_never_collapses_to_nothing(int attempt)
    {
        for (var i = 0; i < 200; i++)
        {
            var delay = Backoff.Delay(attempt, Initial, Cap);
            Assert.InRange(delay, TimeSpan.FromMilliseconds(500), Cap);
        }
    }

    [Fact]
    public void The_window_doubles_with_each_attempt_until_the_cap()
    {
        var minimum = Enumerable.Range(0, 6).Select(a => Enumerable.Range(0, 200).Min(_ => Backoff.Delay(a, Initial, Cap))).ToList();

        for (var i = 1; i < minimum.Count; i++)
        {
            Assert.True(minimum[i] > minimum[i - 1], $"attempt {i} should wait longer than attempt {i - 1}");
        }
    }

    [Fact]
    public void Delays_are_jittered()
    {
        var delays = Enumerable.Range(0, 50).Select(_ => Backoff.Delay(5, Initial, Cap)).Distinct().Count();

        Assert.True(delays > 10);
    }
}
