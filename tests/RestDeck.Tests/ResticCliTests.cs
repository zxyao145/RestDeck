using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class ResticCliTests
{
    static readonly IReadOnlyList<string> Repo = ["-r", "/mnt/x"];

    [Fact]
    public void Backup_args_order_and_plan_tag()
    {
        var call = ResticCli.Backup(Repo, "mac.local", "plan-1", ["/Users/me/Documents", "/Users/me/我的 文件"], ["*.log"], null, ["docs"]);
        Assert.Equal(["-r", "/mnt/x", "backup", "/Users/me/Documents", "/Users/me/我的 文件", "--exclude", "*.log",
                      "--tag", "restdeck-plan=plan-1", "--tag", "docs", "--host", "mac.local", "--json"], call.Args);
        Assert.Equal("restic -r /mnt/x backup /Users/me/Documents \"/Users/me/我的 文件\" --exclude \"*.log\" --tag restdeck-plan=plan-1 --tag docs --host mac.local --json", call.Display);
    }

    [Fact]
    public void Backup_with_exclude_file_has_no_inline_excludes()
    {
        var call = ResticCli.Backup(Repo, "h", "p", ["/a"], ["x", "!y"], "/cfg/excludes/p.exclude", []);
        Assert.Contains("--exclude-file", call.Args);
        Assert.DoesNotContain("--exclude", call.Args);
    }

    [Fact]
    public void ForgetPlan_filters_by_plan_tag_and_skips_zero_keeps()
    {
        Assert.Null(ResticCli.ForgetPlan(Repo, "p", new Retention(0, 0, 0, 0)));
        Assert.Equal(["-r", "/mnt/x", "forget", "--tag", "restdeck-plan=p", "--keep-last", "3", "--prune"],
            ResticCli.ForgetPlan(Repo, "p", new Retention(3, 0, 0, 0))!.Args);
        Assert.DoesNotContain("--prune", ResticCli.ForgetPlan(Repo, "p", new Retention(3, 0, 0, 0), prune: false)!.Args);
    }

    [Fact]
    public void PlanPreview_is_multiline_rendering_of_the_real_calls()
    {
        var backup = ResticCli.Backup(Repo, "mac.local", "plan-1", ["/Users/me/Documents"], ["*.log"], null, ["docs"]);
        var forget = ResticCli.ForgetPlan(Repo, "plan-1", new Retention(5, 7, 4, 12));
        Assert.Equal(
            "# 1. 执行备份\n" +
            "restic -r /mnt/x backup \\\n" +
            "  /Users/me/Documents \\\n" +
            "  --exclude \"*.log\" \\\n" +
            "  --tag restdeck-plan=plan-1 \\\n" +
            "  --tag docs \\\n" +
            "  --host mac.local \\\n" +
            "  --json\n" +
            "\n" +
            "# 2. 应用保留策略\n" +
            "restic -r /mnt/x forget --tag restdeck-plan=plan-1 --keep-last 5 --keep-daily 7 --keep-weekly 4 --keep-monthly 12 --prune",
            ResticCli.PlanPreview(backup, forget, ["*.log"], null));
    }

    [Fact]
    public void PlanPreview_exclude_file_step_and_missing_policy()
    {
        string[] rules = ["bin/", "obj/", "*.log", "*.tmp", "node_modules", ".cache"];
        string directory = Path.GetFullPath(FixtureHostPath.FromRoot("/cfg/excludes"));
        string file = Path.Combine(directory, "app.exclude");
        var backup = ResticCli.Backup(Repo, "h", "p", ["/opt/app"], rules, file, []);
        string preview = ResticCli.PlanPreview(backup, null, rules, file);
        Assert.StartsWith($"# 0. 写入排除规则文件 (6 条)\nmkdir -p {ResticCall.Quote(directory)}\ncat > {ResticCall.Quote(file)} <<'EOF'\nbin/\nobj/\n*.log\n*.tmp\nnode_modules\n.cache\nEOF\n\n# 1. 执行备份\n", preview);
        Assert.EndsWith("# 2. 应用保留策略\n# 未设置保留策略，跳过", preview);
    }

    [Fact]
    public void PlanPreview_quotes_exclude_file_path_with_spaces_consistently()
    {
        string directory = Path.GetFullPath(FixtureHostPath.FromRoot("/Users/a b/excludes"));
        string file = Path.Combine(directory, "app.exclude");
        string quotedDirectory = '"' + directory.Replace("\\", "\\\\") + '"';
        string quotedFile = '"' + file.Replace("\\", "\\\\") + '"';
        string[] rules = ["bin/", "!obj/"];
        var backup = ResticCli.Backup(Repo, "h", "p", ["/opt/app"], rules, file, []);
        string preview = ResticCli.PlanPreview(backup, null, rules, file);
        Assert.Contains($"mkdir -p {quotedDirectory}\n", preview);
        Assert.Contains($"cat > {quotedFile} <<'EOF'\n", preview);
        Assert.Contains($"  --exclude-file {quotedFile} \\\n", preview);
    }

    [Fact]
    public void Restore_args()
    {
        Assert.Equal(
            "restic -r /mnt/x restore a8f3d91c --target /Users/me/Downloads/restic-restore --overwrite if-newer --include /etc/nginx --include /var/backups --dry-run --json",
            ResticCli.Restore(Repo, "a8f3d91c", "/Users/me/Downloads/restic-restore", ["/etc/nginx", "/var/backups"], "if-newer", true).Display);
    }

    [Fact]
    public void LiteralPattern_escapes_restic_glob_characters()
    {
        string expected = OperatingSystem.IsWindows() ? "/a/b[*]c[?]d[[]e]f, h {i} !j" : @"/a/b\*c\?d\[e\]f, h {i} !j";
        Assert.Equal(expected, ResticCli.LiteralPattern("/a/b*c?d[e]f, h {i} !j"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(@"/a/f\\g", ResticCli.LiteralPattern(@"/a/f\g"));

        // The CLI preview quotes the escaped pattern so a shell passes it on unchanged.
        string quoted = OperatingSystem.IsWindows() ? @"""/s/photo[[]1].jpg""" : @"""/s/photo\\[1\\].jpg""";
        Assert.Equal($"restic -r /mnt/x restore a1 --target /t --overwrite always --include {quoted} --json",
            ResticCli.Restore(Repo, "a1", "/t", [ResticCli.LiteralPattern("/s/photo[1].jpg")], "always", false).Display);
    }

    [Fact]
    public void RepoArgs_expands_local_path_and_adds_sftp_key()
    {
        Assert.Equal(["-r", "/Users/me/backup"], ResticCli.RepoArgs(new RepoConfig("l", "Local", "~/backup", "pw"), "/Users/me"));
        Assert.Equal(["-r", "sftp:u@h:/r", "-o", "sftp.args=-i /Users/me/.ssh/k"],
            ResticCli.RepoArgs(new RepoConfig("s", "SFTP", "sftp:u@h:/r", "pw", SshKeyPath: "~/.ssh/k"), "/Users/me"));
    }

    [Theory]
    [InlineData("~", "/Users/me")]
    [InlineData("~/a b", "/Users/me/a b")]
    [InlineData("/x", "/x")]
    [InlineData("~bob/x", "~bob/x")]
    public void ExpandHome(string input, string expected) => Assert.Equal(expected, ResticCli.ExpandHome(input, "/Users/me"));

    [Theory]
    [InlineData("~/a", true)] [InlineData("~", true)]
    [InlineData("a/b", false)] [InlineData("./a", false)] [InlineData("~bob", false)]
    public void IsUsablePath(string p, bool ok) => Assert.Equal(ok, ResticCli.IsUsablePath(p));

    [Fact]
    public void Host_paths_must_be_fully_qualified_on_the_current_platform()
    {
        Assert.Equal(!OperatingSystem.IsWindows(), ResticCli.IsUsablePath("/a"));
        Assert.Equal(OperatingSystem.IsWindows(), ResticCli.IsUsablePath(@"C:\Backups\我的 文件"));
        Assert.Equal(OperatingSystem.IsWindows(), ResticCli.IsUsablePath("C:/Backups"));
        Assert.Equal(OperatingSystem.IsWindows(), ResticCli.IsUsablePath(@"\\server\share\Backups"));
        Assert.False(ResticCli.IsUsablePath(@"C:Backups"));
        Assert.False(ResticCli.IsUsablePath(@"\Backups"));
        Assert.Equal(Path.Combine(ResticCli.Home, "Documents", "我的 文件"),
            ResticCli.ExpandHome("~/Documents/我的 文件", ResticCli.Home));
    }

    [Theory]
    [InlineData("~/Library/Caches", "/Users/me/Library/Caches")]
    [InlineData("!~/Library/Caches/keep", "!/Users/me/Library/Caches/keep")]
    [InlineData("~", "~")]
    [InlineData("~other/x", "~other/x")]
    [InlineData("a/~/b", "a/~/b")]
    [InlineData("*.log", "*.log")]
    public void ExpandExcludeHome(string rule, string expected) => Assert.Equal(expected, ResticCli.ExpandExcludeHome(rule, "/Users/me"));

    [Fact]
    public void ExcludeRules_drops_comments_and_blank_lines()
    {
        var lines = ResticCli.SplitLines("# deps\r\nnode_modules\r\n\r\n  *.log  \n!keep.log\n");
        Assert.Equal(["# deps", "node_modules", "*.log", "!keep.log"], lines);
        Assert.Equal(["node_modules", "*.log", "!keep.log"], ResticCli.ExcludeRules(lines));
    }

    [Fact]
    public void MergeExcludes_puts_global_first_and_keeps_the_last_duplicate()
    {
        // Later patterns win in restic, so dropping an earlier duplicate never changes what gets excluded.
        Assert.Equal(["node_modules", ".DS_Store", "!.cache/keep", "*.log"],
            ResticCli.MergeExcludes(["# global", "*.log", "node_modules", ".DS_Store"], ["!.cache/keep", "*.log"]));
    }

    [Theory]
    [InlineData("/var/lib", "/var")]
    [InlineData("/var", "/")]
    [InlineData("/", "/")]
    public void ParentPath(string path, string expected) => Assert.Equal(expected, ResticCli.ParentPath(path));

    [Fact]
    public void Breadcrumbs_accumulate_segments()
    {
        Assert.Equal(
            new[] { ("/", "/"), ("var", "/var"), ("lib", "/var/lib") },
            ResticCli.Breadcrumbs("/var/lib"));
    }
}

public class DescribeCronTests
{
    [Theory]
    [InlineData("0 */6 * * *", "每 6 小时执行")]
    [InlineData("0 2 * * *", "每天 02:00 执行")]
    [InlineData("30 23 * * *", "每天 23:30 执行")]
    [InlineData("0 4 * * 0", "每周日 04:00 执行")]
    [InlineData("0 4 * * 3", "每周三 04:00 执行")]
    [InlineData("0 4 1 * *", "自定义 Cron 调度")]
    [InlineData("0 2 *", "无效的 Cron 表达式")]
    public void Describes_common_patterns(string cron, string expected) =>
        Assert.Equal(expected, RestDeck.Services.ResticCli.DescribeCron(cron));
}
