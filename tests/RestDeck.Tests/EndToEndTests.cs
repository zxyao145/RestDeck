using System.Collections.Concurrent;
using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>
/// The app's own path against real restic: AppStore over FileConfigStore and ProcessResticRunner, everything under a temp dir.
/// Every store call and every <c>UiPost</c> runs on one pump thread, which stands in for the UI thread that State&lt;T&gt; needs.
/// </summary>
public sealed class EndToEndTests : IAsyncLifetime
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    static readonly string Cache = Path.Combine(Path.GetTempPath(), "restdeck-e2e-cache-" + Guid.NewGuid().ToString("N"));

    static EndToEndTests()
    {
        // Never the user's restic cache. ResticRunnerTests points it at its own temp dir; whichever is set last is used by both.
        Environment.SetEnvironmentVariable("RESTIC_CACHE_DIR", Cache);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Cache, true); } catch { }
        };
    }

    readonly string _tmp = Path.Combine(Path.GetTempPath(), "restdeck-e2e-" + Guid.NewGuid().ToString("N"));
    readonly UiPump _ui = new();
    readonly TrackingRunner _runner = new(new ProcessResticRunner(() => null));

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try { await _runner.Settle(); } // background refreshes still read the repo
        finally
        {
            _ui.Dispose();
            try { Directory.Delete(_tmp, true); } catch { }
        }
    }

    AppStore StartStore(string configDir)
    {
        AwAUI.UI.Reactive.CurrentThreadDispatcher = null; // see StoreFactory
        var s = new AppStore(new FileConfigStore(configDir), _runner) { UiPost = _ui.Post, Scheduler = new FakeScheduler().Schedule };
        s.Start();
        return s;
    }

    static async Task<T> Eventually<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        var until = DateTime.UtcNow + Timeout;
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > until) return value;
            await Task.Delay(50);
        }
    }

    [RequiresResticFact]
    public async Task Start_reads_the_installed_restic_version_without_a_repo()
    {
        var s = await _ui.Run(() => StartStore(Path.Combine(_tmp, "cfg")));
        string? version = await Eventually(() => _ui.Run(() => s.ResticVersion.Value), v => v is not null);

        Assert.Matches(@"^\d+\.\d+\.\d+", version);
        await _ui.Run(() => Assert.Empty(s.Tasks.Value));
    }

    [RequiresResticFact]
    public async Task Real_backup_browse_restore_through_AppStore()
    {
        string configDir = Path.Combine(_tmp, "cfg"), repoDir = Path.Combine(_tmp, "repo"), outDir = Path.Combine(_tmp, "out");
        string src = Path.Combine(_tmp, "我的 文件");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello 你好");

        var s = await _ui.Run(() => StartStore(configDir));

        // Create mode runs restic init, then saves the repo and closes the dialog.
        await (await _ui.Run(() =>
        {
            s.OpenRepoEditor();
            s.SetRepoMode(RepoEditorMode.Create);
            s.EditRepo(d => d with { Name = "local", Type = "Local", Uri = repoDir, Password = "pw" });
            return s.SaveRepo();
        })).WaitAsync(Timeout);
        await _ui.Run(() =>
        {
            Assert.Null(s.RepoEditor.Value?.Message);
            Assert.Null(s.RepoEditor.Value);
        });

        string planId = await _ui.Run(() =>
        {
            s.OpenPlanEditor();
            s.EditPlan(d => d with { Name = "docs", Paths = src });
            string id = s.PlanEditor.Value!.Id;
            s.SavePlan();
            Assert.Null(s.PlanEditor.Value?.Error);
            Assert.True(s.RunPlan(id));
            return id;
        });
        await (await _ui.Run(s.WhenIdle)).WaitAsync(Timeout);
        // The job's own refresh may still be running; this newer one is the one whose result lands.
        await (await _ui.Run(() => s.RefreshRepoAsync("local"))).WaitAsync(Timeout);

        var snap = await _ui.Run(() =>
        {
            var run = s.Tasks.Value[0];
            Assert.True(run.Status == JobStatus.Success, run.Logs);
            Assert.Equal(("backup", planId), (run.Type, run.PlanId));
            return Assert.Single(s.Snapshots.Value);
        });
        Assert.Contains($"restdeck-plan={planId}", snap.Tags);
        Assert.Equal(src, Path.GetFullPath(Assert.Single(snap.Paths)));

        string snapshotDir = await ResticSnapshotFixture.DirectoryPath(_runner, Local with { Uri = repoDir }, snap.Id, Path.GetFileName(src));
        await _ui.Run(() =>
        {
            s.OpenExplorer(snap.Id);
            s.NavigateExplorer(snapshotDir);
        });
        var listing = await Eventually(() => _ui.Run(() => s.ExplorerListing(snapshotDir)), l => !l.Loading);
        Assert.Null(listing.Error);
        Assert.Equal(["a.txt"], listing.Items.Select(i => i.Name));

        await _ui.Run(() =>
        {
            s.OpenRestoreFromExplorer();
            s.EditRestore(d => d with { Target = outDir });
            s.ExecuteRestore();
        });
        await (await _ui.Run(s.WhenIdle)).WaitAsync(Timeout);
        await _ui.Run(() =>
        {
            var run = s.Tasks.Value[0];
            Assert.True(run.Status == JobStatus.Success, run.Logs);
            Assert.Equal("restore", run.Type);
        });
        Assert.Equal("hello 你好", File.ReadAllText(Path.Combine(ResticSnapshotFixture.RestoredDirectory(outDir, snapshotDir), "a.txt")));

        // A fresh config store and app store see what the first one saved.
        await _runner.Settle();
        var reopened = await _ui.Run(() => StartStore(configDir));
        await _ui.Run(() =>
        {
            Assert.Equal(["local"], reopened.Repos.Value.Select(r => r.Id));
            Assert.Equal([planId], reopened.Plans.Value.Select(p => p.Id));
            Assert.Equal([("restore", JobStatus.Success), ("backup", JobStatus.Success)],
                reopened.Tasks.Value.Select(t => (t.Type, t.Status)));
        });
        Assert.Null(_ui.Error);
    }

    const string Host = "e2e-host";
    static readonly RepoConfig Local = new("local", "Local", "", "pw");

    /// <summary>Inits a Local repo at <paramref name="repoDir"/>, writes a config holding it and the plans, and starts a store on it.</summary>
    async Task<AppStore> StartWithRepo(string configDir, string repoDir, params PlanConfig[] plans)
    {
        var repo = Local with { Uri = repoDir };
        Assert.Equal(0, (await _runner.RunAsync(ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "init"), repo)).ExitCode);
        new FileConfigStore(configDir).SaveConfig(new AppConfig(Host, null, [repo], plans, []));
        return await _ui.Run(() => StartStore(configDir));
    }

    static PlanConfig Plan(string id, string src, int keepLast) =>
        new(id, id, [Local.Id], [src], [], "0 0 1 1 *", new Retention(keepLast, 0, 0, 0), []);

    /// <summary>Runs the plan as a manual job and waits for it; it must succeed.</summary>
    async Task RunPlanToEnd(AppStore s, string planId)
    {
        await _ui.Run(() => Assert.True(s.RunPlan(planId)));
        await (await _ui.Run(s.WhenIdle)).WaitAsync(Timeout);
        await _ui.Run(() =>
        {
            var run = s.Tasks.Value[0];
            Assert.True(run.Status == JobStatus.Success, run.Logs);
            Assert.Equal(planId, run.PlanId);
        });
    }

    [RequiresResticFact]
    public async Task Dry_run_reports_sizes_and_saves_nothing()
    {
        string configDir = Path.Combine(_tmp, "cfg"), repoDir = Path.Combine(_tmp, "repo");
        string src = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "previewed, never saved");

        var s = await StartWithRepo(configDir, repoDir, Plan("plan-a", src, keepLast: 1));
        await _ui.Run(() => Assert.True(s.DryRunPlan("plan-a")));
        await (await _ui.Run(s.WhenIdle)).WaitAsync(Timeout);
        await _ui.Run(() =>
        {
            var run = s.Tasks.Value[0];
            Assert.True(run.Status == JobStatus.Success, run.Logs);
            Assert.Equal(("backup --dry-run", "plan-a"), (run.Type, run.PlanId)); // filed under the plan's history, not a run of it
            Assert.Contains("Would add to the repository:", run.Logs);
            Assert.DoesNotContain("saved", run.Logs); // restic 0.20 reports a snapshot id for a dry run too
            Assert.DoesNotContain("forget", run.Command);
            Assert.True(run.Stats.ProcessedBytes > 0);
        });

        var repo = Local with { Uri = repoDir };
        var list = await _runner.RunAsync(ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "snapshots", "--json", "--no-lock"), repo);
        Assert.Equal(0, list.ExitCode);
        Assert.Equal("[]", list.Stdout.Trim());
        Assert.Null(_ui.Error);
    }

    [RequiresResticFact]
    public async Task Explorer_selection_restores_names_with_commas_and_brackets_exactly()
    {
        string configDir = Path.Combine(_tmp, "cfg"), repoDir = Path.Combine(_tmp, "repo"), outDir = Path.Combine(_tmp, "out");
        string src = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(src);
        // photo1.jpg matches the glob photo[1].jpg; "Invoice" is what splitting "Invoice, Jan.pdf" on the comma would ask for.
        foreach (string name in new[] { "photo[1].jpg", "photo1.jpg", "Invoice, Jan.pdf", "Invoice" })
            File.WriteAllText(Path.Combine(src, name), name);

        var s = await StartWithRepo(configDir, repoDir, Plan("plan-docs", src, 0));
        await RunPlanToEnd(s, "plan-docs");
        await (await _ui.Run(() => s.RefreshRepoAsync(Local.Id))).WaitAsync(Timeout);

        string id = await _ui.Run(() => Assert.Single(s.Snapshots.Value).Id);
        string snapshotDir = await ResticSnapshotFixture.DirectoryPath(_runner, Local with { Uri = repoDir }, id, Path.GetFileName(src));
        await _ui.Run(() =>
        {
            s.OpenExplorer(id);
            s.NavigateExplorer(snapshotDir);
        });
        var listing = await Eventually(() => _ui.Run(() => s.ExplorerListing(snapshotDir)), l => !l.Loading);
        Assert.Null(listing.Error);

        await _ui.Run(() =>
        {
            s.SetExplorerDirSelection([ResticCli.ChildPath(snapshotDir, "photo[1].jpg"), ResticCli.ChildPath(snapshotDir, "Invoice, Jan.pdf")]);
            s.OpenRestoreFromExplorer();
            s.EditRestore(d => d with { Target = outDir });
            s.ExecuteRestore();
        });
        await (await _ui.Run(s.WhenIdle)).WaitAsync(Timeout);

        await _ui.Run(() =>
        {
            var run = s.Tasks.Value[0];
            Assert.True(run.Status == JobStatus.Success, run.Logs);
            Assert.Equal("restore", run.Type);
        });
        string restoredDir = ResticSnapshotFixture.RestoredDirectory(outDir, snapshotDir);
        Assert.Equal(["Invoice, Jan.pdf", "photo[1].jpg"],
            Directory.GetFiles(restoredDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("photo[1].jpg", File.ReadAllText(Path.Combine(restoredDir, "photo[1].jpg")));
        Assert.Null(_ui.Error);
    }

    [RequiresResticFact]
    public async Task Plan_retention_forgets_only_its_own_snapshots_and_check_passes()
    {
        string configDir = Path.Combine(_tmp, "cfg"), repoDir = Path.Combine(_tmp, "repo");
        string src = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "same host, same paths for every snapshot");

        var s = await StartWithRepo(configDir, repoDir, Plan("plan-a", src, keepLast: 1), Plan("plan-b", src, keepLast: 0));
        var repo = Local with { Uri = repoDir };
        var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);

        await RunPlanToEnd(s, "plan-b");
        await RunPlanToEnd(s, "plan-b");
        var cli = await _runner.RunAsync(ResticCli.Call(repoArgs, "backup", src, "--host", Host), repo); // made outside RestDeck: untagged
        Assert.True(cli.ExitCode == 0, cli.Stderr);
        await RunPlanToEnd(s, "plan-a");
        await RunPlanToEnd(s, "plan-a"); // its forget --keep-last 1 runs over the four snapshots of this host and path

        var list = await _runner.RunAsync(ResticCli.Call(repoArgs, "snapshots", "--json", "--no-lock"), repo);
        Assert.Equal(0, list.ExitCode);
        using var doc = System.Text.Json.JsonDocument.Parse(list.Stdout);
        var tags = doc.RootElement.EnumerateArray()
            .Select(x => x.TryGetProperty("tags", out var t) ? string.Join(',', t.EnumerateArray().Select(e => e.GetString())) : "")
            .ToList();
        Assert.Equal(1, tags.Count(t => t == "restdeck-plan=plan-a"));
        Assert.Equal(2, tags.Count(t => t == "restdeck-plan=plan-b"));
        Assert.Equal(1, tags.Count(t => t == ""));
        Assert.Equal(4, tags.Count);
        await _ui.Run(() => Assert.Contains("forget --tag restdeck-plan=plan-a --keep-last 1 --prune", s.Tasks.Value[0].Command));

        await _ui.Run(() => Assert.True(s.CheckRepo(Local.Id)));
        await (await _ui.Run(s.WhenIdle)).WaitAsync(Timeout);
        await _ui.Run(() =>
        {
            var check = s.Tasks.Value[0];
            Assert.Equal("check", check.Type);
            Assert.True(check.Status == JobStatus.Success, check.Logs);
        });
        Assert.Null(_ui.Error);
    }

    /// <summary>A dedicated thread that runs posted actions in order, standing in for the UI thread.</summary>
    sealed class UiPump : IDisposable
    {
        readonly BlockingCollection<Action> _queue = new();
        readonly Thread _thread;

        public UiPump()
        {
            _thread = new Thread(() =>
            {
                foreach (var action in _queue.GetConsumingEnumerable())
                {
                    try { action(); }
                    catch (Exception e) { Error ??= e; } // a throwing store update must fail the test, not kill the test host
                }
            }) { IsBackground = true, Name = "e2e-ui" };
            _thread.Start();
        }

        /// <summary>The first exception thrown by an action the store posted.</summary>
        public Exception? Error { get; private set; }

        public void Post(Action action) => _queue.Add(action);

        public Task<T> Run<T>(Func<T> f)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() =>
            {
                try { done.SetResult(f()); }
                catch (Exception e) { done.SetException(e); }
            });
            return done.Task;
        }

        public Task Run(Action action) => Run(() => { action(); return true; });

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>The real runner, keeping each call's task so the test can wait out background refreshes before deleting the repo.</summary>
    sealed class TrackingRunner(IResticRunner inner) : IResticRunner
    {
        readonly List<Task> _calls = [];

        public bool IsAvailable => inner.IsAvailable;
        public Task<string?> GetVersionAsync() => inner.GetVersionAsync();

        public Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null,
            CancellationToken cancel = default)
        {
            var task = inner.RunAsync(call, repo, onStdoutLine, onStderrLine, cancel);
            lock (_calls) _calls.Add(task);
            return task;
        }

        /// <summary>Returns once every call has exited and none started for a moment: a refresh runs its calls one after another.</summary>
        public async Task Settle()
        {
            for (int seen = -1; ;)
            {
                Task[] calls;
                lock (_calls) calls = [.. _calls];
                if (calls.Length == seen) return;
                seen = calls.Length;
                await Task.WhenAll(calls).WaitAsync(Timeout);
                await Task.Delay(200);
            }
        }
    }
}
