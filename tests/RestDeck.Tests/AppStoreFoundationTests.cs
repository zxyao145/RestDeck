using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class AppStoreFoundationTests
{
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");
    static readonly PlanConfig P1 = new("p1", "docs", ["r1"], ["/Users/me/Docs"], ["*.tmp"], "0 2 * * *", new Retention(5, 7, 4, 12), ["docs"]);

    static AppConfig Config(string? resticPath = null, IReadOnlyList<string>? globalExcludes = null) =>
        new("host-a", resticPath, [R1], [P1], globalExcludes ?? []);

    static TaskRecord Task(string id, JobStatus status) =>
        new(id, "backup", "docs", "r1", status, "2026-12-18 02:00:00", "1.0s", "0 B", "restic backup", new TaskStats(0, 0, 0, 0, "0 B", "0 B"), "line 1\nline 2");

    /// <summary>A config store whose load reports a warning, like a corrupt config that was moved aside.</summary>
    sealed class WarningConfigStore(MemoryConfigStore inner, string warning) : IConfigStore
    {
        public (AppConfig Config, string? Warning) LoadConfig() => (inner.LoadConfig().Config, warning);
        public void SaveConfig(AppConfig config) => inner.SaveConfig(config);
        public IReadOnlyList<TaskRecord> LoadTasks() => inner.LoadTasks();
        public void SaveTasks(IReadOnlyList<TaskRecord> newestFirst) => inner.SaveTasks(newestFirst);
        public string ExcludeFilePath(string planName) => inner.ExcludeFilePath(planName);
        public string WriteExcludeFile(string planName, IReadOnlyList<string> rules) => inner.WriteExcludeFile(planName, rules);
    }

    [Fact]
    public void Start_loads_config_and_tasks()
    {
        // Refresh is held so the repo is seen as Start leaves it: loading.
        var s = new AppStore(new MemoryConfigStore(Config("/opt/restic", [".git"]), [Task("t1", JobStatus.Success)]), new FakeResticRunner { HoldRefresh = true },
            () => new DateTimeOffset(new DateTime(2026, 12, 18, 1, 0, 0, DateTimeKind.Local)));
        s.Start();

        Assert.Equal(["r1"], s.Repos.Value.Select(r => r.Id));
        Assert.Equal(["p1"], s.Plans.Value.Select(p => p.Id));
        Assert.Single(s.Tasks.Value);
        Assert.Null(s.SelectedTaskId.Value);
        Assert.Equal([".git"], s.GlobalExcludes.Value);
        Assert.Equal("/opt/restic", s.ResticPathOverride);
        Assert.False(s.ResticMissing.Value);

        var repo = s.Repos.Value[0];
        Assert.Equal(("r1", "r1 (Local)", "Local", "/tmp/r1"), (repo.Name, repo.Label, repo.Type, repo.Uri));
        Assert.Equal(("AES-256 + Poly1305", "-", "从未校验", true), (repo.Encryption, repo.Compression, repo.LastCheck, repo.Loading));

        var plan = s.Plans.Value[0];
        Assert.Equal(("docs", "0 2 * * *", "每天 02:00 执行"), (plan.Name, plan.Cron, plan.CronHuman));
        Assert.Equal(["r1"], plan.Repos.Select(r => r.RepoId));
        Assert.Equal(["/Users/me/Docs"], plan.Paths);
        Assert.Equal(["*.tmp"], plan.Excludes);
        Assert.Equal(["docs"], plan.Tags);
        Assert.Equal(new Retention(5, 7, 4, 12), plan.Retention);
        Assert.Equal(("never", "从未执行", "12-18 02:00"), (plan.Status, plan.Repos[0].LastRun, plan.NextRun));
    }

    [Fact]
    public void Start_marks_interrupted_running_tasks_failed()
    {
        var (s, _, _, _) = StoreFactory.Create(Config(), [Task("t2", JobStatus.Running), Task("t1", JobStatus.Success)]);

        var interrupted = s.Tasks.Value.Single(t => t.Id == "t2");
        Assert.Equal(JobStatus.Failed, interrupted.Status);
        Assert.Equal("line 1\nline 2\nRestDeck 在任务运行期间退出", interrupted.Logs);
        Assert.Equal(JobStatus.Success, s.Tasks.Value.Single(t => t.Id == "t1").Status);
    }

    [Fact]
    public void Missing_restic_is_flagged()
    {
        var runner = new FakeResticRunner { IsAvailable = false };
        var s = new AppStore(new MemoryConfigStore(Config()), runner);
        s.Start();
        Assert.True(s.ResticMissing.Value);
        Assert.Equal("未找到 restic，请先安装：brew install restic", AppStore.ResticMissingMessage);
    }

    [Fact]
    public void Load_warning_is_toasted()
    {
        const string warning = "config.json could not be parsed; moved to /x/config.json.broken-1";
        var s = new AppStore(new WarningConfigStore(new MemoryConfigStore(Config()), warning), new FakeResticRunner());
        s.Start();

        var toast = Assert.Single(s.Toasts.Peek());
        Assert.Contains(warning, toast.Title);
        Assert.Equal(AwA.Arc.ToastTone.Warning, toast.Tone);
        Assert.Equal(10_000, toast.DurationMs); // it names where the broken config went: long enough to read
        Assert.Equal(["r1"], s.Repos.Value.Select(r => r.Id)); // the loaded config is still used
    }

    /// <summary>A config store whose config writes fail, like a read-only or full disk.</summary>
    sealed class FailingSaveStore(MemoryConfigStore inner) : IConfigStore
    {
        public (AppConfig Config, string? Warning) LoadConfig() => inner.LoadConfig();
        public void SaveConfig(AppConfig config) => throw new IOException("Read-only file system");
        public IReadOnlyList<TaskRecord> LoadTasks() => inner.LoadTasks();
        public void SaveTasks(IReadOnlyList<TaskRecord> newestFirst) => inner.SaveTasks(newestFirst);
        public string ExcludeFilePath(string planName) => inner.ExcludeFilePath(planName);
        public string WriteExcludeFile(string planName, IReadOnlyList<string> rules) => inner.WriteExcludeFile(planName, rules);
    }

    const string SaveFailed = "配置保存失败：Read-only file system";

    static (AppStore Store, FakeResticRunner Runner) StartWithFailingSave(AppConfig config)
    {
        AwAUI.UI.Reactive.CurrentThreadDispatcher = null; // see StoreFactory
        var runner = new FakeResticRunner();
        var s = new AppStore(new FailingSaveStore(new MemoryConfigStore(config)), runner) { Scheduler = new FakeScheduler().Schedule };
        s.Start();
        return (s, runner);
    }

    [Fact]
    public void Failed_config_save_is_toasted_and_changes_nothing()
    {
        var r2 = new RepoConfig("r2", "Local", "/tmp/r2", "pw"); // no plan uses it, so it can be removed
        var (s, _) = StartWithFailingSave(new AppConfig("host-a", null, [R1, r2], [P1], []));

        s.EditGlobalExcludes(".DS_Store");
        s.SaveGlobalExcludes();
        Assert.Empty(s.GlobalExcludes.Value);
        Assert.Equal(".DS_Store", s.GlobalExcludesDraft.Value); // kept, so the user can retry

        s.OpenPlanEditor();
        s.EditPlan(d => d with { Name = "photos", Paths = FixtureHostPath.FromRoot("/Users/me/Pictures") });
        s.SavePlan();
        Assert.Equal("photos", s.PlanEditor.Value?.Name); // the dialog stays open

        s.DeletePlan("p1");
        s.AcceptConfirm();

        s.SelectedRepo.Value = "r2";
        s.RemoveRepo("r2");
        s.AcceptConfirm();

        Assert.Equal(["p1"], s.Plans.Value.Select(p => p.Id));
        Assert.Equal(["r1", "r2"], s.Repos.Value.Select(r => r.Id));
        Assert.Equal("r2", s.SelectedRepo.Value);
        var toasts = s.Toasts.Peek();
        Assert.Equal(4, toasts.Count(t => t.Title == SaveFailed && t.Tone == AwA.Arc.ToastTone.Warning));
        Assert.Equal(4, toasts.Count); // and no "saved" / "deleted" / "removed" toast
    }

    [Fact]
    public async Task Failed_repo_save_shows_in_the_dialog_only()
    {
        var (s, runner) = StartWithFailingSave(Config());
        runner.Respond = _ => new FakeReply(Stdout: """{"version":2}""");
        s.OpenRepoEditor();
        s.SetRepoType("Local");
        s.EditRepo(d => d with { Name = "usb", Uri = FixtureHostPath.FromRoot("/Volumes/usb/restic"), Password = "pw" });

        await s.SaveRepo();

        Assert.Equal(SaveFailed, s.RepoEditor.Value?.Message);
        Assert.DoesNotContain(s.Toasts.Peek(), t => t.Title!.Contains("配置保存失败"));
        Assert.Equal(["r1"], s.Repos.Value.Select(r => r.Id));
    }

    [Fact]
    public void Global_excludes_are_persisted()
    {
        var (s, _, config, _) = StoreFactory.Create(Config());
        s.EditGlobalExcludes(".DS_Store\n");
        Assert.Empty(config.Config.GlobalExcludes); // editing alone does not save

        s.SaveGlobalExcludes();
        Assert.Equal([".DS_Store"], config.Config.GlobalExcludes);
        Assert.Equal([".DS_Store"], s.GlobalExcludes.Value);
    }

    [Fact]
    public void Confirm_runs_action_once()
    {
        var (s, _, _, _) = StoreFactory.Create();
        int runs = 0;
        var request = new ConfirmRequest("删除计划", "已产生的快照会保留", "删除", () => runs++);

        s.RequestConfirm(request);
        Assert.Same(request, s.Confirm.Value);
        s.AcceptConfirm();
        s.AcceptConfirm();
        Assert.Equal(1, runs);
        Assert.Null(s.Confirm.Value);

        s.RequestConfirm(request);
        s.CancelConfirm();
        Assert.Null(s.Confirm.Value);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Saved_plans_and_repos_go_to_config_and_survive_rebuilds()
    {
        var at = new DateTimeOffset(2026, 12, 18, 2, 0, 0, TimeSpan.Zero);
        var config = new MemoryConfigStore(Config());
        var runner = new FakeResticRunner();
        var s = new AppStore(config, runner, () => at) { Scheduler = new FakeScheduler().Schedule, ClipboardWriter = _ => { } };
        s.Start();

        s.OpenPlanEditor();
        s.EditPlan(d => d with { Name = "etc", Repos = ["r1"], Paths = FixtureHostPath.FromRoot("/etc") });
        s.SavePlan();
        var saved = config.Config.Plans[^1];
        Assert.Equal(($"plan-{at.ToUnixTimeMilliseconds()}", "etc"), (saved.Id, saved.Name));
        Assert.Equal(["r1"], saved.Repos);
        Assert.Equal([FixtureHostPath.FromRoot("/etc")], saved.Paths);

        runner.Respond = _ => new FakeReply(Stdout: "{\"version\":2}");
        s.OpenRepoEditor();
        s.SetRepoType("Local");
        s.EditRepo(d => d with { Name = "usb", Uri = FixtureHostPath.FromRoot("/Volumes/usb/restic"), Password = "pw2" });
        await s.SaveRepo();
        Assert.Equal(new RepoConfig("usb", "Local", FixtureHostPath.FromRoot("/Volumes/usb/restic"), "pw2"), config.Config.Repos[^1]);

        // A later config change rebuilds the lists from config; nothing saved above is lost.
        s.EditGlobalExcludes("*.iso");
        s.SaveGlobalExcludes();
        Assert.Equal(["p1", saved.Id], s.Plans.Value.Select(p => p.Id));
        Assert.Equal(["r1", "usb"], s.Repos.Value.Select(r => r.Id));
    }

    [Fact]
    public void Config_rebuild_keeps_runtime_state_of_unchanged_repos()
    {
        var (s, _, _, _) = StoreFactory.Create(Config());
        s.Repos.Value = [s.Repos.Value[0] with { Loading = false, SnapshotsCount = 3, Locked = true }];

        s.EditGlobalExcludes("*.iso");
        s.SaveGlobalExcludes();

        var repo = Assert.Single(s.Repos.Value);
        Assert.Equal((false, 3, true), (repo.Loading, repo.SnapshotsCount, repo.Locked));
    }
}
