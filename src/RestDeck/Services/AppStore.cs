using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AwA.Arc;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

public static class ViewIds
{
    public const string Overview = "overview";
    public const string Plans = "plans";
    public const string Snapshots = "snapshots";
    public const string Repos = "repos";
    public const string Tasks = "tasks";
    public const string Excludes = "excludes";
}

public enum ToastTone { Zinc, Emerald, Amber }

public enum RepoTestState { None, Testing, Ok }

/// <summary>The job currently shown in the live banner.</summary>
public sealed record ActiveJob(string TaskId, string Type, string PlanName, string RepoId, int Progress, string CurrentFile, string Stats);

public sealed record PlanDraft(
    string? Id, string Name, string Repo, string Paths, string Excludes, string Tags, string Cron,
    int KeepLast, int KeepDaily, int KeepWeekly, int KeepMonthly);

public sealed record ExplorerState(string SnapshotId, string CurrentPath, IReadOnlyList<string> Selected);

public sealed record RestoreDraft(string SnapshotId, string Repo, string Include, string Target, string Overwrite, bool DryRun);

public sealed record RepoDraft(
    string Name, string Type, string Uri, string AccessKeyId, string SecretAccessKey, string SshKeyPath, string Password, RepoTestState Test);

/// <summary>A pending "are you sure?" question; <see cref="OnConfirm"/> runs only if the user accepts.</summary>
public sealed record ConfirmRequest(string Title, string Message, string ActionLabel, Action OnConfirm);

/// <summary>
/// Application state and behaviour, ported from the design's <c>state</c> object and script.
/// Every field is a <see cref="State{T}"/> cell: components that read <c>.Value</c> during Build re-render on change.
/// Create it, call <see cref="Start"/> and change state on the UI thread only; background work goes through <see cref="Ui"/>.
/// </summary>
public sealed class AppStore
{
    public const string ResticMissingMessage = "未找到 restic，请先安装：brew install restic";

    readonly IConfigStore _configStore;
    readonly IResticRunner _runner;
    readonly Func<DateTimeOffset> _now;
    AppConfig _config = AppConfig.Empty(string.Empty);
    bool _jobRunning;

    public AppStore(IConfigStore configStore, IResticRunner runner, Func<DateTimeOffset>? now = null)
    {
        _configStore = configStore;
        _runner = runner;
        _now = now ?? (() => DateTimeOffset.Now);
        Toasts = new ToastStore();
    }

    /// <summary>Queues an action on the UI thread; the shell wires it to the UI dispatcher on mount. Null runs actions inline.</summary>
    public Action<Action>? UiPost { get; set; }

    /// <summary>One-shot UI-thread timer; the shell wires it to <c>Root.Clock.Schedule</c> on mount.</summary>
    public Func<TimeSpan, Action, IDisposable>? Scheduler { get; set; }

    /// <summary>Writes text to the system clipboard; wired by the shell on mount.</summary>
    public Action<string>? ClipboardWriter { get; set; }

    public ToastStore Toasts { get; }

    public State<string> CurrentView { get; } = new(ViewIds.Overview);
    public State<string> SelectedRepo { get; } = new("all");
    public State<string> SearchQuery { get; } = new(string.Empty);
    public State<bool> Dark { get; } = new(false);
    public State<string?> SelectedTaskId { get; } = new((string?)null);

    public State<IReadOnlyList<Repository>> Repos { get; } = new((IReadOnlyList<Repository>)[]);
    public State<IReadOnlyList<BackupPlan>> Plans { get; } = new((IReadOnlyList<BackupPlan>)[]);
    public State<IReadOnlyList<Snapshot>> Snapshots { get; } = new((IReadOnlyList<Snapshot>)[]);
    public State<IReadOnlyList<TaskRecord>> Tasks { get; } = new((IReadOnlyList<TaskRecord>)[]);

    /// <summary>True when no restic binary was found at start; the shell shows <see cref="ResticMissingMessage"/>.</summary>
    public State<bool> ResticMissing { get; } = new(false);
    public State<ConfirmRequest?> Confirm { get; } = new((ConfirmRequest?)null);

    public State<ActiveJob?> ActiveJob { get; } = new((ActiveJob?)null);
    public State<PlanDraft?> PlanEditor { get; } = new((PlanDraft?)null);
    public State<ExplorerState?> Explorer { get; } = new((ExplorerState?)null);
    public State<RestoreDraft?> Restore { get; } = new((RestoreDraft?)null);
    public State<RepoDraft?> RepoEditor { get; } = new((RepoDraft?)null);

    /// <summary>Exclude lines (comments kept) merged into every plan; see <see cref="ResticCli.MergeExcludes"/>.</summary>
    public State<IReadOnlyList<string>> GlobalExcludes { get; } = new((IReadOnlyList<string>)[]);
    /// <summary>Unsaved text on the global excludes page; null when there are no edits.</summary>
    public State<string?> GlobalExcludesDraft { get; } = new((string?)null);

    /// <summary>restic binary path from the config, if the user set one.</summary>
    public string? ResticPathOverride => _config.ResticPath;

    // ---------------------------------------------------------------- startup, config & threading

    /// <summary>Loads the config and task history into state. Call once, on the UI thread.</summary>
    public void Start()
    {
        var (config, warning) = _configStore.LoadConfig();
        _config = config;
        if (warning is not null) Toast(warning, ToastTone.Amber);

        var tasks = _configStore.LoadTasks()
            .Select(t => t.Status == JobStatus.Running
                ? t with { Status = JobStatus.Failed, Logs = t.Logs + "\nRestDeck 在任务运行期间退出" }
                : t)
            .ToArray();

        Reactive.Batch(() =>
        {
            Tasks.Value = tasks;
            ResticMissing.Value = !_runner.IsAvailable;
            GlobalExcludes.Value = config.GlobalExcludes;
            RebuildRepos();
            RebuildPlans();
        });
    }

    /// <summary>Runs <paramref name="a"/> on the UI thread (inline when <see cref="UiPost"/> is not wired).</summary>
    internal void Ui(Action a)
    {
        if (UiPost is { } post) post(a);
        else a();
    }

    /// <summary>Saves the changed config, then rebuilds the repo and plan state from it.</summary>
    internal void UpdateConfig(Func<AppConfig, AppConfig> change)
    {
        var next = change(_config);
        _configStore.SaveConfig(next);
        _config = next;
        Reactive.Batch(() =>
        {
            RebuildRepos();
            RebuildPlans();
        });
    }

    /// <summary>Repos whose backend is unchanged keep their current state (loaded stats, lock); others start out loading.</summary>
    void RebuildRepos()
    {
        var current = Repos.Peek();
        Repos.Value = _config.Repos
            .Select(c => current.FirstOrDefault(r => r.Id == c.Id && r.Type == c.Type && r.Uri == c.Uri)
                ?? new Repository(c.Id, c.Id, $"{c.Id} ({c.Type})", c.Type, c.Uri, "AES-256 + Poly1305", "-",
                    false, 0, 0, 0, 0, "从未校验", Loading: true))
            .ToArray();
    }

    void RebuildPlans() =>
        Plans.Value = _config.Plans
            .Select(p => new BackupPlan(p.Id, p.Name, p.Repo, p.Paths, p.Excludes, p.Cron, ResticCli.DescribeCron(p.Cron),
                p.Retention, p.Tags, "never", "从未执行", "-"))
            .ToArray();

    // ---------------------------------------------------------------- confirmation

    public void RequestConfirm(ConfirmRequest r) => Confirm.Value = r;

    /// <summary>Closes the dialog, then runs its action; accepting again does nothing.</summary>
    public void AcceptConfirm()
    {
        if (Confirm.Peek() is not { } r) return;
        Confirm.Value = null;
        r.OnConfirm();
    }

    public void CancelConfirm() => Confirm.Value = null;

    // ---------------------------------------------------------------- navigation & filtering

    public string HeaderTitle
    {
        get
        {
            string id = CurrentView.Value;
            var item = MockData.NavItems.Append(MockData.ExcludesNav).FirstOrDefault(n => n.Id == id) ?? MockData.NavItems[0];
            return $"{item.Label} ({item.En})";
        }
    }

    public void SwitchView(string viewId) => CurrentView.Value = viewId;

    public void OpenTaskLogs(string taskId) => Reactive.Batch(() =>
    {
        SelectedTaskId.Value = taskId;
        CurrentView.Value = ViewIds.Tasks;
    });

    bool MatchRepo(string repo, string id)
    {
        string sel = SelectedRepo.Value;
        return sel == "all" || repo == sel || id == sel;
    }

    bool MatchQuery(string haystack)
    {
        string q = SearchQuery.Value.Trim().ToLowerInvariant();
        return q.Length == 0 || haystack.Contains(q, StringComparison.Ordinal);
    }

    public IReadOnlyList<Repository> FilteredRepos() =>
        Repos.Value.Where(r => MatchRepo(r.Id, r.Id) && MatchQuery(r.SearchText)).ToArray();

    public IReadOnlyList<BackupPlan> FilteredPlans() =>
        Plans.Value.Where(p => MatchRepo(p.Repo, p.Id) && MatchQuery(p.SearchText)).ToArray();

    public IReadOnlyList<Snapshot> FilteredSnapshots() =>
        Snapshots.Value.Where(s => MatchRepo(s.Repo, s.Id) && MatchQuery(s.SearchText)).ToArray();

    public IReadOnlyList<TaskRecord> FilteredTasks() =>
        Tasks.Value.Where(t => MatchRepo(t.Repo, t.Id) && MatchQuery(t.SearchText)).ToArray();

    Repository RepoOrFirst(string repoId)
    {
        var repos = Repos.Peek();
        return repos.FirstOrDefault(r => r.Id == repoId) ?? repos[0];
    }

    /// <summary>"all" falls back to the production repo, like the design.</summary>
    string TargetRepo => SelectedRepo.Peek() == "all" ? "prod-s3-r2" : SelectedRepo.Peek();

    // ---------------------------------------------------------------- toast & clipboard

    public void Toast(string message, ToastTone tone = ToastTone.Zinc) =>
        Toasts.Show(new ToastOptions
        {
            Title = message,
            DurationMs = 2600,
            Tone = tone switch
            {
                ToastTone.Emerald => AwA.Arc.ToastTone.Success,
                ToastTone.Amber => AwA.Arc.ToastTone.Warning,
                _ => AwA.Arc.ToastTone.Default,
            },
        });

    public void CopyText(string text)
    {
        if (ClipboardWriter is null)
        {
            Toast("复制失败", ToastTone.Amber);
            return;
        }
        ClipboardWriter(text);
        Toast("已复制到剪贴板");
    }

    // ---------------------------------------------------------------- simulated job engine

    public void TriggerQuickBackup()
    {
        string targetRepo = TargetRepo;
        var plans = Plans.Peek();
        var plan = plans.FirstOrDefault(p => p.Repo == targetRepo) ?? plans[0];
        RunJob("backup", plan.Name, plan.Repo);
    }

    public void RunPolicyPrune() => RunJob("forget --prune", "Policy Prune", TargetRepo);

    public void RunJob(string type, string planName, string repoId)
    {
        if (_jobRunning)
        {
            Toast("已有任务正在执行中，请稍候", ToastTone.Amber);
            return;
        }

        string jobId = "task-" + _now().ToUnixTimeMilliseconds();
        string now = _now().ToString("yyyy-MM-dd HH:mm:ss");
        var repo = RepoOrFirst(repoId);

        var task = new TaskRecord(
            jobId, type, planName, repoId, JobStatus.Running, now, "0.0s", "计算中...",
            (type == "backup"
                ? ResticCli.Backup(["-r", repo.Uri], "localhost", "manual", ["/var/lib/docker/volumes"], [], null, ["manual"])
                : ResticCli.Call(["-r", repo.Uri], type)).Display,
            new TaskStats(0, 0, 0, 0, "0 B", "0 B"),
            $"open repository\nrepository {repoId} opened (version 2, compression level auto)\nacquiring lock...\nstarting {type} operation...\n");

        _jobRunning = true;
        Reactive.Batch(() =>
        {
            Tasks.Value = [task, .. Tasks.Peek()];
            SelectedTaskId.Value = jobId;
            ActiveJob.Value = new ActiveJob(jobId, type, planName, repoId, 0, string.Empty, "0% · 0.0 MB/s · ETA 00:05");
        });

        int progress = 0;
        double elapsed = 0;
        void Tick()
        {
            progress = Math.Min(100, progress + Random.Shared.Next(12, 30));
            elapsed += 0.6;
            string speed = (85 + Random.Shared.NextDouble() * 65).ToString("0.0", CultureInfo.InvariantCulture);
            int eta = Math.Max(0, (int)Math.Ceiling((100 - progress) / 20.0));
            string file = MockData.SampleFiles[Random.Shared.Next(MockData.SampleFiles.Count)];
            bool done = progress >= 100;

            Reactive.Batch(() =>
            {
                ActiveJob.Value = ActiveJob.Peek() is { } j && j.TaskId == jobId
                    ? j with { Progress = progress, CurrentFile = file, Stats = $"{progress}% · {speed} MB/s · ETA 00:0{eta}" }
                    : ActiveJob.Peek();

                UpdateTask(jobId, t => t with
                {
                    Duration = elapsed.ToString("0.0", CultureInfo.InvariantCulture) + "s",
                    Logs = t.Logs + $"[{progress}%] processing {file} ({speed} MB/s)\n",
                });

                if (done) CompleteJob(jobId, type, repoId, now);
            });

            if (!done)
            {
                Schedule(TimeSpan.FromMilliseconds(450), Tick);
                return;
            }

            _jobRunning = false;
            Schedule(TimeSpan.FromMilliseconds(600), () =>
            {
                if (ActiveJob.Peek()?.TaskId == jobId) ActiveJob.Value = null;
                Toast($"{type} 任务 ({planName}) 已完成", ToastTone.Emerald);
            });
        }

        Schedule(TimeSpan.FromMilliseconds(450), Tick);
    }

    void CompleteJob(string jobId, string type, string repoId, string startedAt)
    {
        string added = type == "backup" ? "32.4 MiB" : type.Contains("prune") ? "-410 MiB" : "0 B";
        string? snapId = type == "backup" ? Random.Shared.Next().ToString("x8") : null;

        UpdateTask(jobId, t => t with
        {
            Status = JobStatus.Success,
            DataAdded = added,
            Stats = new TaskStats(6, 14, 2104, 92, added, "6.42 GiB"),
            Logs = t.Logs + (snapId is not null
                ? $"\nFiles: 6 new, 14 changed, 2104 unmodified\nAdded to the repository: 32.410 MiB\nsnapshot {snapId} saved\n"
                : $"\noperation {type} completed with 0 errors.\n"),
        });

        if (snapId is null) return;
        Snapshots.Value =
        [
            new Snapshot(snapId, repoId, startedAt, "prod-node-01", ["/var/lib/docker/volumes"], ["manual", "ui"], "6.42 GB"),
            .. Snapshots.Peek(),
        ];
        Repos.Value = Repos.Peek().Select(r => r.Id == repoId ? r with { SnapshotsCount = r.SnapshotsCount + 1 } : r).ToArray();
    }

    void UpdateTask(string id, Func<TaskRecord, TaskRecord> change) =>
        Tasks.Value = Tasks.Peek().Select(t => t.Id == id ? change(t) : t).ToArray();

    void Schedule(TimeSpan delay, Action callback)
    {
        if (Scheduler is null) throw new InvalidOperationException("AppStore.Scheduler is not attached.");
        Scheduler(delay, callback);
    }

    // ---------------------------------------------------------------- global excludes

    public string GlobalExcludesText() => GlobalExcludesDraft.Value ?? string.Join('\n', GlobalExcludes.Value);

    public bool GlobalExcludesDirty() =>
        GlobalExcludesDraft.Value is { } d && !ResticCli.SplitLines(d).SequenceEqual(GlobalExcludes.Value);

    public void EditGlobalExcludes(string text) => GlobalExcludesDraft.Value = text;

    public void DiscardGlobalExcludes() => GlobalExcludesDraft.Value = null;

    public void SaveGlobalExcludes()
    {
        if (GlobalExcludesDraft.Peek() is not { } text) return;
        var lines = ResticCli.SplitLines(text);
        Reactive.Batch(() =>
        {
            UpdateConfig(c => c with { GlobalExcludes = lines });
            GlobalExcludes.Value = lines;
            GlobalExcludesDraft.Value = null;
        });
        Toast($"全局排除规则已保存 ({ResticCli.ExcludeRules(lines).Count} 条)", ToastTone.Emerald);
    }

    // ---------------------------------------------------------------- plans

    public void OpenPlanEditor(string? planId = null)
    {
        var p = planId is null ? null : Plans.Peek().FirstOrDefault(x => x.Id == planId);
        PlanEditor.Value = p is null
            ? new PlanDraft(null, "app-config-backup", "prod-s3-r2", "/etc/nginx\n/opt/app/config", "*.log\n*.tmp", "prod, config", "0 3 * * *", 5, 7, 4, 12)
            : new PlanDraft(p.Id, p.Name, p.Repo, string.Join('\n', p.Paths), string.Join('\n', p.Excludes), string.Join(", ", p.Tags), p.Cron,
                p.Retention.Last, p.Retention.Daily, p.Retention.Weekly, p.Retention.Monthly);
    }

    public void EditPlan(Func<PlanDraft, PlanDraft> change)
    {
        if (PlanEditor.Peek() is { } d) PlanEditor.Value = change(d);
    }

    public IReadOnlyList<string> PlanExcludeRules(PlanDraft d) =>
        ResticCli.MergeExcludes(GlobalExcludes.Value, ResticCli.SplitLines(d.Excludes));

    public string PlanPreview(PlanDraft d)
    {
        // Temporary: later tasks derive host, repo args and exclude file from real config.
        string[] repoArgs = ["-r", RepoOrFirst(d.Repo).Uri];
        string planId = d.Id ?? "new-plan";
        var rules = PlanExcludeRules(d);
        string? file = ResticCli.NeedsExcludeFile(rules)
            ? ResticCli.ExpandHome($"~/.config/resticui/excludes/{ResticCli.PlanSlug(d.Name)}.exclude", ResticCli.Home)
            : null;
        var backup = ResticCli.Backup(repoArgs, "localhost", planId, ResticCli.SplitLines(d.Paths), rules, file, ResticCli.SplitCommas(d.Tags));
        var forget = ResticCli.ForgetPlan(repoArgs, planId, new Retention(d.KeepLast, d.KeepDaily, d.KeepWeekly, d.KeepMonthly));
        return ResticCli.PlanPreview(backup, forget, rules, file);
    }

    public void SavePlan()
    {
        if (PlanEditor.Peek() is not { } d) return;
        var plan = new PlanConfig(
            d.Id ?? "plan-" + _now().ToUnixTimeMilliseconds(),
            d.Name.Trim() is { Length: > 0 } n ? n : "unnamed-plan",
            d.Repo,
            ResticCli.SplitLines(d.Paths),
            ResticCli.SplitLines(d.Excludes),
            d.Cron.Trim() is { Length: > 0 } c ? c : "0 2 * * *",
            new Retention(d.KeepLast, d.KeepDaily, d.KeepWeekly, d.KeepMonthly),
            ResticCli.SplitCommas(d.Tags));

        Reactive.Batch(() =>
        {
            UpdateConfig(cfg => cfg with
            {
                Plans = d.Id is not null && cfg.Plans.Any(p => p.Id == d.Id)
                    ? cfg.Plans.Select(p => p.Id == d.Id ? plan : p).ToArray()
                    : [.. cfg.Plans, plan],
            });
            PlanEditor.Value = null;
        });
        Toast($"备份计划 {plan.Name} 已保存", ToastTone.Emerald);
    }

    // ---------------------------------------------------------------- snapshot explorer

    public void OpenExplorer(string snapshotId)
    {
        if (Snapshots.Peek().All(s => s.Id != snapshotId)) return;
        Explorer.Value = new ExplorerState(snapshotId, "/", []);
    }

    public void CloseExplorer() => Explorer.Value = null;

    public void NavigateExplorer(string path)
    {
        if (Explorer.Peek() is { } e) Explorer.Value = e with { CurrentPath = path };
    }

    public static IReadOnlyList<FsEntry> ListDir(string path) =>
        MockData.MockFs.TryGetValue(path, out var items) ? items : [];

    public void ToggleExplorerItem(string fullPath, bool isChecked)
    {
        if (Explorer.Peek() is not { } e) return;
        var selected = e.Selected.Where(p => p != fullPath).ToList();
        if (isChecked) selected.Add(fullPath);
        Explorer.Value = e with { Selected = selected };
    }

    /// <summary>Replaces the selection inside the current directory; picks made in other directories are kept.</summary>
    public void SetExplorerDirSelection(IReadOnlyList<string> selectedHere)
    {
        if (Explorer.Peek() is not { } e) return;
        var here = ListDir(e.CurrentPath).Select(i => ResticCli.ChildPath(e.CurrentPath, i.Name)).ToArray();
        var selected = e.Selected.Except(here).Concat(selectedHere).ToList();
        Explorer.Value = e with { Selected = selected };
    }

    public void OpenRestoreFromExplorer()
    {
        if (Explorer.Peek() is not { } e) return;
        OpenRestore(e.SnapshotId, e.Selected.Count > 0 ? string.Join(", ", e.Selected) : e.CurrentPath);
    }

    // ---------------------------------------------------------------- restore & forget

    public void OpenRestore(string snapshotId, string include)
    {
        var snap = Snapshots.Peek().FirstOrDefault(s => s.Id == snapshotId);
        Restore.Value = new RestoreDraft(snapshotId, snap?.Repo ?? "prod-s3-r2", include, "/tmp/restic-restore", "always", false);
    }

    public void EditRestore(Func<RestoreDraft, RestoreDraft> change)
    {
        if (Restore.Peek() is { } d) Restore.Value = change(d);
    }

    public static string RestorePreview(RestoreDraft d) =>
        ResticCli.Restore(["-r", "/tmp/restic-repo"], d.SnapshotId,
            string.IsNullOrWhiteSpace(d.Target) ? "/tmp/restic-restore" : d.Target.Trim(),
            d.Include.Trim() is { Length: > 0 } inc && inc != "/" ? ResticCli.SplitCommas(inc) : [],
            d.Overwrite, d.DryRun).Display;

    public void ExecuteRestore()
    {
        if (Restore.Peek() is not { } d) return;
        Reactive.Batch(() =>
        {
            Restore.Value = null;
            Explorer.Value = null;
        });
        RunJob("restore", $"Restore {d.SnapshotId}", d.Repo);
    }

    public void ForgetSnapshot(string snapshotId)
    {
        Snapshots.Value = Snapshots.Peek().Where(s => s.Id != snapshotId).ToArray();
        Toast($"快照 {snapshotId} 已标记移除 (Forget)", ToastTone.Amber);
    }

    // ---------------------------------------------------------------- repositories

    public static string DefaultUri(string type) => type switch
    {
        "SFTP" => "sftp:backup@192.168.10.50:/srv/restic",
        "REST" => "rest:https://user:pass@backup.internal:8000/repo",
        "Local" => "/mnt/external-ssd/restic-repo",
        _ => "s3:https://s3.us-east-1.amazonaws.com/my-restic-bucket",
    };

    public void OpenRepoEditor() =>
        RepoEditor.Value = new RepoDraft(string.Empty, "S3", DefaultUri("S3"), "AKIAIOSFODNN7EXAMPLE", "••••••••••••••••", "~/.ssh/id_ed25519", "••••••••••••••••", RepoTestState.None);

    public void EditRepo(Func<RepoDraft, RepoDraft> change)
    {
        if (RepoEditor.Peek() is { } d) RepoEditor.Value = change(d);
    }

    public void SetRepoType(string type) => EditRepo(d => d with { Type = type, Uri = DefaultUri(type) });

    public void TestRepoConnection()
    {
        EditRepo(d => d with { Test = RepoTestState.Testing });
        Schedule(TimeSpan.FromMilliseconds(500), () => EditRepo(d => d with { Test = RepoTestState.Ok }));
    }

    public void SaveNewRepo()
    {
        if (RepoEditor.Peek() is not { } d) return;
        string name = d.Name.Trim() is { Length: > 0 } n ? n : "custom-repo-" + Random.Shared.Next(99);
        var repo = new RepoConfig(name, d.Type, d.Uri.Trim(), d.Password,
            d.Type == "S3" ? d.AccessKeyId : "", d.Type == "S3" ? d.SecretAccessKey : "", d.Type == "SFTP" ? d.SshKeyPath : "");
        Reactive.Batch(() =>
        {
            UpdateConfig(c => c with { Repos = [.. c.Repos, repo] });
            RepoEditor.Value = null;
        });
        Toast($"仓库 {name} 已添加", ToastTone.Emerald);
    }

    public void UnlockRepo(string repoId)
    {
        if (Repos.Peek().All(r => r.Id != repoId)) return;
        Repos.Value = Repos.Peek().Select(r => r.Id == repoId ? r with { Locked = false } : r).ToArray();
        Toast($"已执行 restic unlock，仓库 {repoId} 锁已清除", ToastTone.Emerald);
    }
}
