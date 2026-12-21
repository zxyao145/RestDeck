using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>One bar pair of the overview chart; both heights are percentages of the tallest raw bar.</summary>
public sealed record ChartBar(string Label, int RawPct, int DedupPct, TaskRecord Run);

public sealed record OverviewSummary(
    string DedupValue, string DedupDelta, string RawSubtext,
    int SnapshotTotal, string SnapshotDelta, string LatestSnapshot,
    int PlanCount, int UnhealthyPlans, string NextRun,
    string CheckValue, string CheckDelta, string CheckSubtext,
    IReadOnlyList<ChartBar> Chart)
{
    public string PlanHealthValue => $"{PlanCount - UnhealthyPlans} / {PlanCount}";
    public string PlanHealthDelta => UnhealthyPlans == 0 ? "全部正常" : $"{UnhealthyPlans} 个异常";
}

public sealed partial class AppStore
{
    const int ChartRuns = 7;

    /// <summary>The overview KPIs and chart for the current repository context.</summary>
    public OverviewSummary Overview()
    {
        var repos = FilteredRepos();
        var plans = FilteredPlans();
        var tasks = FilteredTasks();
        var now = _now();

        double dedup = repos.Sum(r => r.DedupSizeGB);
        double raw = repos.Sum(r => r.RawSizeGB);
        double uncompressed = repos.Sum(r => r.UncompressedGB);
        string dedupRate = raw > 0 ? RestDeck.Ui.Fixed(Math.Clamp((1 - dedup / raw) * 100, 0, 100), 1) + "%" : "-";
        string saved = uncompressed > 0 ? RestDeck.Ui.Fixed(Math.Clamp((1 - dedup / uncompressed) * 100, 0, 100), 0) + "%" : "-";

        string latest = "无";
        var snapshotTimes = FilteredSnapshots().Select(s => TryParseTime(s.Time)).OfType<DateTimeOffset>().ToList();
        if (snapshotTimes.Count > 0) latest = Fmt.Relative(snapshotTimes.Max(), now);

        int unhealthy = plans.Count(p => PlanStatusInScope(p) is not ("ok" or "never"));
        var dues = plans.Select(p => _due.TryGetValue(p.Id ?? string.Empty, out var e) ? (DateTimeOffset?)e.Due : null).OfType<DateTimeOffset>().ToList();
        string nextRun = dues.Count > 0 ? dues.Min().ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "无";

        var check = tasks.FirstOrDefault(t => t.Type == "check" && t.Status != JobStatus.Running);
        string checkValue = "从未校验", checkDelta = "-", checkSub = "建议定期执行 Check";
        if (check is not null)
        {
            (checkValue, checkDelta) = check.Status switch
            {
                JobStatus.Success => ("通过", "0 错误"),
                JobStatus.Warning => ("有警告", "有警告"),
                JobStatus.Cancelled => ("已停止", "-"),
                _ => ("失败", "发现错误"),
            };
            var at = TryParseTime(check.Time);
            var subset = check.Command.Split(' ').FirstOrDefault(a => a.StartsWith("--read-data-subset=", StringComparison.Ordinal));
            checkSub = string.Join(" · ", new[] { at is { } t ? Fmt.Relative(t, now) : null, subset }.OfType<string>());
        }

        var bars = tasks.Where(t => t.Type == "backup" && t.Status is JobStatus.Success or JobStatus.Warning)
            .Take(ChartRuns).Reverse().ToList();
        long max = bars.Count == 0 ? 0 : bars.Max(t => t.Stats.ProcessedBytes);
        int Pct(long v) => max <= 0 ? 0 : (int)Math.Clamp(Math.Round(v * 100.0 / max), 0, 100);
        var chart = bars.Select(t => new ChartBar(
            TryParseTime(t.Time)?.ToString("MM/dd", CultureInfo.InvariantCulture) ?? "-",
            Pct(t.Stats.ProcessedBytes), Pct(t.Stats.AddedPackedBytes), t)).ToList();

        return new OverviewSummary(
            RestDeck.Ui.Fixed(dedup, 1) + " GB", "去重率 " + dedupRate, $"原始数据 {RestDeck.Ui.Fixed(raw, 2)} GB · 压缩节省 {saved}",
            repos.Sum(r => r.SnapshotsCount), $"跨 {repos.Count} 个仓库", "最新快照: " + latest,
            plans.Count, unhealthy, "下次执行: " + nextRun,
            checkValue, checkDelta, checkSub, chart);
    }

    static DateTimeOffset? TryParseTime(string s)
    {
        try { return Fmt.ParseLocalTime(s); }
        catch (FormatException) { return null; }
    }
}
