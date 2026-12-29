using Attic.Core.Activity;

namespace Attic.Core.Tests;

public sealed class TransferTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(double seconds) => now += TimeSpan.FromSeconds(seconds);
    }

    [Fact]
    public void TimeLeftComesFromTheLastFewSeconds()
    {
        var clock = new Clock();
        using var transfer = new TransferMonitor(clock).Begin(TransferDirection.Download, "Movie.mov", 10_000);
        clock.Advance(1);
        transfer.Report(100);
        Assert.Null(transfer.TimeRemaining); // Too soon to say.
        clock.Advance(3);
        transfer.Report(400);
        Assert.Equal(96, transfer.TimeRemaining!.Value.TotalSeconds, 3);
        // Faster now: the slow start drops out of the average.
        for (var second = 1; second <= 27; second++)
        {
            clock.Advance(1);
            transfer.Report(400 + second * 200);
        }
        Assert.Equal(21, transfer.TimeRemaining!.Value.TotalSeconds, 3);
        clock.Advance(16);
        Assert.Null(transfer.TimeRemaining); // Stalled.
    }

    [Fact]
    public void SlowChunksStillGiveATime()
    {
        var clock = new Clock();
        using var transfer = new TransferMonitor(clock).Begin(TransferDirection.Upload, "Backup.zip", 80_000);
        for (var chunk = 1; chunk <= 5; chunk++)
        {
            clock.Advance(20); // Longer than the window.
            transfer.Report(chunk * 8_000);
            Assert.Equal((80_000 - chunk * 8_000) / 400.0, transfer.TimeRemaining!.Value.TotalSeconds, 3);
        }
    }

    [Theory]
    [InlineData(2, "A few seconds left")]
    [InlineData(41, "45 sec left")]
    [InlineData(56, "1 min left")]
    [InlineData(100, "2 min left")]
    [InlineData(3_600, "1 hr left")]
    [InlineData(5_400, "1 hr 30 min left")]
    [InlineData(100_000, "More than a day left")]
    public void TimeLeftReads(int seconds, string expected) => Assert.Equal(expected, TimeLeft.Text(TimeSpan.FromSeconds(seconds)));
}
