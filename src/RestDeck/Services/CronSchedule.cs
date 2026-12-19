using System;
using Cronos;

namespace RestDeck.Services;

/// <summary>Standard 5-field cron expressions, evaluated in a time zone.</summary>
public static class CronSchedule
{
    /// <summary>The first occurrence strictly after <paramref name="after"/>; null when the expression is invalid or never occurs.</summary>
    public static DateTimeOffset? Next(string cron, DateTimeOffset after, TimeZoneInfo zone)
    {
        try { return CronExpression.Parse(cron, CronFormat.Standard).GetNextOccurrence(after, zone); }
        catch (CronFormatException) { return null; }
        catch (ArgumentNullException) { return null; }
    }

    public static bool IsValid(string cron)
    {
        try { CronExpression.Parse(cron, CronFormat.Standard); return true; }
        catch (CronFormatException) { return false; }
        catch (ArgumentNullException) { return false; }
    }
}
