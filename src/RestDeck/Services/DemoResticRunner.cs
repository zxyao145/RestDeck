using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>
/// Stand-in runner for previews and UI tests: restic counts as installed and answers the read commands with
/// restic-shaped JSON built from <see cref="MockData"/>; every other command succeeds with no output.
/// </summary>
public sealed class DemoResticRunner : IResticRunner
{
    const string LockedRepo = "local-nvme-archive";
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public bool IsAvailable => true;
    public Task<string?> GetVersionAsync() => Task.FromResult<string?>("0.20.0");

    public Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null,
        CancellationToken cancel = default)
    {
        var args = Subcommand(call.Args);
        string stdout = args.Count == 0 ? "" : args[0] switch
        {
            "cat" when args.Contains("config") => """{"version":2,"id":"8f12c9a0"}""",
            "snapshots" => Snapshots(repo.Id),
            "stats" => Stats(repo.Id),
            "list" when args.Contains("locks") => repo.Id == LockedRepo ? "3f2a9c1d7b\n" : "",
            "ls" => Ls(args),
            "backup" when onStdoutLine is not null => Backup(onStdoutLine),
            _ => "",
        };
        return Task.FromResult(new ResticResult(0, stdout, ""));
    }

    /// <summary>The arguments from the subcommand on: everything after the leading <c>-r</c>/<c>-o</c> pairs.</summary>
    static List<string> Subcommand(IReadOnlyList<string> args)
    {
        int i = 0;
        while (i + 1 < args.Count && args[i] is "-r" or "-o") i += 2;
        return args.Skip(i).ToList();
    }

    static string Json(object o) => JsonSerializer.Serialize(o);

    static string Snapshots(string repoId) => Json(MockData.Snapshots().Where(s => s.Repo == repoId).Select(s => new
    {
        time = Fmt.ParseLocalTime(s.Time).ToString("o", Inv),
        paths = s.Paths,
        hostname = s.Host,
        tags = s.Tags,
        id = s.Id + new string('0', 56),
        short_id = s.Id,
        summary = new { total_bytes_processed = (long)(ParseSize(s.Size) ?? 0) },
    }));

    static string Stats(string repoId)
    {
        var r = MockData.Repos().First(x => x.Id == repoId);
        return Json(new
        {
            total_size = (long)(r.DedupSizeGB * 1e9),
            total_uncompressed_size = (long)(r.RawSizeGB * 1e9),
            compression_space_saving = 100 - r.DedupRatio,
            snapshots_count = r.SnapshotsCount,
        });
    }

    /// <summary>restic 0.20 <c>ls --json &lt;snapshot&gt; [dir]</c>: the snapshot line, the dir itself (unless it is the root), then its children.</summary>
    static string Ls(List<string> args)
    {
        var positional = args.Skip(1).Where(a => !a.StartsWith('-')).ToList();
        string dir = positional.Count > 1 ? positional[1] : "/";
        var snapshot = MockData.Snapshots().FirstOrDefault(s => positional.Count > 0 && s.Id == positional[0]);
        var sb = new StringBuilder();
        if (snapshot is not null)
            sb.AppendLine(Json(new
            {
                time = Fmt.ParseLocalTime(snapshot.Time).ToString("o", Inv),
                paths = snapshot.Paths,
                hostname = snapshot.Host,
                id = snapshot.Id + new string('0', 56),
                short_id = snapshot.Id,
                message_type = "snapshot",
                struct_type = "snapshot",
            }));

        if (dir != "/" && MockData.MockFs.TryGetValue(ResticCli.ParentPath(dir), out var siblings)
            && siblings.FirstOrDefault(e => e.Name == dir[(dir.LastIndexOf('/') + 1)..]) is { } self)
            sb.AppendLine(Node(self, dir));
        if (MockData.MockFs.TryGetValue(dir, out var children))
            foreach (var e in children) sb.AppendLine(Node(e, ResticCli.ChildPath(dir, e.Name)));
        return sb.ToString();
    }

    static string Node(FsEntry e, string path) => Json(new
    {
        name = e.Name,
        type = e.IsDir ? "dir" : "file",
        path,
        size = e.IsDir ? (long?)null : (long)(ParseSize(e.Size) ?? 0),
        permissions = e.Perm,
        mtime = Fmt.ParseLocalTime(e.MTime + ":00").ToString("o", Inv),
        message_type = "node",
        struct_type = "node",
    });

    static string Backup(Action<string> onLine)
    {
        onLine("""{"message_type":"status","percent_done":0.4,"total_files":1858,"files_done":743,"total_bytes":19768000000,"bytes_done":7907000000,"seconds_elapsed":4,"seconds_remaining":6,"current_files":["/var/backups/postgres/prod_all.sql.gz"]}""");
        onLine("""{"message_type":"status","percent_done":0.9,"total_files":1858,"files_done":1672,"total_bytes":19768000000,"bytes_done":17791000000,"seconds_elapsed":9,"seconds_remaining":1,"current_files":["/etc/postgresql/pg_hba.conf"]}""");
        onLine("""{"message_type":"summary","files_new":4,"files_changed":12,"files_unmodified":1842,"dirs_new":0,"dirs_changed":3,"dirs_unmodified":83,"data_blobs":84,"tree_blobs":4,"data_added":130660000,"data_added_packed":50550000,"total_files_processed":1858,"total_bytes_processed":19768000000,"total_duration":14.2,"snapshot_id":"a8f3d91c0000"}""");
        return "";
    }

    /// <summary>"18.4 GB" (decimal) or "48.2 MiB" (binary) as bytes; null for "-".</summary>
    static double? ParseSize(string text)
    {
        var parts = text.Split(' ');
        if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, Inv, out double n)) return null;
        double unit = parts[1] switch
        {
            "B" => 1, "KiB" => 1024, "MiB" => 1024 * 1024, "GiB" => 1024.0 * 1024 * 1024, "KB" => 1e3, "MB" => 1e6, "GB" => 1e9, _ => 0,
        };
        return n * unit;
    }
}
