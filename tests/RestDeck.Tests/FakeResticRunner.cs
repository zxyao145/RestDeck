using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>Scripted restic reply; <see cref="Lines"/> and <see cref="ErrLines"/> are fed to the stdout and stderr callbacks when given.</summary>
public sealed record FakeReply(int ExitCode = 0, string Stdout = "", string Stderr = "", IReadOnlyList<string>? Lines = null, IReadOnlyList<string>? ErrLines = null);

/// <summary>Records every restic call and answers from <see cref="Respond"/>; never starts a process.</summary>
public sealed class FakeResticRunner : IResticRunner
{
    readonly SemaphoreSlim _gate = new(0);

    public bool IsAvailable { get; set; } = true;
    public Task<string?> GetVersionAsync() => Task.FromResult<string?>(null);
    public List<(ResticCall Call, RepoConfig Repo)> Calls { get; } = [];

    /// <summary>Held calls that ended because their token was cancelled (a stop or a timeout).</summary>
    public List<ResticCall> CancelledCalls { get; } = [];
    public Func<ResticCall, FakeReply> Respond { get; set; } = _ => new FakeReply();

    /// <summary>
    /// When true, each job call (one without <c>--no-lock</c>) waits for one <see cref="Release"/> (or cancellation, which ends it with exit 130).
    /// A released or cancelled call resumes on a thread-pool thread, so with <c>UiPost</c> null the store's state
    /// changes happen there: <c>await store.WhenIdle()</c> before asserting.
    /// </summary>
    public bool Hold { get; set; }

    /// <summary>Like <see cref="Hold"/>, but for the read-only <c>--no-lock</c> calls of repo refreshes, which <see cref="Hold"/> leaves alone.</summary>
    public bool HoldRefresh { get; set; }

    readonly Dictionary<string, SemaphoreSlim> _uriGates = [];

    /// <summary>
    /// Parks every read-only (<c>--no-lock</c>) call on the repo with this URI until the returned gate is released.
    /// Calls already parked keep waiting on that gate after <see cref="UnholdUri"/>; later calls pass.
    /// </summary>
    public SemaphoreSlim HoldUri(string uri)
    {
        var gate = new SemaphoreSlim(0);
        lock (_uriGates) _uriGates[uri] = gate;
        return gate;
    }

    public void UnholdUri(string uri)
    {
        lock (_uriGates) _uriGates.Remove(uri);
    }

    /// <summary>Lets one held call proceed; a release with no call waiting is kept for the next one.</summary>
    public void Release() => _gate.Release();

    public async Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null,
        CancellationToken cancel = default)
    {
        lock (Calls) Calls.Add((call, repo));
        SemaphoreSlim? uriGate = null;
        if (call.Args.Contains("--no-lock")) lock (_uriGates) _uriGates.TryGetValue(repo.Uri, out uriGate);
        if (uriGate is not null) await uriGate.WaitAsync(cancel);
        if (call.Args.Contains("--no-lock") ? HoldRefresh : Hold)
        {
            try { await _gate.WaitAsync(cancel); }
            catch (OperationCanceledException)
            {
                lock (CancelledCalls) CancelledCalls.Add(call);
                return new ResticResult(ResticExit.Interrupted, "", "");
            }
        }

        var reply = Respond(call);
        if (onStdoutLine is not null && reply.Lines is not null)
            foreach (var line in reply.Lines) onStdoutLine(line);
        if (onStderrLine is not null && reply.ErrLines is not null)
            foreach (var line in reply.ErrLines) onStderrLine(line);
        return new ResticResult(reply.ExitCode, reply.Stdout, reply.Stderr);
    }
}
