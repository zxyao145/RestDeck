using System;
using System.Threading;
using System.Threading.Tasks;

namespace RestDeck.Services;

/// <summary>Stand-in runner for previews and UI tests: restic counts as installed and every call succeeds with no output.</summary>
public sealed class DemoResticRunner : IResticRunner
{
    public bool IsAvailable => true;

    public Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, CancellationToken cancel = default) =>
        Task.FromResult(new ResticResult(0, "", ""));
}
