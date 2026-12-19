# RestDeck 接入真实 restic 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把 RestDeck 的模拟任务引擎和示例数据替换为对本机 `restic` 的真实调用，并把仓库、计划、排除规则、任务历史持久化到本地。

**Architecture:** 新增几个独立的服务：`ResticCli`（构造命令参数）、`ResticJson`（解析 JSON 输出）、`IResticRunner`（启动进程）、`IConfigStore`（本地持久化）、`CronSchedule`。`AppStore` 仍然是界面唯一依赖的对象，按职责拆成多个 partial 文件，通过注入的 runner 和配置存储完成真实操作。restic 进程的输出在后台线程读取，统一经 `AppStore.UiPost` 切回 UI 线程后再修改 `State<T>`。

**Tech Stack:** .NET 10、AwAUI 0.2.26、AwA.Arc 0.1.17、System.Text.Json、Cronos 0.13.0、xunit 2.9、restic 0.20.0（`/opt/homebrew/bin/restic`）。

**Spec:** `docs/superpowers/specs/2026-12-18-real-restic-design.md`（实现者必须同时阅读）

## Global Constraints

- 在分支 `feat/real-restic` 上工作，每个任务结束时提交一次。
- restic 最低 0.17（依赖退出码 10/12），在 0.20.0 上验证。退出码：`0` 成功、`3` 部分文件无法读取但快照已保存、`10` 仓库不存在、`12` 密码错误、`130` 被中断。
- 凭据只通过环境变量传递：`RESTIC_PASSWORD`、`AWS_ACCESS_KEY_ID`、`AWS_SECRET_ACCESS_KEY`。子进程环境中必须删除 `RESTIC_REPOSITORY`、`RESTIC_REPOSITORY_FILE`、`RESTIC_PASSWORD_FILE`、`RESTIC_PASSWORD_COMMAND`。密码和 Secret 不得出现在参数、`Command`、`Logs`、Toast 中。
- 只读查询（`cat config`、`snapshots`、`ls`、`stats`、`list locks`）必须加 `--no-lock`。
- 计划专属标签固定为 `restdeck-plan=<计划ID>`；计划 ID 格式为 `plan-<unix 毫秒>`。
- 源路径必须以 `/` 开头、以 `~/` 开头或等于 `~`，执行前展开 `~`。不接受相对路径：实测 restic 会按相对路径存储，导致恢复时 `--include` 匹配不到。
- 配置目录：默认 `~/.config/resticui/`，可用环境变量 `RESTDECK_CONFIG_DIR` 覆盖。目录权限 `700`，文件权限 `600`。任务历史最多 200 条，每条日志最多保留末尾 2000 行。
- 恢复默认目标目录：`~/Downloads/restic-restore`。
- 停止任务：先发 SIGINT，30 秒后仍未退出才强制结束。应用退出时最多等待 10 秒。
- 调度器每 30 秒检查一次；触发点过去不超过 2 分钟才执行，否则视为错过，不补跑。
- 横幅进度最多每 250ms 更新一次。
- `State<T>` 只能在 UI 线程修改。
- 文案常量（逐字使用）：`"已有任务正在执行中，请稍候"`、`"未找到 restic，请先安装：brew install restic"`。
- 不得修改 README 中的 AwAUI 注意事项；`.awaui` 中的类名必须写成字面量（见 README）。

## Review Focus

1. **含空格或中文的路径**（例如 `~/Documents/我的 文件`）：必须原样传给 restic，备份、浏览、恢复都要正常，命令预览要正确加引号。见 Task 2（预览引号）和 Task 4（真实往返测试）。
2. **外接硬盘未挂载 / 网络断开**：仓库卡片显示"不可用"，其他仓库不受影响，定时备份失败时日志中有明确原因，程序不崩溃。见 Task 8 的 `Unreachable_repo_shows_error_and_others_still_load`。
3. **几个小时的长时间备份**：restic 会输出大量 status 行，不能撑爆内存或日志。runner 有回调时不再收集 stdout，status 行也不写入日志。见 Task 7 的 `Status_flood_does_not_bloat_logs`。
4. **空状态**（没有仓库或计划）：概览页、"立即备份"、新建计划不能崩溃（原来的 `RepoOrFirst` 会访问 `repos[0]`）。见 Task 10 的 `Empty_state_actions_do_not_throw` 和 Task 13 的 `Overview_with_no_data`。
5. **手工编辑过或损坏的 `config.json`**（缺少字段、列表为 null、JSON 不合法）：能容错的就加载；无法解析时把原文件改名备份，然后以空配置启动。见 Task 5。

---

### Task 1: 格式化工具与模型扩展

**Files:**
- Create: `src/RestDeck/Services/Fmt.cs`
- Modify: `src/RestDeck/Models/Models.cs`、`src/RestDeck/Components/StatusBadge.awaui`、`src/RestDeck/Views/TasksView.awaui`、`src/RestDeck/Services/MockData.cs`（只修正构造参数）
- Test: `tests/RestDeck.Tests/FmtTests.cs`

**Interfaces:**
- Produces:
  - `static class Fmt`：`string Bytes(long bytes)`、`string Duration(TimeSpan d)`、`string Relative(DateTimeOffset at, DateTimeOffset now)`、`string LocalTime(DateTimeOffset t)`（`yyyy-MM-dd HH:mm:ss`，本地时区）、`DateTimeOffset ParseLocalTime(string s)`（与 `LocalTime` 互逆）、`string Eta(double seconds)`
  - `enum JobStatus { Running, Success, Warning, Failed, Cancelled }`
  - `TaskStats(..., long ProcessedBytes = 0, long AddedPackedBytes = 0)`
  - `TaskRecord(..., string? PlanId = null)`
  - `Repository(..., double UncompressedGB = 0, string? Error = null, bool Loading = false)`
  - `Snapshot(..., long? ProcessedBytes = null)`

- [ ] **Step 1: 创建分支** `git checkout -b feat/real-restic`

- [ ] **Step 2: 写失败的测试**

```csharp
public class FmtTests
{
    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(512L, "512 B")]
    [InlineData(1536L, "1.5 KiB")]
    [InlineData(33_984_102L, "32.4 MiB")]
    [InlineData(6_893_422_182L, "6.42 GiB")]
    [InlineData(-2_297_757_696L, "-2.14 GiB")]
    public void Bytes_uses_binary_units(long n, string expected) => Assert.Equal(expected, Fmt.Bytes(n));

    [Fact]
    public void Duration_switches_units()
    {
        Assert.Equal("14.2s", Fmt.Duration(TimeSpan.FromSeconds(14.23)));
        Assert.Equal("1m 18s", Fmt.Duration(TimeSpan.FromSeconds(78)));
        Assert.Equal("2h 05m", Fmt.Duration(TimeSpan.FromMinutes(125)));
    }

    [Fact]
    public void Relative_time_in_chinese()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("刚刚", Fmt.Relative(now.AddSeconds(-30), now));
        Assert.Equal("12 分钟前", Fmt.Relative(now.AddMinutes(-12), now));
        Assert.Equal("5 小时前", Fmt.Relative(now.AddHours(-5), now));
        Assert.Equal("3 天前", Fmt.Relative(now.AddDays(-3), now));
    }

    [Fact]
    public void LocalTime_round_trips()
    {
        var t = new DateTimeOffset(2026, 12, 18, 23, 8, 46, TimeSpan.FromHours(-8));
        Assert.Equal(t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), Fmt.LocalTime(t));
        Assert.Equal(Fmt.LocalTime(t), Fmt.LocalTime(Fmt.ParseLocalTime(Fmt.LocalTime(t))));
    }

    [Fact]
    public void Eta_formats_minutes_and_hours()
    {
        Assert.Equal("00:09", Fmt.Eta(9));
        Assert.Equal("1:02:03", Fmt.Eta(3723));
    }
}
```

- [ ] **Step 3: 运行确认失败** `dotnet test --filter FmtTests`，预期编译失败：`Fmt` 不存在。

- [ ] **Step 4: 实现 `Fmt`，并扩展模型**
  - `Bytes`：小于 1024 输出整数加 `B`；KiB、MiB 保留 1 位小数；GiB、TiB 保留 2 位小数；负数加 `-` 前缀。使用 `CultureInfo.InvariantCulture`。
  - `StatusBadge` 的五种状态：Running → Warning 色"运行中"；Success → Success 色"成功"；Warning → Warning 色"有警告"；Failed → 危险色"失败"（用 Arc `BadgeVariant` 中的危险/错误变体）；Cancelled → Secondary 色"已停止"。
  - `TasksView` 圆点颜色与上面一一对应，只有 Running 带 `animate-pulse`。新增的类名常量写成完整字面量。
  - `MockData` 只修正构造参数，让项目能编译。

- [ ] **Step 5: 运行全部测试** `dotnet test`，预期全部通过（原有 37 个 + FmtTests）。

- [ ] **Step 6: 提交** `git add -A && git commit -m "feat: add formatting helpers and extend job/repo models"`

---

### Task 2: restic 命令参数构造与预览

**Files:**
- Modify: `src/RestDeck/Services/ResticCli.cs`
- Test: `tests/RestDeck.Tests/ResticCliTests.cs`（重写 `PlanPreview_*`、`RestorePreview_*`、`JobCommand_*`；保留排除规则、路径和 Cron 相关测试）

**Interfaces:**
- Consumes: `RepoConfig`（Task 5 定义。为避免依赖顺序问题，本任务先在 `src/RestDeck/Services/ConfigStore.cs` 中创建 `RepoConfig` record，签名见 Task 5，Task 5 再补齐其余类型）
- Produces:
  - `sealed record ResticCall(IReadOnlyList<string> Args)`，带 `string Display`：`"restic " + 各参数`。参数为空，或包含空格及 `*?[]!$'"#&;|<>(){}~\`` 中任一字符时，用双引号包裹，内部的 `"`、`\`、`$`、`` ` `` 用反斜杠转义。
  - `ResticCli.Home`（`Environment.GetFolderPath(SpecialFolder.UserProfile)`）
  - `string ExpandHome(string path, string home)`、`bool IsUsablePath(string path)`
  - `IReadOnlyList<string> RepoArgs(RepoConfig repo, string home)`
  - `ResticCall Call(IReadOnlyList<string> repoArgs, params string[] args)`
  - `ResticCall Backup(IReadOnlyList<string> repoArgs, string host, string planId, IReadOnlyList<string> paths, IReadOnlyList<string> excludeRules, string? excludeFile, IReadOnlyList<string> tags)`
  - `ResticCall? ForgetPlan(IReadOnlyList<string> repoArgs, string planId, Retention keep, bool prune = true)`
  - `ResticCall Restore(IReadOnlyList<string> repoArgs, string snapshotId, string target, IReadOnlyList<string> includes, string overwrite, bool dryRun)`
  - `string PlanTag(string planId)`、`string PlanSlug(string planName)`（原 `ExcludeFilePath` 中的 slug 逻辑；空名称返回 `"new-plan"`）
  - `string PlanPreview(ResticCall backup, ResticCall? forget, IReadOnlyList<string> excludeRules, string? excludeFile)`
  - 删除：`JobCommand`、`RestorePreview`、`ExcludeFilePath`、`ExcludeDir`。`NeedsExcludeFile`、`MergeExcludes`、`ExcludeRules` 等保留。

- [ ] **Step 1: 写失败的测试**（替换原有的预览测试）

```csharp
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
    var backup = ResticCli.Backup(Repo, "h", "p", ["/opt/app"], rules, "/cfg/excludes/app.exclude", []);
    string preview = ResticCli.PlanPreview(backup, null, rules, "/cfg/excludes/app.exclude");
    Assert.StartsWith("# 0. 写入排除规则文件 (6 条)\nmkdir -p /cfg/excludes\ncat > /cfg/excludes/app.exclude <<'EOF'\nbin/\nobj/\n*.log\n*.tmp\nnode_modules\n.cache\nEOF\n\n# 1. 执行备份\n", preview);
    Assert.EndsWith("# 2. 应用保留策略\n# 未设置保留策略，跳过", preview);
}

[Fact]
public void Restore_args()
{
    Assert.Equal(
        "restic -r /mnt/x restore a8f3d91c --target /Users/me/Downloads/restic-restore --overwrite if-newer --include /etc/nginx --include /var/backups --dry-run --json",
        ResticCli.Restore(Repo, "a8f3d91c", "/Users/me/Downloads/restic-restore", ["/etc/nginx", "/var/backups"], "if-newer", true).Display);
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
[InlineData("/a", true)] [InlineData("~/a", true)] [InlineData("~", true)]
[InlineData("a/b", false)] [InlineData("./a", false)] [InlineData("~bob", false)]
public void IsUsablePath(string p, bool ok) => Assert.Equal(ok, ResticCli.IsUsablePath(p));
```

- [ ] **Step 2: 运行确认失败** `dotnet test --filter ResticCliTests`，预期编译失败。

- [ ] **Step 3: 实现**
  - `PlanPreview` 的多行规则：第一行是 `restic` + repo 参数 + 子命令。之后每个位置参数单独一行；`--flag 值` 成对占一行；`--json`、`--prune`、`--dry-run` 这类不带值的标志单独一行。行与行之间用 `" \\\n  "` 连接。
  - 第 0 步排除文件的目录用 `Path.GetDirectoryName(excludeFile)`。
  - `AppStore` 中引用旧 API 的地方（`PlanPreview`、`RestorePreview`、`RunJob` 里的 `JobCommand`）先临时改为调用新 API，能编译即可：host 用 `"localhost"`，repo 参数用 `["-r", repo.Uri]`。后续任务会替换。

- [ ] **Step 4: 运行测试** `dotnet test`，预期全部通过。`AppStoreTests` 中断言旧预览格式的两个测试，按新格式更新断言。

- [ ] **Step 5: 提交** `git commit -am "feat: build restic argument lists and render previews from them"`

---

### Task 3: restic JSON 输出解析

**Files:**
- Create: `src/RestDeck/Services/ResticJson.cs`
- Test: `tests/RestDeck.Tests/ResticJsonTests.cs`

**Interfaces:**
- Produces:
  - `abstract record ResticMessage`，以及子类型：
    - `ResticStatus(double PercentDone, double SecondsElapsed, double? SecondsRemaining, long BytesDone, long TotalBytes, string? CurrentFile)`：恢复时 `BytesDone` 取 `bytes_restored`；字段缺失时取 0 或 null。
    - `ResticSummary(int FilesNew, int FilesChanged, int FilesUnmodified, int DirsNew, int DirsChanged, int DirsUnmodified, long DataAdded, long DataAddedPacked, long TotalFilesProcessed, long TotalBytesProcessed, double TotalDuration, string? SnapshotId)`
    - `ResticRestoreSummary(long TotalFiles, long FilesRestored, long TotalBytes, long BytesRestored)`
    - `ResticError(string Message, string? Item)`
    - `ResticExitError(int Code, string Message)`
  - `static ResticMessage? ResticJson.ParseLine(string line)`：不是 JSON 或类型未知时返回 null。`summary` 消息带 `snapshot_id` 或 `files_new` 时解析为 `ResticSummary`，否则解析为 `ResticRestoreSummary`。
  - `static IReadOnlyList<Snapshot> ParseSnapshots(string json, string repoId)`：`Id` 取 `short_id`；`Time` 用 `Fmt.LocalTime`；`Host` 取 `hostname`；`Size` 取 `Fmt.Bytes(summary.total_bytes_processed)`，没有 summary 时为 `"-"`；`ProcessedBytes` 同上，没有时为 null。按时间从新到旧排序。
  - `static IReadOnlyList<FsEntry> ParseLs(string jsonLines, string dir)`：只取 `message_type == "node"` 的行，并跳过 `path == dir` 的节点（目录本身）。`IsDir` 当 `type == "dir"`；`Perm` 取 `permissions`；`Size` 目录为 `"-"`，文件为 `Fmt.Bytes(size)`；`MTime` 为本地时间 `yyyy-MM-dd HH:mm`。
  - `sealed record RepoStats(long TotalSize, long TotalUncompressedSize, double CompressionSpaceSaving, int SnapshotsCount)`，以及 `static RepoStats ParseStats(string json)`
  - `static int ParseConfigVersion(string json)`

- [ ] **Step 1: 写失败的测试**。fixture 是在 restic 0.20.0 上实际抓到的输出，以字符串常量的形式放在测试文件里：

```csharp
const string StatusLine = """{"message_type":"status","percent_done":0.1168635975,"total_files":1,"total_bytes":400000000,"bytes_done":46745439,"current_files":["/big/f.bin"]}""";
const string SummaryLine = """{"message_type":"summary","files_new":2,"files_changed":0,"files_unmodified":0,"dirs_new":9,"dirs_changed":0,"dirs_unmodified":0,"data_blobs":2,"tree_blobs":10,"data_added":4939,"data_added_packed":3835,"total_files_processed":2,"total_bytes_processed":12,"total_duration":0.740311208,"backup_start":"2026-12-18T23:08:46.268965-08:00","backup_end":"2026-12-18T23:08:47.009283-08:00","snapshot_id":"7cd18ce9a58dc801fba0663954304bf3ba5163574a5c06b3238767c6085890e9"}""";
const string ErrorLine = """{"message_type":"error","error":{"message":"/src2/secret: open src2/secret: permission denied"},"during":"archival","item":"/src2/secret"}""";
const string ExitLine = """{"message_type":"exit_error","code":3,"message":"Warning: at least one source file could not be read"}""";
const string SnapshotsJson = """[{"time":"2026-12-18T23:08:46.268965-08:00","tree":"288a","paths":["/Users/me/src"],"hostname":"h1","username":"me","tags":["restdeck-plan=plan-1","x"],"program_version":"restic 0.20.0","summary":{"files_new":2,"total_files_processed":2,"total_bytes_processed":12},"id":"7cd18ce9a58d","short_id":"7cd18ce9"},{"time":"2026-12-19T01:00:00-08:00","paths":["/Users/me/src"],"hostname":"h1","id":"aaaa","short_id":"aaaa1111"}]""";
const string LsSrc = """
{"time":"2026-12-18T23:08:46-08:00","paths":["/s/src"],"hostname":"h1","id":"7cd1","short_id":"7cd18ce9","message_type":"snapshot","struct_type":"snapshot"}
{"name":"src","type":"dir","path":"/s/src","permissions":"drwxr-xr-x","mtime":"2026-12-18T23:08:42.637766159-08:00","message_type":"node","struct_type":"node"}
{"name":"a.txt","type":"file","path":"/s/src/a.txt","size":6,"permissions":"-rw-r--r--","mtime":"2026-12-18T23:08:42.637824993-08:00","message_type":"node","struct_type":"node"}
{"name":"sub","type":"dir","path":"/s/src/sub","permissions":"drwxr-xr-x","mtime":"2026-12-18T23:08:42.637904911-08:00","message_type":"node","struct_type":"node"}
""";
const string StatsJson = """{"total_size":3343,"total_uncompressed_size":5323,"compression_ratio":1.59,"compression_progress":100,"compression_space_saving":37.19706932181101,"total_blob_count":12,"snapshots_count":1}""";
```

测试用例：
  - `Parses_status`：`Assert.Equal(new ResticStatus(0.1168635975, 0, null, 46745439, 400000000, "/big/f.bin"), ResticJson.ParseLine(StatusLine))`
  - `Parses_backup_summary`：`SnapshotId` 以 `"7cd18ce9"` 开头，`DataAdded == 4939`，`DataAddedPacked == 3835`，`TotalBytesProcessed == 12`
  - `Parses_error_and_exit_error`：`ResticError("/src2/secret: open src2/secret: permission denied", "/src2/secret")`；`ResticExitError(3, ...)`
  - `Restore_summary_with_and_without_fields`：`{"message_type":"summary","total_files":4,"files_restored":4,"total_bytes":12,"bytes_restored":12}` 解析为 `ResticRestoreSummary(4, 4, 12, 12)`；`{"message_type":"summary"}` 解析为 `ResticRestoreSummary(0, 0, 0, 0)`
  - `Non_json_is_null`：`Assert.Null(ResticJson.ParseLine("signal interrupt received, cleaning up"))`
  - `Parses_snapshots_newest_first`：结果 Id 依次为 `["aaaa1111", "7cd18ce9"]`；第二项的 `Tags`、`Size == "12 B"`、`ProcessedBytes == 12`；第一项 `Size == "-"`、`ProcessedBytes == null`；`Time == Fmt.LocalTime(DateTimeOffset.Parse("2026-12-18T23:08:46.268965-08:00"))`
  - `Ls_skips_the_listed_dir_itself`：`ParseLs(LsSrc, "/s/src")` 的 Name 为 `["a.txt", "sub"]`；`sub` 的 `IsDir` 为 true 且 `Size == "-"`；`a.txt` 的 `Size == "6 B"`
  - `Parses_stats_and_config_version`：`ParseStats(StatsJson) == new RepoStats(3343, 5323, 37.19706932181101, 1)`；`ParseConfigVersion("""{"version": 2, "id": "81b3"}""") == 2`

- [ ] **Step 2: 运行确认失败** `dotnet test --filter ResticJsonTests`

- [ ] **Step 3: 用 `System.Text.Json` 的 `JsonDocument` 实现**。所有字段都是可选的。

- [ ] **Step 4: 运行测试** `dotnet test --filter ResticJsonTests`，预期通过。

- [ ] **Step 5: 提交** `git commit -am "feat: parse restic JSON output"`

---

### Task 4: 进程 runner、restic 查找与 SIGINT 停止

**Files:**
- Create: `src/RestDeck/Services/ResticRunner.cs`
- Test: `tests/RestDeck.Tests/ResticRunnerTests.cs`、`tests/RestDeck.Tests/RequiresResticFactAttribute.cs`

**Interfaces:**
- Consumes: `ResticCall`（Task 2）、`RepoConfig`（Task 2/5）
- Produces:
  - `sealed record ResticResult(int ExitCode, string Stdout, string Stderr)`
  - `interface IResticRunner { bool IsAvailable { get; } Task<ResticResult> RunAsync(ResticCall call, RepoConfig repo, Action<string>? onStdoutLine = null, CancellationToken cancel = default); }`
  - `static class ResticExit { const int Ok = 0, Fatal = 1, Incomplete = 3, RepoMissing = 10, LockFailed = 11, WrongPassword = 12, Interrupted = 130; }`
  - `static class ResticLocator { static string? Find(string? configured, string? pathEnv, IReadOnlyList<string>? fallbacks = null); static readonly IReadOnlyList<string> DefaultFallbacks = ["/opt/homebrew/bin/restic", "/usr/local/bin/restic"]; }`
  - `sealed class ProcessResticRunner(Func<string?> configuredPath) : IResticRunner`

- [ ] **Step 1: 写失败的测试**
  - `RequiresResticFactAttribute : FactAttribute`：构造函数中如果 `ResticLocator.Find(null, Environment.GetEnvironmentVariable("PATH"))` 返回 null，就设置 `Skip = "restic not installed"`。
  - 单元测试 `Locator_order`：在临时目录中创建三个带执行权限的假文件 `cfg/restic`、`p/restic`、`fb/restic`。断言：有 configured 时返回 configured；configured 为 null 时返回 PATH 中的那个；PATH 中找不到时返回 fallback；configured 路径不存在时继续按顺序往后找。
  - 集成测试，使用 `[RequiresResticFact]`。仓库与数据都放在 `Path.GetTempPath()` 下的新目录，并设置 `RESTIC_CACHE_DIR`（在传给 runner 的 RepoConfig 之外，通过测试进程的环境变量设置即可）：
    - `Roundtrip_with_space_and_cjk_path`：先 `init`，然后备份 `<tmp>/我的 文件/a.txt`（内容 `"hello"`），每一行 stdout 都能用 `ResticJson.ParseLine` 解析，并且出现了 `ResticSummary`。接着 `snapshots --json --no-lock` 返回 1 个快照，再用 `ls --json --no-lock <id> "<tmp>/我的 文件"` 能列出 `a.txt`。最后 `restore` 到 `<tmp>/out`，`File.ReadAllText(<tmp>/out/<tmp>/我的 文件/a.txt) == "hello"`。
    - `Wrong_password_exit_code_is_12`：用错误密码执行 `cat config --no-lock`，`ExitCode == 12`。
    - `Missing_repo_exit_code_is_10`
    - `Cancel_sends_sigint_and_leaves_no_lock`：备份一个 300MB 的随机文件，收到第一行 stdout 后取消 token。断言 `ExitCode == 130`，且之后执行 `list locks --no-lock` 的 stdout 去掉空白后为空。

- [ ] **Step 2: 运行确认失败** `dotnet test --filter ResticRunnerTests`

- [ ] **Step 3: 实现**
  - `ProcessStartInfo`：每次调用 `RunAsync` 时都重新查找 restic 路径；使用 `ArgumentList`；`UseShellExecute = false`；重定向 stdout 和 stderr，编码为 UTF-8。环境变量按 Global Constraints 设置和删除；`AccessKeyId` 和 `SecretAccessKey` 非空时才设置。
  - 按行异步读取 stdout。传了 `onStdoutLine` 时把每一行交给回调，此时 `ResticResult.Stdout` 为空串；没传时把 stdout 收集起来返回。stderr 始终收集，最多保留末尾 2000 行。
  - 取消：通过 P/Invoke `[DllImport("libc", SetLastError = true)] static extern int kill(int pid, int sig);` 发送 `SIGINT = 2`，然后等待退出，最多 30 秒。超时后调用 `Process.Kill(entireProcessTree: true)`，并在 stderr 末尾追加一行 `RestDeck: restic 未在 30 秒内退出，已强制结束，仓库可能残留锁，请执行 Unlock`。Windows 上直接 Kill。
  - restic 找不到时：`IsAvailable == false`；`RunAsync` 返回 `ResticResult(127, "", "未找到 restic，请先安装：brew install restic")`。

- [ ] **Step 4: 运行测试** `dotnet test --filter ResticRunnerTests`，预期全部通过（本机已安装 restic，不应有跳过）。

- [ ] **Step 5: 提交** `git commit -am "feat: run restic as a child process with SIGINT cancellation"`

---

### Task 5: 本地配置持久化

**Files:**
- Modify: `src/RestDeck/Services/ConfigStore.cs`
- Test: `tests/RestDeck.Tests/ConfigStoreTests.cs`

**Interfaces:**
- Produces:
  - `sealed record RepoConfig(string Id, string Type, string Uri, string Password, string AccessKeyId = "", string SecretAccessKey = "", string SshKeyPath = "")`
  - `sealed record PlanConfig(string Id, string Name, string Repo, IReadOnlyList<string> Paths, IReadOnlyList<string> Excludes, string Cron, Retention Retention, IReadOnlyList<string> Tags)`
  - `sealed record AppConfig(string Host, string? ResticPath, IReadOnlyList<RepoConfig> Repos, IReadOnlyList<PlanConfig> Plans, IReadOnlyList<string> GlobalExcludes)`，带 `static AppConfig Empty(string host)`
  - `interface IConfigStore`：
    - `(AppConfig Config, string? Warning) LoadConfig()`
    - `void SaveConfig(AppConfig config)`
    - `IReadOnlyList<TaskRecord> LoadTasks()`
    - `void SaveTasks(IReadOnlyList<TaskRecord> newestFirst)`
    - `string ExcludeFilePath(string planName)`
    - `string WriteExcludeFile(string planName, IReadOnlyList<string> rules)`：返回绝对路径
  - `sealed class FileConfigStore(string dir) : IConfigStore`：`static string DefaultDir()`、`IDisposable? TryAcquireInstanceLock()`、`const int MaxTasks = 200`、`const int MaxLogLines = 2000`
  - `sealed class MemoryConfigStore(AppConfig? config = null, IReadOnlyList<TaskRecord>? tasks = null) : IConfigStore`：公开 `AppConfig Config`、`IReadOnlyList<TaskRecord> Tasks`、`Dictionary<string, string> ExcludeFiles`；默认 host 为 `"test-host"`；`ExcludeFilePath` 返回 `"/mem/excludes/<slug>.exclude"`

- [ ] **Step 1: 写失败的测试**（每个测试使用新的临时目录）
  - `Missing_file_gives_empty_config_with_machine_host`：`Config == AppConfig.Empty(Dns.GetHostName())`，`Warning == null`
  - `Round_trip_and_permissions`：保存后重新加载，Repos、Plans、GlobalExcludes 中的值相等（用 `Assert.Equivalent`）。`File.GetUnixFileMode(dir/config.json) == UserRead | UserWrite`；目录权限为 `UserRead | UserWrite | UserExecute`
  - `Atomic_write_leaves_no_tmp`：保存后目录中没有 `*.tmp` 文件
  - `Broken_json_is_moved_aside`：写入 `"{ not json"` 后加载，得到空配置，`Warning` 中包含 `config.json.broken-`，原文件已被重命名（对应 Review Focus 5）
  - `Tolerates_missing_fields`：写入 `{"host":"h","repos":[{"id":"r","type":"Local","uri":"/x","password":"p"}],"plans":[{"id":"p1","name":"n","repo":"r","paths":["/a"],"cron":"0 2 * * *","retention":{"last":1,"daily":0,"weekly":0,"monthly":0}}]}`（计划没有 `excludes` 和 `tags`）。加载后 `Plans[0].Excludes` 和 `Tags` 都是空列表，`GlobalExcludes` 也是空列表（对应 Review Focus 5）
  - `Tasks_are_capped`：保存 250 条任务，其中一条日志有 3000 行。重新加载后得到 200 条（最新的那些），该日志只剩末尾 2000 行
  - `Exclude_file_written_under_dir`：`WriteExcludeFile("app config", ["a", "b"])` 返回 `<dir>/excludes/app-config.exclude`，文件内容为 `"a\nb\n"`
  - `Instance_lock_is_exclusive`：第一次获取得到非 null；第二次得到 null；释放第一个之后再获取又得到非 null

- [ ] **Step 2: 运行确认失败** `dotnet test --filter ConfigStoreTests`

- [ ] **Step 3: 实现**
  - JSON 使用 camelCase、缩进格式。`config.json` 和 `tasks.json` 都先写 `*.tmp`，再 `File.Move(overwrite: true)`。新建文件或目录后用 `File.SetUnixFileMode` 设置权限。
  - 加载后把为 null 的列表规范化为空列表。
  - 实例锁：以 `FileShare.None` 打开 `<dir>/instance.lock`。

- [ ] **Step 4: 运行测试** `dotnet test --filter ConfigStoreTests`，预期通过。

- [ ] **Step 5: 提交** `git commit -am "feat: persist config and task history under ~/.config/resticui"`

---

### Task 6: AppStore 基础改造（从配置加载、UI 线程切换、确认弹窗、restic 缺失提示）

**Files:**
- Modify: `src/RestDeck/Services/AppStore.cs`、`src/RestDeck/Services/MockData.cs`、`src/RestDeck/Shell.awaui`、`src/RestDeck/Program.cs`（`RestDeckApp` 默认 Store 的构造方式）、`tools/RestDeck.Preview/Program.cs`、`tests/RestDeck.Tests/UiInteractionTests.cs`、`tests/RestDeck.Tests/AppStoreTests.cs`
- Create: `src/RestDeck/Services/DemoResticRunner.cs`、`src/RestDeck/Dialogs/ConfirmDialog.awaui`、`tests/RestDeck.Tests/FakeResticRunner.cs`、`tests/RestDeck.Tests/StoreFactory.cs`

**Interfaces:**
- Consumes: `IConfigStore`、`MemoryConfigStore`、`AppConfig`（Task 5）；`IResticRunner`（Task 4）
- Produces:
  - `AppStore(IConfigStore configStore, IResticRunner runner, Func<DateTimeOffset>? now = null)`（删除 `Random` 参数；在 Task 7 之前，模拟引擎内部暂用 `Random.Shared`）
  - `Action<Action>? UiPost { get; set; }`；内部方法 `void Ui(Action a)`：`UiPost` 为 null 时直接执行
  - `void Start()`、`State<bool> ResticMissing`、`const string ResticMissingMessage = "未找到 restic，请先安装：brew install restic"`
  - `sealed record ConfirmRequest(string Title, string Message, string ActionLabel, Action OnConfirm)`；`State<ConfirmRequest?> Confirm`；`void RequestConfirm(ConfirmRequest r)`、`void AcceptConfirm()`、`void CancelConfirm()`
  - `string? ResticPathOverride`（等于 `_config.ResticPath`）
  - 内部方法 `void UpdateConfig(Func<AppConfig, AppConfig> change)`：保存配置，然后重建 Repos 和 Plans 的界面状态
  - `MockData.Config()` 返回 `AppConfig`（host 为 `"prod-node-01"`，仓库与计划同现有示例，密码为 `"demo"`）；`MockData.Tasks()` 保留
  - `DemoResticRunner : IResticRunner`：本任务中 `IsAvailable == true`，每次调用都返回 `ResticResult(0, "", "")`
  - 测试辅助 `FakeResticRunner : IResticRunner`：
    - `bool IsAvailable { get; set; } = true`
    - `List<(ResticCall Call, RepoConfig Repo)> Calls`
    - `Func<ResticCall, FakeReply> Respond`，默认返回 `new FakeReply()`
    - `bool Hold`：为 true 时，`RunAsync` 返回挂起的 Task，直到调用 `Release()` 或 token 被取消（取消时以退出码 130 完成）
    - `record FakeReply(int ExitCode = 0, string Stdout = "", string Stderr = "", IReadOnlyList<string>? Lines = null)`：有回调时把 `Lines` 逐行交给 `onStdoutLine`
  - 测试辅助 `StoreFactory.Create(AppConfig? config = null, IReadOnlyList<TaskRecord>? tasks = null)`：返回 `(AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config, FakeScheduler Clock)`，已接好 `Scheduler`、`ClipboardWriter`，`UiPost` 为 null，并已调用 `Start()`。`FakeScheduler` 从 `AppStoreTests` 中移过来。

- [ ] **Step 1: 写失败的测试**（新建 `AppStoreFoundationTests`）
  - `Start_loads_config_and_tasks`：配置中有 1 个仓库 `r1`（Local）、1 个计划 `p1`，再加 1 条 Success 任务。断言 `Repos.Value` 的 Id 为 `["r1"]`、`Plans.Value` 的 Id 为 `["p1"]`、`Tasks.Value.Count == 1`、`SelectedTaskId.Value == null`。
  - `Start_marks_interrupted_running_tasks_failed`：加载的任务中有一条 Running。Start 之后其状态为 `Failed`，`Logs` 以 `"\nRestDeck 在任务运行期间退出"` 结尾。
  - `Missing_restic_is_flagged`：设置 `runner.IsAvailable = false` 后 Start，`ResticMissing.Value` 为 true。
  - `Load_warning_is_toasted`：用一个 `LoadConfig` 返回 warning 的 `MemoryConfigStore` 子类或 lambda 包装，Toast 标题中包含该 warning。
  - `Global_excludes_are_persisted`：编辑并保存后，`config.Config.GlobalExcludes` 等于 `[".DS_Store"]`。
  - `Confirm_runs_action_once`：调用 `RequestConfirm` 后再 `AcceptConfirm`，回调执行一次，`Confirm.Value` 变为 null；`CancelConfirm` 不执行回调。
  - 把 `AppStoreTests` 中的导航、筛选、排除规则、计划保存、浏览器相关测试迁移为使用 `StoreFactory.Create(MockData.Config(), MockData.Tasks())`。快照相关测试暂时直接给 `store.Snapshots.Value = MockData.Snapshots()` 赋值。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - 删除 `Repos`、`Plans`、`Snapshots`、`Tasks` 默认值中对 `MockData` 的引用，改为空列表。`SelectedTaskId` 默认为 null。
  - `Start()` 依次执行：加载配置（有 warning 时弹出 Amber Toast）→ 加载任务并标记中断的任务 → 设置 `ResticMissing` → 重建 Repos 和 Plans。仓库显示字段：`Label = $"{Id} ({Type})"`、`Encryption = "AES-256 + Poly1305"`、`Compression = "-"`、`LastCheck = "从未校验"`、`Loading = true`。计划显示字段：`CronHuman = ResticCli.DescribeCron(cron)`、`Status = "never"`、`LastRun = "从未执行"`、`NextRun = "-"`（Task 10、11 会填入真实值）。
  - `Shell.OnMount`：在 UI 线程上取 `Reactive.CurrentThreadDispatcher`，设置 `Store.UiPost = dispatcher.Post`，然后调用 `Store.Start()`。必须确认 headless 测试中 `Post` 的回调会在 `RunFrame` 时执行，否则改用 `UIHost.Dispatcher`。
  - `Shell` 在 `JobBanner` 上方加一条：`ResticMissing` 为 true 时显示 Arc `Alert`（Warning 色调），文案为 `ResticMissingMessage`。挂载 `<ConfirmDialog Store="@Store" />`。
  - `ConfirmDialog.awaui`：基于 Arc `Dialog`，显示 Title 和 Message，按钮为"取消"和 `ActionLabel`（危险样式）。
  - `RestDeckApp`：`Store` 为 null 时暂用 `new AppStore(new MemoryConfigStore(), new DemoResticRunner())`，Task 14 改为真实实现。Preview 和 UI 测试改为 `new AppStore(new MemoryConfigStore(MockData.Config(), MockData.Tasks()), new DemoResticRunner())`。

- [ ] **Step 4: 运行全部测试** `dotnet test`，预期通过。如果因为数据变化导致 UI 测试中的点击坐标需要调整，先用 Preview 工具截图确认新坐标再修改。

- [ ] **Step 5: 提交** `git commit -am "refactor: load AppStore state from config store; add confirm dialog and restic-missing alert"`

---

### Task 7: 真实任务引擎（队列、进度、停止、持久化）

**Files:**
- Create: `src/RestDeck/Services/AppStore.Jobs.cs`（把 `AppStore` 改为 `partial`）
- Modify: `src/RestDeck/Services/AppStore.cs`（删除模拟引擎与 `MockData.SampleFiles` 的使用）、`src/RestDeck/Components/JobBanner.awaui`、`src/RestDeck/Services/MockData.cs`（删除 `SampleFiles`）
- Test: `tests/RestDeck.Tests/JobEngineTests.cs`（替换 `AppStoreTests` 中 `Backup_job_runs_to_completion_and_creates_snapshot` 和 `Prune_job_frees_space_without_snapshot`）

**Interfaces:**
- Consumes: `ResticCli.Call`、`RepoArgs`（Task 2）；`ResticJson.ParseLine`（Task 3）；`IResticRunner`（Task 4）；`IConfigStore.SaveTasks`（Task 5）
- Produces:
  - `ActiveJob(string TaskId, string Type, string PlanName, string RepoId, int Progress, string CurrentFile, string Stats, bool Indeterminate = false, bool Stopping = false)`
  - `bool RunJob(string type, string planName, string repoId)`：作为手动任务对仓库执行 `restic <type 按空格拆分的参数>`。已有任务在运行时弹出 `"已有任务正在执行中，请稍候"` 并返回 false。
  - `State<int> QueueLength`、`Task WhenIdle()`、`void StopActiveJob()`
  - 内部 API，供 Task 9、10、12 使用：
    - `bool EnqueueJob(JobSpec spec, bool scheduled)`
    - `sealed record JobSpec(string Type, string PlanName, string RepoId, string? PlanId, Func<JobRun, Task<JobStatus>> Body)`
    - `JobRun`：
      - `Task<ResticResult> Restic(ResticCall call, bool json)`：把 `call.Display` 追加到任务的 `Command`（多条用 `\n` 分隔）；json 为 true 时把 status 消息转为进度，summary 和 error 消息转为日志与统计
      - `void Log(string line)`
      - `void SetStats(TaskStats stats, string dataAdded)`
      - `ResticSummary? LastSummary`
      - `CancellationToken Cancel`
  - 任务完成时的 Toast：成功或警告为 `"{type} 任务 ({planName}) 已完成"`（Emerald）；失败为 `"{type} 任务 ({planName}) 失败"`（Amber）；停止为 `"{type} 任务 ({planName}) 已停止"`

- [ ] **Step 1: 写失败的测试**（使用 `StoreFactory` 和 `FakeResticRunner`；仓库 `r1`，密码为 `"s3cret-pw"`）
  - `Manual_job_while_busy_is_rejected`：设置 `runner.Hold = true`，执行 `RunJob("check", "Repository Check", "r1")` 返回 true；第二次返回 false，Toast 中出现忙碌提示，`QueueLength.Value == 0`。
  - `Scheduled_job_while_busy_is_queued`：Hold 状态下 `RunJob` 之后调用 `EnqueueJob(spec, scheduled: true)` 返回 true，`QueueLength.Value == 1`。`Release()` 后 `await store.WhenIdle()`，再 Release 一次，最终两条任务都是 Success，且执行顺序与入队顺序一致。
  - `Backup_progress_summary_and_logs`：`Respond` 对 `backup` 返回 `Lines = [StatusLine, SummaryLine]`。断言 `Tasks.Value[0].Status == Success`；`Stats.FilesNew == 2`；`Stats.ProcessedBytes == 12`；`Stats.AddedPackedBytes == 3835`；`DataAdded == "4.8 KiB"`；`Logs` 包含 `"snapshot 7cd18ce9 saved"`；`Logs` 不包含 `"percent_done"`；`ActiveJob.Value == null`。
  - `Exit_3_is_warning_with_error_items`：`Lines = [ErrorLine, SummaryLine]`，`ExitCode = 3`。状态为 `Warning`，`Logs` 包含 `"permission denied"`。
  - `Failure_is_reported`：`ExitCode = 1`，`Stderr = "Fatal: unable to open repository"`。状态为 `Failed`，`Logs` 包含该 stderr，Toast 中有 `"check 任务 (Repository Check) 失败"`。
  - `Stop_sends_cancel_and_marks_cancelled`：Hold 状态下 `RunJob` 后 `StopActiveJob()`，此时 `ActiveJob.Value!.Stopping` 为 true；等待结束后状态为 `Cancelled`。
  - `Secrets_never_reach_command_or_logs`：任务结束后，`Command` 和 `Logs` 都不包含 `"s3cret-pw"`。
  - `Tasks_are_persisted_on_completion`：`config.Tasks[0].Status == Success`。
  - `Status_flood_does_not_bloat_logs`（Review Focus 3）：输入 10000 行 status 加 1 行 summary，`Logs.Length < 2000`。
  - `Missing_restic_blocks_jobs_with_prompt`：设置 `runner.IsAvailable = false` 后 `RunJob` 返回 false，Toast 中出现 `ResticMissingMessage`，没有新增任务记录（对应设计文档 §5.9"所有需要 restic 的按钮点击时提示"）。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - `EnqueueJob` 先检查 `runner.IsAvailable`：为 false 时弹出 `ResticMissingMessage` Toast 并返回 false。Task 9 的测试连接和保存仓库、Task 12 的浏览器加载也做同样的检查。
  - Body 在后台线程上继续执行（`await` 之后没有同步上下文）。Body 只能通过 `JobRun` 的方法或 `Ui(...)` 修改状态。
  - 用一个 `Queue<(JobSpec, string TaskId)>` 保存排队任务，同一时间只执行一个。
  - 任务开始时插入一条 Running 的 `TaskRecord`（`Time = Fmt.LocalTime(now())`，`Command` 先为空），并设置 `SelectedTaskId` 和 `ActiveJob`；`json == false` 时 `ActiveJob.Indeterminate = true`。
  - runner 的回调运行在后台线程：最新的 status 先存到字段里，距上次刷新超过 250ms 才 `Ui(...)` 更新 `ActiveJob`。`Progress = (int)(PercentDone * 100)`；`Stats = $"{pct}% · {MiB/s:0.0} MiB/s · ETA {Fmt.Eta(remaining)}"`，没有 `SecondsRemaining` 时省略 ETA 部分。
  - 非 JSON 命令的 stdout 全部追加进日志，stderr 都追加进日志。所有日志写入都要按 `MaxLogLines` 截断。
  - `summary` 转为日志 `"Files: {new} new, {changed} changed, {unmodified} unmodified\nAdded to the repository: {Fmt.Bytes(DataAdded)}\nsnapshot {id[..8]} saved"`，并更新统计（`Processed = Fmt.Bytes(TotalBytesProcessed)`）。
  - 结束时根据 Body 返回的状态更新任务的 `Duration`、`Status`，调用 `SaveTasks`，弹出 Toast，清空 `ActiveJob`，然后开始下一个排队任务。Body 抛出异常时，记为 Failed，并把异常消息写入日志。
  - `StopActiveJob`：取消当前任务的 `CancellationTokenSource`，并设置 `ActiveJob.Stopping = true`。
  - `RunJob` 的 Body：执行 `ResticCli.Call(RepoArgs(repo, Home), type.Split(' '))`，`json: false`，并按退出码映射状态：0 → Success，3 → Warning，130 → Cancelled，其他 → Failed。
  - `JobBanner`：`Indeterminate` 时 Progress 显示为不定进度（或者不显示进度条，只保留 ProgressRing）。右侧加一个"停止"按钮（Secondary，Small），`Stopping` 时禁用并显示"正在停止..."。

- [ ] **Step 4: 运行全部测试** `dotnet test`。`UiInteractionTests.Backup_now_runs_a_job_to_completion` 改为：点击后推进若干帧，直到 `ActiveJob` 为 null，然后断言 `Tasks.Value[0].Status == Success`（`DemoResticRunner` 会立即完成）。

- [ ] **Step 5: 提交** `git commit -am "feat: real job engine with queue, live progress, stop and persisted history"`

---

### Task 8: 仓库数据刷新（快照、统计、锁、版本）

**Files:**
- Create: `src/RestDeck/Services/AppStore.Repos.cs`
- Modify: `src/RestDeck/Services/DemoResticRunner.cs`、`src/RestDeck/Views/ReposView.awaui`、`src/RestDeck/Services/AppStore.Jobs.cs`（任务结束后刷新）、`src/RestDeck/Services/AppStore.cs`（`Start` 末尾调用 `_ = RefreshAllAsync()`）
- Test: `tests/RestDeck.Tests/RepoRefreshTests.cs`

**Interfaces:**
- Consumes: `ResticJson.ParseSnapshots`、`ParseStats`、`ParseConfigVersion`（Task 3）
- Produces: `Task RefreshRepoAsync(string repoId)`、`Task RefreshAllAsync()`（按顺序逐个刷新）；内部方法 `string LastCheckText(string repoId)`

- [ ] **Step 1: 写失败的测试**
  - `Refresh_populates_snapshots_and_stats`：`Respond` 根据参数中的子命令返回 Task 3 的 fixture：`cat config` 返回 version 2，`snapshots` 返回 `SnapshotsJson`，`stats` 返回 `StatsJson`，`list locks` 返回空。断言：`Snapshots.Value` 中 r1 的快照为 2 个；仓库的 `SnapshotsCount == 2`、`Compression == "auto (zstd)"`、`Locked == false`、`Loading == false`、`Error == null`；`DedupSizeGB == 3343 / 1e9`（`Math.Round` 到 6 位）；`RawSizeGB == 12 / 1e9`（同 host 和路径的快照只取最新那个的 `ProcessedBytes`，那个快照没有该值时取该组中最新的非空值）。所有调用都带有 `--no-lock`。
  - `Unreachable_repo_shows_error_and_others_still_load`（Review Focus 2）：两个仓库 r1、r2，r1 的 `cat config` 返回退出码 10，r2 正常。断言 r1 的 `Error == "仓库不存在或无法访问"`、`Loading == false`；r2 的 `Error == null`，且 r2 的快照已加载。
  - `Wrong_password_error_text`：退出码 12 时 `Error == "仓库密码错误"`。其他退出码时，`Error` 取 stderr 的第一个非空行。
  - `Locks_mark_repo_locked`：`list locks` 返回 `"3f2a...\n"`，`Locked == true`。
  - `Job_completion_refreshes_its_repo`：`RunJob("check", ...)` 结束后，`Calls` 中出现了该仓库的 `snapshots` 调用。
  - `Last_check_text`：最近一条 r1 的 check 任务为 Success、时间是 2 天前时，`LastCheck == "2 天前 · 通过"`；没有 check 任务时为 `"从未校验"`。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - 刷新不经过任务队列，各条命令依次 `await`，结果通过 `Ui(...)` 写回。版本 1 的仓库 `Compression = "不支持压缩"`。
  - 退出码为 0 但 JSON 解析失败时（例如 runner 返回空串），记为 `Error = "无法解析 restic 输出"`，不能抛出未处理的异常。
  - `StoreFactory.Create` 在 `Start()` 之后执行 `runner.Calls.Clear()`，这样每个测试只看到自己触发的调用。本任务的刷新测试显式调用 `RefreshRepoAsync` 或 `RefreshAllAsync`。`DedupRatio = raw > 0 ? Math.Round(Math.Max(0, 1 - total / raw) * 100, 1) : 0`；`UncompressedGB = TotalUncompressedSize / 1e9`。
  - 某个仓库的快照刷新完成后，替换 `Snapshots` 中属于该仓库的条目，再整体按时间从新到旧排序。
  - `DemoResticRunner` 根据 `MockData` 生成对应 JSON（快照、统计、`local-nvme-archive` 有锁、`ls` 返回 `MockFs`、backup 返回两行 status 加一行 summary），这样 Preview 和 UI 测试都能显示数据。`MockData.Repos()` 中的 GB 数值换算为字节写入 stats。
  - `ReposView`：`Loading` 时显示"加载中"徽标；`Error` 时显示危险色"不可用"徽标，统计区域只显示错误文本；其余保持不变。

- [ ] **Step 4: 运行全部测试** `dotnet test`

- [ ] **Step 5: 提交** `git commit -am "feat: load snapshots, stats and lock state from restic"`

---

### Task 9: 仓库管理（连接/新建、测试、编辑、移除、Check/Prune/Unlock）

**Files:**
- Modify: `src/RestDeck/Services/AppStore.Repos.cs`、`src/RestDeck/Services/AppStore.cs`（删除旧的 `RepoDraft`、`SaveNewRepo`、`DefaultUri`、`TestRepoConnection`、`UnlockRepo`）、`src/RestDeck/Dialogs/RepoDialog.awaui`、`src/RestDeck/Views/ReposView.awaui`
- Test: `tests/RestDeck.Tests/RepoManagementTests.cs`（替换 `AppStoreTests.Repo_lifecycle`）

**Interfaces:**
- Produces:
  - `enum RepoEditorMode { Connect, Create, Edit }`
  - `enum RepoTestState { None, Testing, Ok, Missing, WrongPassword, Failed }`
  - `sealed record RepoDraft(RepoEditorMode Mode, string Name, string Type, string Uri, string AccessKeyId, string SecretAccessKey, string SshKeyPath, string Password, RepoTestState Test, string? Message = null, bool Busy = false)`
  - `void OpenRepoEditor()`（Connect 模式，Type 为 `"S3"`，其他字段为空）、`void OpenRepoEditor(string repoId)`（Edit 模式，从配置填充）
  - `void SetRepoMode(RepoEditorMode mode)`、`void SetRepoType(string type)`（清空 Uri）、`static string UriPlaceholder(string type)`、`const string S3UriHint`
  - `Task TestRepoConnection()`、`Task SaveRepo()`、`void RemoveRepo(string repoId)`
  - `bool CheckRepo(string repoId)`、`bool PruneRepo(string repoId)`、`bool UnlockRepo(string repoId)`

- [ ] **Step 1: 写失败的测试**
  - `Test_connection_maps_exit_codes`：`cat config` 返回 0 加 `{"version":2}` 时，`Test == Ok`、`Message == "连接成功：仓库版本 2"`。返回 10 时：Create 模式 `Message == "仓库不存在，可以新建"`；Connect 模式 `Message == "仓库不存在：请检查地址是否填写正确"`；两者 `Test == Missing`。返回 12 时 `Test == WrongPassword`、`Message == "密码错误"`。返回 1 加 stderr `"Fatal: x\n"` 时 `Test == Failed`、`Message == "Fatal: x"`。
  - `Save_validates_before_calling_restic`：名称为空时 `Message == "请填写仓库名称"`；与已有仓库重名时为 `"仓库名称已存在"`；Uri 为空时为 `"请填写仓库地址"`；密码为空时为 `"请填写仓库密码"`。这几种情况下 `runner.Calls` 都为空。
  - `Connect_saves_only_after_cat_config_succeeds`：返回码为 12 时不保存，弹窗保持打开，显示 `Message`；返回 0 时保存，`config.Config.Repos` 中有该仓库（字段完整），弹窗关闭，Toast 为 `"仓库 {name} 已添加"`。
  - `Create_runs_init`：调用的参数中包含 `"init"`；成功后保存，Toast 为 `"仓库 {name} 已初始化并添加"`；init 失败时显示 stderr 的第一行，不保存。
  - `Edit_keeps_name_and_updates_secrets`：在 Edit 模式下修改密码，`cat config` 成功后配置中的密码被更新，Id 不变。
  - `Remove_is_blocked_by_plans_and_jobs`：有计划引用时，Toast 为 `"仓库 r1 仍被计划 p-name 使用，请先删除这些计划"`，`Confirm.Value == null`。该仓库有任务正在运行时，Toast 为 `"仓库 r1 有任务正在执行或排队，请稍后再试"`。
  - `Remove_after_confirm_drops_config_and_snapshots_only`：确认弹窗的 Message 中包含 `"仓库中的快照和数据不会被删除"`。确认后仓库从配置中移除，`Snapshots.Value` 中不再有 r1 的快照，`SelectedRepo` 若是 r1 则重置为 `"all"`，且没有任何 restic 调用。
  - `Check_prune_unlock_args`：三者的 Calls 参数分别以 `["check", "--read-data-subset=5%"]`、`["prune"]`、`["unlock"]` 结尾。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - `UriPlaceholder`：S3 → `"s3:https://<ACCOUNT_ID>.r2.cloudflarestorage.com/<bucket>"`；Local → `"/Volumes/<disk>/restic"`；SFTP → `"sftp:user@host:/path"`；REST → `"rest:https://host:8000/repo"`。
  - `S3UriHint = "R2: s3:https://<ACCOUNT_ID>.r2.cloudflarestorage.com/<bucket> · B2: s3:https://s3.<region>.backblazeb2.com/<bucket>"`
  - 测试和保存期间设置 `Busy = true`。名称、Uri 在保存前 Trim。
  - `RepoDialog`：Edit 模式之外显示 `SegmentedControl`（"连接已有仓库" / "新建仓库"）；Edit 模式下名称输入框禁用，标题为"编辑仓库: {name}"。S3 的地址输入框 `Description` 显示 `S3UriHint`。根据 `Test` 显示不同色调的 `Alert` 加 `Message`；只有 `Message`（校验错误）时用 Danger 色 Alert。主按钮文案：Connect "连接并保存"、Create "初始化并保存"、Edit "验证并保存"；`Busy` 时按钮禁用，并显示"处理中..."。删除写死的 `"连接成功 (RTT 24ms)"`。
  - `ReposView`：卡片底部增加"编辑""移除"按钮，Check、Prune、Unlock 分别改为调用对应的新方法；顶部说明文案改为 `"管理 Cloudflare R2、Backblaze B2 (S3)、本地硬盘等仓库，支持校验、清理与解锁"`。

- [ ] **Step 4: 运行全部测试** `dotnet test`

- [ ] **Step 5: 提交** `git commit -am "feat: connect, create, edit and remove repositories via restic"`

---

### Task 10: 计划（校验、删除、执行备份并清理、立即备份、保留策略清理、状态）

**Files:**
- Create: `src/RestDeck/Services/AppStore.Plans.cs`（把 `AppStore.cs` 中计划相关代码移过来）
- Modify: `src/RestDeck/Dialogs/PlanDialog.awaui`、`src/RestDeck/Views/PlansView.awaui`、`src/RestDeck/Views/SnapshotsView.awaui`（保留策略清理按钮）
- Test: `tests/RestDeck.Tests/PlanTests.cs`（替换 `AppStoreTests.Save_plan_adds_new_and_replaces_edited` 和 `Plan_preview_uses_repo_uri`）

**Interfaces:**
- Consumes: `ResticCli.Backup`、`ForgetPlan`、`PlanPreview`（Task 2）；`IConfigStore.WriteExcludeFile`、`ExcludeFilePath`（Task 5）；`EnqueueJob`、`JobSpec`、`JobRun`（Task 7）
- Produces:
  - `sealed record PlanDraft(string Id, bool IsNew, string Name, string Repo, string Paths, string Excludes, string Tags, string Cron, int KeepLast, int KeepDaily, int KeepWeekly, int KeepMonthly, string? Error = null)`
  - `void OpenPlanEditor(string? planId = null)`、`void SavePlan()`、`void DeletePlan(string planId)`、`string PlanPreview(PlanDraft d)`
  - `bool RunPlan(string planId, bool scheduled = false)`、`void TriggerQuickBackup()`、`bool CanRunPolicyPrune`、`void RunPolicyPrune()`
  - 内部方法 `void RebuildPlans()`：生成显示用的 `BackupPlan`。`Status` 取值为 `ok`、`warning`、`failed`、`never`（Task 11 会增加 `invalid`）；`LastRun` 为 `Fmt.Relative` 或 `"从未执行"`。

- [ ] **Step 1: 写失败的测试**
  - `New_plan_draft_defaults`：有仓库时 `OpenPlanEditor()` 得到的草稿 `IsNew == true`，Id 以 `"plan-"` 开头，`Name == ""`，`Repo` 为第一个仓库，`Cron == "0 2 * * *"`，保留策略为 5/7/4/12。没有仓库时不打开编辑器，Toast 为 `"请先添加仓库"`。
  - `Save_validation_messages`：依次验证以下 Error：名称为空 `"请填写计划名称"`；与其他计划重名（不区分大小写）`"计划名称已存在"`；仓库不存在 `"请选择目标仓库"`；没有源路径 `"请至少填写一个源路径"`；源路径为 `"docs"` 时 `"源路径必须是绝对路径或以 ~/ 开头：docs"`。无效的 Cron 仍允许保存。
  - `Save_persists_and_delete_confirms`：保存后 `config.Config.Plans` 中有该计划。调用 `DeletePlan` 后，确认弹窗的 Message 中包含 `"已产生的快照会保留"`；确认后计划从配置中移除，Toast 为 `"备份计划 {name} 已删除"`。
  - `Delete_drops_queued_runs`：Hold 一个任务，再以 scheduled 方式排队 p1；删除 p1 后 `QueueLength.Value == 0`。
  - `Run_plan_backs_up_then_forgets_with_plan_tag`：计划路径为 `~/Docs`，`Calls` 依次是 backup（参数中包含 `Path.Combine(ResticCli.Home, "Docs")`、`"restdeck-plan=p1"` 和配置中的 host）和 `forget --tag restdeck-plan=p1 ... --prune`。最终只有一条 `TaskRecord`，`Type == "backup"`，`PlanId == "p1"`，`Command` 包含两行。
  - `Exit_3_skips_forget`：backup 返回 3 时没有 forget 调用，状态为 Warning，`Logs` 包含 `"备份有文件无法读取（退出码 3），本次跳过保留策略清理"`。
  - `Failed_forget_is_warning`：backup 返回 0、forget 返回 1 时，状态为 Warning，`Logs` 包含 forget 的 stderr。
  - `Exclude_file_written_when_needed`：合并后有 6 条规则时，`config.ExcludeFiles` 中出现 `/mem/excludes/<slug>.exclude`，且 backup 参数中带 `--exclude-file`。
  - `Preview_matches_executed_command`：`PlanPreview(draft)` 中包含实际执行时 backup 的 `Display`。
  - `Quick_backup_scope`：SelectedRepo 为 `"all"` 且有 2 个计划时，`TriggerQuickBackup` 执行第 1 个并排队第 2 个（`QueueLength == 1`）；选中某个仓库时只执行属于它的计划；范围内没有计划时 Toast 为 `"当前范围内没有备份计划，请先创建"`。
  - `Policy_prune_requires_single_repo`：SelectedRepo 为 `"all"` 时 `CanRunPolicyPrune == false`，`RunPolicyPrune` 只弹 Toast `"请先在左侧选择一个仓库"`。选中 r1 时，`Calls` 依次为每个计划的 `forget --tag ...`（不带 `--prune`），最后是一次 `prune`。
  - `Plan_status_from_last_task`：最近一次任务为 Failed 时 `Status == "failed"`，`LastRun` 为相对时间文本。
  - `Empty_state_actions_do_not_throw`（Review Focus 4）：在没有任何配置的情况下调用 `TriggerQuickBackup()`、`OpenPlanEditor()`、`RunPolicyPrune()`，都不抛异常。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - 删除 `RepoOrFirst`、`TargetRepo` 中的 `"prod-s3-r2"` 回退。
  - 预览中的 host 取配置中的 Host；排除文件路径使用 `ExcludeFilePath(name)`；路径用 `ExpandHome` 展开。
  - `PlansView`：状态圆点颜色为 ok → success、warning → warning、failed → danger、never → muted（四个完整类名常量）。卡片中增加一行 `上次: {LastRun} · 下次: {NextRun}`；增加"删除"按钮；"立即执行"改为调用 `RunPlan(p.Id)`。
  - `PlanDialog`：标题使用 `IsNew` 判断；有 `Error` 时在底部上方显示 Danger 色的 `Alert`。
  - `SnapshotsView` 的清理按钮在 `!CanRunPolicyPrune` 时禁用，并设置 `title="请先在左侧选择一个仓库"`。

- [ ] **Step 4: 运行全部测试** `dotnet test`

- [ ] **Step 5: 提交** `git commit -am "feat: run plans for real with tag-scoped retention; plan delete and validation"`

---

### Task 11: 定时调度

**Files:**
- Create: `src/RestDeck/Services/CronSchedule.cs`、`src/RestDeck/Services/AppStore.Schedule.cs`
- Modify: `src/RestDeck/RestDeck.csproj`（`<PackageReference Include="Cronos" Version="0.13.0" />`）、`AppStore.Plans.cs`（保存或删除计划时重新计算该计划的下次时间；`RebuildPlans` 填入 `NextRun` 和 `invalid` 状态）、`AppStore.cs`（`Start` 中调用 `ArmScheduler()`）
- Test: `tests/RestDeck.Tests/ScheduleTests.cs`

**Interfaces:**
- Produces:
  - `static class CronSchedule { static DateTimeOffset? Next(string cron, DateTimeOffset after, TimeZoneInfo zone); static bool IsValid(string cron); }`
  - `AppStore.SchedulerTick()`（public，方便测试）、`const int SchedulerIntervalSeconds = 30`、`static readonly TimeSpan MissedWindow = TimeSpan.FromMinutes(2)`

- [ ] **Step 1: 写失败的测试**（`now` 用可变的 `DateTimeOffset` 字段注入；时间按本地时区构造：`Local(2026, 12, 18, 2, 0)`）
  - `Cron_next_and_validity`：`Next("0 2 * * *", Local(18 日 01:00))` 等于 `Local(18 日 02:00)`；`IsValid("0 2 *") == false`；无效时 `Next` 返回 null。
  - `Fires_when_due_within_window`：在 01:59 时 Start，把 now 设为 02:00:20 后调用 `SchedulerTick`，backup 被调用；该计划的 `NextRun` 为 `"12-19 02:00"`。
  - `Missed_slot_after_sleep_is_skipped`：在 01:59 时 Start，now 跳到 02:30 后调用 Tick，没有 backup 调用，`NextRun` 为 `"12-19 02:00"`。
  - `No_catch_up_on_start`：在 03:00 时 Start，再调用 Tick，没有调用；`NextRun` 为 `"12-19 02:00"`。
  - `Busy_scheduled_run_is_queued`：Hold 一个手动任务后到点调用 Tick，`QueueLength.Value == 1`。
  - `Invalid_cron_never_runs`：计划的 `Status == "invalid"`，`NextRun == "Cron 无效"`，Tick 不触发任何调用。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - `Next` 使用 `CronExpression.Parse(cron, CronFormat.Standard).GetNextOccurrence(after, zone)`，解析失败时返回 null。
  - `ArmScheduler`：从 now 开始计算每个计划的下次时间，并通过 `Scheduler` 每 30 秒调用一次 `SchedulerTick`（重复调度）。
  - Tick 中：`now >= due` 时，若 `now - due <= MissedWindow` 就调用 `RunPlan(id, scheduled: true)`，否则跳过；两种情况都会从 now 重新计算下次时间。
  - `NextRun` 显示为 `due.ToLocalTime().ToString("MM-dd HH:mm")`。

- [ ] **Step 4: 运行全部测试** `dotnet test`

- [ ] **Step 5: 提交** `git commit -am "feat: cron scheduler while the app is open, no catch-up"`

---

### Task 12: 快照（Forget、文件浏览、恢复）

**Files:**
- Create: `src/RestDeck/Services/AppStore.Snapshots.cs`（把浏览器、恢复、Forget 相关代码移过来）
- Modify: `src/RestDeck/Dialogs/ExplorerSheet.awaui`、`src/RestDeck/Dialogs/RestoreDialog.awaui`、`src/RestDeck/Views/SnapshotsView.awaui`、`src/RestDeck/Services/MockData.cs`（`MockFs` 只给 `DemoResticRunner` 使用）
- Test: `tests/RestDeck.Tests/SnapshotTests.cs`（替换 `AppStoreTests` 中的浏览器、恢复、Forget 测试）

**Interfaces:**
- Consumes: `ResticJson.ParseLs`、`ParseLine`（Task 3）；`ResticCli.Restore`（Task 2）；`EnqueueJob`（Task 7）
- Produces:
  - `sealed record DirListing(bool Loading, IReadOnlyList<FsEntry> Items, string? Error)`
  - `ExplorerState(string SnapshotId, string CurrentPath, IReadOnlyList<string> Selected, IReadOnlyDictionary<string, DirListing> Dirs)`
  - `DirListing ExplorerListing(string path)`：替换原来的静态方法 `ListDir`
  - `string RestorePreview(RestoreDraft d)`：改为实例方法
  - `const string DefaultRestoreTarget = "~/Downloads/restic-restore"`
  - `ForgetSnapshot(string snapshotId)`：改为先确认，再作为任务执行

- [ ] **Step 1: 写失败的测试**
  - `Explorer_loads_dirs_lazily_and_caches`：`OpenExplorer(id)` 调用了 `ls --json --no-lock <id> /`；`ExplorerListing("/")` 不在加载中，且条目与 fixture 一致。导航到 `/s/src` 会再调用一次 ls；返回 `/` 时不再调用。
  - `Explorer_error_is_shown`：ls 返回 1 加 stderr 时，`ExplorerListing(path).Error` 为 stderr 的第一行。
  - `Explorer_selection_survives_directory_changes`：同原测试 `Explorer_dir_selection_keeps_picks_from_other_dirs`，改用 fixture 数据。
  - `Restore_runs_with_expanded_target_and_includes`：`OpenRestore(id, "/s/src/a.txt, /s/src/sub")` 后，`Restore.Value.Target == DefaultRestoreTarget`。`ExecuteRestore()` 的 Calls 参数中包含 `Path.Combine(ResticCli.Home, "Downloads/restic-restore")`、两个 `--include` 和 `--json`；任务 `Type == "restore"`；`RestorePreview` 与执行时的 `Display` 相同；restore summary 写成日志 `"恢复完成：4/4 个文件，12 B"`。
  - `Forget_asks_then_runs_and_refreshes`：调用后确认弹窗的 Message 中包含 `"执行 Prune 后才会回收"`；确认后 Calls 中有 `forget <id>`（不带 `--prune`）；成功后 Toast 为 `"快照 {id} 已标记移除 (Forget)"`，并且有一次 snapshots 刷新调用。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**
  - ls 不经过任务队列，结果通过 `Ui(...)` 写入 `Explorer.Dirs`。如果写回时浏览器已关闭，或者已经换成另一个快照，就丢弃结果。
  - `ExplorerSheet`：`Loading` 时显示 `ProgressRing`；有 `Error` 时显示 Danger 色 `Alert`。底部的命令文本改为实际执行的 `ls` 命令的 `Display`。
  - 恢复任务使用 `json: true`，进度取 `bytes_restored / total_bytes`。

- [ ] **Step 4: 运行全部测试** `dotnet test`

- [ ] **Step 5: 提交** `git commit -am "feat: browse snapshots, restore and forget through restic"`

---

### Task 13: 概览页真实数据

**Files:**
- Create: `src/RestDeck/Services/AppStore.Overview.cs`
- Modify: `src/RestDeck/Views/OverviewView.awaui`、`src/RestDeck/Services/MockData.cs`（删除 `ChartData`）
- Test: `tests/RestDeck.Tests/OverviewTests.cs`

**Interfaces:**
- Produces:
  - `sealed record ChartBar(string Label, int RawPct, int DedupPct)`
  - `sealed record OverviewSummary(string DedupValue, string DedupDelta, string RawSubtext, int SnapshotTotal, string SnapshotDelta, string LatestSnapshot, string PlanHealthValue, string PlanHealthDelta, string NextRun, string CheckValue, string CheckDelta, string CheckSubtext, IReadOnlyList<ChartBar> Chart)`
  - `OverviewSummary Overview()`：基于当前仓库上下文（`Filtered*`）计算

- [ ] **Step 1: 写失败的测试**
  - `Overview_with_no_data`（Review Focus 4）：`DedupValue == "0.0 GB"`、`DedupDelta == "去重率 -"`、`RawSubtext == "原始数据 0.00 GB · 压缩节省 -"`、`LatestSnapshot == "最新快照: 无"`、`PlanHealthValue == "0 / 0"`、`PlanHealthDelta == "全部正常"`、`NextRun == "下次执行: 无"`、`CheckValue == "从未校验"`、`CheckDelta == "-"`、`CheckSubtext == "建议定期执行 Check"`、`Chart` 为空。
  - `Overview_aggregates_repos`：直接给 `store.Repos.Value` 赋两个 `Repository`（Dedup 1.0/2.0、Raw 10.0/10.0、Uncompressed 2.0/4.0、快照数 3/4）。断言 `DedupValue == "3.0 GB"`、`DedupDelta == "去重率 85.0%"`、`RawSubtext == "原始数据 20.00 GB · 压缩节省 50%"`、`SnapshotTotal == 7`、`SnapshotDelta == "跨 2 个仓库"`。
  - `Plan_health_and_check`：有一个 failed 计划和一个 never 计划时，`PlanHealthValue == "1 / 2"`、`PlanHealthDelta == "1 个异常"`。最近一次 check 为 Failed 时 `CheckValue == "失败"`、`CheckDelta == "发现错误"`。
  - `Chart_uses_last_seven_backups`：有 9 条成功的 backup 任务时，`Chart` 只有 7 项，按时间从旧到新排列。`ProcessedBytes` 最大的那一项 `RawPct == 100`；`Label` 格式为 `"MM/dd"`。

- [ ] **Step 2: 运行确认失败**

- [ ] **Step 3: 实现**，并把 `OverviewView` 中所有写死的文案替换为 `Overview()` 的字段；`Chart` 为空时显示文案 `"暂无备份记录"`。

- [ ] **Step 4: 运行全部测试** `dotnet test`

- [ ] **Step 5: 提交** `git commit -am "feat: overview KPIs and chart from real data"`

---

### Task 14: 应用接线、单实例、退出处理、Preview、README 与端到端验证

**Files:**
- Modify: `src/RestDeck/Program.cs`、`src/RestDeck/Services/AppStore.Jobs.cs`（`Shutdown`）、`tools/RestDeck.Preview/Program.cs`、`tests/RestDeck.Tests/UiInteractionTests.cs`、`README.md`
- Test: `tests/RestDeck.Tests/EndToEndTests.cs`

**Interfaces:**
- Consumes: 前面所有任务
- Produces: `void AppStore.Shutdown()`：取消当前任务，等待最多 10 秒，然后保存任务历史。**注意死锁**：`OnExit` 运行在 UI 线程，而任务的收尾逻辑要经 `UiPost` 回到 UI 线程，所以 `Shutdown` 不能等待"任务收尾完成"。它只能等待 runner 返回的 `Task<ResticResult>`（进程退出），然后在当前线程直接把该任务标记为 Cancelled 并调用 `SaveTasks`。

- [ ] **Step 1: 写失败的端到端测试** `[RequiresResticFact] Real_backup_browse_restore_through_AppStore`
  - 使用 `FileConfigStore(<tmp>/cfg)` 和 `ProcessResticRunner(() => null)` 创建 `AppStore`。`UiPost` 接到测试中的一个单线程泵：一个专用线程从 `BlockingCollection<Action>` 中取出并执行动作。测试中所有对 store 的调用也通过这个泵执行，以满足 `State<T>` 的线程要求。
  - 流程：Create 模式新建 Local 仓库 `<tmp>/repo`（密码 `"pw"`）→ 新建计划，源路径为 `<tmp>/我的 文件` → `RunPlan` → `WhenIdle` → 任务状态为 Success，`Snapshots` 中有 1 条，其 `Tags` 包含 `restdeck-plan=<id>` → 打开浏览器并导航到 `<tmp>/我的 文件`，看到 `a.txt` → 恢复到 `<tmp>/out` → 文件内容一致。
  - 再用新的 `FileConfigStore` 和新的 `AppStore` 重新 Start，验证仓库、计划、任务历史都还在。

- [ ] **Step 2: 运行确认失败，然后实现接线**
  - `Program.Main` 在 `Run` 之前执行：`dir = Environment.GetEnvironmentVariable("RESTDECK_CONFIG_DIR") ?? FileConfigStore.DefaultDir()`，然后 `cfg.TryAcquireInstanceLock()`。获取失败时，用同一个 `AwAppBuilder` 打开一个 420×160 的窗口，内容为 Arc `Alert`："RestDeck 已在运行中，请切换到已打开的窗口。"
  - `RestDeckApp`：`Store` 为 null 时创建 `new AppStore(cfg, new ProcessResticRunner(() => store.ResticPathOverride))`；重写 `OnExit()`，在其中调用 `store.Shutdown()`。
  - Preview 工具：使用 `MemoryConfigStore(MockData.Config(), MockData.Tasks())` 和 `DemoResticRunner`；`+job` 场景直接给 `ActiveJob` 赋值；`+repo` 场景调用 `OpenRepoEditor()`。
  - `UiInteractionTests` 中所有用例在新数据下都要通过（必要时根据 Preview 截图调整坐标）。

- [ ] **Step 3: 运行全部测试** `dotnet test`，预期全部通过，且没有跳过的用例。

- [ ] **Step 4: 生成截图并检查** `dotnet run --project tools/RestDeck.Preview -- <scratch>/shots overview plans+plan snapshots+explorer repos+repo tasks+job`，逐张查看：没有残留的写死文案，新增按钮和状态的样式与 Arc 风格一致。

- [ ] **Step 5: 更新 README**
  - 删除"尚未调用真实的 `restic` 命令"这句话。
  - 新增"配置与数据"一节：配置目录、`RESTDECK_CONFIG_DIR`、明文保存密码的说明、R2 和 B2 的地址模板、"完全磁盘访问权限"的说明、只在程序打开期间执行定时任务。
  - 结构表中加入新增的文件。

- [ ] **Step 6: 手动冒烟测试**：执行 `RESTDECK_CONFIG_DIR=<scratch>/cfg dotnet run --project src/RestDeck`，请用户在界面上走一遍：新建本地仓库 → 新建计划 → 立即执行 → 查看快照 → 浏览 → 恢复 → 停止一个长任务。

- [ ] **Step 7: 提交** `git commit -am "feat: wire real config store and restic runner into the app; docs"`
