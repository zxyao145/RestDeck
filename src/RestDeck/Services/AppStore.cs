using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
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

/// <summary>The sidebar's views in order; <see cref="Excludes"/> is listed apart, under "全局设置".</summary>
public static class Nav
{
    public static readonly IReadOnlyList<NavItem> Items =
    [
        new(ViewIds.Overview, "概览", "Overview"),
        new(ViewIds.Plans, "备份计划", "Plans"),
        new(ViewIds.Snapshots, "快照与恢复", "Snapshots"),
        new(ViewIds.Repos, "仓库管理", "Repositories"),
        new(ViewIds.Tasks, "任务与日志", "Tasks & CLI"),
    ];

    public static readonly NavItem Excludes = new(ViewIds.Excludes, "全局排除规则", "Global Excludes");
}

public enum ToastTone { Zinc, Emerald, Amber }

/// <summary>The job currently shown in the live banner.</summary>
public sealed record ActiveJob(
    string TaskId, string Type, string PlanName, string RepoId, int Progress, string CurrentFile, string Stats,
    bool Indeterminate = false, bool Stopping = false);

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
    public State<string?> ResticVersion { get; } = new((string?)null);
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
        if (warning is not null) Toast(warning, ToastTone.Amber, durationMs: 10_000); // names where the broken file went: give time to read it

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
        if (!ResticMissing.Peek()) _ = LoadResticVersionAsync();
        _ = RefreshAllAsync();
        ArmScheduler();
    }

    async Task LoadResticVersionAsync()
    {
        string? version;
        try { version = await _runner.GetVersionAsync().ConfigureAwait(false); }
        catch (Exception) { return; } // The version is optional; keep the existing ready indicator.
        if (!string.IsNullOrWhiteSpace(version)) Ui(() => ResticVersion.Value = version);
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
    /// <see cref="UpdateConfig"/> for user actions: when the config cannot be written, says so in a toast and returns false,
    /// with the config and state unchanged.
    /// </summary>
    bool TryUpdateConfig(Func<AppConfig, AppConfig> change)
    {
        try
        {
            UpdateConfig(change);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Toast($"配置保存失败：{e.Message}", ToastTone.Amber);
            return false;
        }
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
            var item = Nav.Items.Append(Nav.Excludes).FirstOrDefault(n => n.Id == id) ?? Nav.Items[0];
            return $"{item.Label} ({item.En})";
        }
    }

    /// <summary>Shows the view; leaving the task list ends its multi-select.</summary>
    public void SwitchView(string viewId) => Reactive.Batch(() =>
    {
        if (viewId != ViewIds.Tasks && TaskSelecting.Peek()) SetTaskSelecting(false);
        CurrentView.Value = viewId;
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
        Plans.Value.Where(p => (SelectedRepo.Value == "all" || p.Repos.Any(r => r.RepoId == SelectedRepo.Value)) && MatchQuery(p.SearchText)).ToArray();

    public IReadOnlyList<Snapshot> FilteredSnapshots() =>
        Snapshots.Value.Where(s => MatchRepo(s.Repo, s.Id) && MatchQuery(s.SearchText)).ToArray();

    public IReadOnlyList<TaskRecord> FilteredTasks() =>
        Tasks.Value.Where(t => MatchRepo(t.Repo, t.Id) && MatchQuery(t.SearchText)).ToArray();

    // ---------------------------------------------------------------- toast & clipboard

    public void Toast(string message, ToastTone tone = ToastTone.Zinc, int durationMs = 2600) =>
        Toasts.Show(new ToastOptions
        {
            Title = message,
            DurationMs = durationMs,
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

    // ---------------------------------------------------------------- timers (the job engine is in AppStore.Jobs.cs, plans in AppStore.Plans.cs)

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
            if (!TryUpdateConfig(c => c with { GlobalExcludes = lines })) return; // the draft stays for a retry
            GlobalExcludes.Value = lines;
            GlobalExcludesDraft.Value = null;
            Toast($"全局排除规则已保存 ({ResticCli.ExcludeRules(lines).Count} 条)", ToastTone.Emerald);
        });
    }
}
