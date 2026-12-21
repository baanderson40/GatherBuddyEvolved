using GatherBuddy.Time;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public class BitfieldUptimeTests
{
    private const long Hour = EorzeaTimeStampExtensions.MillisecondsPerEorzeaHour;

    // Eorzea hour `hour` (of day `day`), plus extra real milliseconds into that hour.
    private static TimeStamp At(int hour, long extraMs = 0, int day = 10)
        => new((day * 24L + hour) * Hour + extraMs);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ActiveWindowKeepsItsOriginalOpeningAndClose(int hour)
    {
        var uptime = BitfieldUptime.FromHours(1, 4);
        var window = uptime.NextUptime(At(hour, 5000));
        Assert.Equal(At(1).Time, window.Start.Time);
        Assert.Equal(At(4).Time, window.End.Time);
    }

    [Fact]
    public void WindowAcrossMidnightIsContinuousOnBothSides()
    {
        var uptime = BitfieldUptime.FromHours(23, 2);
        var before = uptime.NextUptime(At(23, 100, day: 10));
        var after = uptime.NextUptime(At(0, 100, day: 11));
        Assert.Equal(At(23, day: 10).Time, before.Start.Time);
        Assert.Equal(At(2, day: 11).Time, before.End.Time);
        Assert.Equal(before, after);
    }

    [Fact]
    public void ExactCloseFindsTheNextWindow()
    {
        var uptime = BitfieldUptime.FromHours(1, 4);
        var window = uptime.NextUptime(At(4));
        Assert.Equal(At(1, day: 11).Time, window.Start.Time);
    }

    [Fact]
    public void FutureWindowIsUnchanged()
    {
        var window = BitfieldUptime.FromHours(5, 8).NextUptime(At(2, 1000));
        Assert.Equal(At(5).Time, window.Start.Time);
        Assert.Equal(At(8).Time, window.End.Time);
    }

    [Fact]
    public void SeparateWindowsDoNotMerge()
    {
        var uptime = BitfieldUptime.Combine(BitfieldUptime.FromHours(1, 3), BitfieldUptime.FromHours(5, 7));
        var window = uptime.NextUptime(At(6, 10));
        Assert.Equal(At(5).Time, window.Start.Time);
        Assert.Equal(At(7).Time, window.End.Time);
    }

    [Fact]
    public void AlwaysUpIsStillAlways()
        => Assert.Equal(TimeInterval.Always, BitfieldUptime.AllHours.NextUptime(At(3)));
}
