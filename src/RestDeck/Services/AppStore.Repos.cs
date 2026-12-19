using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>What one refresh learned about a repo: either an <see cref="Error"/> or the loaded data.</summary>
internal sealed record RepoLoad(string? Error, IReadOnlyList<Snapshot> Snapshots, RepoStats? Stats, int Version, bool Locked);

public sealed partial class AppStore
{
    const string UnparseableMessage = "无法解析 restic 输出";

    // Refreshes of one repo can overlap (a job ends while Start's refresh runs): only the newest one may write its result.
    readonly Lock _refreshLock = new();
    readonly Dictionary<string, int> _refreshGen = [];

    /// <summary>Refreshes every repo, one after the other. Never throws.</summary>
    public async Task RefreshAllAsync()
    {
        foreach (string id in _config.Repos.Select(r => r.Id).ToArray())
            await RefreshRepoAsync(id).ConfigureAwait(false);
    }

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
        async Task<(ResticResult Result, string? Error)> Run(params string[] args)
        {
            var result = await _runner.RunAsync(ResticCli.Call(repoArgs, [.. args, "--no-lock"]), repo).ConfigureAwait(false);
            return (result, result.ExitCode == ResticExit.Ok ? null : ExitError(result));
        }

        var config = await Run("cat", "config");
        if (config.Error is not null) return Failed(config.Error);
        var snapshots = await Run("snapshots", "--json");
        if (snapshots.Error is not null) return Failed(snapshots.Error);
        var stats = await Run("stats", "--json", "--mode", "raw-data");
        if (stats.Error is not null) return Failed(stats.Error);
        var locks = await Run("list", "locks");
        if (locks.Error is not null) return Failed(locks.Error);

        try
        {
            return new RepoLoad(null,
                ResticJson.ParseSnapshots(snapshots.Result.Stdout, repo.Id),
                ResticJson.ParseStats(stats.Result.Stdout),
                ResticJson.ParseConfigVersion(config.Result.Stdout),
                locks.Result.Stdout.Trim().Length > 0);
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
        _ => r.Stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? $"restic 退出码 {r.ExitCode}",
    };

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
}
