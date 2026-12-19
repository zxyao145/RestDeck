using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RestDeck.Services;

public sealed partial class AppStore
{
    public const int SchedulerIntervalSeconds = 30;

    /// <summary>A slot due longer ago than this (the app was asleep or busy) is skipped, never caught up.</summary>
    public static readonly TimeSpan MissedWindow = TimeSpan.FromMinutes(2);

    /// <summary>Each valid plan's next slot, with the cron it was computed from so an edited cron is recomputed and an unchanged one is not pushed.</summary>
    readonly Dictionary<string, (string Cron, DateTimeOffset Due)> _due = new();

    /// <summary>Starts the 30 s tick; it reschedules itself, so one pending timer exists at a time.</summary>
    void ArmScheduler()
    {
        if (Scheduler is null) return;
        Schedule(TimeSpan.FromSeconds(SchedulerIntervalSeconds), TimerCallback);
    }

    void TimerCallback()
    {
        try { SchedulerTick(); }
        finally { ArmScheduler(); }
    }

    /// <summary>Runs every plan whose slot has come, unless it was missed by more than <see cref="MissedWindow"/>; then moves it to its next slot.</summary>
    public void SchedulerTick()
    {
        var now = _now();
        foreach (var plan in _config.Plans.ToArray())
        {
            if (!_due.TryGetValue(plan.Id ?? string.Empty, out var entry) || now < entry.Due) continue;
            // Advance first, so a slot never fires twice even if the run below throws.
            if (CronSchedule.Next(plan.Cron, now, TimeZoneInfo.Local) is { } next) _due[plan.Id ?? string.Empty] = (plan.Cron, next);
            else _due.Remove(plan.Id ?? string.Empty);
            if (now - entry.Due > MissedWindow) continue;
            try { RunPlan(plan.Id!, scheduled: true); }
            catch (Exception ex) { Toast($"计划 {plan.Name} 启动失败：{ex.Message}", ToastTone.Amber); }
        }
        RebuildPlans();
    }

    /// <summary>Drops deleted and invalid plans, and (re)computes the slot of new plans and plans whose cron changed.</summary>
    void RefreshSchedule()
    {
        var now = _now();
        var ids = _config.Plans.Select(p => p.Id ?? string.Empty).ToHashSet();
        foreach (string gone in _due.Keys.Where(k => !ids.Contains(k)).ToArray()) _due.Remove(gone);
        foreach (var plan in _config.Plans)
        {
            if (_due.TryGetValue(plan.Id ?? string.Empty, out var entry) && entry.Cron == plan.Cron) continue;
            if (CronSchedule.Next(plan.Cron, now, TimeZoneInfo.Local) is { } next) _due[plan.Id ?? string.Empty] = (plan.Cron, next);
            else _due.Remove(plan.Id ?? string.Empty);
        }
    }

    string NextRunText(PlanConfig plan) =>
        _due.TryGetValue(plan.Id ?? string.Empty, out var entry)
            ? entry.Due.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "Cron 无效";
}
