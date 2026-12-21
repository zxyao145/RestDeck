using RestDeck.Models;
using RestDeck.Services;
using static RestDeck.Tests.ResticJsonTests;

namespace RestDeck.Tests;

public class SnapshotTests
{
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");
    const string SnapLine = """{"time":"2026-12-18T23:08:46-08:00","paths":["/s/src"],"hostname":"h1","id":"7cd1","short_id":"7cd18ce9","message_type":"snapshot","struct_type":"snapshot"}""";
    const string RootLs = SnapLine + "\n" + """{"name":"s","type":"dir","path":"/s","permissions":"drwxr-xr-x","mtime":"2026-12-18T23:08:42-08:00","message_type":"node","struct_type":"node"}""";
    const string RestoreSummary = """{"message_type":"summary","total_files":4,"files_restored":4,"total_bytes":12,"bytes_restored":12}""";

    static string LastArg(ResticCall c) => c.Args[^1];
    static bool IsLs(ResticCall c) => c.Args.Contains("ls");

    static FakeReply Respond(ResticCall c)
    {
        if (IsLs(c)) return new FakeReply(Stdout: LastArg(c) == "/s/src" ? LsSrc : RootLs);
        if (c.Args.Contains("restore")) return new FakeReply(Lines: [RestoreSummary]);
        if (c.Args.Contains("snapshots")) return new FakeReply(Stdout: SnapshotsJson);
        if (c.Args.Contains("stats")) return new FakeReply(Stdout: StatsJson);
        if (c.Args.Contains("config")) return new FakeReply(Stdout: """{"version":2}""");
        return new FakeReply();
    }

    static (AppStore Store, FakeResticRunner Runner) Create()
    {
        var (store, runner, _, _) = StoreFactory.Create(new AppConfig("host-a", null, [R1], [], []));
        runner.Respond = Respond;
        store.Snapshots.Value = ResticJson.ParseSnapshots(SnapshotsJson, "r1");
        return (store, runner);
    }

    static async Task WaitLoaded(AppStore s, string path)
    {
        for (int i = 0; i < 200 && s.ExplorerListing(path).Loading; i++) await Task.Delay(10);
    }

    [Fact]
    public void Explorer_loads_dirs_lazily_and_caches()
    {
        var (s, runner) = Create();
        s.OpenExplorer("7cd18ce9");

        var lsCall = Assert.Single(runner.Calls, c => IsLs(c.Call)).Call;
        Assert.Equal(["-r", "/tmp/r1", "ls", "--json", "--no-lock", "7cd18ce9", "/"], lsCall.Args);
        var root = s.ExplorerListing("/");
        Assert.False(root.Loading);
        Assert.Null(root.Error);
        Assert.Equal(["s"], root.Items.Select(i => i.Name));

        s.NavigateExplorer("/s/src");
        Assert.Equal(2, runner.Calls.Count(c => IsLs(c.Call)));
        Assert.Equal(["a.txt", "sub"], s.ExplorerListing("/s/src").Items.Select(i => i.Name));

        s.NavigateExplorer("/");
        Assert.Equal(2, runner.Calls.Count(c => IsLs(c.Call)));
    }

    [Fact]
    public void Explorer_error_is_shown()
    {
        var (s, runner) = Create();
        runner.Respond = c => IsLs(c) ? new FakeReply(1, Stderr: "Fatal: wrong password\nsecond line") : Respond(c);
        s.OpenExplorer("7cd18ce9");
        Assert.Equal("Fatal: wrong password", s.ExplorerListing("/").Error);
        Assert.False(s.ExplorerListing("/").Loading);
    }

    [Fact]
    public void Explorer_decodes_json_exit_error_and_maps_known_codes()
    {
        var (s, runner) = Create();
        runner.Respond = c => IsLs(c) ? new FakeReply(1, Stderr: """{"message_type":"exit_error","code":1,"message":"Fatal: boom decoded"}""") : Respond(c);
        s.OpenExplorer("7cd18ce9");
        Assert.Equal("Fatal: boom decoded", s.ExplorerListing("/").Error);

        runner.Respond = c => IsLs(c) ? new FakeReply(10, Stderr: """{"message_type":"exit_error","code":10,"message":"Fatal: repository does not exist"}""") : Respond(c);
        s.NavigateExplorer("/s");
        Assert.Equal("仓库不存在或无法访问", s.ExplorerListing("/s").Error);
    }

    [Fact]
    public async Task Explorer_ls_that_hangs_times_out()
    {
        var (s, runner) = Create();
        runner.HoldRefresh = true;
        s.ReadTimeout = TimeSpan.FromMilliseconds(50);

        s.OpenExplorer("7cd18ce9");
        await WaitLoaded(s, "/");

        var root = s.ExplorerListing("/");
        Assert.Equal((false, "restic 响应超时"), (root.Loading, root.Error));
        Assert.True(IsLs(Assert.Single(runner.CancelledCalls)));
    }

    [Fact]
    public void Explorer_unparseable_output_is_an_error_not_an_exception()
    {
        var (s, runner) = Create();
        runner.Respond = c => IsLs(c)
            ? new FakeReply(Stdout: """{"message_type":"node","name":"x","type":"file","path":"/x","mtime":"not a date"}""")
            : Respond(c);
        s.OpenExplorer("7cd18ce9");
        Assert.Equal("无法解析 restic 输出", s.ExplorerListing("/").Error);
    }

    [Fact]
    public void Explorer_without_restic_toasts_and_does_not_call()
    {
        var (s, runner) = Create();
        runner.IsAvailable = false;
        s.OpenExplorer("7cd18ce9");
        Assert.Empty(runner.Calls);
        Assert.Equal(AppStore.ResticMissingMessage, s.ExplorerListing("/").Error);
        Assert.Contains(AppStore.ResticMissingMessage, s.Toasts.Peek().Select(t => t.Title));
    }

    [Fact]
    public async Task Explorer_discards_a_result_for_another_snapshot()
    {
        var (s, runner) = Create();
        runner.Respond = c => IsLs(c) && c.Args.Contains("7cd18ce9") ? new FakeReply(Stdout: SnapLine + "\n" + """{"name":"old","type":"dir","path":"/old","permissions":"d","mtime":"2026-12-18T23:08:42-08:00","message_type":"node"}""") : Respond(c);
        var gate = runner.HoldUri("/tmp/r1");
        s.OpenExplorer("7cd18ce9");
        s.OpenExplorer("aaaa1111");   // replaces the first before its ls returns
        gate.Release();
        await Task.Delay(300);
        Assert.True(s.ExplorerListing("/").Loading);   // the first result was dropped
        Assert.Equal("aaaa1111", s.Explorer.Value!.SnapshotId);
        gate.Release();
        await WaitLoaded(s, "/");
        Assert.Equal(["s"], s.ExplorerListing("/").Items.Select(i => i.Name));
    }

    [Fact]
    public async Task Explorer_result_after_close_is_dropped()
    {
        var (s, runner) = Create();
        var gate = runner.HoldUri("/tmp/r1");
        s.OpenExplorer("7cd18ce9");
        s.CloseExplorer();
        gate.Release();
        await Task.Delay(300);
        Assert.Null(s.Explorer.Value);
    }

    [Fact]
    public void Explorer_selection_survives_directory_changes()
    {
        var (s, _) = Create();
        s.OpenExplorer("7cd18ce9");
        s.NavigateExplorer("/s/src");
        s.SetExplorerDirSelection(["/s/src/a.txt"]);

        s.NavigateExplorer("/");
        s.SetExplorerDirSelection(["/s"]);
        Assert.Equal(["/s/src/a.txt", "/s"], s.Explorer.Value!.Selected);

        s.SetExplorerDirSelection([]);   // "clear" only clears the current directory
        Assert.Equal(["/s/src/a.txt"], s.Explorer.Value!.Selected);

        s.ToggleExplorerItem("/s/src/a.txt", false);
        s.OpenRestoreFromExplorer();
        Assert.Equal("/", s.Restore.Value!.Include);
        Assert.Equal("r1", s.Restore.Value.Repo);
    }

    [Fact]
    public async Task Restore_runs_with_expanded_target_and_includes()
    {
        var (s, runner) = Create();
        s.OpenRestore("7cd18ce9", "/s/src/a.txt, /s/src/sub");
        Assert.Equal(AppStore.DefaultRestoreTarget, s.Restore.Value!.Target);
        string preview = s.RestorePreview(s.Restore.Value);

        s.ExecuteRestore();
        await s.WhenIdle();

        var call = Assert.Single(runner.Calls, c => c.Call.Args.Contains("restore")).Call;
        Assert.Contains(Path.Combine(ResticCli.Home, "Downloads", "restic-restore"), call.Args);
        Assert.Equal(2, call.Args.Count(a => a == "--include"));
        Assert.Contains("--json", call.Args);
        Assert.Null(s.Restore.Value);
        var task = s.Tasks.Value[0];
        Assert.Equal("restore", task.Type);
        Assert.Equal(preview, task.Command);
        Assert.Contains("恢复完成：4/4 个文件，12 B", task.Logs);
    }

    static string[] Includes(ResticCall c) =>
        c.Args.Select((a, i) => (a, i)).Where(x => x.a == "--include").Select(x => c.Args[x.i + 1]).ToArray();

    [Fact]
    public async Task Explorer_selection_restores_each_path_literally()
    {
        // Joined with ", " and split back, "Invoice, Jan.pdf" became two patterns; as a glob, photo[1].jpg matched photo1.jpg.
        var (s, runner) = Create();
        s.OpenExplorer("7cd18ce9");
        s.ToggleExplorerItem("/s/src/Invoice, Jan.pdf", true);
        s.ToggleExplorerItem("/s/src/photo[1].jpg", true);
        s.OpenRestoreFromExplorer();

        var d = s.Restore.Value!;
        Assert.Equal(["/s/src/Invoice, Jan.pdf", "/s/src/photo[1].jpg"], d.SelectedPaths);
        string preview = s.RestorePreview(d);
        s.ExecuteRestore();
        await s.WhenIdle();

        var call = Assert.Single(runner.Calls, c => c.Call.Args.Contains("restore")).Call;
        string literal = OperatingSystem.IsWindows() ? "/s/src/photo[[]1].jpg" : @"/s/src/photo\[1\].jpg";
        Assert.Equal(["/s/src/Invoice, Jan.pdf", literal], Includes(call));
        Assert.Equal(preview, s.Tasks.Value[0].Command);
        Assert.Equal(JobStatus.Success, s.Tasks.Value[0].Status);
    }

    [Fact]
    public async Task Restore_that_matches_nothing_is_a_warning_not_a_success()
    {
        var (s, runner) = Create();
        runner.Respond = c => c.Args.Contains("restore") ? new FakeReply(Lines: ["""{"message_type":"summary"}"""]) : Respond(c);

        async Task<TaskRecord> Run(string include, bool dryRun)
        {
            s.OpenRestore("7cd18ce9", include);
            s.EditRestore(d => d with { DryRun = dryRun });
            s.ExecuteRestore();
            await s.WhenIdle();
            return s.Tasks.Value[0];
        }

        var restore = await Run("/s/src/gone.txt", dryRun: false);
        Assert.Equal(JobStatus.Warning, restore.Status);
        Assert.EndsWith("恢复完成：0/0 个文件，0 B\n没有文件匹配所选路径", restore.Logs);

        var dryRun = await Run("/s/src/gone.txt", dryRun: true);
        Assert.Equal(JobStatus.Warning, dryRun.Status);
        Assert.Contains("没有文件匹配所选路径", dryRun.Logs);

        var whole = await Run("/", dryRun: false); // no include: an empty snapshot restores nothing, and that is no warning
        Assert.Equal(JobStatus.Success, whole.Status);
        Assert.DoesNotContain("没有文件匹配所选路径", whole.Logs);
    }

    [Fact]
    public void Restore_of_root_has_no_include_and_missing_repo_previews_a_message()
    {
        var (s, _) = Create();
        s.OpenRestore("7cd18ce9", "/");
        Assert.DoesNotContain("--include", s.RestorePreview(s.Restore.Value!));

        string missing = s.RestorePreview(s.Restore.Value! with { Repo = "gone" });
        Assert.Equal(AppStore.RepoMissing("gone"), missing);
    }

    [Fact]
    public async Task Forget_asks_then_runs_and_refreshes()
    {
        var (s, runner) = Create();
        s.ForgetSnapshot("7cd18ce9");
        Assert.Contains("执行 Prune 后才会回收", s.Confirm.Value!.Message);
        Assert.Empty(runner.Calls);

        s.Confirm.Value.OnConfirm();
        await s.WhenIdle();

        var forget = Assert.Single(runner.Calls, c => c.Call.Args.Contains("forget")).Call;
        Assert.Equal(["-r", "/tmp/r1", "forget", "7cd18ce9"], forget.Args);
        Assert.Contains("快照 7cd18ce9 已标记移除 (Forget)", s.Toasts.Peek().Select(t => t.Title));
        Assert.Contains(runner.Calls, c => c.Call.Args.Contains("snapshots"));
    }

    [Fact]
    public async Task Failed_forget_does_not_toast_success()
    {
        var (s, runner) = Create();
        runner.Respond = c => c.Args.Contains("forget") ? new FakeReply(1, Stderr: "Fatal: nope") : Respond(c);
        s.ForgetSnapshot("7cd18ce9");
        s.Confirm.Value!.OnConfirm();
        await s.WhenIdle();
        Assert.DoesNotContain("快照 7cd18ce9 已标记移除 (Forget)", s.Toasts.Peek().Select(t => t.Title));
    }
}
