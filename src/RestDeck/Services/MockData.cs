using System.Collections.Generic;
using System.Linq;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>Sample data transcribed from the resticui_restic.html design.</summary>
public static class MockData
{
    public static readonly IReadOnlyList<NavItem> NavItems =
    [
        new("overview", "概览", "Overview"),
        new("plans", "备份计划", "Plans"),
        new("snapshots", "快照与恢复", "Snapshots"),
        new("repos", "仓库管理", "Repositories"),
        new("tasks", "任务与日志", "Tasks & CLI"),
    ];

    /// <summary>Sidebar "全局设置" entry, listed apart from the main navigation.</summary>
    public static readonly NavItem ExcludesNav = new("excludes", "全局排除规则", "Global Excludes");

    public static IReadOnlyList<Repository> Repos() =>
    [
        new("prod-s3-r2", "prod-s3-r2", "Cloudflare R2 (S3)", "S3",
            "s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod",
            "AES-256 + Poly1305", "auto (zstd)", false, 1120, 86.4, 92.3, 68, "2 天前 · 通过"),
        new("nas-sftp-home", "nas-sftp-home", "Home NAS (SFTP)", "SFTP",
            "sftp:backup@192.168.10.50:/volume1/restic-vault",
            "AES-256 + Poly1305", "auto (zstd)", false, 540, 42.1, 92.2, 41, "3 天前 · 通过"),
        new("local-nvme-archive", "local-nvme-archive", "Local NVMe Disk", "Local",
            "/mnt/nvme-backup/restic-archive",
            "AES-256 + Poly1305", "max (zstd)", true, 180, 14.3, 92.1, 19, "5 天前 · 通过"),
    ];

    public static IReadOnlyList<BackupPlan> Plans() =>
    [
        new("plan-1", "pg-database-dump", "prod-s3-r2",
            ["/var/backups/postgres", "/etc/postgresql"], ["*.tmp", "*.lock"],
            "0 */6 * * *", "每 6 小时执行", new(8, 7, 4, 12), ["prod", "db", "postgres"],
            "healthy", "12 分钟前", "今天 06:00"),
        new("plan-2", "docker-volumes", "prod-s3-r2",
            ["/var/lib/docker/volumes", "/etc/nginx"], ["node_modules", "*.log", "cache/*"],
            "0 2 * * *", "每天 02:00 执行", new(5, 7, 4, 6), ["prod", "docker", "infra"],
            "healthy", "22 小时前", "今天 02:00"),
        new("plan-3", "macbook-workspace", "nas-sftp-home",
            ["/Users/dev/projects", "/Users/dev/.ssh"], [".git", "node_modules", "target/", "dist/"],
            "0 23 * * *", "每天 23:00 执行", new(10, 14, 4, 6), ["dev", "macos", "code"],
            "healthy", "1 小时前", "今天 23:00"),
        new("plan-4", "nas-photos", "local-nvme-archive",
            ["/volume1/photos/2025", "/volume1/photos/2026"], ["@eaDir", ".DS_Store", "Thumbs.db"],
            "0 4 * * 0", "每周日 04:00 执行", new(4, 0, 8, 24), ["media", "archive"],
            "healthy", "5 天前", "周日 04:00"),
    ];

    /// <summary>The sample repos (password "demo") and plans as a config for previews and tests.</summary>
    public static AppConfig Config() => new(
        "prod-node-01",
        null,
        Repos().Select(r => new RepoConfig(r.Id, r.Type, r.Uri, "demo")).ToArray(),
        Plans().Select(p => new PlanConfig(p.Id, p.Name, p.Repo, p.Paths, p.Excludes, p.Cron, p.Retention, p.Tags)).ToArray(),
        []);

    public static IReadOnlyList<Snapshot> Snapshots() =>
    [
        new("a8f3d91c", "prod-s3-r2", "2026-12-19 00:15:02", "prod-node-01", ["/var/backups/postgres", "/etc/postgresql"], ["prod", "db"], "18.4 GB"),
        new("7c2e104b", "nas-sftp-home", "2026-12-18 23:00:14", "macbook-pro-m4", ["/Users/dev/projects", "/Users/dev/.ssh"], ["dev", "macos"], "4.12 GB"),
        new("e91b44f0", "prod-s3-r2", "2026-12-18 02:00:08", "prod-node-01", ["/var/lib/docker/volumes", "/etc/nginx"], ["prod", "docker"], "64.8 GB"),
        new("3d5a89c2", "prod-s3-r2", "2026-12-18 00:15:05", "prod-node-01", ["/var/backups/postgres", "/etc/postgresql"], ["prod", "db"], "18.2 GB"),
        new("9f02c7e1", "local-nvme-archive", "2026-12-14 04:00:19", "synology-nas", ["/volume1/photos/2025", "/volume1/photos/2026"], ["media", "archive"], "142.5 GB"),
        new("5b81a3d4", "nas-sftp-home", "2026-12-17 23:00:11", "macbook-pro-m4", ["/Users/dev/projects", "/Users/dev/.ssh"], ["dev", "macos"], "4.09 GB"),
    ];

    public static IReadOnlyList<TaskRecord> Tasks() =>
    [
        new("task-101", "backup", "pg-database-dump", "prod-s3-r2", JobStatus.Success, "2026-12-19 00:15:02", "14.2s", "124.6 MiB",
            "restic -r s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod backup /var/backups/postgres /etc/postgresql --tag prod --tag db --exclude \"*.tmp\"",
            new(4, 12, 1842, 86, "124.6 MiB", "18.4 GiB"),
            "open repository\nrepository 8f12c9a0 opened (version 2, compression level auto)\nusing parent snapshot 3d5a89c2\nload index files\nstart scan on [/var/backups/postgres /etc/postgresql]\nstart backup on [/var/backups/postgres /etc/postgresql]\nscan finished in 0.482s: 1858 files, 18.412 GiB\n\nFiles:           4 new,    12 changed,  1842 unmodified\nDirs:            0 new,     3 changed,    83 unmodified\nData Blobs:     84 new\nTree Blobs:      4 new\nAdded to the repository: 124.618 MiB (48.210 MiB stored)\n\nprocessed 1858 files, 18.412 GiB in 0:14\nsnapshot a8f3d91c saved"),
        new("task-102", "forget --prune", "docker-volumes", "prod-s3-r2", JobStatus.Success, "2026-12-18 02:18:40", "42.8s", "-2.14 GiB",
            "restic -r s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod forget --keep-last 5 --keep-daily 7 --keep-weekly 4 --keep-monthly 6 --prune",
            new(0, 0, 0, 0, "-2.14 GiB (freed)", "68 snapshots"),
            "Applying Policy: keep 5 latest, 7 daily, 4 weekly, 6 monthly snapshots\nremove 2 snapshots:\nID        Time                 Host          Tags\n-------------------------------------------------\n1a4c90b2  2026-11-10 02:00:04  prod-node-01  prod,docker\n6e7d21a9  2026-11-11 02:00:05  prod-node-01  prod,docker\n\n2 snapshots have been removed, running prune\nloading indexes...\nfinding data that is still used for 66 snapshots\n[0:12] 100.00%  66 / 66 snapshots\nrepacking packs...\nremoving 142 old packs\nfreed 2.142 GiB in 42.8s\ndone"),
        new("task-103", "check", "Integrity Check", "prod-s3-r2", JobStatus.Success, "2026-12-17 03:00:00", "1m 18s", "0 B",
            "restic -r s3:https://8a9f2c.r2.cloudflarestorage.com/restic-prod check --read-data-subset=5%",
            new(0, 0, 0, 0, "0 B", "4.32 GiB verified"),
            "using temporary cache in /tmp/restic-check-cache-928174\ncreate exclusive lock for repository\nload indexes\ncheck all packs\ncheck snapshots, trees and blobs\n[0:09] 100.00%  68 / 68 snapshots\nread 5.0% of data packs\n[1:08] 100.00%  128 / 128 packs\nno errors were found"),
        new("task-104", "backup", "macbook-workspace", "nas-sftp-home", JobStatus.Success, "2026-12-18 23:00:14", "6.4s", "18.2 MiB",
            "restic -r sftp:backup@192.168.10.50:/volume1/restic-vault backup /Users/dev/projects /Users/dev/.ssh --exclude .git --exclude node_modules",
            new(19, 42, 14201, 1204, "18.2 MiB", "4.12 GiB"),
            "open repository\nrepository 3c91a4b8 opened (version 2, compression level auto)\nusing parent snapshot 5b81a3d4\nFiles:          19 new,    42 changed, 14201 unmodified\nDirs:            2 new,    14 changed,  1188 unmodified\nAdded to the repository: 18.204 MiB (6.112 MiB stored)\nprocessed 14262 files, 4.120 GiB in 0:06\nsnapshot 7c2e104b saved"),
    ];

    /// <summary>7-run dedup growth chart: (day, raw %, dedup %).</summary>
    public static readonly IReadOnlyList<(string Day, int Raw, int Dedup)> ChartData =
    [
        ("12/13", 72, 14), ("12/14", 78, 16), ("12/15", 81, 17), ("12/16", 85, 18),
        ("12/17", 89, 19), ("12/18", 94, 20), ("12/19", 98, 21),
    ];

    public static readonly IReadOnlyList<string> SampleFiles =
    [
        "/var/lib/docker/volumes/pgdata/_data/base/16384/2619",
        "/etc/nginx/sites-enabled/api.example.com.conf",
        "/var/backups/postgres/prod_all_2026-12-19.sql.gz",
        "/Users/dev/projects/restic-ui/index.html",
    ];

    static FsEntry Dir(string name, string perm, string mtime) => new(name, true, perm, "-", mtime);
    static FsEntry File(string name, string perm, string size, string mtime) => new(name, false, perm, size, mtime);

    /// <summary>Mock virtual filesystem for the snapshot file explorer.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<FsEntry>> MockFs = new Dictionary<string, IReadOnlyList<FsEntry>>
    {
        ["/"] = [Dir("var", "drwxr-xr-x", "2026-12-18 23:40"), Dir("etc", "drwxr-xr-x", "2026-12-18 14:12"), Dir("Users", "drwxr-xr-x", "2026-12-18 22:55")],
        ["/var"] = [Dir("lib", "drwxr-xr-x", "2026-12-18 23:40"), Dir("backups", "drwxr-x---", "2026-12-19 00:14")],
        ["/var/lib"] = [Dir("docker", "drwx--x---", "2026-12-18 01:58")],
        ["/var/lib/docker"] = [Dir("volumes", "drwx-----x", "2026-12-18 01:58")],
        ["/var/lib/docker/volumes"] =
        [
            Dir("pgdata_prod", "drwxr-xr-x", "2026-12-18 01:55"),
            File("redis_cache.rdb", "-rw-r--r--", "48.2 MiB", "2026-12-18 01:58"),
            File("grafana.db", "-rw-r-----", "112.4 MiB", "2026-12-18 01:42"),
        ],
        ["/var/lib/docker/volumes/pgdata_prod"] =
        [
            File("PG_VERSION", "-rw-------", "3 B", "2026-01-12 09:00"),
            File("postgresql.conf", "-rw-------", "28.4 KiB", "2026-11-04 16:22"),
            File("base_dump_20261219.sql.zst", "-rw-r-----", "4.82 GiB", "2026-12-19 00:10"),
        ],
        ["/var/backups"] = [Dir("postgres", "drwxr-x---", "2026-12-19 00:14")],
        ["/var/backups/postgres"] =
        [
            File("prod_all_2026-12-19.sql.gz", "-rw-r-----", "1.84 GiB", "2026-12-19 00:14"),
            File("roles_2026-12-19.sql", "-rw-r-----", "14.2 KiB", "2026-12-19 00:14"),
        ],
        ["/etc"] = [Dir("nginx", "drwxr-xr-x", "2026-12-15 11:20"), Dir("postgresql", "drwxr-xr-x", "2026-12-01 08:10")],
        ["/etc/nginx"] = [File("nginx.conf", "-rw-r--r--", "4.1 KiB", "2026-12-15 11:20"), Dir("sites-enabled", "drwxr-xr-x", "2026-12-15 11:20")],
        ["/etc/nginx/sites-enabled"] =
        [
            File("api.example.com.conf", "-rw-r--r--", "2.8 KiB", "2026-12-15 11:20"),
            File("restic-ui.conf", "-rw-r--r--", "1.9 KiB", "2026-12-10 09:44"),
        ],
        ["/etc/postgresql"] = [File("pg_hba.conf", "-rw-r-----", "5.4 KiB", "2026-12-01 08:10")],
        ["/Users"] = [Dir("dev", "drwxr-xr-x", "2026-12-18 22:55")],
        ["/Users/dev"] = [Dir("projects", "drwxr-xr-x", "2026-12-18 22:55"), Dir(".ssh", "drwx------", "2026-10-02 18:30")],
        ["/Users/dev/projects"] =
        [
            Dir("restic-ui", "drwxr-xr-x", "2026-12-18 22:55"),
            File("go-backup-agent.go", "-rw-r--r--", "18.6 KiB", "2026-12-18 22:40"),
            File("docker-compose.yml", "-rw-r--r--", "3.2 KiB", "2026-12-17 19:15"),
        ],
        ["/Users/dev/projects/restic-ui"] =
        [
            File("index.html", "-rw-r--r--", "42.1 KiB", "2026-12-18 22:55"),
            File("README.md", "-rw-r--r--", "4.8 KiB", "2026-12-18 21:10"),
        ],
        ["/Users/dev/.ssh"] =
        [
            File("config", "-rw-------", "1.2 KiB", "2026-10-02 18:30"),
            File("id_ed25519.pub", "-rw-r--r--", "98 B", "2026-06-15 10:00"),
        ],
    };
}
