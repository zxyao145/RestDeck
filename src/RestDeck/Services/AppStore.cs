using System;
using System.Collections.Generic;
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
public sealed record ActiveJob(
    string TaskId, string Type, string PlanName, string RepoId, int Progress, string CurrentFile, string Stats,
    bool Indeterminate = false, bool Stopping = false);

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
public sealed partial class AppStore
{
    public const string ResticMissingMessage = "未找到 restic，请先安装：brew install restic";

    readonly IConfigStore _configStore;
    readonly IResticRunner _runner;
    readonly Func<DateTimeOffset> _now;
    AppConfig _config = AppConfig.Empty(string.Empty);
    bool _started;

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

    /// <summary>Loads the config and task history into state, then refreshes every repo. Call once, on the UI thread; later calls do nothing.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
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
        _ = RefreshAllAsync();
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
        if (!_started) throw new InvalidOperationException("AppStore.Start has not run.");
        var next = change(_config);
        _configStore.SaveConfig(next);
        _config = next;
        IReadOnlyList<string> added = [];
        Reactive.Batch(() =>
        {
            added = RebuildRepos();
            RebuildPlans();
        });
        foreach (string id in added) _ = RefreshRepoAsync(id);
    }

    /// <summary>
    /// Repos whose backend is unchanged keep their current state (loaded stats, lock); others start out loading.
    /// Returns the ids that start out loading, which the caller refreshes.
    /// </summary>
    IReadOnlyList<string> RebuildRepos()
    {
        var current = Repos.Peek();
        var fresh = new List<string>();
        Repos.Value = _config.Repos
            .Select(c =>
            {
                var kept = current.FirstOrDefault(r => r.Id == c.Id && r.Type == c.Type && r.Uri == c.Uri);
                if (kept is not null) return kept;
                fresh.Add(c.Id);
                return new Repository(c.Id, c.Id, $"{c.Id} ({c.Type})", c.Type, c.Uri, "AES-256 + Poly1305", "-",
                    false, 0, 0, 0, 0, "从未校验", Loading: true);
            })
            .ToArray();
        return fresh;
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

    // ---------------------------------------------------------------- quick actions (the job engine is in AppStore.Jobs.cs)

    public void TriggerQuickBackup()
    {
        string targetRepo = TargetRepo;
        var plans = Plans.Peek();
        var plan = plans.FirstOrDefault(p => p.Repo == targetRepo) ?? plans[0];
        RunJob("backup", plan.Name, plan.Repo);
    }

    public void RunPolicyPrune() => RunJob("forget --prune", "Policy Prune", TargetRepo);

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
