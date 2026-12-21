using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RestDeck.Services;

namespace RestDeck.Tests;

public class ResticRunnerTests : IDisposable
{
    static readonly string SharedCache = Path.Combine(Path.GetTempPath(), "restdeck-test-cache-" + Guid.NewGuid().ToString("N"));

    static ResticRunnerTests()
    {
        Environment.SetEnvironmentVariable("RESTIC_CACHE_DIR", SharedCache);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(SharedCache, true); } catch { }
        };
    }

    readonly string _tmp = Path.Combine(Path.GetTempPath(), "restdeck-test-" + Guid.NewGuid().ToString("N"));

    public ResticRunnerTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, true); } catch { }
    }

    static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public void Locator_order()
    {
        string name = OperatingSystem.IsWindows() ? "restic.exe" : "restic";
        string cfg = Path.Combine(_tmp, "cfg", name);
        string p = Path.Combine(_tmp, "p", name);
        string fb = Path.Combine(_tmp, "fb", name);
        Touch(cfg); Touch(p); Touch(fb);
        string pathEnv = "/nonexistent-dir" + Path.PathSeparator + Path.GetDirectoryName(p);
        var fallbacks = new[] { fb };

        Assert.Equal(cfg, ResticLocator.Find(cfg, pathEnv, fallbacks));
        Assert.Equal(p, ResticLocator.Find(null, pathEnv, fallbacks));
        Assert.Equal(fb, ResticLocator.Find(null, "/nonexistent-dir", fallbacks));
        Assert.Equal(p, ResticLocator.Find(Path.Combine(_tmp, "missing", "restic"), pathEnv, fallbacks));
        Assert.Null(ResticLocator.Find(null, "/nonexistent-dir", ["/nonexistent/restic"]));
    }

    RepoConfig Repo(string dir, string pw) => new("r1", "Local", Path.Combine(_tmp, dir), pw);

    static ProcessResticRunner Runner() => new(() => null);

    [Fact]
    public async Task Throwing_line_callback_does_not_hang_and_is_rethrown()
    {
        if (OperatingSystem.IsWindows()) return;
        string fake = Path.Combine(_tmp, "fake", "restic");
        Touch(fake);
        File.WriteAllText(fake, "#!/bin/sh\ni=0\nwhile [ $i -lt 20000 ]; do echo '{\"message_type\":\"status\"}'; i=$((i+1)); done\n");
        var runner = new ProcessResticRunner(() => fake);
        int calls = 0;
        var boom = new InvalidOperationException("boom");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunAsync(new ResticCall(["x"]), Repo("r", "pw"), _ => { calls++; throw boom; })
                  .WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(boom, ex);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Stderr_lines_reach_the_callback_while_restic_runs()
    {
        if (OperatingSystem.IsWindows()) return;
        string fake = Path.Combine(_tmp, "fake", "restic");
        string seen = Path.Combine(_tmp, "seen");
        Touch(fake);
        // The second line comes only after the callback has seen the first; a runner that hands stderr over at exit makes it exit 1.
        File.WriteAllText(fake, $"#!/bin/sh\necho 'warning: one' >&2\ni=0\nwhile [ ! -f '{seen}' ] && [ $i -lt 200 ]; do sleep 0.05; i=$((i+1)); done\n[ -f '{seen}' ] || exit 1\necho 'warning: two' >&2\n");
        var lines = new List<string>();

        var r = await new ProcessResticRunner(() => fake)
            .RunAsync(new ResticCall(["x"]), Repo("r", "pw"), onStderrLine: line => { lines.Add(line); File.WriteAllText(seen, ""); })
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal((0, ""), (r.ExitCode, r.Stderr)); // streamed lines are not repeated in the result
        Assert.Equal(["warning: one", "warning: two"], lines);
    }

    [Fact]
    public async Task Stdin_is_closed_so_restic_can_never_wait_on_a_prompt()
    {
        if (OperatingSystem.IsWindows()) return;
        string fake = Path.Combine(_tmp, "fake", "restic");
        Touch(fake);
        // The test host's own stdin may be /dev/null (EOF too), so the script also checks it was handed a pipe.
        File.WriteAllText(fake, "#!/bin/sh\ntest -p /dev/stdin || { echo 'stdin is not a pipe' >&2; exit 2; }\ncat >/dev/null\necho eof\n");

        var r = await new ProcessResticRunner(() => fake).RunAsync(new ResticCall(["x"]), Repo("r", "pw"))
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((0, "eof", ""), (r.ExitCode, r.Stdout.Trim(), r.Stderr));
    }

    [Fact]
    public async Task S3_repo_drops_inherited_aws_session_credentials()
    {
        if (OperatingSystem.IsWindows()) return;
        string fake = Path.Combine(_tmp, "fake", "restic");
        Touch(fake);
        File.WriteAllText(fake, "#!/bin/sh\nenv\n");
        string[] stale = ["AWS_SESSION_TOKEN", "AWS_PROFILE", "AWS_SECURITY_TOKEN"];
        var saved = stale.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        foreach (var v in stale) Environment.SetEnvironmentVariable(v, "from-the-shell");
        try
        {
            var s3 = new RepoConfig("r2", "S3", "s3:https://s3.example/bucket", "pw", "AKID", "SECRET");
            var r = await new ProcessResticRunner(() => fake).RunAsync(new ResticCall(["x"]), s3).WaitAsync(TimeSpan.FromSeconds(10));

            var env = r.Stdout.Split('\n');
            Assert.DoesNotContain(env, line => stale.Any(v => line.StartsWith(v + "=", StringComparison.Ordinal)));
            Assert.Contains("AWS_ACCESS_KEY_ID=AKID", env);
            Assert.Contains("AWS_SECRET_ACCESS_KEY=SECRET", env);
        }
        finally
        {
            foreach (var (v, value) in saved) Environment.SetEnvironmentVariable(v, value);
        }
    }

    [RequiresResticFact]
    public async Task Roundtrip_with_space_and_cjk_path()
    {
        var runner = Runner();
        var repo = Repo("repo", "pw");
        var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);
        string src = Path.Combine(_tmp, "我的 文件");
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "a.txt"), "hello");

        var init = await runner.RunAsync(ResticCli.Call(repoArgs, "init"), repo);
        Assert.Equal(0, init.ExitCode);

        var lines = new List<string>();
        var bk = await runner.RunAsync(ResticCli.Call(repoArgs, "backup", "--json", src), repo, lines.Add);
        Assert.Equal(0, bk.ExitCode);
        Assert.Equal("", bk.Stdout);
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.NotNull(ResticJson.ParseLine(l)));
        Assert.Contains(lines, l => ResticJson.ParseLine(l) is ResticSummary);

        var snaps = await runner.RunAsync(ResticCli.Call(repoArgs, "snapshots", "--json", "--no-lock"), repo);
        Assert.Equal(0, snaps.ExitCode);
        using var doc = JsonDocument.Parse(snaps.Stdout);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        string id = doc.RootElement[0].GetProperty("id").GetString()!;

        string snapshotDir = await ResticSnapshotFixture.DirectoryPath(runner, repo, id, Path.GetFileName(src));
        var ls = await runner.RunAsync(ResticCli.Call(repoArgs, "ls", "--json", "--no-lock", id, snapshotDir), repo);
        Assert.True(ls.ExitCode == 0, ls.Stderr);
        Assert.Contains("\"name\":\"a.txt\"", ls.Stdout);

        string outDir = Path.Combine(_tmp, "out");
        var rs = await runner.RunAsync(ResticCli.Call(repoArgs, "restore", id, "--target", outDir), repo);
        Assert.Equal(0, rs.ExitCode);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(ResticSnapshotFixture.RestoredDirectory(outDir, snapshotDir), "a.txt")));
    }

    [RequiresResticFact]
    public async Task Wrong_password_exit_code_is_12()
    {
        var runner = Runner();
        var good = Repo("repo", "pw");
        Assert.Equal(0, (await runner.RunAsync(ResticCli.Call(ResticCli.RepoArgs(good, ResticCli.Home), "init"), good)).ExitCode);

        var bad = good with { Password = "wrong" };
        var r = await runner.RunAsync(ResticCli.Call(ResticCli.RepoArgs(bad, ResticCli.Home), "cat", "config", "--no-lock"), bad);
        Assert.Equal(ResticExit.WrongPassword, r.ExitCode);
    }

    [RequiresResticFact]
    public async Task Missing_repo_exit_code_is_10()
    {
        var repo = Repo("does-not-exist", "pw");
        var r = await Runner().RunAsync(ResticCli.Call(ResticCli.RepoArgs(repo, ResticCli.Home), "cat", "config", "--no-lock"), repo);
        Assert.Equal(ResticExit.RepoMissing, r.ExitCode);
    }

    [RequiresResticFact]
    public async Task Cancel_terminates_restic_and_reports_platform_specific_lock_guarantees()
    {
        var runner = Runner();
        var repo = Repo("repo", "pw");
        var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);
        Assert.Equal(0, (await runner.RunAsync(ResticCli.Call(repoArgs, "init"), repo)).ExitCode);

        string src = Path.Combine(_tmp, "data");
        Directory.CreateDirectory(src);
        var buf = new byte[1 << 20];
        using (var fs = File.Create(Path.Combine(src, "data.bin")))
            for (int i = 0; i < 8; i++) { RandomNumberGenerator.Fill(buf); fs.Write(buf); }

        // A fast backup can emit only a terminal summary. Throttle the disposable upload and
        // observe its live repository lock so the test actually interrupts an active backup.
        string lockDir = Path.Combine(repo.Uri, "locks");
        using var cts = new CancellationTokenSource();
        var backup = runner.RunAsync(ResticCli.Call(repoArgs, "--limit-upload", "1024", "backup", "--json", src), repo, cancel: cts.Token);
        bool sawLock = false;
        try
        {
            var started = Stopwatch.StartNew();
            while (!backup.IsCompleted && started.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (Directory.Exists(lockDir) && Directory.EnumerateFiles(lockDir)
                    .Any(file => Path.GetFileName(file) is { Length: 64 } name && name.All(Uri.IsHexDigit)))
                {
                    sawLock = true;
                    break;
                }
                await Task.Delay(20);
            }
        }
        finally { cts.Cancel(); }

        var r = await backup.WaitAsync(TimeSpan.FromSeconds(35));
        Assert.True(sawLock, $"Did not observe an active backup lock before cancellation (exit {r.ExitCode}): {r.Stderr}");
        if (OperatingSystem.IsWindows())
        {
            Assert.NotEqual(0, r.ExitCode);
            Assert.Contains("已强制结束 restic", r.Stderr);
            Assert.Contains("仓库可能残留锁", r.Stderr);
        }
        else
        {
            Assert.Equal(ResticExit.Interrupted, r.ExitCode);
            Assert.DoesNotContain("已强制结束", r.Stderr);
        }

        var locks = await runner.RunAsync(ResticCli.Call(repoArgs, "list", "locks", "--no-lock"), repo);
        Assert.Equal(0, locks.ExitCode);
        // A genuine SIGINT must clean up the operation's lock. A Windows hard kill cannot promise that.
        if (!OperatingSystem.IsWindows()) Assert.Equal("", locks.Stdout.Trim());
    }
}

internal static class ResticSnapshotFixture
{
    // The snapshot root is independent of the native source path (restic may map C:\\... to /C/…).
    public static async Task<string> DirectoryPath(IResticRunner runner, RepoConfig repo, string id, string leaf)
    {
        var args = ResticCli.RepoArgs(repo, ResticCli.Home);
        var result = await runner.RunAsync(ResticCli.Call(args, "ls", "--json", "--no-lock", id), repo);
        Assert.True(result.ExitCode == 0, result.Stderr);

        List<string> matches = [];
        foreach (string line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var json = JsonDocument.Parse(line);
            var node = json.RootElement;
            if (node.TryGetProperty("type", out var type) && type.GetString() == "dir"
                && node.GetProperty("name").GetString() == leaf)
                matches.Add(node.GetProperty("path").GetString()!);
        }
        string path = Assert.Single(matches);
        Assert.StartsWith("/", path);
        return path;
    }

    public static string RestoredDirectory(string target, string snapshotDirectory) =>
        Path.Combine(target, snapshotDirectory.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
}
