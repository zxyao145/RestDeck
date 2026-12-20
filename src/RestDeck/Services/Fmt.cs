using System;
using System.Globalization;
using RestDeck.Models;

namespace RestDeck.Services;

public static class Fmt
{
    const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Bytes(long bytes)
    {
        var sign = bytes < 0 ? "-" : "";
        var v = Math.Abs((double)bytes);
        if (v < 1024) return $"{sign}{v.ToString("0", Inv)} B";
        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < units.Length - 1);
        var fmt = i < 2 ? "0.0" : "0.00";
        return $"{sign}{v.ToString(fmt, Inv)} {units[i]}";
    }

    /// <summary>A task's size for the history list: a finished backup's total and what it added, else restic's last progress; null when restic reported neither.</summary>
    public static string? TaskSize(TaskStats s) =>
        s.ProcessedBytes > 0 ? $"{Bytes(s.ProcessedBytes)} · +{s.DataAdded}"
        : s.TotalBytes > 0 ? $"{Bytes(s.BytesDone)} / {Bytes(s.TotalBytes)}"
        : null;

    public static string Duration(TimeSpan d)
    {
        if (d.TotalSeconds < 60) return $"{d.TotalSeconds.ToString("0.0", Inv)}s";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes}m {d.Seconds:00}s";
        return $"{(int)d.TotalHours}h {d.Minutes:00}m";
    }

    public static string Relative(DateTimeOffset at, DateTimeOffset now)
    {
        var d = now - at;
        if (d.TotalMinutes < 1) return "刚刚";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} 分钟前";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} 小时前";
        return $"{(int)d.TotalDays} 天前";
    }

    public static string LocalTime(DateTimeOffset t) => t.ToLocalTime().ToString(TimeFormat, Inv);

    public static DateTimeOffset ParseLocalTime(string s)
    {
        var local = DateTime.ParseExact(s, TimeFormat, Inv, DateTimeStyles.None);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    /// <summary>
    /// Never throws: restic's seconds_remaining (elapsed / done × remaining) can be far past TimeSpan's range, so this
    /// does not go through TimeSpan.
    /// </summary>
    public static string Eta(double seconds)
    {
        double total = Math.Floor(Math.Max(0, seconds));
        double hours = Math.Floor(total / 3600);
        int minutes = (int)(total % 3600 / 60), secs = (int)(total % 60);
        return hours >= 1
            ? $"{hours.ToString("0", Inv)}:{minutes:00}:{secs:00}"
            : $"{minutes:00}:{secs:00}";
    }
}
