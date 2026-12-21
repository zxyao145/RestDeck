using System.Collections.Concurrent;
using RestDeck.Models;
using RestDeck.Services;
using static RestDeck.Tests.ResticJsonTests;

namespace RestDeck.Tests;

public class JobEngineTests
{
    const string Password = "s3cret-pw";
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", Password);
    static readonly ResticCall BackupCall = ResticCli.Call(ResticCli.RepoArgs(R1, ResticCli.Home), "backup", "/src", "--json");
    static readonly ResticCall ForgetCall = ResticCli.Call(ResticCli.RepoArgs(R1, ResticCli.Home), "forget", "--tag", "restdeck-plan=p1", "--keep-last", "5");

    const string Status10 = """{"message_type":"status","percent_done":0.1,"seconds_elapsed":1,"bytes_done":1048576,"total_bytes":10485760,"current_files":["/src/a.bin"]}""";
    const string Status50 = """{"message_type":"status","percent_done":0.5,"seconds_elapsed":2,"seconds_remaining":75,"bytes_done":5242880,"total_bytes":10485760,"current_files":["/src/b.bin"]}""";

    static (AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config) Create()
    {
        var (store, runner, config, _) = StoreFactory.Create(new AppConfig("host-a", null, [R1], [], []));
        return (store, runner, config);
    }

    /// <summary>Calls made by jobs; the read-only <c>--no-lock</c> calls are repo refreshes, which every finished job triggers.</summary>
    static List<(ResticCall Call, RepoConfig Repo)> JobCalls(FakeResticRunner runner) =>
        runner.Calls.Where(c => !c.Call.Args.Contains("--no-lock")).ToList();

    static IEnumerable<string?> ToastTitles(AppStore s) => s.Toasts.Peek().Select(t => t.Title);

    /// <summary>A backup the way plan runs do it: restic with --json, status from the shared exit-code mapping.</summary>
    static JobSpec Backup(string planName = "docs") => new("backup", planName, "r1", "p1", async run =>
    {
        var result = await run.Restic(BackupCall, json: true);
        return AppStore.StatusForExit(result.ExitCode);
    });

    [Fact]
    public async Task Manual_job_while_busy_is_rejected()
    {
        var (s, runner, _) = Create();
        runner.Hold = true;

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.False(s.RunJob("check", "Repository Check", "r1"));
        Assert.Contains("已有任务正在执行中，请稍候", ToastTitles(s));
        Assert.Equal(0, s.QueueLength.Value);
        Assert.Single(s.Tasks.Value);

        runner.Release();
        await s.WhenIdle();
        Assert.Single(JobCalls(runner));
    }

    [Fact]
    public async Task Scheduled_job_while_busy_is_queued()
    {
        var (s, runner, _) = Create();
        runner.Hold = true;

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.True(s.EnqueueJob(Backup(), scheduled: true));
        Assert.Equal(1, s.QueueLength.Value);
        Assert.Single(s.Tasks.Value); // a queued job gets its record when it starts

        runner.Release(); // the check
        runner.Release(); // the backup, once it starts
        await s.WhenIdle();

        Assert.Equal(["check", "backup"], JobCalls(runner).Select(c => c.Call.Args[2]));
        Assert.Equal([("backup", JobStatus.Success), ("check", JobStatus.Success)], s.Tasks.Value.Select(t => (t.Type, t.Status)));
        Assert.Equal(0, s.QueueLength.Value);
        Assert.Null(s.ActiveJob.Value);
    }

    [Fact]
    public async Task Backup_progress_summary_and_logs()
    {
        var (s, runner, _) = Create();
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(Lines: [StatusLine, SummaryLine]) : new FakeReply();
        var banner = new List<ActiveJob?>();
        s.UiPost = update => { update(); banner.Add(s.ActiveJob.Peek()); };

        Assert.True(s.EnqueueJob(Backup(), scheduled: false));
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Success, t.Status);
        Assert.Equal(2, t.Stats.FilesNew);
        Assert.Equal(12, t.Stats.ProcessedBytes);
        Assert.Equal(3835, t.Stats.AddedPackedBytes);
        Assert.Equal("4.8 KiB", t.DataAdded);
        Assert.Contains("snapshot 7cd18ce9 saved", t.Logs);
        Assert.DoesNotContain("percent_done", t.Logs);
        Assert.Equal(BackupCall.Display, t.Command);
        Assert.Equal("p1", t.PlanId);
        Assert.Null(s.ActiveJob.Value);
        Assert.Contains(banner, j => j is { Progress: 11, CurrentFile: "/big/f.bin", Stats: "11% · 0.0 MiB/s", Indeterminate: false });
        Assert.Contains("backup 任务 (docs) 已完成", ToastTitles(s));
    }

    [Fact]
    public async Task Banner_throttle_still_shows_the_latest_status()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines: [Status10, Status50, SummaryLine]);
        var banner = new List<ActiveJob>();
        s.UiPost = update => { update(); if (s.ActiveJob.Peek() is { } j) banner.Add(j); };

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        // Status50 arrives inside the 250ms window; it must still reach the banner before the job ends.
        Assert.Equal((50, "/src/b.bin", "50% · 2.5 MiB/s · ETA 01:15"), (banner[^1].Progress, banner[^1].CurrentFile, banner[^1].Stats));
    }

    /// <summary>
    /// restic 0.20 once a file grew after the scan: bytes_done passed total_bytes, percent_done is over 1, and the ETA is
    /// elapsed / done × (total − done) with the difference wrapped around as uint64, far past TimeSpan's range.
    /// </summary>
    const string StatusPastTotal = """{"message_type":"status","percent_done":1.0350388851280246,"seconds_elapsed":607,"seconds_remaining":2697464141810,"bytes_done":4151000000,"total_bytes":4010477345,"current_files":["/src/c.bin"]}""";

    [Fact]
    public async Task Status_past_the_total_does_not_fail_the_backup()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines: [Status50, StatusPastTotal, SummaryLine]);
        var banner = new List<ActiveJob>();
        s.UiPost = update => { update(); if (s.ActiveJob.Peek() is { } j) banner.Add(j); };

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.True(t.Status == JobStatus.Success, t.Logs);
        Assert.Contains("snapshot 7cd18ce9 saved", t.Logs);
        // Past the total, restic's ETA is meaningless and its percent overshoots: the banner drops the one and caps the other.
        Assert.Equal((100, "100% · 6.5 MiB/s"), (banner[^1].Progress, banner[^1].Stats));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Line_RestDeck_cannot_handle_makes_a_saved_backup_a_warning_not_a_failure(bool onStderr)
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => onStderr
            ? new FakeReply(Lines: [SummaryLine], ErrLines: [UnhandledLine])
            : new FakeReply(Lines: [UnhandledLine, SummaryLine]);

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.True(t.Status == JobStatus.Warning, t.Logs); // restic exited 0: its snapshot is saved
        Assert.Contains("RestDeck 未能处理 restic 的一行输出（InvalidOperationException", t.Logs);
        Assert.Contains("snapshot 7cd18ce9 saved", t.Logs); // the lines after it are still handled
        Assert.Equal("4.8 KiB", t.DataAdded);
    }

    [Fact]
    public async Task Lines_RestDeck_cannot_handle_are_logged_once_per_job()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines: [UnhandledLine, UnhandledLine, SummaryLine], ErrLines: [UnhandledLine]);

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        Assert.Single(s.Tasks.Value[0].Logs.Split('\n'), l => l.StartsWith("RestDeck 未能处理"));
    }

    [Fact]
    public async Task Json_run_logs_a_progress_line_every_30_seconds_of_restic_time()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines:
        [
            """{"message_type":"status","percent_done":0.1,"seconds_elapsed":1,"seconds_remaining":9,"bytes_done":1048576,"total_bytes":10485760}""",
            """{"message_type":"status","percent_done":0.2,"seconds_elapsed":29,"seconds_remaining":116,"bytes_done":2097152,"total_bytes":10485760}""",
            """{"message_type":"status","percent_done":0.5,"seconds_elapsed":30,"seconds_remaining":30,"bytes_done":5242880,"total_bytes":10485760}""",
            """{"message_type":"status","percent_done":0.6,"seconds_elapsed":45,"seconds_remaining":30,"bytes_done":6291456,"total_bytes":10485760}""",
            """{"message_type":"status","percent_done":1,"seconds_elapsed":61,"bytes_done":10485760,"total_bytes":10485760}""",
            SummaryLine,
        ]);

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var log = s.Tasks.Value[0].Logs.Split('\n');
        Assert.Equal(
            ["[00:30] 5.0 MiB / 10.0 MiB · 50% · 0.2 MiB/s · ETA 00:30", "[01:01] 10.0 MiB / 10.0 MiB · 100% · 0.2 MiB/s"],
            log.Where(l => l.StartsWith('[')));
        Assert.StartsWith("Files:", log[2]); // the summary follows the progress lines
    }

    [Fact]
    public async Task Stderr_is_logged_line_by_line_with_json_errors_made_readable()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(3, Lines: [SummaryLine], ErrLines: [ErrorLine, "Warning: at least one source file could not be read"]);

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var log = s.Tasks.Value[0].Logs.Split('\n');
        Assert.Single(log, l => l == "error: /src2/secret: open src2/secret: permission denied");
        Assert.Single(log, l => l == "Warning: at least one source file could not be read");
    }

    [Fact]
    public async Task Text_output_of_a_job_is_logged_line_by_line()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines: ["load indexes", "no errors were found"], ErrLines: ["Warning: stale lock"]);

        s.RunJob("check", "Repository Check", "r1");
        await s.WhenIdle();

        Assert.Equal(["load indexes", "no errors were found", "Warning: stale lock"], s.Tasks.Value[0].Logs.Split('\n'));
    }

    [Fact]
    public async Task Stopped_backup_keeps_its_last_live_size()
    {
        var (s, runner, config) = Create();
        runner.Respond = _ => new FakeReply(ExitCode: 130, Lines: [Status10, Status50]); // stopped before any summary

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Cancelled, t.Status);
        Assert.Equal((5242880L, 10485760L), (t.Stats.BytesDone, t.Stats.TotalBytes));
        Assert.Equal((5242880L, 10485760L), (config.Tasks[0].Stats.BytesDone, config.Tasks[0].Stats.TotalBytes)); // saved with the history
    }

    [Fact]
    public async Task Restore_summary_sets_the_final_size_over_a_held_status()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines: [
            """{"message_type":"status","percent_done":0.1,"total_bytes":300,"bytes_restored":30}""",
            """{"message_type":"status","percent_done":0.5,"total_bytes":300,"bytes_restored":150}""", // held by the throttle
            """{"message_type":"summary","total_files":3,"files_restored":3,"total_bytes":300,"bytes_restored":300}"""]);

        s.EnqueueJob(new JobSpec("restore", "Restore 7cd18ce9", "r1", null, async run =>
            AppStore.StatusForExit((await run.Restic(BackupCall, json: true)).ExitCode)), scheduled: false);
        await s.WhenIdle();

        Assert.Equal((300L, 300L), (s.Tasks.Value[0].Stats.BytesDone, s.Tasks.Value[0].Stats.TotalBytes));
    }

    [Fact]
    public async Task Exit_3_is_warning_with_error_items()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(ExitCode: 3, Lines: [ErrorLine, SummaryLine]);

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Warning, t.Status);
        Assert.Contains("permission denied", t.Logs);
        var toast = Assert.Single(s.Toasts.Peek(), x => x.Title == "backup 任务 (docs) 已完成，但有警告");
        Assert.Equal(AwA.Arc.ToastTone.Warning, toast.Tone);
        Assert.DoesNotContain("backup 任务 (docs) 已完成", ToastTitles(s)); // the green success toast
    }

    [Fact]
    public async Task Json_errors_on_stderr_are_logged_as_text()
    {
        // restic 0.20 writes --json error and exit_error messages to stderr, not stdout.
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(ExitCode: 3, Stderr: ErrorLine + "\n" + ExitLine, Lines: [SummaryLine]);

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        var logs = s.Tasks.Value[0].Logs;
        Assert.Contains("error: /src2/secret: open src2/secret: permission denied", logs);
        Assert.Contains("Warning: at least one source file could not be read", logs);
        Assert.DoesNotContain("message_type", logs);
    }

    [Fact]
    public async Task Failure_is_reported()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(ExitCode: 1, Stderr: "Fatal: unable to open repository");

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal(JobStatus.Failed, t.Status);
        Assert.Contains("Fatal: unable to open repository", t.Logs);
        Assert.Contains("check 任务 (Repository Check) 失败", ToastTitles(s));
    }

    [Fact]
    public void Stop_sends_cancel_and_marks_cancelled()
    {
        var (s, runner, _) = Create();
        var posted = new BlockingCollection<Action>();
        s.UiPost = posted.Add; // like the app: job updates wait for the UI thread, which is this test's thread
        runner.Hold = true;

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.Single(runner.Calls); // restic is running (held) once RunJob returns

        s.StopActiveJob();
        Assert.True(s.ActiveJob.Value!.Stopping);

        var idle = s.WhenIdle();
        while (!idle.IsCompleted)
        {
            Assert.True(posted.TryTake(out var update, TimeSpan.FromSeconds(10)), "the job never finished");
            update();
            if (!idle.IsCompleted) Assert.True(s.ActiveJob.Value!.Stopping); // late updates keep the flag
        }

        Assert.Equal(JobStatus.Cancelled, s.Tasks.Value[0].Status);
        Assert.Contains("check 任务 (Repository Check) 已停止", ToastTitles(s));
        Assert.Null(s.ActiveJob.Value);
    }

    [Fact]
    public async Task Shutdown_cancels_the_job_and_saves_it_without_the_ui_thread()
    {
        var (s, runner, config) = Create();
        var posted = new BlockingCollection<Action>();
        s.UiPost = posted.Add; // like the app: OnExit holds the UI thread, so the job's posted finish never runs
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        Assert.True(s.EnqueueJob(Backup(), scheduled: true));

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(s.Shutdown).WaitAsync(TimeSpan.FromSeconds(15)); // a deadlock fails here instead of hanging the run
        Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5)); // restic exited at once; no waiting out the 10 s bound

        var saved = Assert.Single(config.Tasks); // the queued backup never started
        Assert.Equal(("check", JobStatus.Cancelled), (saved.Type, saved.Status));

        while (posted.TryTake(out var update)) update(); // even if the UI ran again, nothing new starts
        Assert.Single(JobCalls(runner));
        Assert.Equal(JobStatus.Cancelled, s.Tasks.Value[0].Status);
    }

    /// <summary>Grants UI access to the thread that created it only, and never runs what is posted: a run loop that has stopped.</summary>
    sealed class StoppedUiDispatcher : AwAUI.Threading.IDispatcher
    {
        readonly int _uiThread = Environment.CurrentManagedThreadId;
        public bool CheckAccess() => Environment.CurrentManagedThreadId == _uiThread;
        public void Post(Action action) { }
    }

    [Fact]
    public async Task Shutdown_from_the_native_exit_hook_still_saves_the_job_as_cancelled()
    {
        // In exit() the hook runs as a new managed thread, so AwAUI posts its State writes to the stopped run loop.
        AwAUI.UI.Reactive.CurrentThreadDispatcher = new StoppedUiDispatcher();
        try
        {
            var config = new MemoryConfigStore(new AppConfig("host-a", null, [R1], [], []));
            var runner = new FakeResticRunner();
            var s = new AppStore(config, runner) { UiPost = _ => { } };
            s.Start();
            runner.Hold = true;
            Assert.True(s.RunJob("check", "Repository Check", "r1"));

            await Task.Run(s.Shutdown).WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(("check", JobStatus.Cancelled), (config.Tasks[0].Type, config.Tasks[0].Status));
        }
        finally { AwAUI.UI.Reactive.CurrentThreadDispatcher = null; }
    }

    [Fact]
    public void Shutdown_runs_once()
    {
        // Closing the window runs it from OnExit, then again from the native exit hook.
        var (s, runner, config) = Create();
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        s.Shutdown();
        Assert.Equal(JobStatus.Cancelled, config.Tasks[0].Status);

        config.SaveTasks([]);
        s.Shutdown();
        Assert.Empty(config.Tasks);
    }

    [Fact]
    public void Shutdown_without_a_job_writes_nothing()
    {
        // Before Start the store's history is empty; saving it then would wipe tasks.json.
        var config = new MemoryConfigStore(new AppConfig("host-a", null, [R1], [], []),
            [new TaskRecord("t1", "check", "Repository Check", "r1", JobStatus.Success, "2026-12-18 02:00:00", "1s", "-", "", new TaskStats(0, 0, 0, 0, "-", "-"), "")]);
        new AppStore(config, new FakeResticRunner()).Shutdown();
        Assert.Equal(["t1"], config.Tasks.Select(t => t.Id));
    }

    [Fact]
    public async Task Stop_between_steps_skips_the_remaining_restic_calls()
    {
        var (s, runner, _) = Create();
        runner.Hold = true;
        s.EnqueueJob(new JobSpec("backup", "docs", "r1", "p1", async run =>
        {
            await run.Restic(BackupCall, json: true);
            var forget = await run.Restic(ForgetCall, json: false);
            return AppStore.StatusForExit(forget.ExitCode);
        }), scheduled: false);

        s.StopActiveJob();
        await s.WhenIdle();

        Assert.Single(JobCalls(runner));
        Assert.Equal(JobStatus.Cancelled, s.Tasks.Value[0].Status);
    }

    [Fact]
    public async Task Secrets_never_reach_command_or_logs()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Stdout: "no errors were found\n", Stderr: "using temporary cache");

        s.RunJob("check", "Repository Check", "r1");
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal("restic -r /tmp/r1 check", t.Command);
        Assert.Equal("no errors were found\nusing temporary cache", t.Logs);
        Assert.Equal(Password, runner.Calls[0].Repo.Password); // handed to the runner, which passes it as RESTIC_PASSWORD
        Assert.DoesNotContain(Password, t.Command);
        Assert.DoesNotContain(Password, t.Logs);
    }

    [Fact]
    public async Task Tasks_are_persisted_on_completion()
    {
        var (s, runner, config) = Create();
        runner.Hold = true;

        s.RunJob("check", "Repository Check", "r1");
        Assert.Equal(JobStatus.Running, config.Tasks[0].Status); // a crash mid-job leaves a record that Start marks failed

        runner.Release();
        await s.WhenIdle();
        Assert.Equal(JobStatus.Success, config.Tasks[0].Status);
        Assert.Equal(s.Tasks.Value, config.Tasks);
    }

    [Fact]
    public async Task Status_flood_does_not_bloat_logs()
    {
        var (s, runner, _) = Create();
        runner.Respond = _ => new FakeReply(Lines: [.. Enumerable.Repeat(StatusLine, 10000), SummaryLine]);
        int posts = 0;
        s.UiPost = update => { posts++; update(); };

        s.EnqueueJob(Backup(), scheduled: false);
        await s.WhenIdle();

        Assert.True(s.Tasks.Value[0].Logs.Length < 2000);
        Assert.InRange(posts, 1, 99); // banner updates are throttled, not one per status line
    }

    [Fact]
    public void Missing_restic_blocks_jobs_with_prompt()
    {
        var (s, runner, _) = Create();
        runner.IsAvailable = false;

        Assert.False(s.RunJob("check", "Repository Check", "r1"));
        Assert.False(s.EnqueueJob(Backup(), scheduled: true));
        Assert.Contains(AppStore.ResticMissingMessage, ToastTitles(s));
        Assert.Empty(s.Tasks.Value);
        Assert.Empty(JobCalls(runner));
    }

    [Fact]
    public async Task Body_exception_fails_the_job_and_the_queue_moves_on()
    {
        var (s, runner, _) = Create();
        runner.Hold = true;
        s.RunJob("check", "Repository Check", "r1");
        s.EnqueueJob(new JobSpec("backup", "docs", "r1", "p1", _ => throw new InvalidOperationException("exclude file not writable")), scheduled: true);
        s.EnqueueJob(Backup("photos"), scheduled: true);

        runner.Release(); // the check
        runner.Release(); // the photos backup
        await s.WhenIdle();

        Assert.Equal([("photos", JobStatus.Success), ("docs", JobStatus.Failed), ("Repository Check", JobStatus.Success)],
            s.Tasks.Value.Select(t => (t.Plan, t.Status)));
        Assert.Equal("exclude file not writable", s.Tasks.Value[1].Logs);
    }

    [Fact]
    public async Task Body_api_records_commands_logs_and_stats()
    {
        var (s, runner, _) = Create();
        runner.Respond = c => c.Args.Contains("backup") ? new FakeReply(Lines: [SummaryLine]) : new FakeReply(Stdout: "removed 1 snapshot\n");
        var banner = new List<ActiveJob>();
        s.UiPost = update => { update(); if (s.ActiveJob.Peek() is { } j) banner.Add(j); };
        ResticSummary? summary = null;

        s.EnqueueJob(new JobSpec("backup", "docs", "r1", "p1", async run =>
        {
            await run.Restic(BackupCall, json: true);
            summary = run.LastSummary;
            run.Log("applying retention policy");
            var forget = await run.Restic(ForgetCall, json: false);
            run.SetStats(new TaskStats(1, 2, 3, 4, "5 B", "6 B"), "5 B");
            return AppStore.StatusForExit(forget.ExitCode);
        }), scheduled: false);
        await s.WhenIdle();

        var t = s.Tasks.Value[0];
        Assert.Equal(BackupCall.Display + "\n" + ForgetCall.Display, t.Command);
        Assert.EndsWith("snapshot 7cd18ce9 saved\napplying retention policy\nremoved 1 snapshot", t.Logs);
        Assert.Equal((new TaskStats(1, 2, 3, 4, "5 B", "6 B"), "5 B"), (t.Stats, t.DataAdded));
        Assert.StartsWith("7cd18ce9", summary?.SnapshotId);
        Assert.True(banner[^1].Indeterminate); // plain-text restic commands have no progress to show
    }

    [Fact]
    public async Task Logs_keep_the_last_2000_lines()
    {
        var (s, _, _) = Create();
        s.EnqueueJob(new JobSpec("check", "Repository Check", "r1", null, run =>
        {
            for (int i = 1; i <= 2500; i++) run.Log($"line {i}");
            return Task.FromResult(JobStatus.Success);
        }), scheduled: false);
        await s.WhenIdle();

        var lines = s.Tasks.Value[0].Logs.Split('\n');
        Assert.Equal(FileConfigStore.MaxLogLines, lines.Length);
        Assert.Equal(("line 501", "line 2500"), (lines[0], lines[^1]));
    }

    /// <summary>A config store whose task-history writes fail, like a full disk.</summary>
    sealed class FailingTasksStore(MemoryConfigStore inner) : IConfigStore
    {
        public (AppConfig Config, string? Warning) LoadConfig() => inner.LoadConfig();
        public void SaveConfig(AppConfig config) => inner.SaveConfig(config);
        public IReadOnlyList<TaskRecord> LoadTasks() => inner.LoadTasks();
        public void SaveTasks(IReadOnlyList<TaskRecord> newestFirst) => throw new IOException("No space left on device");
        public string ExcludeFilePath(string planName) => inner.ExcludeFilePath(planName);
        public string WriteExcludeFile(string planName, IReadOnlyList<string> rules) => inner.WriteExcludeFile(planName, rules);
    }

    [Fact]
    public async Task Failed_history_write_does_not_wedge_the_queue()
    {
        var s = new AppStore(new FailingTasksStore(new MemoryConfigStore(new AppConfig("host-a", null, [R1], [], []))), new FakeResticRunner());
        s.Start();

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        await s.WhenIdle();

        Assert.Equal(JobStatus.Success, s.Tasks.Value[0].Status);
        Assert.Contains("任务历史保存失败：No space left on device", ToastTitles(s));
        Assert.True(s.RunJob("check", "Repository Check", "r1")); // not stuck busy
    }

    [Theory]
    [InlineData(0, JobStatus.Success)]
    [InlineData(3, JobStatus.Warning)]
    [InlineData(130, JobStatus.Cancelled)]
    [InlineData(1, JobStatus.Failed)]
    [InlineData(12, JobStatus.Failed)]
    public void Exit_codes_map_to_statuses(int exitCode, JobStatus status) =>
        Assert.Equal(status, AppStore.StatusForExit(exitCode));
}
