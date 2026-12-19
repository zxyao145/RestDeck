using RestDeck.Models;
using RestDeck.Services;
using static RestDeck.Tests.ResticJsonTests;

namespace RestDeck.Tests;

public class RepoRefreshTests
{
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");
    static readonly RepoConfig R2 = new("r2", "Local", "/tmp/r2", "pw");

    static AppConfig Config(params RepoConfig[] repos) => new("host-a", null, repos, [], []);

    /// <summary>The restic subcommand of a call on a Local repo: the arguments after <c>-r &lt;uri&gt;</c>.</summary>
    static string Sub(ResticCall c) => string.Join(' ', c.Args.Skip(2));

    static FakeReply Healthy(ResticCall c) => Sub(c) switch
    {
        var s when s.StartsWith("cat config") => new FakeReply(Stdout: """{"version":2,"id":"81b3"}"""),
        var s when s.StartsWith("snapshots") => new FakeReply(Stdout: SnapshotsJson),
        var s when s.StartsWith("stats") => new FakeReply(Stdout: StatsJson),
        _ => new FakeReply(), // list locks: none
    };

    static (AppStore Store, FakeResticRunner Runner) Create(Func<ResticCall, FakeReply>? respond = null, params RepoConfig[] repos)
    {
        var (store, runner, _, _) = StoreFactory.Create(Config(repos.Length > 0 ? repos : [R1]));
        runner.Respond = respond ?? Healthy;
        return (store, runner);
    }

    static Repository Repo(AppStore s, string id) => s.Repos.Value.Single(r => r.Id == id);

    [Fact]
    public async Task Refresh_populates_snapshots_and_stats()
    {
        var (s, runner) = Create();

        await s.RefreshRepoAsync("r1");

        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r1"));
        var r = Repo(s, "r1");
        Assert.Equal(2, r.SnapshotsCount);
        Assert.Equal("auto (zstd)", r.Compression);
        Assert.False(r.Locked);
        Assert.False(r.Loading);
        Assert.Null(r.Error);
        Assert.Equal(Math.Round(3343 / 1e9, 6), r.DedupSizeGB);
        Assert.Equal(Math.Round(12 / 1e9, 6), r.RawSizeGB); // newest snapshot of the group has no size: the older one's 12 B counts
        Assert.Equal(5323 / 1e9, r.UncompressedGB);
        Assert.Equal(0, r.DedupRatio); // raw is smaller than stored: clamped
        Assert.NotEmpty(runner.Calls);
        Assert.All(runner.Calls, c => Assert.Contains("--no-lock", c.Call.Args));
        Assert.Contains(runner.Calls, c => Sub(c.Call).StartsWith("cat config"));
        Assert.Contains(runner.Calls, c => Sub(c.Call).StartsWith("list locks"));
    }

    [Fact]
    public async Task Dedup_ratio_is_the_share_saved_against_raw_size()
    {
        const string Snaps = """[{"time":"2026-12-19T01:00:00Z","paths":["/a"],"hostname":"h","id":"a1","short_id":"a1","summary":{"total_bytes_processed":1000}}]""";
        const string Stats = """{"total_size":250,"total_uncompressed_size":400,"compression_space_saving":10,"snapshots_count":1}""";
        var (s, _) = Create(c => Sub(c) switch
        {
            var x when x.StartsWith("snapshots") => new FakeReply(Stdout: Snaps),
            var x when x.StartsWith("stats") => new FakeReply(Stdout: Stats),
            _ => Healthy(c),
        });

        await s.RefreshRepoAsync("r1");

        Assert.Equal(75, Repo(s, "r1").DedupRatio);
    }

    [Fact]
    public async Task Version_1_repo_has_no_compression()
    {
        var (s, _) = Create(c => Sub(c).StartsWith("cat config") ? new FakeReply(Stdout: """{"version":1}""") : Healthy(c));

        await s.RefreshRepoAsync("r1");

        Assert.Equal("不支持压缩", Repo(s, "r1").Compression);
    }

    [Fact]
    public async Task Unreachable_repo_shows_error_and_others_still_load()
    {
        var (s, _) = Create(c => c.Args[1] == "/tmp/r1" && Sub(c).StartsWith("cat config") ? new FakeReply(10, Stderr: "Fatal: repository does not exist") : Healthy(c), R1, R2);

        await s.RefreshAllAsync();

        var r1 = Repo(s, "r1");
        Assert.Equal("仓库不存在或无法访问", r1.Error);
        Assert.False(r1.Loading);
        var r2 = Repo(s, "r2");
        Assert.Null(r2.Error);
        Assert.False(r2.Loading);
        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r2"));
        Assert.DoesNotContain(s.Snapshots.Value, x => x.Repo == "r1");
    }

    [Fact]
    public async Task Wrong_password_error_text()
    {
        var (s, _) = Create(c => new FakeReply(12, Stderr: "Fatal: wrong password or no key found"));
        await s.RefreshRepoAsync("r1");
        Assert.Equal("仓库密码错误", Repo(s, "r1").Error);
    }

    [Fact]
    public async Task Json_exit_error_on_stderr_is_decoded()
    {
        var (s, _) = Create(c => new FakeReply(1, Stderr: """{"message_type":"exit_error","code":1,"message":"Fatal: boom decoded"}""" + "\n"));
        await s.RefreshRepoAsync("r1");
        Assert.Equal("Fatal: boom decoded", Repo(s, "r1").Error);
    }

    [Fact]
    public async Task Other_exit_codes_show_the_first_non_empty_stderr_line()
    {
        var (s, _) = Create(c => new FakeReply(1, Stderr: "\n  \nFatal: unable to open config file\nsecond line\n"));
        await s.RefreshRepoAsync("r1");
        Assert.Equal("Fatal: unable to open config file", Repo(s, "r1").Error);
    }

    [Fact]
    public async Task Locks_mark_repo_locked()
    {
        var (s, _) = Create(c => Sub(c).StartsWith("list locks") ? new FakeReply(Stdout: "3f2a9c\n") : Healthy(c));
        await s.RefreshRepoAsync("r1");
        Assert.True(Repo(s, "r1").Locked);
    }

    [Fact]
    public async Task Job_completion_refreshes_its_repo()
    {
        var (s, runner) = Create();

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        await s.WhenIdle();

        Assert.Contains(runner.Calls, c => Sub(c.Call).StartsWith("snapshots") && c.Repo.Id == "r1");
        Assert.False(Repo(s, "r1").Loading);
    }

    [Fact]
    public async Task Last_check_text()
    {
        var (s, _, _, _) = StoreFactory.Create(Config(R1), [CheckTask("t0", JobStatus.Failed, 1), CheckTask("t1", JobStatus.Success, 2), CheckTask("t2", JobStatus.Success, 9)]);
        // newest first: the failed one is the most recent check
        Assert.Equal("1 天前 · 失败", s.LastCheckText("r1"));

        var (s2, runner2, _, _) = StoreFactory.Create(Config(R1), [CheckTask("t1", JobStatus.Success, 2)]);
        runner2.Respond = Healthy;
        await s2.RefreshRepoAsync("r1");
        Assert.Equal("2 天前 · 通过", Repo(s2, "r1").LastCheck);

        var (s3, runner3, _, _) = StoreFactory.Create(Config(R1));
        runner3.Respond = Healthy;
        await s3.RefreshRepoAsync("r1");
        Assert.Equal("从未校验", Repo(s3, "r1").LastCheck);
    }

    static TaskRecord CheckTask(string id, JobStatus status, int daysAgo) =>
        new(id, "check", "Repository Check", "r1", status, Fmt.LocalTime(DateTimeOffset.Now.AddDays(-daysAgo)), "1.0s", "0 B", "restic check",
            new TaskStats(0, 0, 0, 0, "0 B", "0 B"), "");

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"version\":2}")] // snapshots must be an array: the parser throws InvalidOperationException
    public async Task Unparseable_output_is_an_error_not_an_exception(string snapshots)
    {
        var (s, _) = Create(c => Sub(c).StartsWith("snapshots") ? new FakeReply(Stdout: snapshots) : Healthy(c));

        await s.RefreshRepoAsync("r1");

        var r = Repo(s, "r1");
        Assert.Equal("无法解析 restic 输出", r.Error);
        Assert.False(r.Loading);
    }

    [Fact]
    public async Task Empty_output_for_every_command_is_an_error()
    {
        var (s, _) = Create(_ => new FakeReply());
        await s.RefreshRepoAsync("r1");
        Assert.Equal("无法解析 restic 输出", Repo(s, "r1").Error);
    }

    [Fact]
    public async Task Runner_exception_is_an_error_not_an_exception()
    {
        var (s, _) = Create(_ => throw new InvalidOperationException("boom"));
        await s.RefreshRepoAsync("r1");
        Assert.Equal("boom", Repo(s, "r1").Error);
    }

    [Fact]
    public async Task Refresh_replaces_only_its_repos_snapshots_and_sorts_newest_first()
    {
        var (s, _) = Create(null, R1, R2);
        await s.RefreshAllAsync();
        await s.RefreshRepoAsync("r1");

        Assert.Equal(4, s.Snapshots.Value.Count);
        var times = s.Snapshots.Value.Select(x => x.Time).ToArray();
        Assert.Equal(times.OrderByDescending(t => t, StringComparer.Ordinal), times);
    }

    [Fact]
    public async Task Unreachable_repo_times_out_on_cat_config()
    {
        // restic retries an unreachable S3 backend for minutes; the card must say so instead of loading forever.
        var (s, runner) = Create();
        runner.HoldRefresh = true;
        s.ConnectTimeout = TimeSpan.FromMilliseconds(50);

        await s.RefreshRepoAsync("r1").WaitAsync(TimeSpan.FromSeconds(10));

        var r = Repo(s, "r1");
        Assert.Equal(("无法连接仓库（60 秒超时）", false), (r.Error, r.Loading));
        Assert.Equal("cat config --no-lock", Sub(Assert.Single(runner.CancelledCalls)));
        Assert.DoesNotContain(runner.Calls, c => Sub(c.Call).StartsWith("snapshots"));
    }

    [Fact]
    public async Task Slow_refresh_read_after_cat_config_times_out()
    {
        var (s, runner) = Create();
        runner.HoldRefresh = true;
        runner.Release(); // cat config answers; the snapshots call then hangs
        s.ReadTimeout = TimeSpan.FromMilliseconds(50);

        await s.RefreshRepoAsync("r1").WaitAsync(TimeSpan.FromSeconds(10));

        var r = Repo(s, "r1");
        Assert.Equal(("restic 响应超时", false), (r.Error, r.Loading));
        Assert.StartsWith("snapshots", Sub(Assert.Single(runner.CancelledCalls)));
    }

    [Fact]
    public async Task Refresh_finishing_after_the_repo_was_removed_changes_nothing()
    {
        var (s, runner) = Create();
        runner.HoldRefresh = true;

        var refresh = s.RefreshRepoAsync("r1"); // parked on its first restic call
        s.UpdateConfig(c => c with { Repos = [] });
        for (int i = 0; i < 4; i++) runner.Release();
        runner.HoldRefresh = false;
        await refresh;

        Assert.Empty(s.Repos.Value);
        Assert.Empty(s.Snapshots.Value);
    }

    const string OneSnapshot = """[{"time":"2026-12-18T23:08:46-08:00","paths":["/Users/me/src"],"hostname":"h1","id":"7cd18ce9a58d","short_id":"7cd18ce9"}]""";

    [Fact]
    public async Task Refresh_finishing_after_the_repo_changed_does_not_overwrite_the_new_state()
    {
        // The old backend answers with 1 snapshot, the new one with 2.
        var (s, runner) = Create(c => c.Args[1] == "/tmp/r1" && Sub(c).StartsWith("snapshots") ? new FakeReply(Stdout: OneSnapshot) : Healthy(c));
        var gate = runner.HoldUri("/tmp/r1");

        var stale = s.RefreshRepoAsync("r1"); // parked on its first call
        runner.UnholdUri("/tmp/r1");
        s.UpdateConfig(c => c with { Repos = [R1 with { Uri = "/tmp/elsewhere" }] }); // its own refresh runs to completion
        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r1"));

        gate.Release(10); // the stale refresh now finishes last
        await stale;

        Assert.Equal("/tmp/elsewhere", Repo(s, "r1").Uri);
        Assert.False(Repo(s, "r1").Loading);
        Assert.Equal(2, Repo(s, "r1").SnapshotsCount);
        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r1"));
    }

    [Fact]
    public async Task An_older_refresh_finishing_last_does_not_overwrite_the_newer_one()
    {
        string snapshots = SnapshotsJson; // what the repo says when a call is answered
        var (s, runner) = Create(c => Sub(c).StartsWith("snapshots") ? new FakeReply(Stdout: snapshots) : Healthy(c));
        var gate = runner.HoldUri("/tmp/r1");

        var older = s.RefreshRepoAsync("r1"); // parked on its first call
        runner.UnholdUri("/tmp/r1");
        await s.RefreshRepoAsync("r1");       // the newer refresh completes first, with 2 snapshots
        Assert.Equal(2, Repo(s, "r1").SnapshotsCount);

        snapshots = OneSnapshot;              // the older refresh will read this
        gate.Release(10);
        await older;

        Assert.Equal(2, Repo(s, "r1").SnapshotsCount);
        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r1"));
    }

    [Fact]
    public async Task A_hanging_repo_does_not_keep_the_others_loading()
    {
        var (s, runner) = Create(null, R1, R2);
        var gate = runner.HoldUri("/tmp/r1");

        var all = s.RefreshAllAsync(); // r1 hangs on its first call

        Assert.False(all.IsCompleted);
        var r2 = Repo(s, "r2");
        Assert.False(r2.Loading);
        Assert.Null(r2.Error);
        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r2"));
        Assert.DoesNotContain(s.Snapshots.Value, x => x.Repo == "r1");

        gate.Release(10);
        await all;

        Assert.Null(Repo(s, "r1").Error);
        Assert.Equal(2, s.Snapshots.Value.Count(x => x.Repo == "r1"));
    }

    [Fact]
    public void Adding_a_repo_starts_its_refresh()
    {
        var (s, runner) = Create();
        s.UpdateConfig(c => c with { Repos = [.. c.Repos, R2] });

        Assert.Contains(runner.Calls, c => c.Repo.Id == "r2" && Sub(c.Call).StartsWith("snapshots"));
        Assert.DoesNotContain(runner.Calls, c => c.Repo.Id == "r1"); // unchanged repos are left alone
        Assert.False(Repo(s, "r2").Loading);
    }

    [Fact]
    public void Start_twice_does_nothing_the_second_time()
    {
        var (s, runner, _, _) = StoreFactory.Create(Config(R1));
        s.Start();
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Start_refreshes_every_repo()
    {
        var runner = new FakeResticRunner { Respond = Healthy };
        var s = new AppStore(new MemoryConfigStore(Config(R1, R2), null), runner);
        s.Start();
        Assert.Equal(["r1", "r2"], runner.Calls.Where(c => Sub(c.Call).StartsWith("snapshots")).Select(c => c.Repo.Id));
        Assert.All(s.Repos.Value, r => Assert.False(r.Loading));
    }

    [Fact]
    public void UpdateConfig_before_start_throws()
    {
        var s = new AppStore(new MemoryConfigStore(Config(R1), null), new FakeResticRunner());
        Assert.Throws<InvalidOperationException>(() => s.UpdateConfig(c => c));
    }

    [Fact]
    public async Task In_memory_task_list_is_capped_like_the_persisted_one()
    {
        var old = Enumerable.Range(0, FileConfigStore.MaxTasks)
            .Select(i => CheckTask($"old-{i}", JobStatus.Success, 3) with { Repo = "other" })
            .ToArray();
        var (s, runner, _, _) = StoreFactory.Create(Config(R1), old);
        runner.Respond = Healthy;
        runner.Hold = true;

        Assert.True(s.RunJob("check", "Repository Check", "r1"));

        Assert.Equal(FileConfigStore.MaxTasks, s.Tasks.Value.Count);
        Assert.Equal("Repository Check", s.Tasks.Value[0].Plan);
        Assert.Equal("old-198", s.Tasks.Value[^1].Id);
        runner.Release();
        runner.Hold = false;
        await s.WhenIdle();
    }
}
