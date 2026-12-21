using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using RestDeck.Models;

namespace RestDeck.Services;

public abstract record ResticMessage;
public sealed record ResticStatus(double PercentDone, double SecondsElapsed, double? SecondsRemaining, long BytesDone, long TotalBytes, string? CurrentFile) : ResticMessage;
/// <remarks>A <see cref="DryRun"/> summary still carries a <see cref="SnapshotId"/> (restic 0.20), though nothing was saved.</remarks>
public sealed record ResticSummary(int FilesNew, int FilesChanged, int FilesUnmodified, int DirsNew, int DirsChanged, int DirsUnmodified, long DataAdded, long DataAddedPacked, long TotalFilesProcessed, long TotalBytesProcessed, double TotalDuration, string? SnapshotId, bool DryRun = false) : ResticMessage;
public sealed record ResticRestoreSummary(long TotalFiles, long FilesRestored, long TotalBytes, long BytesRestored) : ResticMessage;
public sealed record ResticError(string Message, string? Item) : ResticMessage;
public sealed record ResticExitError(int Code, string Message) : ResticMessage;
public sealed record RepoStats(long TotalSize, long TotalUncompressedSize, double CompressionSpaceSaving, int SnapshotsCount);

/// <summary>Pure parsers for restic's --json output. All fields are optional.</summary>
public static class ResticJson
{
    public static ResticMessage? ParseLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            switch (Str(r, "message_type"))
            {
                case "status":
                    return new ResticStatus(
                        Dbl(r, "percent_done"), Dbl(r, "seconds_elapsed"), DblOrNull(r, "seconds_remaining"),
                        r.TryGetProperty("bytes_restored", out var br) && br.ValueKind == JsonValueKind.Number ? (long)br.GetDouble() : Lng(r, "bytes_done"),
                        Lng(r, "total_bytes"), FirstFile(r));
                case "summary":
                    if (r.TryGetProperty("snapshot_id", out _) || r.TryGetProperty("files_new", out _))
                        return new ResticSummary(
                            (int)Lng(r, "files_new"), (int)Lng(r, "files_changed"), (int)Lng(r, "files_unmodified"),
                            (int)Lng(r, "dirs_new"), (int)Lng(r, "dirs_changed"), (int)Lng(r, "dirs_unmodified"),
                            Lng(r, "data_added"), Lng(r, "data_added_packed"),
                            Lng(r, "total_files_processed"), Lng(r, "total_bytes_processed"),
                            Dbl(r, "total_duration"), Str(r, "snapshot_id"),
                            r.TryGetProperty("dry_run", out var dry) && dry.ValueKind == JsonValueKind.True);
                    return new ResticRestoreSummary(Lng(r, "total_files"), Lng(r, "files_restored"), Lng(r, "total_bytes"), Lng(r, "bytes_restored"));
                case "error":
                    var msg = r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? Str(e, "message") : null;
                    return new ResticError(msg ?? "", Str(r, "item"));
                case "exit_error":
                    return new ResticExitError((int)Lng(r, "code"), Str(r, "message") ?? "");
                default:
                    return null;
            }
        }
        catch (JsonException) { return null; }
    }

    public static IReadOnlyList<Snapshot> ParseSnapshots(string json, string repoId)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<(DateTimeOffset T, Snapshot S)>();
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            var t = DateTimeOffset.Parse(Str(s, "time") ?? "", CultureInfo.InvariantCulture);
            long? processed = s.TryGetProperty("summary", out var sum) && sum.ValueKind == JsonValueKind.Object
                && sum.TryGetProperty("total_bytes_processed", out var tb) && tb.ValueKind == JsonValueKind.Number
                ? tb.GetInt64() : null;
            list.Add((t, new Snapshot(
                Str(s, "short_id") ?? "", repoId, Fmt.LocalTime(t), Str(s, "hostname") ?? "",
                Strs(s, "paths"), Strs(s, "tags"),
                processed is long p ? Fmt.Bytes(p) : "-", processed)));
        }
        return list.OrderByDescending(x => x.T).Select(x => x.S).ToList();
    }

    public static IReadOnlyList<FsEntry> ParseLs(string jsonLines, string dir)
    {
        var result = new List<FsEntry>();
        foreach (var line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object || Str(r, "message_type") != "node" || Str(r, "path") == dir) continue;
                var isDir = Str(r, "type") == "dir";
                var mtime = Str(r, "mtime");
                result.Add(new FsEntry(
                    Str(r, "name") ?? "", isDir, Str(r, "permissions") ?? "",
                    isDir ? "-" : Fmt.Bytes(Lng(r, "size")),
                    mtime is null ? "" : DateTimeOffset.Parse(mtime, CultureInfo.InvariantCulture).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
            }
            catch (JsonException) { }
        }
        return result;
    }

    public static RepoStats ParseStats(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new RepoStats(Lng(r, "total_size"), Lng(r, "total_uncompressed_size"), Dbl(r, "compression_space_saving"), (int)Lng(r, "snapshots_count"));
    }

    public static string? ParseVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Str(doc.RootElement, "version");
    }

    public static int ParseConfigVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return (int)Lng(doc.RootElement, "version");
    }

    static string? FirstFile(JsonElement r) =>
        r.TryGetProperty("current_files", out var f) && f.ValueKind == JsonValueKind.Array && f.GetArrayLength() > 0
            ? f[0].GetString() : null;

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static long Lng(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (long)v.GetDouble() : 0;

    static double Dbl(JsonElement e, string name) => DblOrNull(e, name) ?? 0;

    static double? DblOrNull(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    static IReadOnlyList<string> Strs(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : [];
}
