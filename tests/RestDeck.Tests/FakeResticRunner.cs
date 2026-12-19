using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>Scripted restic reply; <see cref="Lines"/> are fed to the stdout callback when one is given.</summary>
public sealed record FakeReply(int ExitCode = 0, string Stdout = "", string Stderr = "", IReadOnlyList<string>? Lines = null);

/// <summary>Records every restic call and answers from <see cref="Respond"/>; never starts a process.</summary>
public sealed class FakeResticRunner : IResticRunner
{
    readonly SemaphoreSlim _gate = new(0);

    public bool IsAvailable { get; set; } = true;
    public List<(ResticCall Call, RepoConfig Repo)> Calls { get; } = [];
    public Func<ResticCall, FakeReply> Respond { get; set; } = _ => new FakeReply();

    /// <summary>
    /// When true, each job call (one without <c>--no-lock</c>) waits for one <see cref="Release"/> (or cancellation, which ends it with exit 130).
    /// A released or cancelled call resumes on a thread-pool thread, so with <c>UiPost</c> null the store's state
    /// changes happen there: <c>await store.WhenIdle()</c> before asserting.
    /// </summary>
    public bool Hold { get; set; }

    /// <summary>Like <see cref="Hold"/>, but for the read-only <c>--no-lock</c> calls of repo refreshes, which <see cref="Hold"/> leaves alone.</summary>
    public bool HoldRefresh { get; set; }

    /// <summary>Lets one held call proceed; a release with no call waiting is kept for the next one.</summary>
    public void Release() => _gate.Release();

    public async Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, CancellationToken cancel = default)
    {
        lock (Calls) Calls.Add((call, repo));
        if (call.Args.Contains("--no-lock") ? HoldRefresh : Hold)
        {
            try { await _gate.WaitAsync(cancel); }
            catch (OperationCanceledException) { return new ResticResult(ResticExit.Interrupted, "", ""); }
        }

        var reply = Respond(call);
        if (onStdoutLine is not null && reply.Lines is not null)
            foreach (var line in reply.Lines) onStdoutLine(line);
        return new ResticResult(reply.ExitCode, reply.Stdout, reply.Stderr);
    }
}
