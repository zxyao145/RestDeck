<img src="logo.svg" alt="RestDeck" width="80">

# RestDeck 桌面版

RestDeck 是 [restic](https://restic.net/) 的桌面客户端，支持 macOS、Windows 和 Linux。你可以把同一组目录定时备份到本地磁盘、NAS 和对象存储，查看每个仓库的执行结果，也可以从某次快照里单独恢复一个文件。

[下载安装包](https://github.com/zxyao145/RestDeck/releases) · [首次备份](#首次备份) · [恢复文件](#恢复文件) · [本地开发](#本地开发)

![RestDeck 概览，展示最近七次备份的扫描量与写入量、各仓库占用空间和任务状态](docs/screenshots/overview.png)

## 主要功能

- **仓库管理**　连接或新建本地、S3 兼容、SFTP 和 REST 仓库，查看空间占用，执行校验、清理和解锁。
- **备份计划**　为多个源目录设置 Cron 调度、排除规则、标签和快照保留策略。一个计划可选多个目标仓库，分别记录结果。
- **快照与恢复**　按快照 ID、路径或标签搜索，跨目录勾选文件，预演恢复并选择如何处理同名文件。
- **任务与日志**　按计划或仓库筛选任务，查看进度、文件变化、实际执行的 restic 命令和日志。

## 安装

1. 安装 [restic 命令行工具](https://github.com/restic/restic/releases)，确保终端运行 `restic version` 能看到版本号。macOS 可用 `brew install restic`。项目 CI 使用 restic 0.20.0。
2. 在 [RestDeck Releases](https://github.com/zxyao145/RestDeck/releases) 下载对应平台的文件。macOS Apple Silicon 提供 DMG，Windows x64 提供安装程序和便携 ZIP，Linux x64 提供 AppImage。
3. 启动 RestDeck，检查左下角是否显示 restic 版本号和「已就绪」。如果提示「未找到 restic」，请检查 [配置与数据](#配置与数据) 中的查找路径。

> **请单独保管仓库密码。** RestDeck 将仓库密码和 S3 访问密钥明文写入本机的 `config.json`。请另存一份到密码管理器，避免分享或提交配置文件。如果遗失了唯一的仓库密码，就无法读取已有备份。

## 首次备份

### 1. 添加仓库

打开「仓库管理 → 添加仓库」。第一次试用可以选「新建仓库」和 `Local Directory`，把仓库放在备份源目录之外，例如 `~/restic-demo`。填写仓库名称和加密密码，点击「初始化并保存」。

如果已有 restic 仓库，选「连接已有仓库」，填写原仓库的地址和密码，先「测试连接」，再「连接并保存」。

| 后端 | 地址填写方式 |
| --- | --- |
| Local Directory | 使用绝对路径或以 `~/` 开头的路径。 |
| S3 / Cloudflare R2 / MinIO | 分别填写 Endpoint、Bucket、可选的仓库路径和访问密钥。Endpoint 只填服务地址，例如 `https://<ACCOUNT_ID>.r2.cloudflarestorage.com` 或 `https://s3.<region>.backblazeb2.com`。 |
| SFTP (SSH) | 填写 `sftp:user@host:/path`，可另填 SSH 私钥路径。 |
| REST Server | 填写 `rest:https://host:8000/repo`。 |

![仓库管理页显示 S3、SFTP 和本地仓库的状态与维护操作，连接地址已打码](docs/screenshots/repositories.png)

### 2. 设置备份计划

1. 先看「全局排除规则」。新配置默认排除 `*.log`、`*.exe`、`node_modules/`、`.vscode/` 等文件和目录。若要备份这些内容，调整后点击「保存规则」。完整列表见 [DefaultExcludes.cs](src/RestDeck/Services/DefaultExcludes.cs)。
2. 打开「备份计划 → 新建计划」，填写名称并选择一个或多个仓库。源路径每行一个，使用绝对路径或 `~/` 开头的路径，例如 `~/Documents`。
3. 设置五段式 Cron 表达式，例如 `0 2 * * *` 表示每天本地时间 02:00 执行。按需填写排除规则、逗号分隔的标签，以及最近、每日、每周和每月的快照保留数量。
4. 检查编辑器底部的命令预览，点击「保存计划」，确认卡片上的「下次执行」符合预期。Cron 无效时计划仍可保存，但不会自动运行。

![备份计划卡片展示执行频率、下次执行时间、排除规则、保留策略和各仓库的结果](docs/screenshots/plans.png)

### 3. 先预演，再执行

在计划卡片上点击「预演」，到「任务与日志」查看预计扫描和写入的数据量。预演不会写入仓库，也不会清理旧快照。确认范围后，点击同一卡片上的「立即执行」。完成后，到「快照与恢复」确认新快照的时间和路径。

| 操作 | 执行范围 |
| --- | --- |
| 计划卡片的「立即执行」 | 只运行这一个计划，依次备份到它的所有目标仓库。 |
| 顶部的「立即备份」 | 运行左侧仓库范围内的所有计划。选中单个仓库时只写入该仓库，选中「全部仓库」时会运行所有计划的全部目标。 |

**定时备份需要 RestDeck 保持运行。** 有系统托盘时，关闭窗口会让程序继续在后台运行。左键点击托盘图标可重新打开窗口，右键选择「退出」才会结束程序。没有托盘的桌面环境下，关闭窗口即退出。退出期间错过的计划不会补跑，休眠等原因导致延迟超过两分钟的任务也会跳过。

## 恢复文件

1. 在「快照与恢复」找到目标快照，核对仓库、主机和时间。恢复整个快照可直接点「恢复」。
2. 只取回部分文件时，点「浏览」，勾选文件或目录，再点「恢复选中项」。切换目录会保留之前的勾选。下图只选中了 `grafana.db`。

   ![在深色主题的快照文件浏览器中勾选 grafana.db，准备恢复单个文件](docs/screenshots/snapshot-browser.png)

3. 将目标设为一个新的空目录。默认覆盖策略是 `always`，要跳过已有文件请选择 `never`。勾选「仅演练」后点「开始恢复」，先在日志中检查结果。
4. 确认无误后，再次打开恢复窗口，核对路径与覆盖策略，取消「仅演练」并开始恢复。完成后打开恢复出的文件，确认内容符合预期。

<details>
<summary>查看恢复演练的设置示例</summary>

![恢复对话框已选择跳过现有文件并勾选仅演练，目标目录与对象存储地址已打码](docs/screenshots/restore.png)

</details>

## 查看日志与排查问题

从计划卡片的「执行历史」查看历次运行，或点击某个仓库旁的「查看日志」直接定位该次任务。一个仓库失败不会阻止同一计划继续备份到其他仓库。

![任务与日志页按计划和仓库筛选历史，展示文件统计、执行命令和 restic 输出](docs/screenshots/tasks.png)

- **备份有警告**　先看日志中哪些文件未能读取。macOS 出现 `operation not permitted` 时，检查 RestDeck 或启动它的终端是否有权读取相应目录，必要时检查「完全磁盘访问权限」。若部分文件未能备份，本次会跳过保留策略清理。若警告来自清理失败，本次备份仍已保存。
- **仓库已锁定**　先确认其他设备或进程没有在使用仓库。若任务异常中断后仍有残留锁，可在「仓库管理」中点「解锁」。
- **需要校验仓库**　「校验」调用 `restic check --read-data-subset=5%`，会抽查 5% 的数据。建议首次备份后也实际恢复一个文件。

## 排除规则与快照清理

**排除规则**每行一条，`#` 开头的行是注释。RestDeck 先读取全局规则，再追加计划规则，重复项只保留最后一条。例如，全局排除了 `*.log`，可以在某个计划中添加 `!important.log` 来保留这个文件。规则开头的 `~/` 和 `!~/` 会展开为主目录路径。

**保留策略**只清理带有当前计划标签 `restdeck-plan=<计划 ID>` 的快照。这个前缀由 RestDeck 保留。每个仓库完整备份成功后，才会按已设置的策略运行 `forget --prune`。所有保留数量均为 0 时跳过自动清理。

| 操作 | 对数据的影响 |
| --- | --- |
| 删除计划或移除仓库配置 | 保留仓库中已有的快照。删除计划也会取消该计划尚未开始的排队任务。 |
| 移除快照（Forget） | 删除指定快照，尚未释放的空间可在之后清理。 |
| 仓库管理 → 清理（Prune） | 回收不再被任何快照引用的数据。 |
| 快照与恢复 → 按保留策略清理 | 先在左侧选定一个仓库。逐个应用相关计划的保留策略，最后统一执行 Prune。 |

## 配置与数据

配置目录默认为 `~/.config/restdeck/`，可通过环境变量 `RESTDECK_CONFIG_DIR` 指定其他目录。同一配置目录只能运行一个实例。macOS 和 Linux 下配置目录权限为 `700`，写入的配置和日志文件权限为 `600`。

| 文件 | 用途 |
| --- | --- |
| `config.json` | 仓库、凭据、计划、全局排除规则、可选的 `resticPath`，以及首次启动时记录的备份主机名。解析失败时原文件会改名为 `config.json.broken-<时间>`，程序以空配置启动并提示。 |
| `tasks.json` | 至多 200 条任务记录，每条保留最后 2,000 行日志。可在「任务与日志」中多选删除或清空筛选结果。 |
| `excludes/` | 合并后的规则超过 5 条或含 `!` 取反时，生成供 `--exclude-file` 读取的文件。 |
| `instance.lock` | 避免多个实例同时写入相同配置。 |

RestDeck 依次从 `config.json` 的 `resticPath`、系统 `PATH`、`/opt/homebrew/bin/restic` 和 `/usr/local/bin/restic` 查找可执行文件。运行时通过环境变量传递仓库密码和 S3 密钥。命令预览与日志仍可能包含本地路径、主机名和存储地址，分享前请打码。

<details>
<summary>配置兼容性与后台任务</summary>

- 旧版计划中的单个 `repo` 会在加载时转换为 `repos` 列表，下次保存时写回新格式。手动修改配置时请保留原计划 ID。ID 为空会跳过保留策略，重复或含逗号、空白字符的 ID 会阻止计划执行。
- S3 任务启动时会移除继承的 `AWS_SESSION_TOKEN`、`AWS_SECURITY_TOKEN` 和 `AWS_PROFILE`，避免它们干扰仓库配置中的密钥。
- 到达调度时间时，若同一计划在某个仓库上的任务仍在运行或排队，本次只跳过该仓库。
- macOS 启用菜单栏图标时，关闭窗口会隐藏程序坞图标，`Cmd+Q` 不可用。退出程序会取消排队任务，并最多等待 10 秒让运行中的任务停止。Windows 会直接结束 restic 进程，macOS 和 Linux 会先发送 `SIGINT`。

</details>

## 本地开发

项目使用 .NET 10、[AwAUI](https://github.com/AwAUI/AwAUI) 和 [AwA.Arc](https://github.com/AwAUI/AwA.Arc)。安装符合 [global.json](global.json) 要求的 .NET 10 SDK，并准备好 restic。在仓库根目录运行以下命令。

```sh
dotnet build RestDeck.slnx
dotnet test RestDeck.slnx
dotnet run --project src/RestDeck
```

测试包括单元测试、无窗口交互测试和在临时目录中运行的 restic 集成测试。找不到 restic 时，依赖它的测试会跳过。

### 隔离配置与调试

普通启动会读取日常配置。开发时可用独立的临时目录启动并打开 DevTools，避免改动已有计划。该模式仍调用本机 restic，请使用测试仓库。

```sh
# macOS / Linux
RESTDECK_CONFIG_DIR="$(mktemp -d)" dotnet run --project src/RestDeck -- --devtools
```

```powershell
# Windows PowerShell
$env:RESTDECK_CONFIG_DIR = Join-Path $env:TEMP "restdeck-dev"
dotnet run --project src/RestDeck -- --devtools
```

### 生成界面截图

[RestDeck.Preview](tools/RestDeck.Preview/Program.cs) 使用内存配置和模拟的 restic 输出，无需打开桌面窗口或连接真实仓库。第一个参数是输出目录，后续参数是场景名，`+dark` 切换深色主题。

```sh
dotnet run --project tools/RestDeck.Preview -- out/preview overview repos plans snapshots+explorer+dark snapshots+restore+dark tasks+dark
```

本文截图使用已脱敏的示例数据。预览工具本身不会自动打码，更新截图时请检查源路径、恢复目标、存储地址、命令预览和日志。

### 代码入口

| 位置 | 内容 |
| --- | --- |
| [Program.cs](src/RestDeck/Program.cs)、[Tray.cs](src/RestDeck/Tray.cs) | 启动、单实例锁、托盘和退出处理 |
| [Shell.awaui](src/RestDeck/Shell.awaui)、[Views](src/RestDeck/Views/)、[Dialogs](src/RestDeck/Dialogs/)、[Components](src/RestDeck/Components/) | 导航、页面、弹窗和共享组件 |
| [Services](src/RestDeck/Services/) 下的 `AppStore.*.cs` | 计划、调度、任务队列、仓库管理、快照和恢复 |
| [ResticCli.cs](src/RestDeck/Services/ResticCli.cs)、[ResticRunner.cs](src/RestDeck/Services/ResticRunner.cs)、[ResticJson.cs](src/RestDeck/Services/ResticJson.cs) | 构造命令、执行子进程、解析输出 |
| [ConfigStore.cs](src/RestDeck/Services/ConfigStore.cs) | 配置与历史记录的读写、文件权限和实例锁 |
| [RestDeck.Tests](tests/RestDeck.Tests/) | 业务逻辑、界面交互和真实仓库的端到端测试 |
| [build.yml](.github/workflows/build.yml) | 在三个平台运行测试并打包，推送 `v*` 标签时发布 GitHub Release |

<details>
<summary>AwAUI 开发注意事项</summary>

- **SDK 10 需要新编译器**：AwAUI.Markup 0.2.26 的 `.awaui` 源生成器依赖 Roslyn 5.12，因此项目引用了 `Microsoft.Net.Compilers.Toolset 5.12.0`。`dotnet watch` 热重载不走这个包，可能不可用。
- **样式表注册顺序**：多张 Tailwind 表里同名同特异性的规则，后注册的赢。项目设了 `AwAUITailwindRegister=false`，在 `RestDeckApp.Initialize` 里先注册 Arc 的表、最后注册应用的表，所以应用里的 `lg:grid-cols-3` 之类不会被 Arc 表里的基础类盖掉；反过来，若应用也用了某个 Arc 组件内部配合响应式变体使用的基础类（如 `DialogFooter` 的 `flex-col-reverse`），那个组件的 `sm:` 变体会输。
- **Arc 语义 token**：`Styles/app.css` 只导入 Tailwind 的 theme + utilities（preflight 由 Arc 提供），并照搬 Arc 的 `@theme inline` 映射，应用里才能写 `bg-surface`、`text-secondary`、`border-border` 等类。
- **`dark:` 跟随主题切换**：`ArcTheme.Apply(t => t.Dark(...))` 会在根上设置 `data-aw-theme` / `data-arc-theme`，`@custom-variant dark` 匹配它们，弹窗、抽屉等 portal 也能同步；侧栏的 `ThemeSwitcher` 自己切主题，再经 `OnToggle` 回写 `Store.Dark`。
- **Arc Table 的行点击**：`OnRowActivated` 只响应回车键，鼠标点击走 `SelectedIndexChanged`（概览页“最近任务”两者都接了）。多选模式下 `SelectedIdsChanged` 只返回当前行集里的选中项，快照浏览器用 `AppStore.SetExplorerDirSelection` 保留其他目录的勾选。
- **`.awaui` 没有 `<button>` 内建元素**：需要原生按钮（侧栏导航、任务列表）时用 `@using UIButton = AwAUI.UI.Button` 起别名；`@code` 里 `Button` 在 `AwA.Arc` 与 `AwAUI.UI` 间有歧义，写 `AwA.Arc.Button`。不要同时 `@using AwAUI.Controls.Primitives`，它也有 `Dialog`。
- **SVG 图标不吃 CSS `fill`**：需要填充的图标（实心播放、半透明填充的文件夹）在 `AppIcons` 里把 fill 写进 SVG。
- **类名需字面量**：Tailwind 在构建期扫描字符串字面量，插值拼出的类名不会生成，因此复用的类放在 `Ui` 常量里。

</details>

## 许可证

[MIT](LICENSE)
