using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class RepoManagementTests
{
    static readonly RepoConfig R1 = new("r1", "Local", FixtureHostPath.FromRoot("/tmp/r1"), "pw");
    const string Version2 = """{"version":2}""";

    static PlanConfig Plan(string name, string repo) => new("p-id", name, [repo], [FixtureHostPath.FromRoot("/etc")], [], "0 3 * * *", new Retention(1, 1, 1, 1), []);

    static (AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config) Create(params PlanConfig[] plans)
    {
        var (store, runner, config, _) = StoreFactory.Create(new AppConfig("host-a", null, [R1], plans, []));
        return (store, runner, config);
    }

    static string Sub(ResticCall c) => string.Join(' ', c.Args.Skip(2));
    static IEnumerable<string?> Toasts(AppStore s) => s.Toasts.Peek().Select(t => t.Title);

    /// <summary>Opens the editor on a new Local repo with a complete draft.</summary>
    static void Fill(AppStore s, RepoEditorMode mode, string name = "usb", string? uri = null, string pw = "secret-pw")
    {
        s.OpenRepoEditor();
        s.SetRepoType("Local");
        s.SetRepoMode(mode);
        s.EditRepo(d => d with { Name = name, Uri = uri ?? FixtureHostPath.FromRoot("/Volumes/usb/restic"), Password = pw });
    }

    [Fact]
    public void Open_editor_defaults_to_connect_s3_and_set_type_clears_uri()
    {
        var (s, _, _) = Create();
        s.OpenRepoEditor();
        var d = s.RepoEditor.Value!;
        Assert.Equal((RepoEditorMode.Connect, "S3", "", "", RepoTestState.None), (d.Mode, d.Type, d.Name, d.Uri, d.Test));
        s.EditRepo(x => x with { Uri = "s3:https://x/y" });
        s.SetRepoType("SFTP");
        Assert.Equal("", s.RepoEditor.Value!.Uri);
        Assert.Equal("sftp:user@host:/path", AppStore.UriPlaceholder("SFTP"));
        Assert.Equal("/Volumes/<disk>/restic", AppStore.UriPlaceholder("Local"));
        Assert.Equal("rest:https://host:8000/repo", AppStore.UriPlaceholder("REST"));
    }

    [Theory]
    [InlineData(RepoEditorMode.Create, 10, "仓库不存在，可以新建", RepoTestState.Missing)]
    [InlineData(RepoEditorMode.Connect, 10, "仓库不存在：请检查地址是否填写正确", RepoTestState.Missing)]
    [InlineData(RepoEditorMode.Edit, 10, "仓库不存在：请检查地址，或在此位置初始化新仓库", RepoTestState.Missing)]
    [InlineData(RepoEditorMode.Connect, 12, "密码错误", RepoTestState.WrongPassword)]
    public async Task Test_connection_maps_exit_codes(RepoEditorMode mode, int exit, string message, RepoTestState state)
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(exit);
        Fill(s, mode);

        await s.TestRepoConnection();

        var d = s.RepoEditor.Value!;
        Assert.Equal((state, message, false), (d.Test, d.Message, d.Busy));
        Assert.Equal(["cat", "config", "--json", "--no-lock"], runner.Calls.Single().Call.Args.Skip(2));
    }

    [Fact]
    public async Task Test_connection_to_an_unreachable_repo_times_out()
    {
        var (s, runner, _) = Create();
        runner.HoldRefresh = true;
        s.ConnectTimeout = TimeSpan.FromMilliseconds(50);
        Fill(s, RepoEditorMode.Connect);

        await s.TestRepoConnection().WaitAsync(TimeSpan.FromSeconds(10));

        var d = s.RepoEditor.Value!;
        Assert.Equal((RepoTestState.Failed, "无法连接仓库（60 秒超时）", false), (d.Test, d.Message, d.Busy));
        Assert.Equal("cat config --json --no-lock", Sub(Assert.Single(runner.CancelledCalls)));
    }

    [Fact]
    public async Task Test_connection_ok_and_failed()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        Fill(s, RepoEditorMode.Connect);
        await s.TestRepoConnection();
        Assert.Equal((RepoTestState.Ok, "连接成功：仓库版本 2"), (s.RepoEditor.Value!.Test, s.RepoEditor.Value.Message));

        runner.Respond = _ => new FakeReply(1, "", "Fatal: x\n");
        await s.TestRepoConnection();
        Assert.Equal((RepoTestState.Failed, "Fatal: x"), (s.RepoEditor.Value!.Test, s.RepoEditor.Value.Message));

        runner.Respond = _ => new FakeReply(0, "not json");
        await s.TestRepoConnection();
        Assert.Equal(RepoTestState.Failed, s.RepoEditor.Value!.Test);
    }

    [Fact]
    public async Task Test_connection_decodes_json_stderr()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(1, "", """{"message_type":"exit_error","code":1,"message":"Fatal: boom decoded"}""");
        Fill(s, RepoEditorMode.Connect);
        await s.TestRepoConnection();
        Assert.Equal((RepoTestState.Failed, "Fatal: boom decoded"), (s.RepoEditor.Value!.Test, s.RepoEditor.Value.Message));
    }

    [Fact]
    public async Task Test_and_save_do_nothing_when_restic_is_missing()
    {
        var (s, runner, config) = Create();
        runner.IsAvailable = false;
        Fill(s, RepoEditorMode.Connect);

        await s.TestRepoConnection();
        await s.SaveRepo();

        Assert.Empty(runner.Calls);
        Assert.Equal(2, Toasts(s).Count(t => t == AppStore.ResticMissingMessage));
        Assert.Single(config.Config.Repos);
        Assert.False(s.RepoEditor.Value!.Busy);
    }

    [Fact]
    public async Task Save_validates_before_calling_restic()
    {
        var (s, runner, _) = Create();
        Fill(s, RepoEditorMode.Connect, name: " ");
        await s.SaveRepo();
        Assert.Equal("请填写仓库名称", s.RepoEditor.Value!.Message);

        s.EditRepo(d => d with { Name = "r1" });
        await s.SaveRepo();
        Assert.Equal("仓库名称已存在", s.RepoEditor.Value!.Message);

        s.EditRepo(d => d with { Name = "usb", Uri = "  " });
        await s.SaveRepo();
        Assert.Equal("请填写仓库地址", s.RepoEditor.Value!.Message);

        s.EditRepo(d => d with { Uri = FixtureHostPath.FromRoot("/x"), Password = "" });
        await s.SaveRepo();
        Assert.Equal("请填写仓库密码", s.RepoEditor.Value!.Message);

        Assert.Empty(runner.Calls);
        Assert.False(s.RepoEditor.Value.Busy);
    }

    [Fact]
    public async Task Connect_saves_only_after_cat_config_succeeds()
    {
        var (s, runner, config) = Create();
        runner.Respond = _ => new FakeReply(12);
        Fill(s, RepoEditorMode.Connect, name: " usb ", uri: " " + FixtureHostPath.FromRoot("/Volumes/usb/restic") + " ");
        await s.SaveRepo();

        Assert.Equal("密码错误", s.RepoEditor.Value!.Message);
        Assert.False(s.RepoEditor.Value.Busy);
        Assert.Single(config.Config.Repos);

        runner.Respond = _ => new FakeReply(0, Version2);
        await s.SaveRepo();

        Assert.Null(s.RepoEditor.Value);
        Assert.Equal(new RepoConfig("usb", "Local", FixtureHostPath.FromRoot("/Volumes/usb/restic"), "secret-pw"), config.Config.Repos[^1]);
        Assert.Contains("仓库 usb 已添加", Toasts(s));
        Assert.DoesNotContain(Toasts(s), t => t!.Contains("secret-pw"));
        Assert.Contains(s.Repos.Value, r => r.Id == "usb");
    }

    [Fact]
    public async Task Connect_keeps_s3_keys_and_drops_unrelated_fields()
    {
        var (s, runner, config) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        s.OpenRepoEditor();
        s.EditRepo(d => d with
        {
            Name = "r2", Uri = "s3:https://a.r2.cloudflarestorage.com/b", Password = "pw", AccessKeyId = "AK", SecretAccessKey = "SK", SshKeyPath = "/key",
        });
        await s.SaveRepo();
        Assert.Equal(new RepoConfig("r2", "S3", "s3:https://a.r2.cloudflarestorage.com/b", "pw", "AK", "SK", ""), config.Config.Repos[^1]);
    }

    [Fact]
    public async Task Create_runs_init_and_saves()
    {
        var (s, runner, config) = Create();
        Fill(s, RepoEditorMode.Create);

        await s.SaveRepo();

        Assert.Contains(runner.Calls, c => c.Call.Args.Contains("init"));
        Assert.Null(s.RepoEditor.Value);
        Assert.Equal("usb", config.Config.Repos[^1].Id);
        Assert.Contains("仓库 usb 已初始化并添加", Toasts(s));
    }

    [Fact]
    public async Task Create_shows_first_stderr_line_and_does_not_save_when_init_fails()
    {
        var (s, runner, config) = Create();
        runner.Respond = c => c.Args.Contains("init") ? new FakeReply(1, "", "\nFatal: create repository failed\nmore\n") : new FakeReply();
        Fill(s, RepoEditorMode.Create);

        await s.SaveRepo();

        var d = s.RepoEditor.Value!;
        Assert.Equal(("Fatal: create repository failed", RepoTestState.Failed, false), (d.Message, d.Test, d.Busy));
        Assert.Single(config.Config.Repos);
    }

    [Fact]
    public async Task Edit_keeps_name_and_updates_secrets_with_one_refresh()
    {
        var (s, runner, config) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        s.OpenRepoEditor("r1");
        var d = s.RepoEditor.Value!;
        Assert.Equal((RepoEditorMode.Edit, "r1", "Local", FixtureHostPath.FromRoot("/tmp/r1"), "pw"), (d.Mode, d.Name, d.Type, d.Uri, d.Password));

        s.EditRepo(x => x with { Password = "new-pw" });
        await s.SaveRepo();

        Assert.Null(s.RepoEditor.Value);
        var saved = Assert.Single(config.Config.Repos);
        Assert.Equal(new RepoConfig("r1", "Local", FixtureHostPath.FromRoot("/tmp/r1"), "new-pw"), saved);
        Assert.Contains("仓库 r1 已更新", Toasts(s));
        // one verify call, plus exactly one refresh (cat config --no-lock, snapshots, stats, list locks)
        Assert.Equal(1, runner.Calls.Count(c => Sub(c.Call).StartsWith("snapshots")));
        Assert.Equal("new-pw", runner.Calls.Last().Repo.Password);
    }

    [Fact]
    public async Task Edit_with_changed_uri_refreshes_once()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        s.OpenRepoEditor("r1");
        s.EditRepo(x => x with { Uri = FixtureHostPath.FromRoot("/tmp/elsewhere") });
        await s.SaveRepo();
        Assert.Equal(1, runner.Calls.Count(c => Sub(c.Call).StartsWith("snapshots")));
    }

    static readonly RepoConfig Oss = new("oss", "S3", "s3:https://oss-cn-hangzhou.aliyuncs.com/old-bucket/mac", "pw", "AK", "SK");
    const string NewBucketUri = "s3:https://oss-cn-hangzhou.aliyuncs.com/new-bucket/mac";

    static (AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config) CreateWith(RepoConfig repo)
    {
        var (store, runner, config, _) = StoreFactory.Create(new AppConfig("host-a", null, [repo], [], []));
        return (store, runner, config);
    }

    [Theory]
    [InlineData("s3:https://oss-cn-hangzhou.aliyuncs.com/old-bucket/mac", "https://oss-cn-hangzhou.aliyuncs.com", "old-bucket", "mac")]
    [InlineData("s3:https://minio.lan:9000/b/a/b/", "https://minio.lan:9000", "b", "a/b")]
    [InlineData("s3:s3.amazonaws.com/b", "s3.amazonaws.com", "b", "")]
    [InlineData("s3:https://a.r2.cloudflarestorage.com", "https://a.r2.cloudflarestorage.com", "", "")]
    public void Edit_splits_an_s3_uri_into_endpoint_bucket_and_path(string uri, string endpoint, string bucket, string path)
    {
        var (s, _, _) = CreateWith(Oss with { Uri = uri });
        s.OpenRepoEditor("oss");
        var d = s.RepoEditor.Value!;
        Assert.Equal((endpoint, bucket, path, uri), (d.Endpoint, d.Bucket, d.RepoPath, d.Uri));
    }

    [Fact]
    public async Task Connect_s3_saves_the_uri_built_from_its_parts()
    {
        var (s, runner, config) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        s.OpenRepoEditor();
        s.EditRepo(d => d with { Name = "oss", Endpoint = " https://oss-cn-hangzhou.aliyuncs.com/ ", Bucket = " new-bucket ", RepoPath = "/mac/", Password = "pw" });
        Assert.Equal(NewBucketUri, s.RepoEditor.Value!.Uri);

        s.EditRepo(d => d with { RepoPath = "" });
        await s.SaveRepo();
        Assert.Equal("s3:https://oss-cn-hangzhou.aliyuncs.com/new-bucket", config.Config.Repos[^1].Uri);
    }

    [Fact]
    public async Task S3_validation_names_the_missing_endpoint_or_bucket()
    {
        var (s, runner, _) = Create();
        s.OpenRepoEditor();
        s.EditRepo(d => d with { Name = "oss", Bucket = "b", Password = "pw" });
        await s.SaveRepo();
        Assert.Equal("请填写 Endpoint", s.RepoEditor.Value!.Message);

        s.EditRepo(d => d with { Endpoint = "https://e", Bucket = " " });
        await s.TestRepoConnection();
        Assert.Equal("请填写 Bucket 名称", s.RepoEditor.Value!.Message);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public void Switching_backend_type_clears_the_s3_parts()
    {
        var (s, _, _) = Create();
        s.OpenRepoEditor();
        s.EditRepo(d => d with { Endpoint = "https://e", Bucket = "b", RepoPath = "p" });
        s.SetRepoType("Local");
        s.SetRepoType("S3");
        var d = s.RepoEditor.Value!;
        Assert.Equal(("", "", "", ""), (d.Endpoint, d.Bucket, d.RepoPath, d.Uri));
    }

    [Fact]
    public async Task Edit_changing_the_bucket_rebuilds_the_uri_and_clears_the_test()
    {
        var (s, runner, _) = CreateWith(Oss);
        runner.Respond = _ => new FakeReply(0, Version2);
        s.OpenRepoEditor("oss");
        await s.TestRepoConnection();
        Assert.Equal(RepoTestState.Ok, s.RepoEditor.Value!.Test);

        s.EditRepo(d => d with { Bucket = "new-bucket" });
        var d = s.RepoEditor.Value!;
        Assert.Equal((NewBucketUri, RepoTestState.None), (d.Uri, d.Test));
    }

    [Fact]
    public async Task Edit_inits_a_new_location_only_after_save_found_no_repo_there()
    {
        var (s, runner, config) = CreateWith(Oss);
        runner.Respond = c => c.Args.Contains("init") ? new FakeReply() : new FakeReply(10);
        s.OpenRepoEditor("oss");
        s.EditRepo(d => d with { Bucket = "new-bucket" });
        Assert.False(s.RepoEditor.Value!.OffersInit);

        await s.SaveRepo();
        var d = s.RepoEditor.Value!;
        Assert.Equal((RepoTestState.Missing, true), (d.Test, d.OffersInit));
        Assert.DoesNotContain(runner.Calls, c => c.Call.Args.Contains("init"));
        Assert.Equal(Oss, Assert.Single(config.Config.Repos));

        await s.SaveRepo();
        var init = Assert.Single(runner.Calls, c => c.Call.Args.Contains("init"));
        Assert.Equal(NewBucketUri, init.Repo.Uri);
        Assert.Null(s.RepoEditor.Value);
        Assert.Equal(Oss with { Uri = NewBucketUri }, Assert.Single(config.Config.Repos));
        Assert.Contains("仓库 oss 已初始化并更新", Toasts(s));
    }

    [Fact]
    public async Task Connect_never_offers_init()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(10);
        Fill(s, RepoEditorMode.Connect);
        await s.SaveRepo();
        await s.SaveRepo();
        Assert.False(s.RepoEditor.Value!.OffersInit);
        Assert.DoesNotContain(runner.Calls, c => c.Call.Args.Contains("init"));
    }

    [Fact]
    public async Task Edit_init_is_saved_even_when_the_dialog_was_closed()
    {
        var (s, runner, config) = CreateWith(Oss);
        runner.Respond = c => c.Args.Contains("init") ? new FakeReply() : new FakeReply(10);
        s.OpenRepoEditor("oss");
        s.EditRepo(d => d with { Bucket = "new-bucket" });
        await s.SaveRepo(); // finds no repo there

        runner.Hold = true; // init is a job call
        var save = s.SaveRepo();
        s.RepoEditor.Value = null;
        runner.Release();
        await save;

        Assert.Equal(NewBucketUri, Assert.Single(config.Config.Repos).Uri);
        Assert.Contains("仓库 oss 已初始化并更新", Toasts(s));
    }

    [Fact]
    public async Task Closing_the_dialog_during_a_test_is_safe()
    {
        var (s, runner, config) = Create();
        runner.Hold = false;
        var gate = runner.HoldUri(FixtureHostPath.FromRoot("/Volumes/usb/restic"));
        runner.Respond = _ => new FakeReply(0, Version2);
        Fill(s, RepoEditorMode.Connect);

        var test = s.TestRepoConnection();
        Assert.True(s.RepoEditor.Value!.Busy);
        s.RepoEditor.Value = null;
        gate.Release();
        await test;
        Assert.Null(s.RepoEditor.Value);

        Fill(s, RepoEditorMode.Connect);
        var gate2 = runner.HoldUri(FixtureHostPath.FromRoot("/Volumes/usb/restic"));
        var save = s.SaveRepo();
        s.RepoEditor.Value = null;
        gate2.Release();
        await save;
        Assert.Null(s.RepoEditor.Value);
        Assert.Single(config.Config.Repos);
    }

    [Fact]
    public async Task Remove_is_blocked_by_plans_and_jobs()
    {
        var (s, runner, config) = Create(Plan("p-name", "r1"));
        s.RemoveRepo("r1");
        Assert.Contains("仓库 r1 是计划 p-name 唯一的目标仓库，请先修改或删除这些计划", Toasts(s));
        Assert.Null(s.Confirm.Value);

        var (s2, runner2, _) = Create();
        runner2.Hold = true;
        Assert.True(s2.CheckRepo("r1"));
        s2.RemoveRepo("r1");
        Assert.Contains("仓库 r1 有任务正在执行或排队，请稍后再试", Toasts(s2));
        Assert.Null(s2.Confirm.Value);
        runner2.Release();
        await s2.WhenIdle();
        Assert.Single(config.Config.Repos);
    }

    [Fact]
    public void Remove_a_shared_target_detaches_it_from_its_plans()
    {
        var r2 = new RepoConfig("r2", "Local", "/tmp/r2", "pw");
        var (s, _, config, _) = StoreFactory.Create(new AppConfig("host-a", null, [R1, r2],
            [Plan("docs", "r1") with { Repos = ["r1", "r2"] }, Plan("photos", "r2") with { Id = "p-2" }], []));

        s.RemoveRepo("r1");
        Assert.Contains("将从计划 docs 中移除该仓库", s.Confirm.Value!.Message);
        s.AcceptConfirm();

        Assert.Equal(["r2"], config.Config.Repos.Select(r => r.Id));
        Assert.Equal([["r2"], ["r2"]], config.Config.Plans.Select(p => p.Repos.ToArray()));
        Assert.Equal(["r2"], s.Plans.Value.Single(p => p.Name == "docs").Repos.Select(r => r.RepoId));
    }

    [Fact]
    public void Remove_after_confirm_drops_config_and_snapshots_only()
    {
        var (s, runner, config) = Create();
        s.Snapshots.Value = [new Snapshot("a1", "r1", "2026-12-18 02:00", "h", [], [], "0 B")];
        s.SelectedRepo.Value = "r1";

        s.RemoveRepo("r1");
        Assert.Contains("仓库中的快照和数据不会被删除", s.Confirm.Value!.Message);
        s.AcceptConfirm();

        Assert.Empty(config.Config.Repos);
        Assert.Empty(s.Repos.Value);
        Assert.DoesNotContain(s.Snapshots.Value, x => x.Repo == "r1");
        Assert.Equal("all", s.SelectedRepo.Value);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Check_prune_unlock_args()
    {
        var (s, runner, _) = Create();
        Assert.True(s.CheckRepo("r1"));
        await s.WhenIdle();
        Assert.True(s.PruneRepo("r1"));
        await s.WhenIdle();
        Assert.True(s.UnlockRepo("r1"));
        await s.WhenIdle();

        var jobs = runner.Calls.Where(c => !c.Call.Args.Contains("--no-lock")).Select(c => c.Call.Args.Skip(2).ToArray()).ToArray();
        Assert.Equal(["check", "--read-data-subset=5%"], jobs[0]);
        Assert.Equal(["prune"], jobs[1]);
        Assert.Equal(["unlock"], jobs[2]);
    }

    [Fact]
    public async Task Check_is_recorded_as_check_and_updates_last_check()
    {
        var (s, runner, _) = Create();
        runner.Respond = c => Sub(c) switch
        {
            var x when x.StartsWith("cat config") => new FakeReply(Stdout: Version2),
            var x when x.StartsWith("snapshots") => new FakeReply(Stdout: "[]"),
            var x when x.StartsWith("stats") => new FakeReply(Stdout: ResticJsonTests.StatsJson),
            _ => new FakeReply(),
        };
        Assert.Equal("从未校验", s.Repos.Value[0].LastCheck);

        Assert.True(s.CheckRepo("r1"));
        await s.WhenIdle();

        var task = s.Tasks.Value[0];
        Assert.Equal(("check", "Repository Check"), (task.Type, task.Plan));
        Assert.Equal(["check", "--read-data-subset=5%"], runner.Calls.Last(c => !c.Call.Args.Contains("--no-lock")).Call.Args.Skip(2));
        Assert.NotEqual("从未校验", s.LastCheckText("r1"));
        Assert.NotEqual("从未校验", s.Repos.Value[0].LastCheck); // the job's closing refresh picked it up
    }

    [Fact]
    public async Task Create_is_saved_after_init_even_when_the_dialog_was_closed()
    {
        var (s, runner, config) = Create();
        runner.Hold = true; // init is a job call
        Fill(s, RepoEditorMode.Create);

        var save = s.SaveRepo();
        s.RepoEditor.Value = null;
        runner.Release();
        await save;

        Assert.Equal("usb", config.Config.Repos[^1].Id);
        Assert.Contains("仓库 usb 已初始化并添加", Toasts(s));
        Assert.Null(s.RepoEditor.Value);
    }

    [Theory]
    [InlineData("restic-repo", false)]
    [InlineData("./backups", false)]
    [InlineData("~backups", false)]
    [InlineData("/Volumes/usb/restic", true)]
    [InlineData("C:relative", false)]
    [InlineData("~/restic", true)]
    [InlineData("~", true)]
    public async Task Local_repo_path_must_be_absolute_or_under_home(string uri, bool ok)
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        Fill(s, RepoEditorMode.Connect, uri: uri.StartsWith('/') ? FixtureHostPath.FromRoot(uri) : uri);

        await s.TestRepoConnection();

        var d = s.RepoEditor.Value!;
        if (ok) Assert.Equal(RepoTestState.Ok, d.Test);
        else Assert.Equal((RepoTestState.None, "本地仓库路径必须是绝对路径或以 ~/ 开头"), (d.Test, d.Message));
        Assert.Equal(ok, runner.Calls.Count > 0);
    }

    [Fact]
    public async Task Test_connection_validates_before_calling_restic()
    {
        var (s, runner, _) = Create();
        Fill(s, RepoEditorMode.Connect, pw: "");
        await s.TestRepoConnection();
        Assert.Equal(("请填写仓库密码", false), (s.RepoEditor.Value!.Message, s.RepoEditor.Value.Busy));
        s.EditRepo(d => d with { Uri = " ", Password = "x" });
        await s.TestRepoConnection();
        Assert.Equal("请填写仓库地址", s.RepoEditor.Value!.Message);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Editing_a_connection_field_clears_the_test_result()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(0, Version2);
        foreach (Func<RepoDraft, RepoDraft> edit in new Func<RepoDraft, RepoDraft>[]
        {
            d => d with { Uri = "/other" }, d => d with { Password = "other" }, d => d with { AccessKeyId = "ak" },
            d => d with { SecretAccessKey = "sk" }, d => d with { SshKeyPath = "/k" },
        })
        {
            Fill(s, RepoEditorMode.Connect);
            await s.TestRepoConnection();
            Assert.Equal(RepoTestState.Ok, s.RepoEditor.Value!.Test);
            s.EditRepo(edit);
            Assert.Equal((RepoTestState.None, (string?)null), (s.RepoEditor.Value!.Test, s.RepoEditor.Value.Message));
        }
        await s.TestRepoConnection();
        s.EditRepo(d => d with { Name = "renamed" });
        Assert.Equal(RepoTestState.Ok, s.RepoEditor.Value!.Test);
    }
    [Fact]
    public void Copy_prefills_every_s3_field_in_create_mode()
    {
        var (s, _, _) = CreateWith(Oss);
        s.OpenRepoCopy("oss");

        var d = s.RepoEditor.Value!;
        Assert.Equal((RepoEditorMode.Create, "oss-copy", "oss", "S3"), (d.Mode, d.Name, d.CopyOf, d.Type));
        Assert.Equal((Oss.Uri, "https://oss-cn-hangzhou.aliyuncs.com", "old-bucket", "mac"), (d.Uri, d.Endpoint, d.Bucket, d.RepoPath));
        Assert.Equal(("AK", "SK", "pw"), (d.AccessKeyId, d.SecretAccessKey, d.Password));
        Assert.Equal((RepoTestState.None, (string?)null, false), (d.Test, d.Message, d.Busy));
    }

    [Fact]
    public void Copy_prefills_an_sftp_repo_with_its_key()
    {
        var sftp = new RepoConfig("nas", "SFTP", "sftp:me@nas:/restic", "pw2", SshKeyPath: "~/.ssh/id_nas");
        var (s, _, _) = CreateWith(sftp);
        s.OpenRepoCopy("nas");

        var d = s.RepoEditor.Value!;
        Assert.Equal(("nas-copy", "SFTP", "sftp:me@nas:/restic", "~/.ssh/id_nas", "pw2"), (d.Name, d.Type, d.Uri, d.SshKeyPath, d.Password));
        Assert.Equal(RepoEditorMode.Create, d.Mode);
    }

    [Fact]
    public void Copy_name_is_unique()
    {
        var (s, _, _, _) = StoreFactory.Create(new AppConfig("host-a", null,
            [R1, R1 with { Id = "r1-copy" }, R1 with { Id = "r1-copy-2" }], [], []));
        s.OpenRepoCopy("r1");
        Assert.Equal("r1-copy-3", s.RepoEditor.Value!.Name);
    }

    [Fact]
    public async Task Copy_saves_like_add_and_leaves_the_original()
    {
        var (s, runner, config) = Create();
        s.OpenRepoCopy("r1");
        s.EditRepo(d => d with { Uri = FixtureHostPath.FromRoot("/tmp/r1-second") });

        await s.SaveRepo();

        Assert.Contains(runner.Calls, c => c.Call.Args.Contains("init") && c.Repo.Uri == FixtureHostPath.FromRoot("/tmp/r1-second"));
        Assert.Null(s.RepoEditor.Value);
        Assert.Equal([("r1", FixtureHostPath.FromRoot("/tmp/r1")), ("r1-copy", FixtureHostPath.FromRoot("/tmp/r1-second"))], config.Config.Repos.Select(r => (r.Id, r.Uri)));
        Assert.Equal("pw", config.Config.Repos[1].Password);
    }

    [Fact]
    public void Copy_of_an_unknown_repo_does_nothing()
    {
        var (s, _, _) = Create();
        s.OpenRepoCopy("gone");
        Assert.Null(s.RepoEditor.Value);
    }
}
