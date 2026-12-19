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
        Assert.Equal([src], snap.Paths);

        await _ui.Run(() =>
        {
            s.OpenExplorer(snap.Id);
            s.NavigateExplorer(src);
        });
        var listing = await Eventually(() => _ui.Run(() => s.ExplorerListing(src)), l => !l.Loading);
        Assert.Null(listing.Error);
        Assert.Equal(["a.txt"], listing.Items.Select(i => i.Name));

        await _ui.Run(() =>
        {
            s.OpenRestore(snap.Id, src);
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
        Assert.Equal("hello 你好", File.ReadAllText(Path.Join(outDir, src, "a.txt")));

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

        public Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, CancellationToken cancel = default)
        {
            var task = inner.RunAsync(call, repo, onStdoutLine, cancel);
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
