using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>A restic invocation as an argument list; <see cref="Display"/> is the shell-style rendering of those same arguments.</summary>
public sealed record ResticCall(IReadOnlyList<string> Args)
{
    const string SpecialChars = "*?[]!$'\"#&;|<>(){}~\\` ";

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(SpecialChars.ToCharArray()) < 0) return arg;
        var sb = new System.Text.StringBuilder("\"");
        foreach (char c in arg)
        {
            if (c is '"' or '\\' or '$' or '`') sb.Append('\\');
            sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    public string Display => "restic " + string.Join(' ', Args.Select(Quote));
}

/// <summary>Builds restic argument lists and the "equivalent restic CLI" previews shown in the plan and restore dialogs.</summary>
public static class ResticCli
{
    public static IReadOnlyList<string> SplitLines(string? text) =>
        (text ?? string.Empty).Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

    public static IReadOnlyList<string> SplitCommas(string? text) =>
        (text ?? string.Empty).Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

    /// <summary>Exclude-file lines minus <c>#</c> comments (restic skips those in --exclude-file too).</summary>
    public static IReadOnlyList<string> ExcludeRules(IEnumerable<string> lines) =>
        lines.Where(l => !l.StartsWith('#')).ToArray();

    /// <summary>
    /// Final rules for a plan: global rules first so a plan's <c>!pattern</c> can cancel one of them.
    /// restic applies the last matching pattern, so only the last copy of a duplicate is kept.
    /// </summary>
    public static IReadOnlyList<string> MergeExcludes(IEnumerable<string> globalLines, IEnumerable<string> planLines)
    {
        var all = ExcludeRules(globalLines.Concat(planLines));
        var seen = new HashSet<string>();
        return all.Reverse().Where(seen.Add).Reverse().ToArray();
    }

    /// <summary>More rules than this, or any <c>!</c> negation, go into the plan's --exclude-file instead of inline --exclude flags.</summary>
    public const int InlineExcludeLimit = 5;

    public static bool NeedsExcludeFile(IReadOnlyList<string> rules) =>
        rules.Count > InlineExcludeLimit || rules.Any(r => r.StartsWith('!'));

    public static string Home { get; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string ExpandHome(string path, string home)
    {
        if (path == "~") return home;
        if (!path.StartsWith("~/", StringComparison.Ordinal)) return path;

        // Keep native Windows host paths consistent; a slash-rooted home (e.g. in a POSIX preview) stays POSIX.
        return OperatingSystem.IsWindows() && Path.IsPathFullyQualified(home)
            ? Path.Join(home, path[2..].Replace('/', Path.DirectorySeparatorChar))
            : home + path[1..];
    }

    /// <summary>
    /// The pattern that matches <paramref name="path"/> and nothing else: restic 0.20 matches --include/--exclude
    /// patterns segment by segment with Go's filepath.Match. Backslash escapes on Unix, but on Windows
    /// it is a path separator, so use single-character classes for glob metacharacters there.
    /// </summary>
    public static string LiteralPattern(string path)
    {
        var sb = new System.Text.StringBuilder(path.Length);
        foreach (char c in path)
        {
            if (OperatingSystem.IsWindows())
            {
                if (c is '*' or '?' or '[') sb.Append('[').Append(c).Append(']');
                else sb.Append(c); // ']' is literal outside a character class.
            }
            else
            {
                if (c is '*' or '?' or '[' or ']' or '\\') sb.Append('\\');
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>restic does not expand <c>~</c> in exclude patterns: a leading <c>~/</c>, also after a leading <c>!</c>, becomes the home directory.</summary>
    public static string ExpandExcludeHome(string rule, string home) =>
        rule.StartsWith("~/", StringComparison.Ordinal) ? home + rule[1..]
        : rule.StartsWith("!~/", StringComparison.Ordinal) ? "!" + home + rule[2..]
        : rule;

    public static bool IsUsablePath(string path) =>
        Path.IsPathFullyQualified(path) || path == "~" || path.StartsWith("~/", StringComparison.Ordinal);

    public static IReadOnlyList<string> RepoArgs(RepoConfig repo, string home)
    {
        var args = new List<string> { "-r", repo.Type == "Local" ? ExpandHome(repo.Uri, home) : repo.Uri };
        if (repo.Type == "SFTP" && repo.SshKeyPath.Length > 0)
        {
            args.Add("-o");
            args.Add($"sftp.args=-i {ExpandHome(repo.SshKeyPath, home)}");
        }
        return args;
    }

    public static ResticCall Call(IReadOnlyList<string> repoArgs, params string[] args) => new([.. repoArgs, .. args]);

    public static string PlanTag(string planId) => $"restdeck-plan={planId}";

    public static string PlanSlug(string planName)
    {
        string slug = string.Join('-', planName.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length > 0 ? slug : "new-plan";
    }

    public static ResticCall Backup(IReadOnlyList<string> repoArgs, string host, string planId, IReadOnlyList<string> paths,
        IReadOnlyList<string> excludeRules, string? excludeFile, IReadOnlyList<string> tags)
    {
        var a = new List<string> { "backup" };
        a.AddRange(paths);
        if (excludeFile is not null) { a.Add("--exclude-file"); a.Add(excludeFile); }
        else foreach (var r in excludeRules) { a.Add("--exclude"); a.Add(r); }
        a.Add("--tag"); a.Add(PlanTag(planId));
        foreach (var t in tags) { a.Add("--tag"); a.Add(t); }
        a.Add("--host"); a.Add(host);
        a.Add("--json");
        return Call(repoArgs, [.. a]);
    }

    public static ResticCall? ForgetPlan(IReadOnlyList<string> repoArgs, string planId, Retention keep, bool prune = true)
    {
        var a = new List<string> { "forget", "--tag", PlanTag(planId) };
        void Keep(string flag, int n) { if (n > 0) { a.Add(flag); a.Add(n.ToString()); } }
        Keep("--keep-last", keep.Last);
        Keep("--keep-daily", keep.Daily);
        Keep("--keep-weekly", keep.Weekly);
        Keep("--keep-monthly", keep.Monthly);
        if (a.Count == 3) return null;
        if (prune) a.Add("--prune");
        return Call(repoArgs, [.. a]);
    }

    public static ResticCall Restore(IReadOnlyList<string> repoArgs, string snapshotId, string target, IReadOnlyList<string> includes, string overwrite, bool dryRun)
    {
        var a = new List<string> { "restore", snapshotId, "--target", target, "--overwrite", overwrite };
        foreach (var i in includes) { a.Add("--include"); a.Add(i); }
        if (dryRun) a.Add("--dry-run");
        a.Add("--json");
        return Call(repoArgs, [.. a]);
    }

    static readonly string[] FlagsWithoutValue = ["--json", "--prune", "--dry-run"];

    public static string PlanPreview(ResticCall backup, ResticCall? forget, IReadOnlyList<string> excludeRules, string? excludeFile)
    {
        string writeStep = string.Empty;
        if (excludeFile is not null)
        {
            string dir = System.IO.Path.GetDirectoryName(excludeFile) ?? string.Empty;
            writeStep = $"# 0. 写入排除规则文件 ({excludeRules.Count} 条)\nmkdir -p {ResticCall.Quote(dir)}\ncat > {ResticCall.Quote(excludeFile)} <<'EOF'\n{string.Join('\n', excludeRules)}\nEOF\n\n";
        }

        var args = backup.Args;
        int sub = 0;
        while (sub < args.Count && (args[sub] != "backup" || (sub > 0 && args[sub - 1] is "-r" or "-o"))) sub++;
        var lines = new List<string> { "restic " + string.Join(' ', args.Take(sub + 1).Select(ResticCall.Quote)) };
        for (int i = sub + 1; i < args.Count; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal) && !FlagsWithoutValue.Contains(a) && i + 1 < args.Count)
            {
                lines.Add($"{ResticCall.Quote(a)} {ResticCall.Quote(args[i + 1])}");
                i++;
            }
            else lines.Add(ResticCall.Quote(a));
        }
        string backupCmd = string.Join(" \\\n  ", lines);
        string forgetCmd = forget?.Display ?? "# 未设置保留策略，跳过";
        return $"{writeStep}# 1. 执行备份\n{backupCmd}\n\n# 2. 应用保留策略\n{forgetCmd}";
    }

    /// <summary>Human-readable text for the cron patterns used by the plans ("0 */6 * * *" → "每 6 小时执行").</summary>
    public static string DescribeCron(string? cron)
    {
        var f = (cron ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 5) return "无效的 Cron 表达式";
        if (f[2] != "*" || f[3] != "*") return "自定义 Cron 调度";
        if (f[0] == "0" && f[1].StartsWith("*/") && f[4] == "*") return $"每 {f[1][2..]} 小时执行";
        if (int.TryParse(f[0], out int m) && int.TryParse(f[1], out int h) && m is >= 0 and < 60 && h is >= 0 and < 24)
        {
            string at = $"{h:00}:{m:00}";
            if (f[4] == "*") return $"每天 {at} 执行";
            if (int.TryParse(f[4], out int d) && d is >= 0 and <= 7) return $"每周{"日一二三四五六日"[d]} {at} 执行";
        }
        return "自定义 Cron 调度";
    }

    /// <summary>Parent directory of an explorer path ("/var/lib" → "/var", "/var" → "/").</summary>
    public static string ParentPath(string path)
    {
        int idx = path.LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }

    public static string ChildPath(string dir, string name) => dir == "/" ? $"/{name}" : $"{dir}/{name}";

    /// <summary>Breadcrumb segments for a path: ("/", "/"), ("var", "/var"), ("lib", "/var/lib").</summary>
    public static IReadOnlyList<(string Label, string Path)> Breadcrumbs(string path)
    {
        var list = new List<(string, string)> { ("/", "/") };
        string acc = string.Empty;
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            acc += "/" + part;
            list.Add((part, acc));
        }
        return list;
    }
}
