using RestDeck.Models;
using RestDeck.Services;
using static RestDeck.Tests.ResticJsonTests;

namespace RestDeck.Tests;

public class PlanTests
{
    const string Host = "host-a";
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");
    static readonly RepoConfig R2 = new("r2", "Local", "/tmp/r2", "pw");
    static readonly RepoConfig R3 = new("r3", "Local", "/tmp/r3", "pw");

    static PlanConfig Plan(string id, string name, string repo = "r1", string[]? paths = null, string[]? excludes = null, Retention? keep = null,
        string[]? repos = null) =>
        new(id, name, repos ?? [repo], paths ?? [FixtureHostPath.FromRoot("/src")], excludes ?? [], "0 2 * * *", keep ?? new Retention(5, 0, 0, 0), []);

    static (AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config) Create(
        IReadOnlyList<RepoConfig> repos, IReadOnlyList<PlanConfig> plans, IReadOnlyList<string>? globals = null,
        IReadOnlyList<TaskRecord>? tasks = null, Func<DateTimeOffset>? now = null)
    {
        var (store, runner, config, _) = StoreFactory.Create(new AppConfig(Host, null, repos, plans, globals ?? []), tasks, now);
        return (store, runner, config);
    }

    /// <summary>Calls made by jobs; the read-only <c>--no-lock</c> calls are repo refreshes, which every finished job triggers.</summary>
    static List<ResticCall> JobCalls(FakeResticRunner runner) =>
        runner.Calls.Where(c => !c.Call.Args.Contains("--no-lock")).Select(c => c.Call).ToList();

    /// <summary>The value after <paramref name="flag"/>.</summary>
    static string After(ResticCall call, string flag) => call.Args[call.Args.ToList().IndexOf(flag) + 1];

    static IEnumerable<string?> Toasts(AppStore s) => s.Toasts.Peek().Select(t => t.Title);

    static TaskRecord Task(string id, string? planId, JobStatus status, string time, string repo = "r1", string type = "backup", string dataAdded = "0 B") =>
        new(id, type, "docs", repo, status, time, "1.0s", dataAdded, "restic backup", new TaskStats(0, 0, 0, 0, dataAdded, "0 B"), "", planId);

    /// <summary>"&lt;repo path&gt; &lt;subcommand&gt;" of each job call, in order.</summary>
    static List<string> RepoCalls(FakeResticRunner runner) => JobCalls(runner).Select(c => c.Args[1] + " " + c.Args[2]).ToList();

    [Fact]
    public void New_plan_draft_defaults()
    {
        var (s, _, _) = Create([R1, R2], []);
        s.OpenPlanEditor();

        var d = s.PlanEditor.Value!;
        Assert.True(d.IsNew);
        Assert.StartsWith("plan-", d.Id);
        Assert.Equal(("", "", "", "", "0 2 * * *"), (d.Name, d.Paths, d.Excludes, d.Tags, d.Cron));
        Assert.Equal(["r1"], d.Repos);
        Assert.Equal((5, 7, 4, 12), (d.KeepLast, d.KeepDaily, d.KeepWeekly, d.KeepMonthly));
        Assert.Null(d.Error);

        var (empty, _, _) = Create([], []);
        empty.OpenPlanEditor();
        Assert.Null(empty.PlanEditor.Value);
        Assert.Contains("请先添加仓库", Toasts(empty));
    }

    [Fact]
    public void Save_validation_messages()
    {
        var (s, _, config) = Create([R1], [Plan("p1", "Docs")]);
        s.OpenPlanEditor();
        string? Save(Func<PlanDraft, PlanDraft> change)
        {
            s.EditPlan(change);
            s.SavePlan();
            return s.PlanEditor.Value?.Error;
        }

        Assert.Equal("请填写计划名称", Save(d => d with { Name = "  ", Paths = FixtureHostPath.FromRoot("/a") }));
        Assert.Equal("计划名称已存在", Save(d => d with { Name = " docs " }));
        Assert.Equal("请选择目标仓库", Save(d => d with { Name = "etc", Repos = ["gone"] }));
        Assert.Equal("请至少填写一个源路径", Save(d => d with { Repos = ["r1"], Paths = " \n " }));
        Assert.Equal("源路径必须是绝对路径或以 ~/ 开头：docs", Save(d => d with { Paths = $"{FixtureHostPath.FromRoot("/etc")}\ndocs" }));
        Assert.Single(config.Config.Plans); // nothing was saved

        s.EditPlan(d => d with { Paths = $"{FixtureHostPath.FromRoot("/etc")}\n~/notes" });
        Assert.Null(s.PlanEditor.Value!.Error); // an edit clears the stale message

        Assert.Null(Save(d => d with { Cron = "not a cron" })); // an invalid cron still saves
        Assert.Null(s.PlanEditor.Value);
        var saved = config.Config.Plans[^1];
        Assert.Equal(("etc", "not a cron"), (saved.Name, saved.Cron));
        Assert.Equal(["r1"], saved.Repos);
        Assert.Equal([FixtureHostPath.FromRoot("/etc"), "~/notes"], saved.Paths);

        s.OpenPlanEditor("p1"); // a plan keeps its own name when edited
        s.EditPlan(d => d with { Name = "DOCS" });
        s.SavePlan();
        Assert.Null(s.PlanEditor.Value);
        Assert.Equal(["DOCS", "etc"], config.Config.Plans.Select(p => p.Name));
    }

    [Theory]
    [InlineData("docs, restdeck-plan=plan-123")]
    [InlineData("docs,x,restdeck-plan=plan-123")]
    [InlineData("docs,   restdeck-plan=plan-123  ")]
    public void Reserved_plan_tag_is_rejected(string tags)
    {
        var (s, _, config) = Create([R1], []);
        s.OpenPlanEditor();
        s.EditPlan(d => d with { Name = "docs", Paths = FixtureHostPath.FromRoot("/docs"), Tags = tags });
        s.SavePlan();
        Assert.Equal("标签不能以 restdeck-plan= 开头（该前缀保留给 RestDeck）", s.PlanEditor.Value!.Error);
        Assert.Empty(config.Config.Plans);

        s.EditPlan(d => d with { Tags = "docs, plan-123" });
        s.SavePlan();
        Assert.Null(s.PlanEditor.Value);
        Assert.Equal(["docs", "plan-123"], config.Config.Plans[0].Tags);
    }

    [Theory]
    [InlineData("restdeck-plan=p2")]
    [InlineData("x, restdeck-plan=p2")] // restic splits a --tag value on commas and trims the pieces
    [InlineData(" restdeck-plan=p2")]
    public async Task Reserved_tag_in_config_fails_the_run_before_restic(string tag)
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs") with { Tags = [tag] }, Plan("p2", "photos")]);

        Assert.True(s.RunPlan("p1"));
        await s.WhenIdle();

        Assert.Empty(JobCalls(runner));
        var t = s.Tasks.Value[0];
        Assert.Equal(("p1", JobStatus.Failed), (t.PlanId, t.Status));
        Assert.Contains("标签不能以 restdeck-plan= 开头（该前缀保留给 RestDeck）", t.Logs);
    }

    [Fact]
    public void Save_persists_and_delete_confirms()
    {
        var (s, _, config) = Create([R1], []);
        s.OpenPlanEditor();
        string id = s.PlanEditor.Value!.Id;
        s.EditPlan(d => d with { Name = " photos ", Paths = $"~/Pictures\n{FixtureHostPath.FromRoot("/Volumes/x")}", Excludes = "*.tmp", Tags = "a, b", KeepLast = 3 });
        s.SavePlan();

        var saved = Assert.Single(config.Config.Plans);
        Assert.Equal((id, "photos", "0 2 * * *", new Retention(3, 7, 4, 12)), (saved.Id, saved.Name, saved.Cron, saved.Retention));
        Assert.Equal(["r1"], saved.Repos);
        Assert.Equal(["~/Pictures", FixtureHostPath.FromRoot("/Volumes/x")], saved.Paths);
        Assert.Equal(["*.tmp"], saved.Excludes);
        Assert.Equal(["a", "b"], saved.Tags);
        Assert.Equal([id], s.Plans.Value.Select(p => p.Id));
        Assert.Contains("备份计划 photos 已保存", Toasts(s));

        s.OpenPlanEditor(id);
        var edit = s.PlanEditor.Value!;
        Assert.Equal((id, false, "photos", $"~/Pictures\n{FixtureHostPath.FromRoot("/Volumes/x")}", "a, b"), (edit.Id, edit.IsNew, edit.Name, edit.Paths, edit.Tags));
        s.PlanEditor.Value = null;

        s.DeletePlan(id);
        Assert.Single(config.Config.Plans); // nothing happens until confirmed
        Assert.Contains("已产生的快照会保留", s.Confirm.Value!.Message);
        s.AcceptConfirm();
        Assert.Empty(config.Config.Plans);
        Assert.Empty(s.Plans.Value);
        Assert.Contains("备份计划 photos 已删除", Toasts(s));
    }

    [Fact]
    public async Task Delete_drops_queued_runs()
    {
        var (s, runner, config) = Create([R1], [Plan("p1", "docs"), Plan("p2", "photos")]);
        runner.Hold = true;
        Assert.True(s.RunPlan("p2"));
        Assert.True(s.RunPlan("p1", scheduled: true));
        Assert.Equal(1, s.QueueLength.Value);

        s.DeletePlan("p1");
        s.AcceptConfirm();
        Assert.Equal(0, s.QueueLength.Value);

        s.DeletePlan("p2"); // the running plan's job is not affected and ends normally
        s.AcceptConfirm();
        Assert.Empty(config.Config.Plans);

        runner.Release(); // p2's backup
        runner.Release(); // p2's forget
        await s.WhenIdle();

        Assert.Equal(["backup", "forget"], JobCalls(runner).Select(c => c.Args[2]));
        Assert.DoesNotContain(JobCalls(runner), c => c.Args.Contains("restdeck-plan=p1"));
        var t = Assert.Single(s.Tasks.Value);
        Assert.Equal(("p2", JobStatus.Success), (t.PlanId, t.Status));
    }

    [Fact]
    public async Task Run_plan_backs_up_then_forgets_with_plan_tag()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs", paths: ["~/Docs", FixtureHostPath.FromRoot("/etc")], keep: new Retention(5, 7, 0, 0))]);
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(Lines: [SummaryLine]) : new FakeReply(Stdout: "removed 1 snapshot\n");

        Assert.True(s.RunPlan("p1"));
        await s.WhenIdle();

        var calls = JobCalls(runner);
        Assert.Equal(2, calls.Count);
        var backup = calls[0];
        Assert.Equal(["-r", "/tmp/r1", "backup", Path.Combine(ResticCli.Home, "Docs"), FixtureHostPath.FromRoot("/etc")], backup.Args.Take(5));
        Assert.DoesNotContain("~/Docs", backup.Args);
        Assert.Equal("restdeck-plan=p1", After(backup, "--tag"));
        Assert.Equal(Host, After(backup, "--host"));
        Assert.Equal("--json", backup.Args[^1]);
        Assert.Equal(["-r", "/tmp/r1", "forget", "--tag", "restdeck-plan=p1", "--keep-last", "5", "--keep-daily", "7", "--prune"], calls[1].Args);

        var t = Assert.Single(s.Tasks.Value);
        Assert.Equal(("backup", "p1", "docs", "r1", JobStatus.Success), (t.Type, t.PlanId, t.Plan, t.Repo, t.Status));
        Assert.Equal(backup.Display + "\n" + calls[1].Display, t.Command);
        Assert.Contains("snapshot 7cd18ce9 saved", t.Logs);
        Assert.Contains("removed 1 snapshot", t.Logs);
    }

    [Fact]
    public async Task Dry_run_backs_up_with_dry_run_and_never_forgets()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs", keep: new Retention(5, 7, 0, 0))]);
        runner.Respond = _ => new FakeReply(Lines: [DryRunSummaryLine]);

        Assert.True(s.DryRunPlan("p1"));
        await s.WhenIdle();

        var backup = Assert.Single(JobCalls(runner));
        Assert.Equal("backup", backup.Args[2]);
        Assert.Contains("--dry-run", backup.Args);
        Assert.Equal("restdeck-plan=p1", After(backup, "--tag"));

        var t = Assert.Single(s.Tasks.Value);
        Assert.Equal(("backup --dry-run", "p1", "docs", "r1", JobStatus.Success), (t.Type, t.PlanId, t.Plan, t.Repo, t.Status)); // in the plan's history
        Assert.Equal(backup.Display, t.Command);
        Assert.Contains("Would add to the repository: 5.96 GiB", t.Logs);
        Assert.DoesNotContain("saved", t.Logs); // restic reports a snapshot id for a dry run too
        Assert.Equal(12369159991, t.Stats.ProcessedBytes);
    }

    [Fact]
    public async Task Dry_run_is_not_a_run_of_the_plan()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c => c.Args.Contains("--dry-run") ? new FakeReply(Lines: [DryRunSummaryLine])
            : c.Args.Contains("backup") ? new FakeReply(Lines: [SummaryLine]) : new FakeReply();
        runner.Hold = true;

        Assert.True(s.DryRunPlan("p1"));
        Assert.True(s.RunPlan("p1", scheduled: true)); // a scheduled run queues behind the dry run instead of being skipped as a duplicate
        Assert.Equal(1, s.QueueLength.Value);
        for (int i = 0; i < 3; i++) runner.Release(); // dry-run backup, backup, forget
        await s.WhenIdle();

        Assert.Equal(["backup --dry-run", "backup"], s.Tasks.Value.Reverse().Select(t => t.Type));
        var p1 = s.Plans.Value.Single();
        Assert.Equal(("ok", "刚刚"), (p1.Status, p1.Repos.Single().LastRun));
        Assert.Single(s.Overview().Chart); // the chart shows the real backup only
    }

    [Fact]
    public async Task Dry_run_alone_leaves_the_plan_never_run()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = _ => new FakeReply(Lines: [DryRunSummaryLine]);

        s.DryRunPlan("p1");
        await s.WhenIdle();

        var p1 = s.Plans.Value.Single();
        Assert.Equal(("never", "从未执行"), (p1.Status, p1.Repos.Single().LastRun));
        Assert.Empty(s.Overview().Chart);
    }

    [Fact]
    public async Task Exit_3_skips_forget()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(3, Lines: [ErrorLine, SummaryLine]) : new FakeReply();

        s.RunPlan("p1");
        await s.WhenIdle();

        Assert.Equal(["backup"], JobCalls(runner).Select(c => c.Args[2]));
        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Warning, t.Status);
        Assert.Contains("备份有文件无法读取（退出码 3），本次跳过保留策略清理", t.Logs);
        Assert.DoesNotContain("forget", t.Command);
    }

    [Theory]
    [InlineData(1, JobStatus.Failed)]
    [InlineData(130, JobStatus.Cancelled)]
    public async Task Failed_or_interrupted_backup_never_forgets(int exit, JobStatus status)
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(exit, Stderr: "Fatal: something broke") : new FakeReply();

        s.RunPlan("p1");
        await s.WhenIdle();

        Assert.Equal(["backup"], JobCalls(runner).Select(c => c.Args[2]));
        Assert.Equal(status, s.Tasks.Value[0].Status);
    }

    [Fact]
    public async Task Stop_after_backup_prevents_the_forget()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c =>
        {
            if (c.Args.Contains("backup")) s.StopActiveJob(); // the stop lands after restic exits 0, before forget starts
            return new FakeReply();
        };

        s.RunPlan("p1");
        await s.WhenIdle();

        Assert.Equal(["backup"], JobCalls(runner).Select(c => c.Args[2]));
        Assert.Equal(JobStatus.Cancelled, s.Tasks.Value[0].Status);
    }

    [Theory]
    [InlineData("p1", true)]    // a copy-pasted plan block: both plans write the same scope tag
    [InlineData("p1,x", false)] // restic stores --tag "restdeck-plan=p1,x" as [restdeck-plan=p1, x]
    [InlineData("p1 ", false)]  // restic trims "restdeck-plan=p1 " to restdeck-plan=p1
    [InlineData("p 1", false)]
    public async Task Aliasing_plan_id_fails_before_any_restic_call(string id, bool duplicate)
    {
        PlanConfig[] plans = duplicate ? [Plan(id, "docs"), Plan(id, "copy", paths: ["/copy"])] : [Plan(id, "docs")];
        var (s, runner, _) = Create([R1], plans);

        Assert.True(s.RunPlan(id));
        await s.WhenIdle();

        Assert.Empty(JobCalls(runner));
        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Failed, t.Status);
        Assert.Contains("计划 docs 的 ID 无效或重复，请修改 config.json 后再执行", t.Logs);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)] // a plan block without "id" in config.json loads with a null id; its card passes that null
    public async Task Unsafe_plan_id_backs_up_but_skips_the_forget(string? id)
    {
        // Its backup tag is "restdeck-plan=" alone, which no valid plan's forget selects.
        var (s, runner, _) = Create([R1], [Plan(id!, "docs")]);

        Assert.True(s.RunPlan(id!));
        await s.WhenIdle();

        Assert.Equal(["backup"], JobCalls(runner).Select(c => c.Args[2]));
        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Warning, t.Status);
        Assert.Contains("计划 docs 的 ID 无效或重复，已跳过保留策略清理", t.Logs);
    }

    [Fact]
    public async Task Queued_run_uses_the_retention_saved_when_it_starts()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.True(s.RunPlan("p1", scheduled: true));

        s.OpenPlanEditor("p1"); // the user drops the policy while the run waits
        s.EditPlan(d => d with { KeepLast = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0 });
        s.SavePlan();

        runner.Hold = false;
        runner.Release(); // the check
        await s.WhenIdle();

        Assert.Equal(["check", "backup"], JobCalls(runner).Select(c => c.Args[2]));
        Assert.Equal(("p1", JobStatus.Success), (s.Tasks.Value[0].PlanId, s.Tasks.Value[0].Status));
    }

    [Fact]
    public async Task Queued_job_for_a_repo_removed_from_the_plan_is_cancelled()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])]);
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.True(s.RunPlan("p1", scheduled: true));
        Assert.Equal(2, s.QueueLength.Value);

        s.OpenPlanEditor("p1");
        s.EditPlan(d => d with { Repos = ["r1"] });
        s.SavePlan();

        runner.Hold = false;
        runner.Release(); // the check
        await s.WhenIdle();

        Assert.Equal(["/tmp/r1 check", "/tmp/r1 backup", "/tmp/r1 forget"], RepoCalls(runner));
        var t = s.Tasks.Value[0];
        Assert.Equal(("r2", "p1", JobStatus.Cancelled), (t.Repo, t.PlanId, t.Status));
        Assert.Contains("计划已不再备份到仓库 r2，任务取消", t.Logs);
    }

    [Fact]
    public async Task Run_now_queues_one_job_per_repo_in_config_order()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r2", "r1"])]);
        runner.Hold = true;

        Assert.True(s.RunPlan("p1"));
        Assert.Equal(1, s.QueueLength.Value);
        for (int i = 0; i < 4; i++) runner.Release(); // backup + forget on each repo
        await s.WhenIdle();

        Assert.Equal(["/tmp/r1 backup", "/tmp/r1 forget", "/tmp/r2 backup", "/tmp/r2 forget"], RepoCalls(runner));
        Assert.All(JobCalls(runner), c => Assert.Contains("restdeck-plan=p1", c.Args));
        Assert.Equal([("r2", JobStatus.Success), ("r1", JobStatus.Success)], s.Tasks.Value.Select(t => (t.Repo, t.Status)));
        Assert.All(s.Tasks.Value, t => Assert.Equal(("p1", "backup"), (t.PlanId, t.Type)));
    }

    [Fact]
    public async Task One_repo_failing_does_not_affect_the_other()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])]);
        runner.Respond = c => c.Args[1] == "/tmp/r1" && c.Args.Contains("backup") ? new FakeReply(1, Stderr: "Fatal: unable to open repository") : new FakeReply();

        Assert.True(s.RunPlan("p1"));
        await s.WhenIdle();

        Assert.Equal(["/tmp/r1 backup", "/tmp/r2 backup", "/tmp/r2 forget"], RepoCalls(runner)); // no forget on the failed repo
        Assert.Equal([("r2", JobStatus.Success), ("r1", JobStatus.Failed)], s.Tasks.Value.Select(t => (t.Repo, t.Status)));
        var rows = s.Plans.Value.Single().Repos;
        Assert.Equal([("r1", "failed"), ("r2", "ok")], rows.Select(r => (r.RepoId, r.Status)));
    }

    [Fact]
    public async Task Stopping_one_repo_does_not_cancel_the_next()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])]);
        runner.Hold = true;

        Assert.True(s.RunPlan("p1"));
        s.StopActiveJob(); // the r1 backup
        // A release before the cancelled wait has unwound would be handed to it (SemaphoreSlim removes a cancelled waiter
        // asynchronously): wait until the r1 call has ended, then let the r2 backup + forget through.
        for (int i = 0; i < 500 && runner.CancelledCalls.Count == 0; i++) await System.Threading.Tasks.Task.Delay(10);
        for (int i = 0; i < 2; i++) runner.Release();
        await s.WhenIdle();

        Assert.Equal([("r2", JobStatus.Success), ("r1", JobStatus.Cancelled)], s.Tasks.Value.Select(t => (t.Repo, t.Status)));
        Assert.Equal(["/tmp/r1 backup", "/tmp/r2 backup", "/tmp/r2 forget"], RepoCalls(runner));
    }

    [Fact]
    public async Task Missing_repo_fails_only_its_own_job()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs", repos: ["gone", "r1"])]); // a hand-edited config

        Assert.True(s.RunPlan("p1"));
        await s.WhenIdle();

        Assert.Equal([("gone", JobStatus.Failed), ("r1", JobStatus.Success)], s.Tasks.Value.Select(t => (t.Repo, t.Status)));
        Assert.Contains("仓库 gone 不存在", s.Tasks.Value[0].Logs);
        Assert.Equal(["/tmp/r1 backup", "/tmp/r1 forget"], RepoCalls(runner));
    }

    [Fact]
    public async Task Scheduled_run_skips_only_the_busy_repo()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])]);
        runner.Hold = true;

        Assert.True(s.RunPlan("p1", onlyRepo: "r1"));
        Assert.True(s.RunPlan("p1", scheduled: true)); // r1 is running: only r2 is queued
        Assert.Equal(1, s.QueueLength.Value);
        Assert.False(s.RunPlan("p1", scheduled: true)); // r1 running and r2 queued: nothing new
        Assert.Equal(1, s.QueueLength.Value);
        for (int i = 0; i < 4; i++) runner.Release();
        await s.WhenIdle();

        Assert.Equal(["r2", "r1"], s.Tasks.Value.Select(t => t.Repo));
    }

    [Fact]
    public async Task Quick_backup_in_repo_scope_runs_only_that_repo()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"]), Plan("p2", "photos", "r1")]);

        s.SelectedRepo.Value = "r2";
        s.TriggerQuickBackup();
        await s.WhenIdle();
        var t = Assert.Single(s.Tasks.Value);
        Assert.Equal(("p1", "r2"), (t.PlanId, t.Repo));

        s.SelectedRepo.Value = "all";
        s.TriggerQuickBackup();
        await s.WhenIdle();
        Assert.Equal([("p2", "r1"), ("p1", "r2"), ("p1", "r1"), ("p1", "r2")], s.Tasks.Value.Select(x => (x.PlanId!, x.Repo)));
    }

    [Fact]
    public void Plan_card_rows_and_worst_status()
    {
        var now = Fmt.ParseLocalTime("2026-12-18 12:00:00");
        var (s, _, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])],
            tasks:
            [
                Task("t4", "p1", JobStatus.Failed, "2026-12-18 11:30:00", repo: "r1", type: "backup --dry-run"), // a dry run is not a run
                Task("t3", "p1", JobStatus.Failed, "2026-12-18 10:00:00", repo: "r2"),
                Task("t2", "p1", JobStatus.Success, "2026-12-18 09:00:00", repo: "r1", dataAdded: "120 MiB"),
                Task("t1", "p1", JobStatus.Success, "2026-12-17 09:00:00", repo: "r2"),
            ],
            now: () => now);

        var p = s.Plans.Value.Single();
        Assert.Equal("failed", p.Status);
        Assert.Equal([new PlanRepoStatus("r1", "ok", "3 小时前", "t2", "120 MiB"), new PlanRepoStatus("r2", "failed", "2 小时前", "t3", "0 B")], p.Repos);
        Assert.Equal(p.Repos, s.PlanRows(p));
        Assert.Equal("failed", s.PlanStatusInScope(p));

        s.SelectedRepo.Value = "r1";
        Assert.Equal(["r1"], s.PlanRows(p).Select(r => r.RepoId));
        Assert.Equal("ok", s.PlanStatusInScope(p));
    }

    [Fact]
    public void Plan_card_row_for_a_repo_never_run()
    {
        var (s, _, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])],
            tasks: [Task("t1", "p1", JobStatus.Warning, "2026-12-18 09:00:00", repo: "r1")]);
        var p = s.Plans.Value.Single();
        Assert.Equal(new PlanRepoStatus("r2", "never", "从未执行", null, ""), p.Repos[1]);
        Assert.Equal("warning", p.Status); // warning beats never
    }

    [Fact]
    public async Task A_stopped_run_reads_stopped_on_its_card_row()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c =>
        {
            if (c.Args.Contains("backup")) s.StopActiveJob();
            return new FakeReply();
        };
        s.RunPlan("p1");
        await s.WhenIdle();

        var p = s.Plans.Value.Single();
        Assert.Equal("stopped", p.Repos.Single().Status);
        Assert.Equal("stopped", p.Status);
    }

    [Fact]
    public void Stopped_ranks_with_warning_below_failed()
    {
        var (s, _, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])],
            tasks: [Task("t2", "p1", JobStatus.Cancelled, "2026-12-18 10:00:00", repo: "r2"), Task("t1", "p1", JobStatus.Failed, "2026-12-18 09:00:00")]);
        Assert.Equal("failed", s.Plans.Value.Single().Status);
    }

    [Fact]
    public void A_plan_without_repos_says_so_and_does_not_block_quick_backup()
    {
        var (s, runner, _) = Create([R1], [Plan("p0", "empty", repos: []), Plan("p1", "docs")]); // a hand-edited config

        Assert.False(s.RunPlan("p0"));
        Assert.Contains("计划 empty 没有目标仓库，请编辑计划后再执行", Toasts(s));

        s.TriggerQuickBackup();
        var t = Assert.Single(s.Tasks.Value);
        Assert.Equal("p1", t.PlanId);
    }

    [Fact]
    public async Task Delete_drops_queued_dry_runs()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])]);
        runner.Hold = true;
        Assert.True(s.DryRunPlan("p1")); // r1 runs, r2 waits
        Assert.Equal(1, s.QueueLength.Value);

        s.DeletePlan("p1");
        s.AcceptConfirm();
        Assert.Equal(0, s.QueueLength.Value);

        runner.Release();
        await s.WhenIdle();
        Assert.Equal(["r1"], s.Tasks.Value.Select(x => x.Repo));
    }

    [Fact]
    public async Task Dry_run_of_a_two_repo_plan_runs_on_each_repo()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs", repos: ["r1", "r2"])]);
        runner.Respond = _ => new FakeReply(Lines: [DryRunSummaryLine]);
        Assert.True(s.DryRunPlan("p1"));
        await s.WhenIdle();

        Assert.Equal(["/tmp/r1 backup", "/tmp/r2 backup"], RepoCalls(runner));
        Assert.All(JobCalls(runner), c => Assert.Contains("--dry-run", c.Args));
        Assert.All(s.Tasks.Value, t => Assert.Equal(("backup --dry-run", "p1"), (t.Type, t.PlanId)));
    }

    [Fact]
    public void Editor_multi_repo_save_preview_and_validation()
    {
        var (s, _, config) = Create([R1, R2], []);
        s.OpenPlanEditor();
        s.EditPlan(d => d with { Name = "docs", Paths = FixtureHostPath.FromRoot("/a"), Repos = [] });
        s.SavePlan();
        Assert.Equal("请选择目标仓库", s.PlanEditor.Value!.Error);

        s.EditPlan(d => d with { Repos = ["r2", "r1"] });
        string preview = s.PlanPreview(s.PlanEditor.Value!);
        Assert.StartsWith("# → r1\n", preview);
        Assert.Contains("\n\n# → r2\n", preview);
        Assert.Contains("-r /tmp/r2 backup", preview);

        s.SavePlan();
        var saved = Assert.Single(config.Config.Plans);
        Assert.Equal(["r1", "r2"], saved.Repos); // config order, not click order
        s.OpenPlanEditor(saved.Id);
        Assert.Equal(["r1", "r2"], s.PlanEditor.Value!.Repos);
    }

    [Fact]
    public async Task Queued_run_of_a_plan_gone_from_the_config_is_cancelled()
    {
        // DeletePlan drops queued runs; this covers a plan that leaves the config any other way while its run waits.
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.True(s.RunPlan("p1", scheduled: true));

        s.UpdateConfig(c => c with { Plans = [] });

        runner.Hold = false;
        runner.Release(); // the check
        await s.WhenIdle();

        Assert.Equal(["check"], JobCalls(runner).Select(c => c.Args[2]));
        var t = s.Tasks.Value[0];
        Assert.Equal(("p1", JobStatus.Cancelled), (t.PlanId, t.Status));
        Assert.Contains("计划已删除，任务取消", t.Logs);
    }

    [Fact]
    public async Task Failed_forget_is_warning()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c => c.Args.Contains("forget")
            ? new FakeReply(1, Stderr: "Fatal: unable to create lock in backend: repository is already locked")
            : new FakeReply(Lines: [SummaryLine]);

        s.RunPlan("p1");
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Warning, t.Status);
        Assert.Contains("Fatal: unable to create lock in backend: repository is already locked", t.Logs);
        Assert.Equal(["backup", "forget"], JobCalls(runner).Select(c => c.Args[2]));
    }

    [Fact]
    public async Task Line_RestDeck_cannot_handle_does_not_skip_the_forget()
    {
        // The forget follows restic's exit code, not RestDeck's handling of its output.
        var (s, runner, _) = Create([R1], [Plan("p1", "docs")]);
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(Lines: [UnhandledLine, SummaryLine]) : new FakeReply();

        s.RunPlan("p1");
        await s.WhenIdle();

        Assert.Equal(["backup", "forget"], JobCalls(runner).Select(c => c.Args[2]));
        Assert.Equal(JobStatus.Warning, s.Tasks.Value[0].Status);
    }

    [Fact]
    public async Task Exclude_file_written_when_needed()
    {
        var (s, runner, config) = Create([R1],
            [Plan("p1", "my docs", excludes: ["*.log", "dist/", "build/"]), Plan("p2", "small", excludes: ["*.log"])],
            globals: ["# junk", ".DS_Store", "*.tmp", "node_modules"]);

        s.RunPlan("p1");
        await s.WhenIdle();
        s.RunPlan("p2");
        await s.WhenIdle();

        const string file = "/mem/excludes/my-docs.exclude";
        Assert.Equal([file], config.ExcludeFiles.Keys);
        Assert.Equal(".DS_Store\n*.tmp\nnode_modules\n*.log\ndist/\nbuild/\n", config.ExcludeFiles[file]);

        var backups = JobCalls(runner).Where(c => c.Args[2] == "backup").ToList();
        Assert.Equal(file, After(backups[0], "--exclude-file"));
        Assert.DoesNotContain("--exclude", backups[0].Args);
        Assert.DoesNotContain("--exclude-file", backups[1].Args); // 4 rules stay inline
        Assert.Equal(4, backups[1].Args.Count(a => a == "--exclude"));
    }

    [Fact]
    public async Task Leading_tilde_in_exclude_rules_is_expanded_in_preview_and_run()
    {
        // restic does not expand ~ in --exclude patterns, so "~/Library/Caches" would never match.
        string home = ResticCli.Home;
        var (s, runner, config) = Create([R1],
            [Plan("p1", "inline", excludes: ["~/Library/Caches"]), Plan("p2", "file", excludes: ["!~/.Trash/keep", "a~/b", "~"])],
            globals: ["~/.Trash", "# ~/comment"]);

        s.OpenPlanEditor("p1");
        string preview = s.PlanPreview(s.PlanEditor.Value!);
        s.PlanEditor.Value = null;
        s.RunPlan("p1");
        await s.WhenIdle();
        s.RunPlan("p2");
        await s.WhenIdle();

        var backups = JobCalls(runner).Where(c => c.Args[2] == "backup").ToList();
        Assert.Equal([home + "/.Trash", home + "/Library/Caches"],
            backups[0].Args.Select((a, i) => (a, i)).Where(x => x.a == "--exclude").Select(x => backups[0].Args[x.i + 1]));
        Assert.Contains(backups[0].Display, preview.Replace(" \\\n  ", " "));
        Assert.Equal($"{home}/.Trash\n!{home}/.Trash/keep\na~/b\n~\n", config.ExcludeFiles["/mem/excludes/file.exclude"]);
    }

    [Fact]
    public async Task Preview_matches_executed_command()
    {
        var (s, runner, _) = Create([R1, R2], [], globals: [".DS_Store", "*.tmp", "node_modules", ".cache"]);
        s.OpenPlanEditor();
        s.EditPlan(d => d with
        {
            Name = "my docs", Repos = ["r2"], Paths = $"~/Documents/我的 文件\n{FixtureHostPath.FromRoot("/etc")}", Excludes = "*.log\n!keep.log", Tags = "docs, mac",
            KeepLast = 3, KeepDaily = 0,
        });
        string preview = s.PlanPreview(s.PlanEditor.Value!);
        string id = s.PlanEditor.Value!.Id;
        s.SavePlan();

        s.RunPlan(id);
        await s.WhenIdle();

        var calls = JobCalls(runner);
        Assert.Equal(2, calls.Count);
        Assert.Contains(calls[0].Display, preview.Replace(" \\\n  ", " ")); // the preview wraps the backup one flag per line
        Assert.Contains("\n" + calls[1].Display, preview);
        Assert.Contains($"restdeck-plan={id}", calls[1].Args);
        Assert.Contains(Path.Combine(ResticCli.Home, "Documents", "我的 文件"), calls[0].Args);
        Assert.Contains("--host host-a", preview);
    }

    [Fact]
    public async Task Quick_backup_scope()
    {
        var (s, runner, _) = Create([R1, R2, R3], [Plan("p1", "docs", "r1"), Plan("p2", "photos", "r2")]);
        runner.Hold = true;

        s.TriggerQuickBackup(); // "all": every plan, the first now and the rest queued
        Assert.Equal(1, s.QueueLength.Value);
        Assert.Equal("p1", Assert.Single(s.Tasks.Value).PlanId);
        for (int i = 0; i < 4; i++) runner.Release(); // backup + forget of each plan
        await s.WhenIdle();
        Assert.Equal(["p2", "p1"], s.Tasks.Value.Select(t => t.PlanId));

        runner.Hold = false;
        runner.Calls.Clear();
        s.SelectedRepo.Value = "r2";
        s.TriggerQuickBackup();
        await s.WhenIdle();
        Assert.Equal(0, s.QueueLength.Value);
        Assert.All(JobCalls(runner), c => Assert.Equal("restdeck-plan=p2", After(c, "--tag")));
        Assert.Equal(2, JobCalls(runner).Count);

        runner.Calls.Clear();
        s.SelectedRepo.Value = "r3";
        s.TriggerQuickBackup();
        Assert.Contains("当前范围内没有备份计划，请先创建", Toasts(s));
        Assert.Empty(JobCalls(runner));
    }

    [Fact]
    public async Task Policy_prune_requires_single_repo()
    {
        var (s, runner, _) = Create([R1, R2],
            [Plan("p1", "docs", "r1"), Plan("p0", "no-policy", "r1", keep: new Retention(0, 0, 0, 0)), Plan("p2", "photos", "r1", keep: new Retention(0, 7, 4, 0)), Plan("p3", "other", "r2")]);

        Assert.False(s.CanRunPolicyPrune);
        s.RunPolicyPrune();
        Assert.Contains("请先在左侧选择一个仓库", Toasts(s));
        Assert.Empty(JobCalls(runner));
        Assert.Empty(s.Tasks.Value);

        s.SelectedRepo.Value = "r1";
        Assert.True(s.CanRunPolicyPrune);
        s.RunPolicyPrune();
        await s.WhenIdle();

        Assert.Equal(
        [
            "-r /tmp/r1 forget --tag restdeck-plan=p1 --keep-last 5",
            "-r /tmp/r1 forget --tag restdeck-plan=p2 --keep-daily 7 --keep-weekly 4",
            "-r /tmp/r1 prune",
        ], JobCalls(runner).Select(c => string.Join(' ', c.Args)));
        var t = Assert.Single(s.Tasks.Value);
        Assert.Equal(("r1", JobStatus.Success), (t.Repo, t.Status));
    }

    [Fact]
    public async Task Policy_prune_skips_unsafe_plan_ids_and_goes_on()
    {
        var (s, runner, _) = Create([R1],
            [Plan("p1", "docs"), Plan("a,b", "bad"), Plan("p3", "dup-1"), Plan("p3", "dup-2"), Plan(null!, "no-id"), Plan("p2", "photos")]);
        s.SelectedRepo.Value = "r1";

        s.RunPolicyPrune();
        await s.WhenIdle();

        Assert.Equal(
        [
            "-r /tmp/r1 forget --tag restdeck-plan=p1 --keep-last 5",
            "-r /tmp/r1 forget --tag restdeck-plan=p2 --keep-last 5",
            "-r /tmp/r1 prune",
        ], JobCalls(runner).Select(c => string.Join(' ', c.Args)));
        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Warning, t.Status);
        Assert.Contains("计划 bad 的 ID 无效或重复，已跳过保留策略清理", t.Logs);
        Assert.Contains("计划 dup-1 的 ID 无效或重复，已跳过保留策略清理", t.Logs);
        Assert.Contains("计划 dup-2 的 ID 无效或重复，已跳过保留策略清理", t.Logs);
        Assert.Contains("计划 no-id 的 ID 无效或重复，已跳过保留策略清理", t.Logs);
    }

    [Fact]
    public async Task Policy_prune_stops_at_a_failed_forget()
    {
        var (s, runner, _) = Create([R1], [Plan("p1", "docs"), Plan("p2", "photos")]);
        runner.Respond = c => c.Args.Contains("restdeck-plan=p1") ? new FakeReply(1, Stderr: "Fatal: repository is already locked") : new FakeReply();
        s.SelectedRepo.Value = "r1";

        s.RunPolicyPrune();
        await s.WhenIdle();

        Assert.Equal(["forget"], JobCalls(runner).Select(c => c.Args[2]));
        Assert.Equal(JobStatus.Failed, s.Tasks.Value[0].Status);
    }

    [Fact]
    public async Task Plan_status_from_last_task()
    {
        var now = Fmt.ParseLocalTime("2026-12-18 12:00:00");
        var (s, runner, _) = Create([R1], [Plan("p1", "docs"), Plan("p2", "photos")],
            tasks:
            [
                Task("t3", null, JobStatus.Success, "2026-12-18 11:00:00"), // a policy prune belongs to no plan
                Task("t2", "p1", JobStatus.Failed, "2026-12-18 10:00:00"),
                Task("t1", "p1", JobStatus.Success, "2026-12-17 02:00:00"),
            ],
            now: () => now);

        var p1 = s.Plans.Value.Single(p => p.Id == "p1");
        Assert.Equal(("failed", "2 小时前"), (p1.Status, p1.Repos.Single().LastRun));
        var p2 = s.Plans.Value.Single(p => p.Id == "p2");
        Assert.Equal(("never", "从未执行"), (p2.Status, p2.Repos.Single().LastRun));

        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(3) : new FakeReply();
        s.RunPlan("p2");
        await s.WhenIdle();
        p2 = s.Plans.Value.Single(p => p.Id == "p2");
        Assert.Equal(("warning", "刚刚"), (p2.Status, p2.Repos.Single().LastRun));

        runner.Respond = _ => new FakeReply();
        s.RunPlan("p1");
        await s.WhenIdle();
        Assert.Equal("ok", s.Plans.Value.Single(p => p.Id == "p1").Status);
    }

    [Fact]
    public void Plan_ids_are_unique_with_a_frozen_clock()
    {
        var at = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);
        long ms = at.ToUnixTimeMilliseconds();
        var (s, _, config) = Create([R1], [Plan($"plan-{ms}", "a")], now: () => at);

        s.OpenPlanEditor();
        Assert.Equal($"plan-{ms + 1}", s.PlanEditor.Value!.Id);
        s.EditPlan(d => d with { Name = "b", Paths = FixtureHostPath.FromRoot("/b") });
        s.SavePlan();

        s.OpenPlanEditor();
        Assert.Equal($"plan-{ms + 2}", s.PlanEditor.Value!.Id);
        Assert.Equal([$"plan-{ms}", $"plan-{ms + 1}"], config.Config.Plans.Select(p => p.Id));
    }

    [Fact]
    public void Empty_state_actions_do_not_throw()
    {
        var (s, runner, _, _) = StoreFactory.Create();

        s.TriggerQuickBackup();
        s.OpenPlanEditor();
        s.RunPolicyPrune();
        s.PlanPreview(new PlanDraft("plan-1", true, "", ["gone"], "", "", "", "0 2 * * *", 5, 7, 4, 12));

        Assert.Null(s.PlanEditor.Value);
        Assert.Empty(JobCalls(runner));
        Assert.Contains("当前范围内没有备份计划，请先创建", Toasts(s));
        Assert.Contains("请先添加仓库", Toasts(s));
        Assert.Contains("请先在左侧选择一个仓库", Toasts(s));
    }
}
