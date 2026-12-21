using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>What the add/edit repository dialog is doing: connect to an existing repo, create one with <c>restic init</c>, or edit a saved one.</summary>
public enum RepoEditorMode { Connect, Create, Edit }

public enum RepoTestState { None, Testing, Ok, Missing, WrongPassword, Failed }

/// <summary>
/// The dialog's form. <see cref="Message"/> is the last test or save outcome (or a validation error when <see cref="Test"/> is None);
/// <see cref="Busy"/> is set while restic runs.
/// </summary>
public sealed record RepoDraft(
    RepoEditorMode Mode, string Name, string Type, string Uri, string AccessKeyId, string SecretAccessKey, string SshKeyPath, string Password,
    RepoTestState Test, string? Message = null, bool Busy = false)
{
    // S3 only: the parts the dialog edits. Changing one rebuilds Uri (see EditRepo); Uri stays what gets saved.
    public string Endpoint { get; init; } = "";
    public string Bucket { get; init; } = "";
    public string RepoPath { get; init; } = "";

    /// <summary>The repo this draft was copied from ("复制"), for the dialog title; null for a plain add or edit.</summary>
    public string? CopyOf { get; init; }

    /// <summary>Edit, after a test or save found no repo at the edited location: saving now runs <c>restic init</c> there.</summary>
    public bool OffersInit => Mode == RepoEditorMode.Edit && Test == RepoTestState.Missing;
}

/// <summary>What one refresh learned about a repo: either an <see cref="Error"/> or the loaded data.</summary>
internal sealed record RepoLoad(string? Error, IReadOnlyList<Snapshot> Snapshots, RepoStats? Stats, int Version, bool Locked);

public sealed partial class AppStore
{
    const string UnparseableMessage = "无法解析 restic 输出";
    const string ConnectTimeoutMessage = "无法连接仓库（60 秒超时）";
    const string ReadTimeoutMessage = "restic 响应超时";

    /// <summary>
    /// Bound on <c>cat config</c>, the first call made against a repo: restic retries an unreachable backend (an offline
    /// R2/B2 endpoint) for many minutes. Settable so tests can shrink it.
    /// </summary>
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Bound on the other read-only calls: a refresh's snapshots, stats and list locks, and the explorer's ls. Jobs have
    /// no timeout: a backup, restore, check or prune may run for hours, and the user can stop it.
    /// </summary>
    internal TimeSpan ReadTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Runs a read-only call that is cancelled (SIGINT, through the runner) after <paramref name="timeout"/>; null when it timed out.</summary>
    async Task<ResticResult?> RunRead(ResticCall call, RepoConfig repo, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var result = await _runner.RunAsync(call, repo, cancel: cts.Token).ConfigureAwait(false);
            return result.ExitCode != ResticExit.Ok && cts.IsCancellationRequested ? null : result;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return null;
        }
    }

    // Refreshes of one repo can overlap (a job ends while Start's refresh runs): only the newest one may write its result.
    readonly Lock _refreshLock = new();
    readonly Dictionary<string, int> _refreshGen = [];

    /// <summary>Refreshes every repo in parallel, so a slow or unreachable one never keeps the others loading. Never throws.</summary>
    public Task RefreshAllAsync() =>
        Task.WhenAll(_config.Repos.Select(r => r.Id).ToArray().Select(RefreshRepoAsync));

    /// <summary>
    /// Loads a repo's version, snapshots, stats and locks (read-only, no repo lock, not queued as a job) and writes them
    /// into state through <see cref="Ui"/>. Failures become the repo's <c>Error</c>; nothing is thrown.
    /// </summary>
    public async Task RefreshRepoAsync(string repoId)
    {
        var repo = _config.Repos.FirstOrDefault(r => r.Id == repoId);
        if (repo is null) return;

        int gen;
        lock (_refreshLock) gen = _refreshGen[repoId] = _refreshGen.GetValueOrDefault(repoId) + 1;

        RepoLoad load;
        try { load = await LoadRepo(repo).ConfigureAwait(false); }
        catch (Exception e) { load = Failed(e.Message); }
        Ui(() => ApplyRefresh(repo, gen, load));
    }

    static RepoLoad Failed(string error) => new(error, [], null, 0, false);

    async Task<RepoLoad> LoadRepo(RepoConfig repo)
    {
        if (!_runner.IsAvailable) return Failed(ResticMissingMessage);

        var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);
        async Task<(string Stdout, string? Error)> Run(TimeSpan timeout, string timedOut, params string[] args)
        {
            if (await RunRead(ResticCli.Call(repoArgs, [.. args, "--no-lock"]), repo, timeout).ConfigureAwait(false) is not { } result)
                return ("", timedOut);
            return (result.Stdout, result.ExitCode == ResticExit.Ok ? null : ExitError(result));
        }

        var config = await Run(ConnectTimeout, ConnectTimeoutMessage, "cat", "config");
        if (config.Error is not null) return Failed(config.Error);
        var snapshots = await Run(ReadTimeout, ReadTimeoutMessage, "snapshots", "--json");
        if (snapshots.Error is not null) return Failed(snapshots.Error);
        var stats = await Run(ReadTimeout, ReadTimeoutMessage, "stats", "--json", "--mode", "raw-data");
        if (stats.Error is not null) return Failed(stats.Error);
        var locks = await Run(ReadTimeout, ReadTimeoutMessage, "list", "locks");
        if (locks.Error is not null) return Failed(locks.Error);

        try
        {
            return new RepoLoad(null,
                ResticJson.ParseSnapshots(snapshots.Stdout, repo.Id),
                ResticJson.ParseStats(stats.Stdout),
                ResticJson.ParseConfigVersion(config.Stdout),
                locks.Stdout.Trim().Length > 0);
        }
        catch (Exception) // the parsers throw FormatException, InvalidOperationException and JsonException on bad output
        {
            return Failed(UnparseableMessage);
        }
    }

    static string ExitError(ResticResult r) => r.ExitCode switch
    {
        ResticExit.RepoMissing => "仓库不存在或无法访问",
        ResticExit.WrongPassword => "仓库密码错误",
        _ => ResticMessage(r),
    };

    /// <summary>
    /// The human message of a failed call: the first non-empty stderr line, where a <c>--json</c> exit_error / error line
    /// (restic 0.20 writes those to stderr) stands for its message text; without stderr, the exit code.
    /// </summary>
    internal static string ResticMessage(ResticResult r)
    {
        string? line = r.Stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null) return $"restic 退出码 {r.ExitCode}";
        if (line.StartsWith('{'))
        {
            try
            {
                return ResticJson.ParseLine(line) switch
                {
                    ResticExitError { Message.Length: > 0 } x => x.Message,
                    ResticError { Message.Length: > 0 } e => e.Message,
                    _ => line,
                };
            }
            catch (Exception) { }
        }
        return line;
    }

    /// <summary>Runs on the UI thread. Drops the result when a newer refresh started or the repo was removed or pointed elsewhere.</summary>
    void ApplyRefresh(RepoConfig repo, int gen, RepoLoad load)
    {
        lock (_refreshLock)
            if (_refreshGen.GetValueOrDefault(repo.Id) != gen) return;
        if (_config.Repos.FirstOrDefault(c => c.Id == repo.Id) is not { } now || now.Type != repo.Type || now.Uri != repo.Uri) return;

        Repository Updated(Repository r)
        {
            if (load.Error is not null) return r with { Loading = false, Error = load.Error };
            double raw = RawBytes(load.Snapshots);
            return r with
            {
                Loading = false,
                Error = null,
                Compression = load.Version >= 2 ? "auto (zstd)" : "不支持压缩",
                Locked = load.Locked,
                SnapshotsCount = load.Snapshots.Count,
                RawSizeGB = Math.Round(raw / 1e9, 6),
                DedupSizeGB = Math.Round(load.Stats!.TotalSize / 1e9, 6),
                UncompressedGB = load.Stats.TotalUncompressedSize / 1e9,
                DedupRatio = raw > 0 ? Math.Round(Math.Max(0, 1 - load.Stats.TotalSize / raw) * 100, 1) : 0,
                LastCheck = LastCheckText(repo.Id),
            };
        }

        Reactive.Batch(() =>
        {
            Repos.Value = Repos.Peek().Select(r => r.Id == repo.Id ? Updated(r) : r).ToArray();
            if (load.Error is null)
                Snapshots.Value = Snapshots.Peek().Where(s => s.Repo != repo.Id).Concat(load.Snapshots)
                    .OrderByDescending(s => s.Time, StringComparer.Ordinal).ToArray();
        });
    }

    /// <summary>
    /// Bytes backed up, summed over each host and path set: the newest snapshot of the group that reports a size
    /// (<paramref name="newestFirst"/> is sorted that way) stands for the whole group.
    /// </summary>
    static double RawBytes(IReadOnlyList<Snapshot> newestFirst) =>
        newestFirst.GroupBy(s => (s.Host, Paths: string.Join('\n', s.Paths)))
            .Sum(g => g.Select(s => s.ProcessedBytes).FirstOrDefault(b => b is not null) ?? 0);

    /// <summary>"2 天前 · 通过" for the most recent finished check of the repo, "从未校验" when there is none.</summary>
    internal string LastCheckText(string repoId)
    {
        var check = Tasks.Peek().FirstOrDefault(t => t.Type == "check" && t.Repo == repoId && t.Status != JobStatus.Running);
        if (check is null) return "从未校验";
        string outcome = check.Status switch
        {
            JobStatus.Success => "通过",
            JobStatus.Warning => "有警告",
            JobStatus.Cancelled => "已停止",
            _ => "失败",
        };
        try { return $"{Fmt.Relative(Fmt.ParseLocalTime(check.Time), _now())} · {outcome}"; }
        catch (FormatException) { return outcome; }
    }

    // ---------------------------------------------------------------- repository management

    public const string S3EndpointHint =
        "R2: https://<ACCOUNT_ID>.r2.cloudflarestorage.com · B2: https://s3.<region>.backblazeb2.com";

    public const string S3EndpointPlaceholder = "https://<ACCOUNT_ID>.r2.cloudflarestorage.com";

    // Bumped on every open: a test or save that finishes after the dialog was closed (or reopened) must not touch it.
    int _repoEditorSession;

    public static string UriPlaceholder(string type) => type switch
    {
        "SFTP" => "sftp:user@host:/path",
        "REST" => "rest:https://host:8000/repo",
        _ => "/Volumes/<disk>/restic",
    };

    /// <summary><c>s3:https://host/bucket/a/b</c> → (<c>https://host</c>, <c>bucket</c>, <c>a/b</c>); the endpoint keeps its scheme, if any.</summary>
    static (string Endpoint, string Bucket, string Path) SplitS3(string uri)
    {
        string rest = uri.Trim();
        if (rest.StartsWith("s3:", StringComparison.Ordinal)) rest = rest[3..];
        int scheme = rest.IndexOf("://", StringComparison.Ordinal);
        int hostEnd = rest.IndexOf('/', scheme < 0 ? 0 : scheme + 3);
        if (hostEnd < 0) return (rest, "", "");
        string[] parts = rest[(hostEnd + 1)..].Split('/', 2);
        return (rest[..hostEnd], parts[0], parts.Length > 1 ? parts[1].Trim('/') : "");
    }

    static string JoinS3(string endpoint, string bucket, string path)
    {
        string uri = $"s3:{endpoint.Trim().TrimEnd('/')}/{bucket.Trim().Trim('/')}";
        path = path.Trim().Trim('/');
        return path.Length == 0 ? uri : $"{uri}/{path}";
    }

    /// <summary>Opens the dialog to connect an existing repo (S3 by default).</summary>
    public void OpenRepoEditor()
    {
        _repoEditorSession++;
        RepoEditor.Value = new RepoDraft(RepoEditorMode.Connect, "", "S3", "", "", "", "", "", RepoTestState.None);
    }

    /// <summary>Opens the dialog to edit a saved repo; its name (the id) is fixed.</summary>
    public void OpenRepoEditor(string repoId)
    {
        if (_config.Repos.FirstOrDefault(r => r.Id == repoId) is not { } r) return;
        _repoEditorSession++;
        var (endpoint, bucket, path) = r.Type == "S3" ? SplitS3(r.Uri) : ("", "", "");
        RepoEditor.Value = new RepoDraft(RepoEditorMode.Edit, r.Id, r.Type, r.Uri, r.AccessKeyId, r.SecretAccessKey, r.SshKeyPath, r.Password, RepoTestState.None)
        {
            Endpoint = endpoint, Bucket = bucket, RepoPath = path,
        };
    }

    /// <summary>
    /// "复制": the add dialog in Create mode with every field of the saved repo filled in, under a free "&lt;id&gt;-copy" name,
    /// so a second repo (say, another bucket path) takes a few edits. Saving works exactly like adding a repo.
    /// </summary>
    public void OpenRepoCopy(string repoId)
    {
        if (_config.Repos.FirstOrDefault(r => r.Id == repoId) is not { } r) return;
        _repoEditorSession++;
        var (endpoint, bucket, path) = r.Type == "S3" ? SplitS3(r.Uri) : ("", "", "");
        RepoEditor.Value = new RepoDraft(RepoEditorMode.Create, CopyName(r.Id), r.Type, r.Uri, r.AccessKeyId, r.SecretAccessKey, r.SshKeyPath, r.Password,
            RepoTestState.None)
        {
            Endpoint = endpoint, Bucket = bucket, RepoPath = path, CopyOf = r.Id,
        };
    }

    /// <summary>"&lt;id&gt;-copy", or "-copy-2", "-copy-3"... when taken.</summary>
    string CopyName(string id)
    {
        string name = id + "-copy";
        for (int n = 2; _config.Repos.Any(r => r.Id == name); n++) name = $"{id}-copy-{n}";
        return name;
    }

    /// <summary>
    /// Applies the change; a changed S3 part rebuilds the Uri, and editing a connection field drops the last test result,
    /// which no longer describes the form.
    /// </summary>
    public void EditRepo(Func<RepoDraft, RepoDraft> change)
    {
        if (RepoEditor.Peek() is not { } d) return;
        var n = change(d);
        if (n.Type == "S3" && (n.Endpoint, n.Bucket, n.RepoPath) != (d.Endpoint, d.Bucket, d.RepoPath))
            n = n with { Uri = JoinS3(n.Endpoint, n.Bucket, n.RepoPath) };
        if (n.Uri != d.Uri || n.Password != d.Password || n.AccessKeyId != d.AccessKeyId || n.SecretAccessKey != d.SecretAccessKey || n.SshKeyPath != d.SshKeyPath)
            n = n with { Test = RepoTestState.None, Message = null };
        RepoEditor.Value = n;
    }

    public void SetRepoMode(RepoEditorMode mode) =>
        EditRepo(d => d.Mode == RepoEditorMode.Edit ? d : d with { Mode = mode, Test = RepoTestState.None, Message = null });

    public void SetRepoType(string type) =>
        EditRepo(d => d with { Type = type, Uri = "", Endpoint = "", Bucket = "", RepoPath = "", Test = RepoTestState.None, Message = null });

    static RepoConfig ToConfig(RepoDraft d) => new(d.Name.Trim(), d.Type, d.Uri.Trim(), d.Password,
        d.Type == "S3" ? d.AccessKeyId : "", d.Type == "S3" ? d.SecretAccessKey : "", d.Type == "SFTP" ? d.SshKeyPath : "");

    /// <summary>Runs <c>cat config</c> on the draft's repo (not a job) and says what it found; the message never contains secrets.</summary>
    async Task<(RepoTestState State, string Message)> Probe(RepoDraft d)
    {
        var repo = ToConfig(d);
        var call = ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "cat", "config", "--json", "--no-lock");
        if (await RunRead(call, repo, ConnectTimeout).ConfigureAwait(false) is not { } result)
            return (RepoTestState.Failed, ConnectTimeoutMessage);
        switch (result.ExitCode)
        {
            case ResticExit.Ok:
                try { return (RepoTestState.Ok, $"连接成功：仓库版本 {ResticJson.ParseConfigVersion(result.Stdout)}"); }
                catch (Exception) { return (RepoTestState.Failed, UnparseableMessage); }
            case ResticExit.RepoMissing:
                return (RepoTestState.Missing, d.Mode switch
                {
                    RepoEditorMode.Create => "仓库不存在，可以新建",
                    RepoEditorMode.Edit => "仓库不存在：请检查地址，或在此位置初始化新仓库",
                    _ => "仓库不存在：请检查地址是否填写正确",
                });
            case ResticExit.WrongPassword:
                return (RepoTestState.WrongPassword, "密码错误");
            default:
                return (RepoTestState.Failed, ResticMessage(result));
        }
    }

    /// <summary>Writes into the open dialog, unless it was closed or reopened since <paramref name="session"/>.</summary>
    void EditRepoIfOpen(int session, Func<RepoDraft, RepoDraft> change) =>
        Ui(() =>
        {
            if (session == _repoEditorSession) EditRepo(change);
        });

    /// <summary>Checks the draft's repo with <c>cat config</c> and shows the outcome in the dialog.</summary>
    public async Task TestRepoConnection()
    {
        if (RepoEditor.Peek() is not { Busy: false } d) return;
        if (!_runner.IsAvailable) { Toast(ResticMissingMessage, ToastTone.Amber); return; }
        if (Validate(d, checkName: false) is { } invalid)
        {
            EditRepo(x => x with { Test = RepoTestState.None, Message = invalid });
            return;
        }
        int session = _repoEditorSession;
        EditRepo(x => x with { Busy = true, Test = RepoTestState.Testing, Message = null });
        (RepoTestState State, string Message) outcome;
        try { outcome = await Probe(d).ConfigureAwait(false); }
        catch (Exception e) { outcome = (RepoTestState.Failed, e.Message); }
        EditRepoIfOpen(session, x => x with { Busy = false, Test = outcome.State, Message = outcome.Message });
    }

    string? Validate(RepoDraft d, bool checkName = true)
    {
        string name = d.Name.Trim();
        if (checkName && name.Length == 0) return "请填写仓库名称";
        if (checkName && d.Mode != RepoEditorMode.Edit && _config.Repos.Any(r => r.Id == name)) return "仓库名称已存在";
        if (d.Type == "S3")
        {
            var (endpoint, bucket, _) = SplitS3(d.Uri);
            if (endpoint.Length == 0) return "请填写 Endpoint";
            if (bucket.Length == 0) return "请填写 Bucket 名称";
        }
        else if (d.Uri.Trim().Length == 0) return "请填写仓库地址";
        if (d.Type == "Local" && !ResticCli.IsUsablePath(d.Uri.Trim())) return "本地仓库路径必须是绝对路径或以 ~/ 开头";
        if (d.Password.Length == 0) return "请填写仓库密码";
        return null;
    }

    /// <summary>
    /// Connect and Edit save once <c>cat config</c> succeeds; Create (and Edit when it <see cref="RepoDraft.OffersInit"/>)
    /// runs <c>restic init</c> and saves once it succeeds. A failure stays in the dialog as its <see cref="RepoDraft.Message"/>.
    /// </summary>
    public async Task SaveRepo()
    {
        if (RepoEditor.Peek() is not { Busy: false } d) return;
        if (!_runner.IsAvailable) { Toast(ResticMissingMessage, ToastTone.Amber); return; }
        if (Validate(d) is { } error)
        {
            EditRepo(x => x with { Test = RepoTestState.None, Message = error });
            return;
        }

        int session = _repoEditorSession;
        var repo = ToConfig(d);
        bool runInit = d.Mode == RepoEditorMode.Create || d.OffersInit;
        EditRepo(x => x with { Busy = true, Test = RepoTestState.Testing, Message = null });
        (bool Saved, RepoTestState State, string? Message) outcome;
        try
        {
            if (runInit)
            {
                var init = await _runner.RunAsync(ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "init"), repo).ConfigureAwait(false);
                outcome = init.ExitCode == ResticExit.Ok ? (true, RepoTestState.Ok, null) : (false, RepoTestState.Failed, ResticMessage(init));
            }
            else
            {
                var (state, message) = await Probe(d).ConfigureAwait(false);
                outcome = (state == RepoTestState.Ok, state, message);
            }
        }
        catch (Exception e) { outcome = (false, RepoTestState.Failed, e.Message); }

        Ui(() => FinishSave(session, d.Mode, runInit, repo, outcome.Saved, outcome.State, outcome.Message));
    }

    void FinishSave(int session, RepoEditorMode mode, bool init, RepoConfig repo, bool saved, RepoTestState state, string? message)
    {
        bool open = session == _repoEditorSession && RepoEditor.Peek() is not null;
        // restic init already wrote a repo to storage: keep it in the config even if the dialog was closed meanwhile.
        // A save without init changed nothing in storage, so closing the dialog cancels it.
        if (!saved || (!open && !init))
        {
            if (open) EditRepo(x => x with { Busy = false, Test = state, Message = message });
            return;
        }

        try
        {
            var old = _config.Repos.FirstOrDefault(r => r.Id == repo.Id);
            UpdateConfig(c => c with
            {
                Repos = old is null ? [.. c.Repos, repo] : c.Repos.Select(r => r.Id == repo.Id ? repo : r).ToArray(),
            });
            // A new repo or a changed backend is refreshed by UpdateConfig; one with the same backend (new password or keys) is not.
            if (old is not null && old.Type == repo.Type && old.Uri == repo.Uri) _ = RefreshRepoAsync(repo.Id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (open) EditRepo(x => x with { Busy = false, Test = RepoTestState.Failed, Message = $"配置保存失败：{e.Message}" });
            else Toast($"仓库 {repo.Id} 已初始化，但配置保存失败：{e.Message}", ToastTone.Amber);
            return;
        }
        if (open) RepoEditor.Value = null;
        Toast(mode switch
        {
            RepoEditorMode.Create => $"仓库 {repo.Id} 已初始化并添加",
            RepoEditorMode.Edit when init => $"仓库 {repo.Id} 已初始化并更新",
            RepoEditorMode.Edit => $"仓库 {repo.Id} 已更新",
            _ => $"仓库 {repo.Id} 已添加",
        }, ToastTone.Emerald);
    }

    /// <summary>
    /// Removes the repo from RestDeck after confirmation; the repo's snapshots and data stay where they are. Plans that
    /// also back up elsewhere lose it from their targets; a plan it is the only target of blocks the removal.
    /// </summary>
    public void RemoveRepo(string repoId)
    {
        if (RemoveBlocker(repoId) is { } blocker)
        {
            Toast(blocker, ToastTone.Amber);
            return;
        }
        var shared = _config.Plans.Where(p => p.Repos.Contains(repoId)).Select(p => p.Name).ToArray();
        string message = "只会从 RestDeck 中移除该仓库的配置，仓库中的快照和数据不会被删除，之后可以重新连接。"
            + (shared.Length > 0 ? $"同时将从计划 {string.Join("、", shared)} 中移除该仓库。" : string.Empty);
        RequestConfirm(new ConfirmRequest($"移除仓库 {repoId}？", message, "移除", () =>
            {
                if (RemoveBlocker(repoId) is { } now) { Toast(now, ToastTone.Amber); return; }
                Reactive.Batch(() =>
                {
                    if (!TryUpdateConfig(c => c with
                    {
                        Repos = c.Repos.Where(r => r.Id != repoId).ToArray(),
                        Plans = c.Plans.Select(p => p.Repos.Contains(repoId) ? p with { Repos = p.Repos.Where(r => r != repoId).ToArray() } : p).ToArray(),
                    })) return;
                    Snapshots.Value = Snapshots.Peek().Where(s => s.Repo != repoId).ToArray();
                    if (SelectedRepo.Peek() == repoId) SelectedRepo.Value = "all";
                    Toast($"仓库 {repoId} 已移除", ToastTone.Emerald);
                });
            }));
    }

    string? RemoveBlocker(string repoId)
    {
        var plans = _config.Plans.Where(p => p.Repos.Count > 0 && p.Repos.All(r => r == repoId)).Select(p => p.Name).ToArray();
        if (plans.Length > 0) return $"仓库 {repoId} 是计划 {string.Join("、", plans)} 唯一的目标仓库，请先修改或删除这些计划";
        if (HasJobFor(repoId)) return $"仓库 {repoId} 有任务正在执行或排队，请稍后再试";
        return null;
    }

    public bool CheckRepo(string repoId) => RunRestic("check", "Repository Check", repoId, "check", "--read-data-subset=5%");
    public bool PruneRepo(string repoId) => RunJob("prune", "Repository Prune", repoId);
    public bool UnlockRepo(string repoId) => RunJob("unlock", "Repository Unlock", repoId);
}
