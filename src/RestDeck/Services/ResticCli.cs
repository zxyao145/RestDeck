using System;
using System.Collections.Generic;
using System.Linq;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>Builds the "equivalent restic CLI" previews shown in the plan and restore dialogs.</summary>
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

    const string ExcludeDir = "~/.config/resticui/excludes";

    public static string ExcludeFilePath(string planName)
    {
        string slug = string.Join('-', planName.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return $"{ExcludeDir}/{(slug.Length > 0 ? slug : "new-plan")}.exclude";
    }

    public static string PlanPreview(string repoUri, string planName, IEnumerable<string> paths, IEnumerable<string> excludeLines, IEnumerable<string> tags, Retention keep)
    {
        var rules = ExcludeRules(excludeLines);
        var backupParts = new List<string> { $"restic -r {repoUri} backup" };
        backupParts.AddRange(paths);
        string writeStep = string.Empty;
        if (NeedsExcludeFile(rules))
        {
            string file = ExcludeFilePath(planName);
            writeStep = $"# 0. 写入排除规则文件 ({rules.Count} 条)\nmkdir -p {ExcludeDir}\ncat > {file} <<'EOF'\n{string.Join('\n', rules)}\nEOF\n\n";
            backupParts.Add($"--exclude-file {file}");
        }
        else
            backupParts.AddRange(rules.Select(e => $"--exclude \"{e}\""));
        backupParts.AddRange(tags.Select(t => $"--tag {t}"));
        string backupCmd = string.Join(" \\\n  ", backupParts);

        string forgetCmd = $"restic -r {repoUri} forget --keep-last {keep.Last} --keep-daily {keep.Daily} --keep-weekly {keep.Weekly} --keep-monthly {keep.Monthly} --prune";

        return $"{writeStep}# 1. 执行备份\n{backupCmd}\n\n# 2. 应用保留策略\n{forgetCmd}";
    }

    public static string RestorePreview(string snapshotId, string? target, string? include, string overwrite, bool dryRun)
    {
        string tgt = string.IsNullOrWhiteSpace(target) ? "/tmp/restic-restore" : target.Trim();
        string cmd = $"restic restore {snapshotId} --target \"{tgt}\" --overwrite {overwrite}";
        string inc = (include ?? string.Empty).Trim();
        if (inc.Length > 0 && inc != "/")
        {
            foreach (var p in SplitCommas(inc))
                cmd += $" --include \"{p}\"";
        }
        if (dryRun) cmd += " --dry-run";
        return cmd;
    }

    public static string JobCommand(string repoUri, string type) =>
        $"restic -r {repoUri} {type} {(type == "backup" ? "/var/lib/docker/volumes --tag manual" : string.Empty)}".Trim();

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
