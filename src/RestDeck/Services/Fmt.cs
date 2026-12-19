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

    public static string Eta(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }
}
