using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class ResticCliTests
{
    [Fact]
    public void PlanPreview_matches_design_format()
    {
        string preview = ResticCli.PlanPreview(
            "s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod",
            "app-config-backup",
            ResticCli.SplitLines("/etc/nginx\n/opt/app/config\n"),
            ResticCli.SplitLines("*.log\n*.tmp"),
            ResticCli.SplitCommas("prod, config"),
            new Retention(5, 7, 4, 12));

        Assert.Equal(
            "# 1. 执行备份\n" +
            "restic -r s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod backup \\\n" +
            "  /etc/nginx \\\n" +
            "  /opt/app/config \\\n" +
            "  --exclude \"*.log\" \\\n" +
            "  --exclude \"*.tmp\" \\\n" +
            "  --tag prod \\\n" +
            "  --tag config\n" +
            "\n" +
            "# 2. 应用保留策略\n" +
            "restic -r s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod forget --keep-last 5 --keep-daily 7 --keep-weekly 4 --keep-monthly 12 --prune",
            preview);
    }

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

    [Fact]
    public void PlanPreview_moves_many_rules_to_an_exclude_file()
    {
        string[] rules = ["# build output", "bin/", "obj/", "*.log", "*.tmp", "node_modules", ".cache"];
        string preview = ResticCli.PlanPreview("/srv/restic", "app-config-backup", ["/opt/app"], rules, ["prod"], new Retention(1, 1, 1, 1));

        Assert.StartsWith(
            "# 0. 写入排除规则文件 (6 条)\n" +
            "mkdir -p ~/.config/resticui/excludes\n" +
            "cat > ~/.config/resticui/excludes/app-config-backup.exclude <<'EOF'\n" +
            "bin/\nobj/\n*.log\n*.tmp\nnode_modules\n.cache\n" +
            "EOF\n" +
            "\n" +
            "# 1. 执行备份\n" +
            "restic -r /srv/restic backup \\\n" +
            "  /opt/app \\\n" +
            "  --exclude-file ~/.config/resticui/excludes/app-config-backup.exclude \\\n" +
            "  --tag prod\n",
            preview);
        Assert.DoesNotContain("--exclude \"", preview);
    }

    [Fact]
    public void PlanPreview_uses_exclude_file_for_negated_rules()
    {
        string preview = ResticCli.PlanPreview("/srv/restic", " home dirs ", ["/home"], ["/home/*", "!/home/dev"], [], new Retention(1, 1, 1, 1));
        Assert.Contains("  --exclude-file ~/.config/resticui/excludes/home-dirs.exclude\n", preview);
    }

    [Fact]
    public void RestorePreview_root_include_adds_no_include_flag()
    {
        Assert.Equal(
            "restic restore a8f3d91c --target \"/tmp/restic-restore\" --overwrite always",
            ResticCli.RestorePreview("a8f3d91c", "/tmp/restic-restore", "/", "always", dryRun: false));
    }

    [Fact]
    public void RestorePreview_multiple_includes_and_dry_run()
    {
        Assert.Equal(
            "restic restore a8f3d91c --target \"/tmp/restic-restore\" --overwrite if-newer --include \"/etc/nginx\" --include \"/var/backups\" --dry-run",
            ResticCli.RestorePreview("a8f3d91c", "  ", "/etc/nginx, /var/backups", "if-newer", dryRun: true));
    }

    [Fact]
    public void JobCommand_only_backup_gets_paths()
    {
        Assert.Equal("restic -r /mnt/x backup /var/lib/docker/volumes --tag manual", ResticCli.JobCommand("/mnt/x", "backup"));
        Assert.Equal("restic -r /mnt/x check", ResticCli.JobCommand("/mnt/x", "check"));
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
