using RestDeck.Services;

namespace RestDeck.Tests;

public class ResticJsonTests
{
    internal const string StatusLine = """{"message_type":"status","percent_done":0.1168635975,"total_files":1,"total_bytes":400000000,"bytes_done":46745439,"current_files":["/big/f.bin"]}""";
    internal const string SummaryLine = """{"message_type":"summary","files_new":2,"files_changed":0,"files_unmodified":0,"dirs_new":9,"dirs_changed":0,"dirs_unmodified":0,"data_blobs":2,"tree_blobs":10,"data_added":4939,"data_added_packed":3835,"total_files_processed":2,"total_bytes_processed":12,"total_duration":0.740311208,"backup_start":"2026-12-18T23:08:46.268965-08:00","backup_end":"2026-12-18T23:08:47.009283-08:00","snapshot_id":"7cd18ce9a58dc801fba0663954304bf3ba5163574a5c06b3238767c6085890e9"}""";
    /// <remarks>restic 0.20 reports a snapshot_id even for a dry run, which saves nothing.</remarks>
    internal const string DryRunSummaryLine = """{"message_type":"summary","files_new":147111,"files_changed":0,"files_unmodified":0,"dirs_new":37014,"dirs_changed":0,"dirs_unmodified":0,"data_blobs":76718,"tree_blobs":36634,"data_added":6398369252,"data_added_packed":4369489736,"total_files_processed":147111,"total_bytes_processed":12369159991,"total_duration":33.366211792,"backup_start":"2026-12-20T07:10:52.449536-08:00","backup_end":"2026-12-20T07:11:25.816326-08:00","snapshot_id":"cc5d969b1d03407d53d9375dcba8e79afbc885490808ee02a5ac26fde71e7c67","dry_run":true}""";
    internal const string ErrorLine ="""{"message_type":"error","error":{"message":"/src2/secret: open src2/secret: permission denied"},"during":"archival","item":"/src2/secret"}""";
    internal const string ExitLine = """{"message_type":"exit_error","code":3,"message":"Warning: at least one source file could not be read"}""";
    /// <summary>
    /// A line RestDeck's own handling throws on (ResticJson reads current_files[0] as a string), standing in for any display
    /// bug such as the TimeSpan overflow of an absurd ETA. Should ParseLine ever accept it, pick another such line.
    /// </summary>
    internal const string UnhandledLine = """{"message_type":"status","percent_done":0.5,"bytes_done":5242880,"total_bytes":10485760,"current_files":[1]}""";
    internal const string SnapshotsJson = """[{"time":"2026-12-18T23:08:46.268965-08:00","tree":"288a","paths":["/Users/me/src"],"hostname":"h1","username":"me","tags":["restdeck-plan=plan-1","x"],"program_version":"restic 0.20.0","summary":{"files_new":2,"total_files_processed":2,"total_bytes_processed":12},"id":"7cd18ce9a58d","short_id":"7cd18ce9"},{"time":"2026-12-19T01:00:00-08:00","paths":["/Users/me/src"],"hostname":"h1","id":"aaaa","short_id":"aaaa1111"}]""";
    internal const string LsSrc = """
{"time":"2026-12-18T23:08:46-08:00","paths":["/s/src"],"hostname":"h1","id":"7cd1","short_id":"7cd18ce9","message_type":"snapshot","struct_type":"snapshot"}
{"name":"src","type":"dir","path":"/s/src","permissions":"drwxr-xr-x","mtime":"2026-12-18T23:08:42.637766159-08:00","message_type":"node","struct_type":"node"}
{"name":"a.txt","type":"file","path":"/s/src/a.txt","size":6,"permissions":"-rw-r--r--","mtime":"2026-12-18T23:08:42.637824993-08:00","message_type":"node","struct_type":"node"}
{"name":"sub","type":"dir","path":"/s/src/sub","permissions":"drwxr-xr-x","mtime":"2026-12-18T23:08:42.637904911-08:00","message_type":"node","struct_type":"node"}
""";
    internal const string StatsJson = """{"total_size":3343,"total_uncompressed_size":5323,"compression_ratio":1.59,"compression_progress":100,"compression_space_saving":37.19706932181101,"total_blob_count":12,"snapshots_count":1}""";

    [Fact]
    public void Parses_status() =>
        Assert.Equal(new ResticStatus(0.1168635975, 0, null, 46745439, 400000000, "/big/f.bin"), ResticJson.ParseLine(StatusLine));

    [Fact]
    public void Parses_backup_summary()
    {
        var s = Assert.IsType<ResticSummary>(ResticJson.ParseLine(SummaryLine));
        Assert.StartsWith("7cd18ce9", s.SnapshotId);
        Assert.Equal(4939, s.DataAdded);
        Assert.Equal(3835, s.DataAddedPacked);
        Assert.Equal(12, s.TotalBytesProcessed);
        Assert.False(s.DryRun);
    }

    [Fact]
    public void Parses_dry_run_backup_summary() =>
        Assert.True(Assert.IsType<ResticSummary>(ResticJson.ParseLine(DryRunSummaryLine)).DryRun);

    [Fact]
    public void Parses_error_and_exit_error()
    {
        Assert.Equal(new ResticError("/src2/secret: open src2/secret: permission denied", "/src2/secret"), ResticJson.ParseLine(ErrorLine));
        Assert.Equal(new ResticExitError(3, "Warning: at least one source file could not be read"), ResticJson.ParseLine(ExitLine));
    }

    [Fact]
    public void Restore_summary_with_and_without_fields()
    {
        Assert.Equal(new ResticRestoreSummary(4, 4, 12, 12),
            ResticJson.ParseLine("""{"message_type":"summary","total_files":4,"files_restored":4,"total_bytes":12,"bytes_restored":12}"""));
        Assert.Equal(new ResticRestoreSummary(0, 0, 0, 0), ResticJson.ParseLine("""{"message_type":"summary"}"""));
    }

    [Fact]
    public void Restore_status_uses_bytes_restored() =>
        Assert.Equal(new ResticStatus(0.5, 0, null, 6, 12, null),
            ResticJson.ParseLine("""{"message_type":"status","percent_done":0.5,"total_bytes":12,"bytes_restored":6}"""));

    [Fact]
    public void Non_json_is_null()
    {
        Assert.Null(ResticJson.ParseLine("signal interrupt received, cleaning up"));
        Assert.Null(ResticJson.ParseLine("""{"message_type":"weird"}"""));
    }

    [Fact]
    public void Parses_snapshots_newest_first()
    {
        var r = ResticJson.ParseSnapshots(SnapshotsJson, "repo-1");
        Assert.Equal(["aaaa1111", "7cd18ce9"], r.Select(x => x.Id));
        Assert.Equal(["restdeck-plan=plan-1", "x"], r[1].Tags);
        Assert.Equal("12 B", r[1].Size);
        Assert.Equal(12, r[1].ProcessedBytes);
        Assert.Equal("-", r[0].Size);
        Assert.Null(r[0].ProcessedBytes);
        Assert.Equal(Fmt.LocalTime(DateTimeOffset.Parse("2026-12-18T23:08:46.268965-08:00")), r[1].Time);
        Assert.Equal("h1", r[1].Host);
        Assert.Equal("repo-1", r[1].Repo);
    }

    [Fact]
    public void Ls_skips_the_listed_dir_itself()
    {
        var r = ResticJson.ParseLs(LsSrc, "/s/src");
        Assert.Equal(["a.txt", "sub"], r.Select(x => x.Name));
        Assert.True(r[1].IsDir);
        Assert.Equal("-", r[1].Size);
        Assert.Equal("6 B", r[0].Size);
        Assert.Equal("-rw-r--r--", r[0].Perm);
        Assert.Equal(DateTimeOffset.Parse("2026-12-18T23:08:42.637824993-08:00").ToLocalTime().ToString("yyyy-MM-dd HH:mm"), r[0].MTime);
    }

    [Fact]
    public void Parses_stats_and_config_version()
    {
        Assert.Equal(new RepoStats(3343, 5323, 37.19706932181101, 1), ResticJson.ParseStats(StatsJson));
        Assert.Equal(2, ResticJson.ParseConfigVersion("""{"version": 2, "id": "81b3"}"""));
    }
}
