using System.Collections.Generic;
using System.Linq;

namespace RestDeck.Models;

public sealed record Repository(
    string Id,
    string Name,
    string Label,
    string Type,
    string Uri,
    string Encryption,
    string Compression,
    bool Locked,
    double RawSizeGB,
    double DedupSizeGB,
    double DedupRatio,
    int SnapshotsCount,
    string LastCheck,
    double UncompressedGB = 0,
    string? Error = null,
    bool Loading = false)
{
    public string SearchText => string.Join(' ', Id, Name, Label, Type, Uri, Encryption, Compression, LastCheck).ToLowerInvariant();
}

public sealed record Retention(int Last, int Daily, int Weekly, int Monthly);

/// <summary>
/// A plan's latest finished backup on one of its repos (dry runs excluded): <see cref="Status"/> is ok, warning, stopped,
/// failed or never; <see cref="TaskId"/> is null when the plan never ran there.
/// </summary>
public sealed record PlanRepoStatus(string RepoId, string Status, string LastRun, string? TaskId, string DataAdded);

/// <summary>A plan card. <see cref="Status"/> is the worst of <see cref="Repos"/>, or "invalid" for a cron that never fires.</summary>
public sealed record BackupPlan(
    string Id,
    string Name,
    IReadOnlyList<PlanRepoStatus> Repos,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Excludes,
    string Cron,
    string CronHuman,
    Retention Retention,
    IReadOnlyList<string> Tags,
    string Status,
    string NextRun)
{
    public string SearchText =>
        string.Join(' ', Id, Name, string.Join(' ', Repos.Select(r => r.RepoId)), string.Join(' ', Paths), string.Join(' ', Excludes), Cron, CronHuman,
                string.Join(' ', Tags), Status, NextRun)
            .ToLowerInvariant();
}

public sealed record Snapshot(
    string Id,
    string Repo,
    string Time,
    string Host,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> Tags,
    string Size,
    long? ProcessedBytes = null)
{
    public string SearchText => string.Join(' ', Id, Repo, Time, Host, string.Join(' ', Paths), string.Join(' ', Tags), Size).ToLowerInvariant();
}

public enum JobStatus { Running, Success, Warning, Failed, Cancelled }

/// <remarks><see cref="BytesDone"/>/<see cref="TotalBytes"/> are restic's latest progress (bytes_done or bytes_restored, total_bytes), so a running or stopped job has a size too.</remarks>
public sealed record TaskStats(int FilesNew, int FilesChanged, int FilesUnchanged, int Dirs, string DataAdded, string Processed, long ProcessedBytes = 0, long AddedPackedBytes = 0,
    long BytesDone = 0, long TotalBytes = 0);

public sealed record TaskRecord(
    string Id,
    string Type,
    string Plan,
    string Repo,
    JobStatus Status,
    string Time,
    string Duration,
    string DataAdded,
    string Command,
    TaskStats Stats,
    string Logs,
    string? PlanId = null)
{
    public string SearchText => string.Join(' ', Id, Type, Plan, Repo, Time, Duration, DataAdded, Command, Logs).ToLowerInvariant();
}

public sealed record FsEntry(string Name, bool IsDir, string Perm, string Size, string MTime);

public sealed record NavItem(string Id, string Label, string En);
