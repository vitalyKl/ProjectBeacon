namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client;
using Xunit;

public sealed class ChatTurnTimeBudgetTests
{
    [Fact]
    public void RemainingBudgetCountsActiveTimeAndExcludesUserWaits()
    {
        var clock = new ManualTimeProvider();
        var budget = new ChatTurnTimeBudget(TimeSpan.FromSeconds(10), clock);

        Assert.Equal(10, budget.GetRemainingSeconds());
        clock.Advance(TimeSpan.FromMilliseconds(2200));
        Assert.Equal(8, budget.GetRemainingSeconds());

        budget.SetPaused(true);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(8, budget.GetRemainingSeconds());

        // Repeated pause notifications must not reset or double-count the timer.
        budget.SetPaused(true);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(8, budget.GetRemainingSeconds());

        budget.SetPaused(false);
        clock.Advance(TimeSpan.FromMilliseconds(1100));
        Assert.Equal(7, budget.GetRemainingSeconds());

        budget.SetPaused(false);
        clock.Advance(TimeSpan.FromSeconds(6.9));
        Assert.Equal(0, budget.GetRemainingSeconds());
    }

    [Fact]
    public void HasRemainingExpiresAtExactActiveTimeBoundaryAndExcludesPausedTime()
    {
        var clock = new ManualTimeProvider();
        var budget = new ChatTurnTimeBudget(TimeSpan.FromSeconds(10), clock);

        clock.Advance(TimeSpan.FromMilliseconds(9_999));
        Assert.True(budget.HasRemaining);
        Assert.Equal(1, budget.GetRemainingSeconds());

        budget.SetPaused(true);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(budget.HasRemaining);

        budget.SetPaused(false);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(budget.HasRemaining);
        Assert.Equal(0, budget.GetRemainingSeconds());
    }

    [Fact]
    public void ConstructorRejectsNonPositiveBudgets()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChatTurnTimeBudget(TimeSpan.Zero, new ManualTimeProvider()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChatTurnTimeBudget(TimeSpan.FromSeconds(-1), new ManualTimeProvider()));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public void Advance(TimeSpan amount)
            => Interlocked.Add(ref _timestamp, amount.Ticks);
    }
}
