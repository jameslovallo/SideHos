using SideHos.Core.Formatting;

namespace SideHos.Core.Tests;

public sealed class TimeFormatterTests
{
    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(9.99, "0:09")]
    [InlineData(59.999, "0:59")]
    [InlineData(60, "1:00")]
    [InlineData(75.4, "1:15")]
    [InlineData(599, "9:59")]
    [InlineData(600, "10:00")]
    [InlineData(3599, "59:59")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3661.8, "1:01:01")]
    [InlineData(86399, "23:59:59")]
    public void Format_Seconds_ReturnsClockString(double seconds, string expected)
    {
        Assert.Equal(expected, TimeFormatter.Format(seconds));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Format_InvalidSeconds_ReturnsPlaceholder(double seconds)
    {
        Assert.Equal("--:--", TimeFormatter.Format(seconds));
    }

    [Fact]
    public void Format_NullTimeSpan_ReturnsPlaceholder()
    {
        Assert.Equal("--:--", TimeFormatter.Format((TimeSpan?)null));
    }

    [Fact]
    public void Format_TimeSpan_UsesSameRules()
    {
        Assert.Equal("1:30", TimeFormatter.Format(TimeSpan.FromSeconds(90)));
        Assert.Equal("--:--", TimeFormatter.Format(TimeSpan.FromSeconds(-5)));
    }
}
