using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AwAUI.Threading;
using AwAUI.UI;
using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>
/// Quitting from the menu, the Dock or logout goes through AppKit's <c>terminate:</c>, which calls native <c>exit()</c>
/// from the run loop: <c>OnExit</c> never runs. A child process does what the app does up to that point (store over a
/// real config dir and real restic, the same terminate hook), starts a plan's backup and sends <c>terminate:</c> on its
/// main thread while restic is mid-backup.
/// </summary>
public sealed class QuitHookTests : IDisposable
{
    static readonly string Cache = Path.Combine(Path.GetTempPath(), "restdeck-quit-cache-" + Guid.NewGuid().ToString("N"));

    static QuitHookTests()
    {
        Environment.SetEnvironmentVariable("RESTIC_CACHE_DIR", Cache); // the child inherits it; see EndToEndTests
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Cache, true); } catch { }
        };
    }

    readonly string _tmp = Path.Combine(Path.GetTempPath(), "restdeck-quit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch { }
    }

    [RequiresResticFact]
    public Task Quitting_during_a_backup_stops_restic_with_sigint_and_leaves_no_lock() => QuitDuringBackup(QuitProbe.Quit);

    /// <summary>Closing the window (or Quit in the tray) runs Shutdown from OnExit, then Main returns: no terminate:, no hook.</summary>
    [RequiresResticFact]
    public Task Closing_the_window_during_a_backup_runs_shutdown_once_and_exits_cleanly() => QuitDuringBackup(QuitProbe.Close);

    async Task QuitDuringBackup(string mode)
    {
        if (!OperatingSystem.IsMacOS()) return; // the hook is installed on macOS, where terminate: calls exit()
        var runner = new ProcessResticRunner(() => null);
        var repo = new RepoConfig("local", "Local", Path.Combine(_tmp, "repo"), "pw");
        var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);
        Assert.Equal(0, (await runner.RunAsync(ResticCli.Call(repoArgs, "init"), repo)).ExitCode);

        string src = Path.Combine(_tmp, "src");
        Directory.CreateDirectory(src);
        var buf = new byte[1 << 20];
        using (var fs = File.Create(Path.Combine(src, "big.bin")))
            for (int i = 0; i < 200; i++) { RandomNumberGenerator.Fill(buf); fs.Write(buf); }
        new FileConfigStore(Path.Combine(_tmp, "cfg")).SaveConfig(new AppConfig("quit-host", null, [repo],
            [new PlanConfig(QuitProbe.PlanId, "quit", ["local"], [src], [], "0 0 1 1 *", new Retention(0, 0, 0, 0), [])], []));

        var (exitCode, output) = await RunProbe(_tmp, mode);

        Assert.True(File.Exists(Path.Combine(_tmp, QuitProbe.QuitMarker)), "the probe never saw the backup running:\n" + output);
        Assert.True(exitCode == 0, $"probe exit {exitCode}:\n{output}");
        string exits = File.Exists(Path.Combine(_tmp, QuitProbe.ExitLog)) ? File.ReadAllText(Path.Combine(_tmp, QuitProbe.ExitLog)) : "";
        // restic got SIGINT and exited before the process ended; once, so the second Shutdown did nothing
        Assert.Equal([$"backup exit {ResticExit.Interrupted}"], exits.Split('\n').Where(l => l.StartsWith("backup ", StringComparison.Ordinal)));

        var locks = await runner.RunAsync(ResticCli.Call(repoArgs, "list", "locks", "--no-lock"), repo);
        Assert.Equal((0, ""), (locks.ExitCode, locks.Stdout.Trim()));

        var task = Assert.Single(new FileConfigStore(Path.Combine(_tmp, "cfg")).LoadTasks(), t => t.Type == "backup");
        Assert.Equal(JobStatus.Cancelled, task.Status);
    }

    static async Task<(int ExitCode, string Output)> RunProbe(string dir, string mode)
    {
        string host = Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet"
            ? p
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var psi = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "exec", typeof(QuitProbe).Assembly.Location, QuitProbe.Verb, dir, mode }) psi.ArgumentList.Add(a);
        using var child = Process.Start(psi)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (TimeoutException)
        {
            child.Kill(entireProcessTree: true);
            throw;
        }
        return (child.ExitCode, await stdout + await stderr);
    }
}

/// <summary>
/// The child side of <see cref="QuitHookTests"/>, entered through this assembly's <c>Main</c>. Its main thread plays the
/// UI thread: it runs what the store posts, and its dispatcher grants UI access by managed thread id, as AwAUI's
/// <c>MacDispatcher</c> does.
/// </summary>
static class QuitProbe
{
    public const string Verb = "quit-probe", PlanId = "plan-quit", QuitMarker = "quit.txt", ExitLog = "exits.txt";

    /// <summary><see cref="Quit"/>: terminate: from the main thread, as Cmd+Q sends. <see cref="Close"/>: OnExit's Shutdown, then return from Main.</summary>
    public const string Quit = "quit", Close = "close";

    const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjC)]
    static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    static extern IntPtr Send(IntPtr receiver, IntPtr sel);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    static extern void Send(IntPtr receiver, IntPtr sel, IntPtr arg);

    /// <summary>[NSApp terminate:nil]: posts NSApplicationWillTerminateNotification, then calls exit(0). Never returns.</summary>
    static void Terminate()
    {
        NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit"); // else NSApplication is nil and terminate: a no-op
        Send(Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication")), sel_registerName("terminate:"), IntPtr.Zero);
    }

    public static int Run(string dir, string mode)
    {
        var dispatcher = new MainThreadDispatcher();
        Reactive.CurrentThreadDispatcher = dispatcher;
        var runner = new ExitLoggingRunner(new ProcessResticRunner(() => null), Path.Combine(dir, ExitLog));
        var store = new AppStore(new FileConfigStore(Path.Combine(dir, "cfg")), runner) { UiPost = dispatcher.Post };
        TerminateHook.Register(store.Shutdown); // as RestDeckApp does, before the store starts any restic
        store.Start();
        if (!store.RunPlan(PlanId)) return 2;

        string locks = Path.Combine(dir, "repo", "locks");
        for (var until = DateTime.UtcNow.AddSeconds(60); DateTime.UtcNow < until;)
        {
            dispatcher.RunPending(TimeSpan.FromMilliseconds(20));
            // A status line reached the banner and restic holds its lock: the backup is under way.
            if (store.ActiveJob.Peek() is { Stats.Length: > 0 } && Directory.EnumerateFileSystemEntries(locks).Any())
            {
                File.WriteAllText(Path.Combine(dir, QuitMarker), mode + " during the backup\n");
                if (mode == Quit)
                {
                    Terminate(); // what Cmd+Q, Dock Quit and logout send; never returns
                    return 4;
                }
                store.Shutdown(); // what OnExit does once the window closed and the run loop stopped
                return 0;
            }
        }
        return 3;
    }

    sealed class MainThreadDispatcher : IDispatcher
    {
        readonly int _mainThreadId = Environment.CurrentManagedThreadId;
        readonly BlockingCollection<Action> _queue = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == _mainThreadId;
        public void Post(Action action) => _queue.Add(action);

        public void RunPending(TimeSpan wait)
        {
            while (_queue.TryTake(out var action, wait))
            {
                action();
                wait = TimeSpan.Zero;
            }
        }
    }

    /// <summary>Appends "&lt;command&gt; exit &lt;code&gt;" once each restic call has exited, before the call's task completes.</summary>
    sealed class ExitLoggingRunner(IResticRunner inner, string log) : IResticRunner
    {
        public bool IsAvailable => inner.IsAvailable;
        public Task<string?> GetVersionAsync() => inner.GetVersionAsync();

        public async Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null,
            CancellationToken cancel = default)
        {
            var r = await inner.RunAsync(call, repo, onStdoutLine, onStderrLine, cancel).ConfigureAwait(false);
            lock (this) File.AppendAllText(log, $"{call.Args[2]} exit {r.ExitCode}\n{r.Stderr}\n");
            return r;
        }
    }
}

/// <summary>The test assembly's entry point: test runners load it as a library; <see cref="QuitHookTests"/> runs it as the probe.</summary>
static class TestAssemblyProgram
{
    public static int Main(string[] args) => args is [QuitProbe.Verb, var dir, var mode] ? QuitProbe.Run(dir, mode) : 0;
}
