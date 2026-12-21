using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>
/// One job for the queue. <see cref="Body"/> runs restic through its <see cref="JobRun"/> and returns the final status;
/// it starts on the enqueuing thread and, after its first await, continues on the thread pool. <see cref="PlanId"/> is set
/// for a run of a plan; <see cref="HistoryPlanId"/> files a job that is not a run (a dry run) under the plan's history only.
/// </summary>
internal sealed record JobSpec(string Type, string PlanName, string RepoId, string? PlanId, Func<JobRun, Task<JobStatus>> Body, string? HistoryPlanId = null);

public sealed partial class AppStore
{
    const string BusyMessage = "已有任务正在执行中，请稍候";
    static readonly TimeSpan ShutdownWait = TimeSpan.FromSeconds(10);

    // _active, _queue, _idle, _lastTaskMs and _shutDown are guarded by _jobLock: in tests (UiPost null) jobs finish on pool threads.
    readonly Lock _jobLock = new();
    readonly Queue<(JobSpec Spec, string TaskId)> _queue = new();
    JobRun? _active;
    TaskCompletionSource? _idle;
    long _lastTaskMs;
    bool _shutDown;

    /// <summary>Scheduled jobs waiting behind the running one.</summary>
    public State<int> QueueLength { get; } = new(0);

    /// <summary>Completes once no job is running or queued.</summary>
    public Task WhenIdle()
    {
        lock (_jobLock) return _idle?.Task ?? Task.CompletedTask;
    }

    /// <summary>Runs <c>restic &lt;type&gt;</c> (split on spaces) on the repo as a manual job; false when busy or restic is missing.</summary>
    public bool RunJob(string type, string planName, string repoId) => RunRestic(type, planName, repoId, type.Split(' '));

    /// <summary>Runs <c>restic &lt;args&gt;</c> on the repo as a manual job recorded as <paramref name="type"/>.</summary>
    internal bool RunRestic(string type, string planName, string repoId, params string[] args)
    {
        var repo = _config.Repos.FirstOrDefault(r => r.Id == repoId);
        return EnqueueJob(new JobSpec(type, planName, repoId, null, async run =>
        {
            var repoArgs = ResticCli.RepoArgs(repo ?? throw new InvalidOperationException(RepoMissing(repoId)), ResticCli.Home);
            var result = await run.Restic(ResticCli.Call(repoArgs, args), json: false);
            return StatusForExit(result.ExitCode);
        }), scheduled: false);
    }

    /// <summary>The job status for a restic exit code; every job body maps its result through this.</summary>
    internal static JobStatus StatusForExit(int exitCode) => exitCode switch
    {
        ResticExit.Ok => JobStatus.Success,
        ResticExit.Incomplete => JobStatus.Warning,
        ResticExit.Interrupted => JobStatus.Cancelled,
        _ => JobStatus.Failed,
    };

    internal static string RepoMissing(string repoId) => $"仓库 {repoId} 不存在";

    /// <summary>
    /// Starts the job now, or queues it behind the running one when <paramref name="scheduled"/>;
    /// a manual job while busy is refused with a toast. Call on the UI thread.
    /// </summary>
    internal bool EnqueueJob(JobSpec spec, bool scheduled)
    {
        if (!_runner.IsAvailable)
        {
            Toast(ResticMissingMessage, ToastTone.Amber);
            return false;
        }

        JobRun run;
        lock (_jobLock)
        {
            if (_active is not null && !scheduled)
            {
                Toast(BusyMessage, ToastTone.Amber);
                return false;
            }
            string taskId = NextTaskId();
            if (_active is not null)
            {
                _queue.Enqueue((spec, taskId));
                QueueLength.Value = _queue.Count;
                return true;
            }
            _active = run = NewRun(spec, taskId);
            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Begin(spec, run);
        return true;
    }

    /// <summary>Drops the queued (not yet started) jobs that match; the running job is not affected.</summary>
    internal void RemoveQueued(Func<JobSpec, bool> match)
    {
        lock (_jobLock)
        {
            var keep = _queue.Where(q => !match(q.Spec)).ToArray();
            _queue.Clear();
            foreach (var q in keep) _queue.Enqueue(q);
            QueueLength.Value = _queue.Count;
        }
    }

    /// <summary>True while a job on the repo runs or waits in the queue.</summary>
    internal bool HasJobFor(string repoId)
    {
        lock (_jobLock) return _active?.RepoId == repoId || _queue.Any(q => q.Spec.RepoId == repoId);
    }

    /// <summary>True while a run of the plan on the repo runs or waits in the queue.</summary>
    internal bool HasJobForPlan(string planId, string repoId)
    {
        lock (_jobLock)
            return (_active?.PlanId == planId && _active.RepoId == repoId) || _queue.Any(q => q.Spec.PlanId == planId && q.Spec.RepoId == repoId);
    }

    /// <summary>Asks restic to stop (SIGINT) and shows "正在停止..." until it exits. Queued jobs still run afterwards.</summary>
    public void StopActiveJob()
    {
        JobRun? run;
        lock (_jobLock) run = _active;
        if (run is null || ActiveJob.Peek() is not { Stopping: false } job || job.TaskId != run.TaskId) return;
        ActiveJob.Value = job with { Stopping = true };
        run.Stop();
    }

    /// <summary>
    /// For app exit, from OnExit or the native exit hook: drops the queue, stops the running job (SIGINT) and waits up to
    /// 10 s for its restic process to exit, then records the job as Cancelled and saves the history. It cannot wait for the
    /// job's own finish, which is posted to the UI thread. Runs once; later calls do nothing. Never throws.
    /// </summary>
    public void Shutdown()
    {
        JobRun? run;
        lock (_jobLock)
        {
            if (_shutDown) return;
            _shutDown = true;
            run = _active;
            _queue.Clear();
            QueueLength.Value = 0;
        }
        if (run is null) return; // nothing to record; before Start the history in memory is empty and must not be saved

        try
        {
            run.Stop();
            run.LastCall?.Wait(ShutdownWait);
        }
        catch (Exception) { } // restic's outcome no longer changes what is recorded
        // From the exit hook, State writes are only posted (see NativeExitHook): save the list built here, not Tasks.
        var tasks = Tasks.Peek().Select(t => t.Id == run.TaskId
            ? t with { Status = JobStatus.Cancelled, Duration = Fmt.Duration(_now() - run.StartedAt) }
            : t).ToArray();
        Tasks.Value = tasks;
        SaveTaskHistory(tasks);
    }

    /// <summary>Task ids are <c>task-&lt;unix ms&gt;</c>, bumped when two jobs are enqueued in the same millisecond.</summary>
    string NextTaskId()
    {
        _lastTaskMs = Math.Max(_now().ToUnixTimeMilliseconds(), _lastTaskMs + 1);
        return "task-" + _lastTaskMs;
    }

    JobRun NewRun(JobSpec spec, string taskId) =>
        new(this, _runner, taskId, spec.RepoId, spec.PlanId, _config.Repos.FirstOrDefault(r => r.Id == spec.RepoId), _now());

    /// <summary>Shows the job as running (on the UI thread), then starts its body.</summary>
    void Begin(JobSpec spec, JobRun run)
    {
        var task = new TaskRecord(run.TaskId, spec.Type, spec.PlanName, spec.RepoId, JobStatus.Running, Fmt.LocalTime(run.StartedAt),
            "-", "-", string.Empty, new TaskStats(0, 0, 0, 0, "-", "-"), string.Empty, spec.PlanId ?? spec.HistoryPlanId);
        Reactive.Batch(() =>
        {
            Tasks.Value = [task, .. Tasks.Peek().Take(FileConfigStore.MaxTasks - 1)];
            SelectedTaskId.Value = run.TaskId;
            ActiveJob.Value = new ActiveJob(run.TaskId, spec.Type, spec.PlanName, spec.RepoId, 0, string.Empty, string.Empty, Indeterminate: true);
        });
        SaveTaskHistory(); // a crash mid-job leaves a Running record; Start marks it failed
        _ = Execute(spec, run);
    }

    /// <summary>A failed write must not throw out of Begin/Finish, or the engine would stay busy forever.</summary>
    void SaveTaskHistory(IReadOnlyList<TaskRecord>? tasks = null)
    {
        try { _configStore.SaveTasks(tasks ?? Tasks.Peek()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Toast($"任务历史保存失败：{e.Message}", ToastTone.Amber);
        }
    }

    async Task Execute(JobSpec spec, JobRun run)
    {
        JobStatus status;
        try
        {
            status = await StartBody(spec, run).ConfigureAwait(false);
            if (status == JobStatus.Success && run.LineFailed) status = JobStatus.Warning; // restic succeeded; some of its output was lost
        }
        catch (OperationCanceledException) when (run.Cancel.IsCancellationRequested)
        {
            status = JobStatus.Cancelled;
        }
        catch (Exception e)
        {
            run.Log(e.Message);
            status = JobStatus.Failed;
        }
        Ui(() => Finish(spec, run, status));
    }

    /// <summary>
    /// Runs the body up to its first await with no SynchronizationContext, so it resumes on the thread pool
    /// whoever enqueued it (the UI thread has none; test threads do).
    /// </summary>
    static Task<JobStatus> StartBody(JobSpec spec, JobRun run)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { return spec.Body(run); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    /// <summary>Records the outcome, then starts the next queued job or goes idle. Runs on the UI thread.</summary>
    void Finish(JobSpec spec, JobRun run, JobStatus status)
    {
        UpdateTask(run.TaskId, t => t with { Status = status, Duration = Fmt.Duration(_now() - run.StartedAt) });
        if (spec.PlanId is not null) RebuildPlans(); // the plan card shows its latest run
        SaveTaskHistory();
        _ = RefreshRepoAsync(spec.RepoId); // the job may have changed the repo; check results show in its card
        string head = $"{spec.Type} 任务 ({spec.PlanName})";
        switch (status)
        {
            case JobStatus.Success: Toast($"{head} 已完成", ToastTone.Emerald); break;
            case JobStatus.Warning: Toast($"{head} 已完成，但有警告", ToastTone.Amber); break; // e.g. a failed forget: never a green success
            case JobStatus.Cancelled: Toast($"{head} 已停止"); break;
            default: Toast($"{head} 失败", ToastTone.Amber); break;
        }

        (JobSpec Spec, JobRun Run)? next = null;
        TaskCompletionSource? idle = null;
        lock (_jobLock)
        {
            if (_queue.TryDequeue(out var queued))
            {
                _active = NewRun(queued.Spec, queued.TaskId);
                next = (queued.Spec, _active);
                QueueLength.Value = _queue.Count;
            }
            else
            {
                _active = null;
                ActiveJob.Value = null;
                (idle, _idle) = (_idle, null);
            }
        }
        if (next is { } n) Begin(n.Spec, n.Run);
        idle?.TrySetResult(); // last, so WhenIdle callers see the final state
    }

    internal void UpdateTask(string id, Func<TaskRecord, TaskRecord> change) =>
        Tasks.Value = Tasks.Peek().Select(t => t.Id == id ? change(t) : t).ToArray();

    /// <summary>Changes the banner only while it still shows <paramref name="taskId"/>, so a late update never touches another job.</summary>
    internal void UpdateActiveJob(string taskId, Func<ActiveJob, ActiveJob> change)
    {
        if (ActiveJob.Peek() is { } j && j.TaskId == taskId) ActiveJob.Value = change(j);
    }
}

/// <summary>
/// A running job as its <see cref="JobSpec.Body"/> sees it. Members may be called from any thread;
/// they change store state only through <see cref="AppStore.Ui"/>.
/// </summary>
internal sealed class JobRun
{
    static readonly long ProgressInterval = Stopwatch.Frequency / 4; // banner updates at most every 250ms

    /// <summary>restic seconds between the progress lines a --json call logs; the kept log lines then span over 16 hours.</summary>
    const double ProgressLogInterval = 30;

    readonly AppStore _store;
    readonly IResticRunner _runner;
    readonly string _repoId;
    readonly RepoConfig? _repo;
    readonly CancellationTokenSource _cts = new();

    // Written by the runner's stdout callback, which runs on one thread at a time and has returned before Restic reads them.
    ResticStatus? _pendingStatus;
    long _lastProgress;
    double _nextProgressLog; // in the current call's seconds_elapsed
    volatile Task? _lastCall;
    int _lineFailed; // 1 once a line failed; the stdout and stderr callbacks run on different threads

    internal JobRun(AppStore store, IResticRunner runner, string taskId, string repoId, string? planId, RepoConfig? repo, DateTimeOffset startedAt)
    {
        _store = store;
        _runner = runner;
        TaskId = taskId;
        _repoId = repoId;
        PlanId = planId;
        _repo = repo;
        StartedAt = startedAt;
    }

    internal string TaskId { get; }
    internal string RepoId => _repoId;
    internal string? PlanId { get; }
    internal DateTimeOffset StartedAt { get; }

    /// <summary>Cancelled when the user stops the job; restic calls made through <see cref="Restic"/> get SIGINT.</summary>
    public CancellationToken Cancel => _cts.Token;

    /// <summary>The backup summary of the last <c>json: true</c> call that reported one.</summary>
    public ResticSummary? LastSummary { get; private set; }

    /// <summary>The restore summary of the last <c>json: true</c> call that reported one.</summary>
    public ResticRestoreSummary? LastRestoreSummary { get; private set; }

    internal void Stop() => _cts.Cancel();

    /// <summary>The runner task of the latest restic call (null before the first); it completes once that restic process has exited.</summary>
    internal Task? LastCall => _lastCall;

    /// <summary>True once RestDeck failed to handle a line of restic's output; the job then ends as a warning at best.</summary>
    internal bool LineFailed => Volatile.Read(ref _lineFailed) != 0;

    /// <summary>
    /// Runs restic on the job's repo and appends <paramref name="call"/>'s display to the task's command. The task log
    /// gets restic's output line by line as it is written, so a long job shows it while it runs. With
    /// <paramref name="json"/>, stdout is restic's messages: status lines drive the banner and log a progress line every
    /// 30 s of restic time, summary/error lines go to the log and stats. Otherwise stdout is logged as is and the banner
    /// shows indeterminate progress. Stderr is always logged. A line RestDeck fails to handle is skipped, never failing the
    /// call (see <see cref="LineFailed"/>). After a stop, returns exit 130 without starting restic.
    /// </summary>
    public async Task<ResticResult> Restic(ResticCall call, bool json)
    {
        if (_repo is null) throw new InvalidOperationException(AppStore.RepoMissing(_repoId));
        if (Cancel.IsCancellationRequested) return new ResticResult(ResticExit.Interrupted, string.Empty, string.Empty);

        _store.Ui(() =>
        {
            _store.UpdateTask(TaskId, t => t with { Command = t.Command.Length == 0 ? call.Display : t.Command + "\n" + call.Display });
            _store.UpdateActiveJob(TaskId, j => j with { Progress = 0, CurrentFile = string.Empty, Stats = string.Empty, Indeterminate = !json });
        });

        _nextProgressLog = ProgressLogInterval;
        var running = _runner.RunAsync(call, _repo, Tolerant(json ? OnJsonLine : Log), Tolerant(line => Log(json ? Readable(line) : line)), Cancel);
        _lastCall = running;
        var result = await running.ConfigureAwait(false);
        if (json) PublishProgress(); // the throttle may still hold the latest status

        // What a runner returned instead of streaming it, and RestDeck's own notes (a forced kill).
        if (result.Stdout.Length > 0) Log(result.Stdout);
        if (result.Stderr.Length > 0) Log(json ? Readable(result.Stderr) : result.Stderr);
        return result;
    }

    /// <summary>Appends to the task's log, which keeps only its last <see cref="FileConfigStore.MaxLogLines"/> lines.</summary>
    public void Log(string line)
    {
        string text = line.TrimEnd('\r', '\n');
        _store.Ui(() => _store.UpdateTask(TaskId, t => t with
        {
            Logs = LastLines(t.Logs.Length == 0 ? text : t.Logs + "\n" + text, FileConfigStore.MaxLogLines),
        }));
    }

    /// <summary>
    /// A line handler that cannot fail the restic call: RestDeck's own bug on one line (a display or parsing one) must not turn
    /// a backup restic saved into a failed job. The line is skipped and the first such failure of the job is logged.
    /// </summary>
    Action<string> Tolerant(Action<string> handle) => line =>
    {
        try { handle(line); }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref _lineFailed, 1) == 0)
                Log($"RestDeck 未能处理 restic 的一行输出（{e.GetType().Name}: {e.Message}），已跳过，之后同类错误不再记录；restic 本身不受影响");
        }
    };

    public void SetStats(TaskStats stats, string dataAdded) =>
        _store.Ui(() => _store.UpdateTask(TaskId, t => t with { Stats = stats, DataAdded = dataAdded }));

    void OnJsonLine(string line)
    {
        switch (ResticJson.ParseLine(line))
        {
            case ResticStatus status:
                _pendingStatus = status;
                if (Stopwatch.GetTimestamp() - _lastProgress >= ProgressInterval) PublishProgress();
                if (status.SecondsElapsed >= _nextProgressLog)
                {
                    _nextProgressLog = (Math.Floor(status.SecondsElapsed / ProgressLogInterval) + 1) * ProgressLogInterval;
                    Log($"[{Fmt.Eta(status.SecondsElapsed)}] {Fmt.Bytes(status.BytesDone)} / {Fmt.Bytes(status.TotalBytes)} · {ProgressText(status)}");
                }
                break;
            case ResticSummary s:
                LastSummary = s;
                Log($"Files: {s.FilesNew} new, {s.FilesChanged} changed, {s.FilesUnmodified} unmodified\n"
                    + $"{(s.DryRun ? "Would add" : "Added")} to the repository: {Fmt.Bytes(s.DataAdded)}"
                    + (!s.DryRun && s.SnapshotId is { } id ? $"\nsnapshot {id[..Math.Min(8, id.Length)]} saved" : string.Empty));
                SetStats(new TaskStats(s.FilesNew, s.FilesChanged, s.FilesUnmodified, s.DirsNew + s.DirsChanged + s.DirsUnmodified,
                    Fmt.Bytes(s.DataAdded), Fmt.Bytes(s.TotalBytesProcessed), s.TotalBytesProcessed, s.DataAddedPacked), Fmt.Bytes(s.DataAdded));
                break;
            case ResticRestoreSummary r:
                LastRestoreSummary = r;
                _pendingStatus = null; // older than the summary: the post-run flush must not overwrite its size
                SetSize(r.BytesRestored, r.TotalBytes);
                break;
            case var other when Describe(other) is { } text:
                Log(text);
                break;
        }
    }

    void PublishProgress()
    {
        if (_pendingStatus is not { } s) return;
        _pendingStatus = null;
        _lastProgress = Stopwatch.GetTimestamp();

        int pct = Percent(s);
        string stats = ProgressText(s);
        string file = s.CurrentFile ?? string.Empty;
        _store.Ui(() => _store.UpdateActiveJob(TaskId, j => j with { Progress = pct, CurrentFile = file, Stats = stats }));
        SetSize(s.BytesDone, s.TotalBytes);
    }

    static int Percent(ResticStatus s) => Math.Min((int)(s.PercentDone * 100), 100);

    /// <summary>
    /// "99% · 6.5 MiB/s · ETA 00:02", for the banner and the log's progress lines. A file that grew after restic's scan
    /// pushes bytes_done past total_bytes: percent_done then overshoots 1, and the ETA comes from total - done wrapped
    /// around as uint64. The percent is capped and the ETA dropped.
    /// </summary>
    static string ProgressText(ResticStatus s)
    {
        bool pastTotal = s.BytesDone > s.TotalBytes;
        double mibPerSec = s.SecondsElapsed > 0 ? s.BytesDone / s.SecondsElapsed / (1024 * 1024) : 0;
        return $"{Percent(s)}% · {mibPerSec.ToString("0.0", CultureInfo.InvariantCulture)} MiB/s"
            + (s.SecondsRemaining is { } left && !pastTotal ? $" · ETA {Fmt.Eta(left)}" : string.Empty);
    }

    void SetSize(long done, long total) =>
        _store.Ui(() => _store.UpdateTask(TaskId, t => t with { Stats = t.Stats with { BytesDone = done, TotalBytes = total } }));

    /// <summary>restic 0.20 writes --json error and exit_error messages to stderr; log them as text.</summary>
    static string Readable(string stderr) =>
        string.Join('\n', stderr.Split('\n').Select(l => l.StartsWith('{') && Describe(ResticJson.ParseLine(l)) is { } text ? text : l));

    static string? Describe(ResticMessage? message) => message switch
    {
        ResticError e => "error: " + e.Message,
        ResticExitError x => x.Message,
        _ => null,
    };

    static string LastLines(string text, int max)
    {
        int cut = text.Length;
        for (int n = 0; n < max; n++)
        {
            if (cut == 0) return text;
            cut = text.LastIndexOf('\n', cut - 1);
            if (cut < 0) return text;
        }
        return text[(cut + 1)..];
    }
}
