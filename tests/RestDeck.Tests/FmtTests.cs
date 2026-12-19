using RestDeck.Services;

namespace RestDeck.Tests;

public class FmtTests
{
    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(512L, "512 B")]
    [InlineData(1536L, "1.5 KiB")]
    [InlineData(33_984_102L, "32.4 MiB")]
    [InlineData(6_893_422_182L, "6.42 GiB")]
    [InlineData(-2_297_757_696L, "-2.14 GiB")]
    public void Bytes_uses_binary_units(long n, string expected) => Assert.Equal(expected, Fmt.Bytes(n));

    [Fact]
    public void Duration_switches_units()
    {
        Assert.Equal("14.2s", Fmt.Duration(TimeSpan.FromSeconds(14.23)));
        Assert.Equal("1m 18s", Fmt.Duration(TimeSpan.FromSeconds(78)));
        Assert.Equal("2h 05m", Fmt.Duration(TimeSpan.FromMinutes(125)));
    }

    [Fact]
    public void Relative_time_in_chinese()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("刚刚", Fmt.Relative(now.AddSeconds(-30), now));
        Assert.Equal("12 分钟前", Fmt.Relative(now.AddMinutes(-12), now));
        Assert.Equal("5 小时前", Fmt.Relative(now.AddHours(-5), now));
        Assert.Equal("3 天前", Fmt.Relative(now.AddDays(-3), now));
    }

    [Fact]
    public void LocalTime_round_trips()
    {
        var t = new DateTimeOffset(2026, 12, 18, 23, 8, 46, TimeSpan.FromHours(-8));
        Assert.Equal(t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), Fmt.LocalTime(t));
        Assert.Equal(Fmt.LocalTime(t), Fmt.LocalTime(Fmt.ParseLocalTime(Fmt.LocalTime(t))));
    }

    [Fact]
    public void Eta_formats_minutes_and_hours()
    {
        Assert.Equal("00:09", Fmt.Eta(9));
        Assert.Equal("1:02:03", Fmt.Eta(3723));
    }
}
