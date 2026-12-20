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

    static PlanConfig Plan(string id, string name, string repo = "r1", string[]? paths = null, string[]? excludes = null, Retention? keep = null) =>
        new(id, name, repo, paths ?? ["/src"], excludes ?? [], "0 2 * * *", keep ?? new Retention(5, 0, 0, 0), []);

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

    static TaskRecord Task(string id, string? planId, JobStatus status, string time) =>
        new(id, "backup", "docs", "r1", status, time, "1.0s", "0 B", "restic backup", new TaskStats(0, 0, 0, 0, "0 B", "0 B"), "", planId);

    [Fact]
    public void New_plan_draft_defaults()
    {
        var (s, _, _) = Create([R1, R2], []);
        s.OpenPlanEditor();

        var d = s.PlanEditor.Value!;
        Assert.True(d.IsNew);
        Assert.StartsWith("plan-", d.Id);
        Assert.Equal(("", "r1", "", "", "", "0 2 * * *"), (d.Name, d.Repo, d.Paths, d.Excludes, d.Tags, d.Cron));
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

        Assert.Equal("请填写计划名称", Save(d => d with { Name = "  ", Paths = "/a" }));
        Assert.Equal("计划名称已存在", Save(d => d with { Name = " docs " }));
        Assert.Equal("请选择目标仓库", Save(d => d with { Name = "etc", Repo = "gone" }));
        Assert.Equal("请至少填写一个源路径", Save(d => d with { Repo = "r1", Paths = " \n " }));
        Assert.Equal("源路径必须是绝对路径或以 ~/ 开头：docs", Save(d => d with { Paths = "/etc\ndocs" }));
        Assert.Single(config.Config.Plans); // nothing was saved

        s.EditPlan(d => d with { Paths = "/etc\n~/notes" });
        Assert.Null(s.PlanEditor.Value!.Error); // an edit clears the stale message

        Assert.Null(Save(d => d with { Cron = "not a cron" })); // an invalid cron still saves
        Assert.Null(s.PlanEditor.Value);
        var saved = config.Config.Plans[^1];
        Assert.Equal(("etc", "r1", "not a cron"), (saved.Name, saved.Repo, saved.Cron));
        Assert.Equal(["/etc", "~/notes"], saved.Paths);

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
        s.EditPlan(d => d with { Name = "docs", Paths = "/docs", Tags = tags });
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
        s.EditPlan(d => d with { Name = " photos ", Paths = "~/Pictures\n/Volumes/x", Excludes = "*.tmp", Tags = "a, b", KeepLast = 3 });
        s.SavePlan();

        var saved = Assert.Single(config.Config.Plans);
        Assert.Equal((id, "photos", "r1", "0 2 * * *", new Retention(3, 7, 4, 12)), (saved.Id, saved.Name, saved.Repo, saved.Cron, saved.Retention));
        Assert.Equal(["~/Pictures", "/Volumes/x"], saved.Paths);
        Assert.Equal(["*.tmp"], saved.Excludes);
        Assert.Equal(["a", "b"], saved.Tags);
        Assert.Equal([id], s.Plans.Value.Select(p => p.Id));
        Assert.Contains("备份计划 photos 已保存", Toasts(s));

        s.OpenPlanEditor(id);
        var edit = s.PlanEditor.Value!;
        Assert.Equal((id, false, "photos", "~/Pictures\n/Volumes/x", "a, b"), (edit.Id, edit.IsNew, edit.Name, edit.Paths, edit.Tags));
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
        var (s, runner, _) = Create([R1], [Plan("p1", "docs", paths: ["~/Docs", "/etc"], keep: new Retention(5, 7, 0, 0))]);
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(Lines: [SummaryLine]) : new FakeReply(Stdout: "removed 1 snapshot\n");

        Assert.True(s.RunPlan("p1"));
        await s.WhenIdle();

        var calls = JobCalls(runner);
        Assert.Equal(2, calls.Count);
        var backup = calls[0];
        Assert.Equal(["-r", "/tmp/r1", "backup", Path.Combine(ResticCli.Home, "Docs"), "/etc"], backup.Args.Take(5));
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
        Assert.Equal(("backup --dry-run", (string?)null, "docs", "r1", JobStatus.Success), (t.Type, t.PlanId, t.Plan, t.Repo, t.Status));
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
        Assert.Equal(("ok", "刚刚"), (p1.Status, p1.LastRun));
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
        Assert.Equal(("never", "从未执行"), (p1.Status, p1.LastRun));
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
    public async Task Queued_run_fails_when_the_plan_moved_to_another_repo()
    {
        var (s, runner, _) = Create([R1, R2], [Plan("p1", "docs")]);
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.True(s.RunPlan("p1", scheduled: true));

        s.OpenPlanEditor("p1");
        s.EditPlan(d => d with { Repo = "r2" });
        s.SavePlan();

        runner.Hold = false;
        runner.Release(); // the check
        await s.WhenIdle();

        Assert.Equal(["check"], JobCalls(runner).Select(c => c.Args[2]));
        var t = s.Tasks.Value[0];
        Assert.Equal(("p1", JobStatus.Failed), (t.PlanId, t.Status));
        Assert.Contains("计划的目标仓库已更改，请重新执行", t.Logs);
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
            Name = "my docs", Repo = "r2", Paths = "~/Documents/我的 文件\n/etc", Excludes = "*.log\n!keep.log", Tags = "docs, mac",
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
        Assert.Equal(("failed", "2 小时前"), (p1.Status, p1.LastRun));
        var p2 = s.Plans.Value.Single(p => p.Id == "p2");
        Assert.Equal(("never", "从未执行"), (p2.Status, p2.LastRun));

        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(3) : new FakeReply();
        s.RunPlan("p2");
        await s.WhenIdle();
        p2 = s.Plans.Value.Single(p => p.Id == "p2");
        Assert.Equal(("warning", "刚刚"), (p2.Status, p2.LastRun));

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
        s.EditPlan(d => d with { Name = "b", Paths = "/b" });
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
        s.PlanPreview(new PlanDraft("plan-1", true, "", "gone", "", "", "", "0 2 * * *", 5, 7, 4, 12));

        Assert.Null(s.PlanEditor.Value);
        Assert.Empty(JobCalls(runner));
        Assert.Contains("当前范围内没有备份计划，请先创建", Toasts(s));
        Assert.Contains("请先添加仓库", Toasts(s));
        Assert.Contains("请先在左侧选择一个仓库", Toasts(s));
    }
}
