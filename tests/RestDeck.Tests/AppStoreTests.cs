using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class AppStoreTests
{
    /// <summary>Collects scheduled callbacks so tests can run the simulated clock deterministically.</summary>
    sealed class FakeScheduler
    {
        readonly Queue<Action> _pending = new();
        public IDisposable Schedule(TimeSpan _, Action callback)
        {
            _pending.Enqueue(callback);
            return new Noop();
        }
        public int RunAll(int max = 100)
        {
            int n = 0;
            while (_pending.Count > 0 && n++ < max) _pending.Dequeue()();
            return n;
        }
        sealed class Noop : IDisposable { public void Dispose() { } }
    }

    static (AppStore Store, FakeScheduler Clock) Create()
    {
        var clock = new FakeScheduler();
        var store = new AppStore(new Random(42)) { Scheduler = clock.Schedule, ClipboardWriter = _ => { } };
        return (store, clock);
    }

    static IEnumerable<string?> ToastTitles(AppStore s) => s.Toasts.Peek().Select(t => t.Title);

    [Fact]
    public void Filters_by_selected_repo_and_search_query()
    {
        var (s, _) = Create();
        Assert.Equal(4, s.FilteredPlans().Count);

        s.SelectedRepo.Value = "nas-sftp-home";
        Assert.Equal(["macbook-workspace"], s.FilteredPlans().Select(p => p.Name));
        Assert.Equal(["nas-sftp-home"], s.FilteredRepos().Select(r => r.Id));

        s.SelectedRepo.Value = "all";
        s.SearchQuery.Value = "  每天 ";   // Chinese text must match (design searched JSON.stringify output)
        Assert.Equal(["docker-volumes", "macbook-workspace"], s.FilteredPlans().Select(p => p.Name));

        s.SearchQuery.Value = "A8F3";
        Assert.Equal(["a8f3d91c"], s.FilteredSnapshots().Select(x => x.Id));
    }

    [Fact]
    public void Header_title_follows_current_view()
    {
        var (s, _) = Create();
        Assert.Equal("概览 (Overview)", s.HeaderTitle);
        s.OpenTaskLogs("task-103");
        Assert.Equal("任务与日志 (Tasks & CLI)", s.HeaderTitle);
        Assert.Equal("task-103", s.SelectedTaskId.Value);
    }

    [Fact]
    public void Backup_job_runs_to_completion_and_creates_snapshot()
    {
        var (s, clock) = Create();
        int snaps = s.Snapshots.Value.Count;
        int repoSnaps = s.Repos.Value.Single(r => r.Id == "prod-s3-r2").SnapshotsCount;

        s.TriggerQuickBackup();
        var job = Assert.IsType<ActiveJob>(s.ActiveJob.Value);
        Assert.Equal(("backup", "pg-database-dump", "prod-s3-r2"), (job.Type, job.PlanName, job.RepoId));
        var running = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Running, running.Status);
        Assert.Equal(running.Id, s.SelectedTaskId.Value);

        // A second job while one is running is rejected.
        s.RunJob("check", "Repository Check", "prod-s3-r2");
        Assert.Equal(running.Id, s.Tasks.Value[0].Id);
        Assert.Contains("已有任务正在执行中，请稍候", ToastTitles(s));

        clock.RunAll();

        var done = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Success, done.Status);
        Assert.Equal("32.4 MiB", done.DataAdded);
        Assert.Contains("[100%] processing", done.Logs);
        Assert.Null(s.ActiveJob.Value);
        Assert.Equal(snaps + 1, s.Snapshots.Value.Count);
        Assert.Contains($"snapshot {s.Snapshots.Value[0].Id} saved", done.Logs);
        Assert.Equal(repoSnaps + 1, s.Repos.Value.Single(r => r.Id == "prod-s3-r2").SnapshotsCount);
        Assert.Contains("backup 任务 (pg-database-dump) 已完成", ToastTitles(s));
    }

    [Fact]
    public void Prune_job_frees_space_without_snapshot()
    {
        var (s, clock) = Create();
        int snaps = s.Snapshots.Value.Count;
        s.SelectedRepo.Value = "nas-sftp-home";
        s.RunPolicyPrune();
        clock.RunAll();

        var done = s.Tasks.Value[0];
        Assert.Equal(("forget --prune", "nas-sftp-home", "-410 MiB"), (done.Type, done.Repo, done.DataAdded));
        Assert.Equal(snaps, s.Snapshots.Value.Count);
    }

    [Fact]
    public void Save_plan_adds_new_and_replaces_edited()
    {
        var (s, _) = Create();
        s.OpenPlanEditor();
        s.EditPlan(d => d with { Name = "  etc-backup ", Paths = "/etc\n\n/opt ", Excludes = "# build\r\nbin/\n\nobj/", Tags = "a, b" });
        s.SavePlan();

        Assert.Null(s.PlanEditor.Value);
        var added = s.Plans.Value[^1];
        Assert.Equal("etc-backup", added.Name);
        Assert.Equal(["/etc", "/opt"], added.Paths);
        Assert.Equal(["a", "b"], added.Tags);
        Assert.Equal(["# build", "bin/", "obj/"], added.Excludes);

        s.OpenPlanEditor("plan-2");
        Assert.Equal("/var/lib/docker/volumes\n/etc/nginx", s.PlanEditor.Value!.Paths);
        Assert.Equal("node_modules\n*.log\ncache/*", s.PlanEditor.Value!.Excludes);
        s.EditPlan(d => d with { KeepLast = 9 });
        s.SavePlan();
        Assert.Equal(5, s.Plans.Value.Count);
        Assert.Equal(9, s.Plans.Value.Single(p => p.Id == "plan-2").Retention.Last);
    }

    [Fact]
    public void Global_excludes_page_saves_discards_and_merges_into_the_plan_preview()
    {
        var (s, _) = Create();
        s.SwitchView(ViewIds.Excludes);
        Assert.Equal("全局排除规则 (Global Excludes)", s.HeaderTitle);
        Assert.Equal("", s.GlobalExcludesText());

        s.EditGlobalExcludes("# 系统垃圾\n.DS_Store\n\nnode_modules");
        Assert.True(s.GlobalExcludesDirty());
        Assert.Empty(s.GlobalExcludes.Value); // nothing applies until saved

        s.SaveGlobalExcludes();
        Assert.False(s.GlobalExcludesDirty());
        Assert.Equal(["# 系统垃圾", ".DS_Store", "node_modules"], s.GlobalExcludes.Value);
        Assert.Equal("# 系统垃圾\n.DS_Store\nnode_modules", s.GlobalExcludesText());

        s.EditGlobalExcludes("*.iso");
        s.DiscardGlobalExcludes();
        Assert.False(s.GlobalExcludesDirty());
        Assert.Equal("# 系统垃圾\n.DS_Store\nnode_modules", s.GlobalExcludesText());

        s.OpenPlanEditor("plan-2"); // node_modules, *.log, cache/*
        Assert.Equal([".DS_Store", "node_modules", "*.log", "cache/*"], s.PlanExcludeRules(s.PlanEditor.Value!));
        Assert.Contains(
            "  --exclude \".DS_Store\" \\\n  --exclude \"node_modules\" \\\n  --exclude \"*.log\" \\\n  --exclude \"cache/*\" \\\n",
            s.PlanPreview(s.PlanEditor.Value!));
    }

    [Fact]
    public void Plan_preview_uses_repo_uri()
    {
        var (s, _) = Create();
        s.OpenPlanEditor("plan-3");
        Assert.StartsWith("# 1. 执行备份\nrestic -r sftp:backup@192.168.10.50:/volume1/restic-vault backup", s.PlanPreview(s.PlanEditor.Value!));
    }

    [Fact]
    public void Explorer_selection_feeds_restore_include()
    {
        var (s, _) = Create();
        s.OpenExplorer("a8f3d91c");
        s.NavigateExplorer("/etc");
        s.SetExplorerDirSelection(["/etc/nginx", "/etc/postgresql"]);
        Assert.Equal(["/etc/nginx", "/etc/postgresql"], s.Explorer.Value!.Selected);

        s.ToggleExplorerItem("/etc/nginx", false);
        s.OpenRestoreFromExplorer();
        Assert.Equal("/etc/postgresql", s.Restore.Value!.Include);
        Assert.Equal("prod-s3-r2", s.Restore.Value.Repo);
    }

    [Fact]
    public void Explorer_dir_selection_keeps_picks_from_other_dirs()
    {
        var (s, _) = Create();
        s.OpenExplorer("a8f3d91c");
        s.NavigateExplorer("/etc");
        s.SetExplorerDirSelection(["/etc/nginx"]);

        s.NavigateExplorer("/var");
        s.SetExplorerDirSelection(["/var/backups"]);
        Assert.Equal(["/etc/nginx", "/var/backups"], s.Explorer.Value!.Selected);

        s.SetExplorerDirSelection([]);   // table "clear selection" only clears the current directory
        Assert.Equal(["/etc/nginx"], s.Explorer.Value!.Selected);
    }

    [Fact]
    public void Explorer_without_selection_restores_current_dir()
    {
        var (s, clock) = Create();
        s.OpenExplorer("7c2e104b");
        s.NavigateExplorer("/Users/dev");
        s.OpenRestoreFromExplorer();
        Assert.Equal("/Users/dev", s.Restore.Value!.Include);

        s.ExecuteRestore();
        Assert.Null(s.Restore.Value);
        Assert.Null(s.Explorer.Value);
        Assert.Equal(("restore", "Restore 7c2e104b", "nas-sftp-home"), (s.Tasks.Value[0].Type, s.Tasks.Value[0].Plan, s.Tasks.Value[0].Repo));
        clock.RunAll();
    }

    [Fact]
    public void Repo_lifecycle()
    {
        var (s, clock) = Create();
        s.OpenRepoEditor();
        s.SetRepoType("SFTP");
        Assert.Equal("sftp:backup@192.168.10.50:/srv/restic", s.RepoEditor.Value!.Uri);

        s.TestRepoConnection();
        Assert.Equal(RepoTestState.Testing, s.RepoEditor.Value!.Test);
        clock.RunAll();
        Assert.Equal(RepoTestState.Ok, s.RepoEditor.Value!.Test);

        s.EditRepo(d => d with { Name = "b2-offsite" });
        s.SaveNewRepo();
        Assert.Null(s.RepoEditor.Value);
        Assert.Equal(("b2-offsite", "SFTP"), (s.Repos.Value[^1].Id, s.Repos.Value[^1].Type));

        s.UnlockRepo("local-nvme-archive");
        Assert.False(s.Repos.Value.Single(r => r.Id == "local-nvme-archive").Locked);
    }

    [Fact]
    public void Forget_snapshot_removes_it()
    {
        var (s, _) = Create();
        s.ForgetSnapshot("e91b44f0");
        Assert.DoesNotContain(s.Snapshots.Value, x => x.Id == "e91b44f0");
        Assert.Contains("快照 e91b44f0 已标记移除 (Forget)", ToastTitles(s));
    }
}
