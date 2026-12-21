using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RestDeck.Services;

public sealed record ResticResult(int ExitCode, string Stdout, string Stderr);

public interface IResticRunner
{
    bool IsAvailable { get; }
    Task<string?> GetVersionAsync();

    /// <summary>
    /// Runs restic and returns its exit code and output. A stream with a line callback is handed over line by line as restic
    /// writes it and is left out of the result; the stderr result then holds only RestDeck's own notes.
    /// </summary>
    Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null,
        CancellationToken cancel = default);
}

public static class ResticExit
{
    public const int Ok = 0, Fatal = 1, Incomplete = 3, RepoMissing = 10, LockFailed = 11, WrongPassword = 12, Interrupted = 130;
}

public static class ResticLocator
{
    public static readonly IReadOnlyList<string> DefaultFallbacks = ["/opt/homebrew/bin/restic", "/usr/local/bin/restic"];

    /// <summary>Order: configured path, then PATH, then fallbacks. Returns the first that exists.</summary>
    public static string? Find(string? configured, string? pathEnv, IReadOnlyList<string>? fallbacks = null)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var dir in (pathEnv ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "restic.exe" : "restic");
            if (File.Exists(candidate)) return candidate;
        }
        foreach (var fb in fallbacks ?? DefaultFallbacks)
            if (File.Exists(fb)) return fb;
        return null;
    }
}

public sealed class ProcessResticRunner(Func<string?> configuredPath) : IResticRunner
{
    const int StderrMaxLines = 2000;
    const int SigInt = 2;
    static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(30);
    const string NotFound = "未找到 restic，请先安装：brew install restic";

    [DllImport("libc", SetLastError = true)]
    static extern int kill(int pid, int sig);

    string? Resolve() => ResticLocator.Find(configuredPath(), Environment.GetEnvironmentVariable("PATH"));

    public bool IsAvailable => Resolve() is not null;

    public async Task<string?> GetVersionAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await RunAsync(new ResticCall(["version", "--json"]), repo: null, cancel: timeout.Token).ConfigureAwait(false);
        return result.ExitCode == ResticExit.Ok ? ResticJson.ParseVersion(result.Stdout) : null;
    }

    public async Task<ResticResult> RunAsync(ResticCall call, RepoConfig? repo, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null,
        CancellationToken cancel = default)
    {
        var exe = Resolve();
        if (exe is null) return new ResticResult(127, "", NotFound);

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true, // closed right after start: restic fails fast instead of prompting for a password
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in call.Args) psi.ArgumentList.Add(a);
        foreach (var v in new[] { "RESTIC_REPOSITORY", "RESTIC_REPOSITORY_FILE", "RESTIC_PASSWORD_FILE", "RESTIC_PASSWORD_COMMAND" })
            psi.Environment.Remove(v);
        if (repo?.Type == "S3") // a shell's temporary or profile credentials must never mix with the repo's own keys
            foreach (var v in new[] { "AWS_SESSION_TOKEN", "AWS_SECURITY_TOKEN", "AWS_PROFILE" })
                psi.Environment.Remove(v);
        psi.Environment["RESTIC_PASSWORD"] = repo?.Password;
        if (repo?.AccessKeyId.Length > 0) psi.Environment["AWS_ACCESS_KEY_ID"] = repo.AccessKeyId;
        if (repo?.SecretAccessKey.Length > 0) psi.Environment["AWS_SECRET_ACCESS_KEY"] = repo.SecretAccessKey;

        using var proc = new Process { StartInfo = psi };
        try { proc.Start(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return new ResticResult(127, "", NotFound);
        }
        proc.StandardInput.Close();

        var stdout = onStdoutLine is null ? new StringBuilder() : null;
        var stderr = new Queue<string>();
        bool forceKilled = false;
        Exception? callbackError = null; // the first callback failure, from either stream

        // After a callback fails, the stream is still drained so restic never blocks on a full pipe.
        void Deliver(Action<string> callback, string line)
        {
            if (Volatile.Read(ref callbackError) is not null) return;
            try { callback(line); }
            catch (Exception e) { Interlocked.CompareExchange(ref callbackError, e, null); }
        }

        var outTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) is not null)
            {
                if (onStdoutLine is null) stdout!.AppendLine(line);
                else Deliver(onStdoutLine, line);
            }
        });
        var errTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync()) is not null)
            {
                if (onStderrLine is not null)
                {
                    Deliver(onStderrLine, line);
                    continue;
                }
                lock (stderr)
                {
                    stderr.Enqueue(line);
                    if (stderr.Count > StderrMaxLines) stderr.Dequeue();
                }
            }
        });

        using var exited = new CancellationTokenSource();
        using var reg = cancel.Register(() => _ = StopAsync());

        async Task StopAsync()
        {
            if (OperatingSystem.IsWindows())
            {
                forceKilled = true;
                TryKill(proc);
                return;
            }
            try { if (!proc.HasExited) kill(proc.Id, SigInt); } catch { } // once reaped, the pid may belong to another process
            try
            {
                await Task.Delay(StopGrace, exited.Token);
                forceKilled = true;
                TryKill(proc);
            }
            catch (OperationCanceledException) { }
        }

        try { await proc.WaitForExitAsync(); }
        finally { exited.Cancel(); }
        await Task.WhenAll(outTask, errTask);
        if (callbackError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(callbackError).Throw();

        string err;
        lock (stderr)
        {
            if (forceKilled) stderr.Enqueue(OperatingSystem.IsWindows()
                ? "RestDeck: 已强制结束 restic，仓库可能残留锁，请检查并在需要时执行 Unlock"
                : "RestDeck: restic 未在 30 秒内退出，已强制结束，仓库可能残留锁，请执行 Unlock");
            err = string.Join('\n', stderr);
        }
        return new ResticResult(proc.ExitCode, stdout?.ToString() ?? "", err);
    }

    static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }
}
