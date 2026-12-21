using System.Net;
using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class ConfigStoreTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "restdeck-cfg-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    static TaskRecord Task(string id, string logs = "") =>
        new(id, "backup", "p", "r", JobStatus.Warning, "t", "1s", "0 B", "cmd", new TaskStats(1, 2, 3, 4, "1 B", "2 B"), logs, "plan-1");

    [Fact]
    public void Missing_file_gives_empty_config_with_machine_host_and_default_excludes()
    {
        var (cfg, warning) = new FileConfigStore(_dir).LoadConfig();
        Assert.Equal(AppConfig.Empty(Dns.GetHostName()).Host, cfg.Host);
        Assert.Empty(cfg.Repos);
        Assert.Empty(cfg.Plans);
        Assert.Equal(DefaultExcludes.Lines, cfg.GlobalExcludes);
        Assert.Null(cfg.ResticPath);
        Assert.Null(warning);
        Assert.Equal(DefaultExcludes.Lines, new FileConfigStore(_dir).LoadConfig().Config.GlobalExcludes); // seeded to disk
    }

    [Fact]
    public void Default_excludes_keep_comments_and_drop_blank_lines()
    {
        Assert.Contains("# 通用操作系统垃圾文件", DefaultExcludes.Lines);
        Assert.Contains("node_modules/", DefaultExcludes.Lines);
        Assert.Contains("**/.history", DefaultExcludes.Lines);
        Assert.Equal(".venv", DefaultExcludes.Lines[^1]);
        Assert.All(DefaultExcludes.Lines, l => Assert.Equal(l.Trim(), l));
        Assert.DoesNotContain("", DefaultExcludes.Lines);
    }

    [Fact]
    public void First_load_pins_host_to_disk_and_persisted_host_wins()
    {
        var first = new FileConfigStore(_dir).LoadConfig();
        Assert.Null(first.Warning);
        string path = Path.Combine(_dir, "config.json");
        Assert.True(File.Exists(path));
        Assert.Contains(first.Config.Host, File.ReadAllText(path));
        AssertPrivateModes();

        File.WriteAllText(path, File.ReadAllText(path).Replace(first.Config.Host, "pinned-host"));
        Assert.Equal("pinned-host", new FileConfigStore(_dir).LoadConfig().Config.Host);
    }

    [Fact]
    public void Round_trip_and_permissions()
    {
        var store = new FileConfigStore(_dir);
        var config = new AppConfig("h", "/usr/bin/restic",
            [new RepoConfig("r", "S3", "s3:x/y", "pw", "AK", "SK", "/k")],
            [new PlanConfig("p1", "n", ["r"], ["/a"], ["*.tmp"], "0 2 * * *", new Retention(1, 2, 3, 4), ["t"])],
            ["node_modules"]);
        store.SaveConfig(config);
        store.SaveConfig(config); // overwrite path must keep permissions too

        var loaded = new FileConfigStore(_dir).LoadConfig().Config;
        Assert.Equal("h", loaded.Host);
        Assert.Equal("/usr/bin/restic", loaded.ResticPath);
        Assert.Equivalent(config.Repos, loaded.Repos);
        Assert.Equivalent(config.Plans, loaded.Plans);
        Assert.Equivalent(config.GlobalExcludes, loaded.GlobalExcludes);
        AssertPrivateModes();
    }

    void AssertPrivateModes()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "config.json")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir));
    }

    [Fact]
    public void Overwrite_tightens_loose_existing_permissions()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{}");
        File.SetUnixFileMode(Path.Combine(_dir, "config.json"), (UnixFileMode)0x1A4); // 644
        File.SetUnixFileMode(_dir, (UnixFileMode)0x1ED); // 755
        new FileConfigStore(_dir).SaveConfig(AppConfig.Empty("h"));
        AssertPrivateModes();
    }

    [Fact]
    public void Atomic_write_leaves_no_tmp()
    {
        var store = new FileConfigStore(_dir);
        store.SaveConfig(AppConfig.Empty("h"));
        store.SaveTasks([Task("a")]);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void Broken_json_is_moved_aside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{ not json");
        var (cfg, warning) = new FileConfigStore(_dir).LoadConfig();
        Assert.Empty(cfg.Repos);
        Assert.Contains("config.json.broken-", warning);
        Assert.False(File.Exists(Path.Combine(_dir, "config.json")));
        Assert.Single(Directory.GetFiles(_dir, "config.json.broken-*"));
    }

    [Fact]
    public void Tolerates_missing_fields()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"),
            """{"host":"h","repos":[{"id":"r","type":"Local","uri":"/x","password":"p"}],"plans":[{"id":"p1","name":"n","repo":"r","paths":["/a"],"cron":"0 2 * * *","retention":{"last":1,"daily":0,"weekly":0,"monthly":0}}]}""");
        var (cfg, warning) = new FileConfigStore(_dir).LoadConfig();
        Assert.Null(warning);
        Assert.Empty(cfg.Plans[0].Excludes);
        Assert.Empty(cfg.Plans[0].Tags);
        Assert.Empty(cfg.GlobalExcludes);
        Assert.Equal("", cfg.Repos[0].AccessKeyId);
    }

    [Fact]
    public void Legacy_repo_field_loads_as_single_repo_list()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path,
            """{"host":"h","repos":[{"id":"r1","type":"Local","uri":"/x","password":"p"}],"plans":[{"id":"p1","name":"n","repo":"r1","paths":["/a"],"cron":"0 2 * * *"}]}""");
        var store = new FileConfigStore(_dir);
        var cfg = store.LoadConfig().Config;

        var plan = Assert.Single(cfg.Plans);
        Assert.Equal(["r1"], plan.Repos);
        Assert.Null(plan.LegacyRepo);

        store.SaveConfig(cfg);
        string json = File.ReadAllText(path);
        Assert.Contains("\"repos\"", json);
        Assert.DoesNotContain("\"repo\":", json);
    }

    [Fact]
    public void Repos_wins_over_legacy_repo_and_is_cleaned()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"),
            """{"host":"h","plans":[{"id":"p1","name":"n","repo":"old","repos":["r1",null,"","r2","r1"],"paths":["/a"],"cron":"0 2 * * *"}]}""");
        var plan = Assert.Single(new FileConfigStore(_dir).LoadConfig().Config.Plans);
        Assert.Equal(["r1", "r2"], plan.Repos);
    }

    [Fact]
    public void Plan_without_id_loads_and_the_overview_renders()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"),
            """{"host":"h","repos":[{"id":"r","type":"Local","uri":"/x","password":"p"}],"plans":[{"name":"n","repo":"r","paths":["/a"],"cron":"0 2 * * *","retention":{"last":1,"daily":0,"weekly":0,"monthly":0}}]}""");
        var config = new FileConfigStore(_dir);
        Assert.Equal("", config.LoadConfig().Config.Plans[0].Id);

        AwAUI.UI.Reactive.CurrentThreadDispatcher = null; // see StoreFactory
        var store = new AppStore(config, new FakeResticRunner());
        store.Start();
        var overview = store.Overview();
        Assert.Equal("1 / 1", overview.PlanHealthValue);
    }

    [Fact]
    public void Null_strings_become_empty_and_null_list_items_are_dropped()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "config.json"),
            """
            {"host":"h","repos":[{"id":null,"type":null,"uri":null,"password":null,"accessKeyId":null,"secretAccessKey":null,"sshKeyPath":null}],
             "plans":[{"id":"p1","name":null,"repo":null,"paths":["/a",null],"excludes":[null,"*.tmp"],"cron":null,"tags":[null]}],
             "globalExcludes":[null,".DS_Store"]}
            """);
        var cfg = new FileConfigStore(_dir).LoadConfig().Config;

        var repo = Assert.Single(cfg.Repos);
        Assert.Equal(new RepoConfig("", "", "", "", "", "", ""), repo);
        var plan = Assert.Single(cfg.Plans);
        Assert.Equal(("p1", "", ""), (plan.Id, plan.Name, plan.Cron));
        Assert.Empty(plan.Repos);
        Assert.Equal(["/a"], plan.Paths);
        Assert.Equal(["*.tmp"], plan.Excludes);
        Assert.Empty(plan.Tags);
        Assert.Equal([".DS_Store"], cfg.GlobalExcludes);
    }

    [Fact]
    public void Task_with_null_fields_loads_and_saves()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "tasks.json"),
            """[{"id":"t1","type":"backup","plan":"p","repo":"r","status":"Success","time":null,"duration":"1s","dataAdded":null,"command":null,"stats":null,"logs":null}]""");
        var store = new FileConfigStore(_dir);

        var task = Assert.Single(store.LoadTasks());
        Assert.Equal(("", "", "", ""), (task.Time, task.DataAdded, task.Command, task.Logs));
        Assert.Equal(new TaskStats(0, 0, 0, 0, "", ""), task.Stats);
        store.SaveTasks([task]);
        Assert.Equal("", Assert.Single(store.LoadTasks()).Logs);
    }

    [Fact]
    public void Tasks_round_trip_with_status_as_string()
    {
        var store = new FileConfigStore(_dir);
        store.SaveTasks([Task("a", "x")]);
        Assert.Contains("\"Warning\"", File.ReadAllText(Path.Combine(_dir, "tasks.json")));
        Assert.Equivalent(new[] { Task("a", "x") }, store.LoadTasks());
    }

    [Fact]
    public void Tasks_are_capped()
    {
        var store = new FileConfigStore(_dir);
        var tasks = Enumerable.Range(0, 250)
            .Select(i => Task("t" + i, i == 0 ? string.Join('\n', Enumerable.Range(0, 3000).Select(n => "line" + n)) : ""))
            .ToList();
        store.SaveTasks(tasks);
        var loaded = store.LoadTasks();
        Assert.Equal(FileConfigStore.MaxTasks, loaded.Count);
        Assert.Equal("t0", loaded[0].Id);
        var lines = loaded[0].Logs.Split('\n');
        Assert.Equal(FileConfigStore.MaxLogLines, lines.Length);
        Assert.Equal("line2999", lines[^1]);
        Assert.Equal("line1000", lines[0]);
    }

    [Fact]
    public void Exclude_file_written_under_dir()
    {
        var store = new FileConfigStore(_dir);
        string path = store.WriteExcludeFile("app config", ["a", "b"]);
        Assert.Equal(Path.Combine(_dir, "excludes", "app-config.exclude"), path);
        Assert.Equal("a\nb\n", File.ReadAllText(path));
    }

    [Fact]
    public void Exclude_slug_never_escapes_excludes_dir()
    {
        Assert.Equal(Path.Combine(_dir, "excludes", "a-b.exclude"), new FileConfigStore(_dir).ExcludeFilePath("a/b"));
        Assert.Equal("/mem/excludes/a-b-c.exclude", new MemoryConfigStore().ExcludeFilePath("a/b\\c"));
    }

    [Fact]
    public void Instance_lock_is_exclusive()
    {
        var store = new FileConfigStore(_dir);
        var first = store.TryAcquireInstanceLock();
        Assert.NotNull(first);
        Assert.Null(store.TryAcquireInstanceLock());
        first!.Dispose();
        var again = store.TryAcquireInstanceLock();
        Assert.NotNull(again);
        again!.Dispose();
    }

    [Fact]
    public void App_config_dir_is_RESTDECK_CONFIG_DIR_unless_unset_or_empty()
    {
        Assert.Equal("/x/cfg", Program.ConfigDir("/x/cfg"));
        Assert.Equal(FileConfigStore.DefaultDir(), Program.ConfigDir(""));
        Assert.Equal(FileConfigStore.DefaultDir(), Program.ConfigDir(null));
    }

    [Fact]
    public void Default_config_dir_is_named_after_restdeck()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, ".config", "restdeck"), FileConfigStore.DefaultDir());
    }

    [Fact]
    public void Memory_store_defaults()
    {
        var m = new MemoryConfigStore();
        Assert.Equal("test-host", m.LoadConfig().Config.Host);
        Assert.Equal("/mem/excludes/x-y.exclude", m.WriteExcludeFile("x y", ["r"]) );
        Assert.Equal("r\n", m.ExcludeFiles["/mem/excludes/x-y.exclude"]);
    }
}
