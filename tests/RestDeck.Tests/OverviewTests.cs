using System.Globalization;
using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class OverviewTests
{
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");

    static DateTimeOffset Local(int y, int mo, int d, int h, int min, int s = 0)
    {
        var dt = new DateTime(y, mo, d, h, min, s, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    static PlanConfig Plan(string id, string cron = "0 2 * * *") =>
        new(id, id, ["r1"], ["/src"], [], cron, new Retention(5, 0, 0, 0), []);

    static Repository Repo(string id, double raw, double dedup, double uncompressed, int snaps) =>
        new(id, id, id, "Local", "/tmp/" + id, "", "", false, raw, dedup, 0, snaps, "", uncompressed);

    static TaskRecord Task(string id, string type, JobStatus status, string time, string? planId = null, long processed = 0, long added = 0, string command = "restic") =>
        new(id, type, planId ?? type, "r1", status, time, "1s", "", command,
            new TaskStats(0, 0, 0, 0, "", "", processed, added), "", planId);

    static readonly DateTimeOffset Now = Local(2026, 12, 19, 12, 0);

    [Fact]
    public void Overview_tolerates_a_plan_with_a_null_id()
    {
        var (s, _, _, _) = StoreFactory.Create(new AppConfig("h", null, [R1], [Plan(null!)], []), null, () => Now);
        Assert.Equal("1 / 1", s.Overview().PlanHealthValue);
    }

    [Fact]
    public void Overview_with_no_data()
    {
        var (s, _, _, _) = StoreFactory.Create(AppConfig.Empty("h"), null, () => Now);
        var o = s.Overview();
        Assert.Equal("0.0 GB", o.DedupValue);
        Assert.Equal("去重率 -", o.DedupDelta);
        Assert.Equal("原始数据 0.00 GB · 压缩节省 -", o.RawSubtext);
        Assert.Equal(0, o.SnapshotTotal);
        Assert.Equal("最新快照: 无", o.LatestSnapshot);
        Assert.Equal("0 / 0", o.PlanHealthValue);
        Assert.Equal("全部正常", o.PlanHealthDelta);
        Assert.Equal("下次执行: 无", o.NextRun);
        Assert.Equal("从未校验", o.CheckValue);
        Assert.Equal("-", o.CheckDelta);
        Assert.Equal("建议定期执行 Check", o.CheckSubtext);
        Assert.Empty(o.Chart);
    }

    [Fact]
    public void Overview_aggregates_repos()
    {
        var (s, _, _, _) = StoreFactory.Create(AppConfig.Empty("h"), null, () => Now);
        s.Repos.Value = [Repo("a", 10, 1, 2, 3), Repo("b", 10, 2, 4, 4)];
        var o = s.Overview();
        Assert.Equal("3.0 GB", o.DedupValue);
        Assert.Equal("去重率 85.0%", o.DedupDelta);
        Assert.Equal("原始数据 20.00 GB · 压缩节省 50%", o.RawSubtext);
        Assert.Equal(7, o.SnapshotTotal);
        Assert.Equal("跨 2 个仓库", o.SnapshotDelta);
    }

    [Fact]
    public void Latest_snapshot_is_the_newest_time_relative_to_now()
    {
        var (s, _, _, _) = StoreFactory.Create(AppConfig.Empty("h"), null, () => Now);
        s.Snapshots.Value =
        [
            new("old", "r1", "2026-12-17 08:00:00", "h", [], [], "1 B"),
            new("new", "r1", "2026-12-19 11:30:00", "h", [], [], "1 B"),
        ];
        Assert.Equal("最新快照: 30 分钟前", s.Overview().LatestSnapshot);
    }

    [Fact]
    public void Plan_health_counts_the_scope_status_of_multi_repo_plans()
    {
        var r2 = new RepoConfig("r2", "Local", "/tmp/r2", "pw");
        var tasks = new[]
        {
            Task("t2", "backup", JobStatus.Failed, "2026-12-19 10:00:00", planId: "p1") with { Repo = "r2" },
            Task("t1", "backup", JobStatus.Success, "2026-12-19 09:00:00", planId: "p1"),
        };
        var (s, _, _, _) = StoreFactory.Create(new AppConfig("h", null, [R1, r2], [Plan("p1") with { Repos = ["r1", "r2"] }], []), tasks, () => Now);
        Assert.Equal("0 / 1", s.Overview().PlanHealthValue);
        s.SelectedRepo.Value = "r1";
        Assert.Equal("1 / 1", s.Overview().PlanHealthValue);
    }

    [Fact]
    public void Plan_health_and_check()
    {
        var tasks = new[]
        {
            Task("t2", "check", JobStatus.Failed, "2026-12-19 10:00:00", command: "restic check --read-data-subset=5%"),
            Task("t1", "backup", JobStatus.Failed, "2026-12-18 02:00:00", planId: "p1"),
        };
        var (s, _, _, _) = StoreFactory.Create(new AppConfig("h", null, [R1], [Plan("p1"), Plan("p2", "30 3 * * *")], []), tasks, () => Now);
        var o = s.Overview();
        Assert.Equal("1 / 2", o.PlanHealthValue);
        Assert.Equal("1 个异常", o.PlanHealthDelta);
        Assert.Equal("下次执行: " + Local(2026, 12, 20, 2, 0).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), o.NextRun);
        Assert.Equal("失败", o.CheckValue);
        Assert.Equal("发现错误", o.CheckDelta);
        Assert.Equal("2 小时前 · --read-data-subset=5%", o.CheckSubtext);
    }

    [Fact]
    public void Successful_check_reports_zero_errors()
    {
        var (s, _, _, _) = StoreFactory.Create(AppConfig.Empty("h"), [Task("t", "check", JobStatus.Success, "2026-12-17 12:00:00")], () => Now);
        var o = s.Overview();
        Assert.Equal("通过", o.CheckValue);
        Assert.Equal("0 错误", o.CheckDelta);
        Assert.Equal("2 天前", o.CheckSubtext);
    }

    [Fact]
    public void Chart_uses_last_seven_backups()
    {
        // newest first, as the store keeps them; the oldest three of ten fall outside the seven shown (and the oldest one failed)
        var tasks = Enumerable.Range(1, 10).Select(d =>
            Task("t" + d, "backup", d == 10 ? JobStatus.Failed : JobStatus.Success, $"2026-12-{(11 - d):00} 02:00:00",
                 processed: d == 4 ? 1000 : 100 * d, added: d == 4 ? 250 : 10)).ToList();
        var (s, _, _, _) = StoreFactory.Create(AppConfig.Empty("h"), tasks, () => Now);
        var chart = s.Overview().Chart;
        Assert.Equal(7, chart.Count);
        Assert.Equal(["12/04", "12/05", "12/06", "12/07", "12/08", "12/09", "12/10"], chart.Select(c => c.Label));
        Assert.Equal(100, chart.Single(c => c.Label == "12/07").RawPct);
        Assert.Equal(25, chart.Single(c => c.Label == "12/07").DedupPct);
        Assert.All(chart, c => Assert.InRange(c.RawPct, 0, 100));
    }
}
