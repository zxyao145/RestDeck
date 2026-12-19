using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>A directory of the snapshot explorer: loading, failed (<see cref="Error"/>) or loaded.</summary>
public sealed record DirListing(bool Loading, IReadOnlyList<FsEntry> Items, string? Error);

public sealed record ExplorerState(
    string SnapshotId, string CurrentPath, IReadOnlyList<string> Selected, IReadOnlyDictionary<string, DirListing> Dirs);

/// <summary>
/// The restore dialog's form. <see cref="SelectedPaths"/> is the explorer's selection, restored path by path exactly as
/// named; without one, <see cref="Include"/> holds the user's comma-separated restic patterns.
/// </summary>
public sealed record RestoreDraft(
    string SnapshotId, string Repo, string Include, string Target, string Overwrite, bool DryRun, IReadOnlyList<string>? SelectedPaths = null);

public sealed partial class AppStore
{
    public const string DefaultRestoreTarget = "~/Downloads/restic-restore";
    const string NoMatchMessage = "没有文件匹配所选路径";

    const string RootPath = "/";

    // ---------------------------------------------------------------- snapshot explorer

    public void OpenExplorer(string snapshotId)
    {
        if (Snapshots.Peek().All(s => s.Id != snapshotId)) return;
        Explorer.Value = new ExplorerState(snapshotId, RootPath, [], new Dictionary<string, DirListing>());
        LoadDir(snapshotId, RootPath);
    }

    public void CloseExplorer() => Explorer.Value = null;

    public void NavigateExplorer(string path)
    {
        if (Explorer.Peek() is not { } e) return;
        Explorer.Value = e with { CurrentPath = path };
        if (!e.Dirs.ContainsKey(path)) LoadDir(e.SnapshotId, path);
    }

    /// <summary>The directory as loaded so far; one that was never requested counts as loading.</summary>
    public DirListing ExplorerListing(string path) =>
        Explorer.Value is { } e && e.Dirs.TryGetValue(path, out var l) ? l : new DirListing(true, [], null);

    /// <summary>The <c>restic ls</c> that lists <paramref name="path"/> of the explorer's snapshot; null when its repo is gone.</summary>
    ResticCall? LsCall(string snapshotId, string path) =>
        RepoOfSnapshot(snapshotId) is { } repo
            ? ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "ls", "--json", "--no-lock", snapshotId, path)
            : null;

    /// <summary>The command shown in the explorer footer: the <c>ls</c> for the directory on screen.</summary>
    public string ExplorerCommand(ExplorerState e) => LsCall(e.SnapshotId, e.CurrentPath)?.Display ?? string.Empty;

    RepoConfig? RepoOfSnapshot(string snapshotId) =>
        Snapshots.Peek().FirstOrDefault(s => s.Id == snapshotId) is { } snap
            ? _config.Repos.FirstOrDefault(r => r.Id == snap.Repo)
            : null;

    void SetDir(string snapshotId, string path, DirListing listing)
    {
        // The explorer may have been closed, or pointed at another snapshot, while the ls ran.
        if (Explorer.Peek() is not { } e || e.SnapshotId != snapshotId) return;
        Explorer.Value = e with { Dirs = new Dictionary<string, DirListing>(e.Dirs) { [path] = listing } };
    }

    void LoadDir(string snapshotId, string path)
    {
        SetDir(snapshotId, path, new DirListing(true, [], null));
        if (!_runner.IsAvailable)
        {
            Toast(ResticMissingMessage, ToastTone.Amber);
            SetDir(snapshotId, path, new DirListing(false, [], ResticMissingMessage));
            return;
        }
        if (RepoOfSnapshot(snapshotId) is not { } repo || LsCall(snapshotId, path) is not { } call)
        {
            SetDir(snapshotId, path, new DirListing(false, [], "仓库不存在"));
            return;
        }
        _ = LoadDirAsync(snapshotId, path, repo, call);
    }

    async Task LoadDirAsync(string snapshotId, string path, RepoConfig repo, ResticCall call)
    {
        DirListing listing;
        try
        {
            var result = await RunRead(call, repo, ReadTimeout).ConfigureAwait(false);
            listing = result is null ? new DirListing(false, [], ReadTimeoutMessage)
                : result.ExitCode == ResticExit.Ok ? new DirListing(false, ResticJson.ParseLs(result.Stdout, path), null)
                : new DirListing(false, [], ExitError(result));
        }
        catch (Exception)
        {
            listing = new DirListing(false, [], UnparseableMessage);
        }
        Ui(() => SetDir(snapshotId, path, listing));
    }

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
        var here = e.Dirs.TryGetValue(e.CurrentPath, out var l)
            ? l.Items.Select(i => ResticCli.ChildPath(e.CurrentPath, i.Name)).ToArray()
            : [];
        var selected = e.Selected.Except(here).Concat(selectedHere).ToList();
        Explorer.Value = e with { Selected = selected };
    }

    /// <summary>Restores the selection, kept as a list (a name may contain ", "); with nothing selected, the directory on screen.</summary>
    public void OpenRestoreFromExplorer()
    {
        if (Explorer.Peek() is not { } e) return;
        if (e.Selected.Count > 0) OpenRestore(e.SnapshotId, string.Empty, [.. e.Selected]);
        else OpenRestore(e.SnapshotId, e.CurrentPath);
    }

    // ---------------------------------------------------------------- restore & forget

    public void OpenRestore(string snapshotId, string include, IReadOnlyList<string>? selectedPaths = null)
    {
        var snap = Snapshots.Peek().FirstOrDefault(s => s.Id == snapshotId);
        if (snap is null) return;
        Restore.Value = new RestoreDraft(snapshotId, snap.Repo, include, DefaultRestoreTarget, "always", false, selectedPaths);
    }

    public void EditRestore(Func<RestoreDraft, RestoreDraft> change)
    {
        if (Restore.Peek() is { } d) Restore.Value = change(d);
    }

    /// <summary>The --include patterns: each selected path made literal, or the typed patterns; none for "/".</summary>
    static IReadOnlyList<string> RestoreIncludes(RestoreDraft d) =>
        d.SelectedPaths is { } selected ? selected.Select(ResticCli.LiteralPattern).ToArray()
        : d.Include.Trim() is { Length: > 0 } inc && inc != RootPath ? ResticCli.SplitCommas(inc)
        : [];

    /// <summary>The restore the draft stands for; null when its repo no longer exists. Preview and run use this same call.</summary>
    ResticCall? RestoreCall(RestoreDraft d)
    {
        if (_config.Repos.FirstOrDefault(r => r.Id == d.Repo) is not { } repo) return null;
        string target = ResticCli.ExpandHome(string.IsNullOrWhiteSpace(d.Target) ? DefaultRestoreTarget : d.Target.Trim(), ResticCli.Home);
        return ResticCli.Restore(ResticCli.RepoArgs(repo, ResticCli.Home), d.SnapshotId, target, RestoreIncludes(d), d.Overwrite, d.DryRun);
    }

    public string RestorePreview(RestoreDraft d) => RestoreCall(d)?.Display ?? RepoMissing(d.Repo);

    public void ExecuteRestore()
    {
        if (Restore.Peek() is not { } d) return;
        if (RestoreCall(d) is not { } call)
        {
            Toast(RepoMissing(d.Repo), ToastTone.Amber);
            return;
        }
        bool filtered = RestoreIncludes(d).Count > 0;
        bool started = EnqueueJob(new JobSpec("restore", $"Restore {d.SnapshotId}", d.Repo, null, async run =>
        {
            var result = await run.Restic(call, json: true);
            var status = StatusForExit(result.ExitCode);
            if (run.LastRestoreSummary is not { } s) return status;
            run.Log($"恢复完成：{s.FilesRestored}/{s.TotalFiles} 个文件，{Fmt.Bytes(s.BytesRestored)}");
            // restic exits 0 when no path matched the includes (its summary is then empty); that is not a successful restore.
            if (filtered && status == JobStatus.Success && s.FilesRestored == 0 && s.TotalFiles == 0)
            {
                run.Log(NoMatchMessage);
                return JobStatus.Warning;
            }
            return status;
        }), scheduled: false);
        if (!started) return; // busy or no restic: keep the dialog so the user can retry
        Reactive.Batch(() =>
        {
            Restore.Value = null;
            Explorer.Value = null;
        });
    }

    /// <summary>Asks first, then runs <c>restic forget &lt;id&gt;</c> (never <c>--prune</c>) as a job.</summary>
    public void ForgetSnapshot(string snapshotId)
    {
        if (Snapshots.Peek().FirstOrDefault(s => s.Id == snapshotId) is not { } snap) return;
        RequestConfirm(new ConfirmRequest($"移除快照 {snapshotId}？",
            "快照会被标记为移除 (Forget)，但仓库中的数据要在执行 Prune 后才会回收。", "移除",
            () => RunForget(snap)));
    }

    void RunForget(Snapshot snap) =>
        EnqueueJob(new JobSpec("forget", $"Forget {snap.Id}", snap.Repo, null, async run =>
        {
            var repo = _config.Repos.FirstOrDefault(r => r.Id == snap.Repo) ?? throw new InvalidOperationException(RepoMissing(snap.Repo));
            var result = await run.Restic(ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "forget", snap.Id), json: false);
            if (result.ExitCode == ResticExit.Ok) Ui(() => Toast($"快照 {snap.Id} 已标记移除 (Forget)", ToastTone.Amber));
            return StatusForExit(result.ExitCode);
        }), scheduled: false);
}
