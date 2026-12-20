using RestDeck.Models;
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
    public void Task_size_prefers_the_backup_summary_over_live_progress()
    {
        Assert.Equal("18.40 GiB · +124.6 MiB",
            Fmt.TaskSize(new TaskStats(4, 12, 1842, 86, "124.6 MiB", "18.40 GiB", 19_756_849_562, 0, BytesDone: 5, TotalBytes: 10)));
        Assert.Equal("7.36 GiB / 18.41 GiB", Fmt.TaskSize(new TaskStats(0, 0, 0, 0, "-", "-", BytesDone: 7_907_000_000, TotalBytes: 19_768_000_000)));
        Assert.Null(Fmt.TaskSize(new TaskStats(0, 0, 0, 0, "-", "-")));
    }

    [Fact]
    public void Eta_formats_minutes_and_hours()
    {
        Assert.Equal("00:09", Fmt.Eta(9));
        Assert.Equal("1:02:03", Fmt.Eta(3723));
    }

    [Fact]
    public void Eta_beyond_the_timespan_range_does_not_throw()
    {
        // restic's ETA is elapsed / done × remaining: a few bytes done early in a long backup puts it past TimeSpan.MaxValue.
        Assert.Equal("277777777:46:40", Fmt.Eta(1e12));
        Assert.NotEmpty(Fmt.Eta(1.8e19));
    }
}
