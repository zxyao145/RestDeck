<img src="logo.svg" alt="RestDeck" width="96">

# RestDeck 桌面版

按 `resticui_restic.html` 设计稿的布局，用 [AwAUI](https://github.com/AwAUI/AwAUI) 0.2.26 + [AwA.Arc](https://github.com/AwAUI/AwA.Arc) 0.1.17（Tailwind v4 + Lucide）实现的 Restic 备份管理桌面程序，视觉采用 Arc 原生风格（Neutral 强调色、Compact 密度）。界面上的每个操作都调用本机的 `restic`；仓库、计划、全局排除规则和任务历史保存在本地配置目录（见「配置与数据」）。

## 运行

```sh
dotnet run --project src/RestDeck              # 启动桌面程序（使用 ~/.config/restdeck）
RESTDECK_CONFIG_DIR=/tmp/restdeck-try dotnet run --project src/RestDeck
                                                # 用另一个配置目录试用，不碰正式配置
dotnet run --project src/RestDeck -- --devtools # 同时打开 F12 DevTools
dotnet test                                     # 单元测试 + headless 交互测试 + 真实 restic 集成测试
dotnet run --project tools/RestDeck.Preview -- out overview plans+plan snapshots+explorer+dark
                                                # 无窗口渲染 PNG 截图，使用示例数据（场景见 tools/RestDeck.Preview/Program.cs）
```

需要 .NET SDK 10（`global.json`）和 restic（`brew install restic`）。集成测试在找不到 restic 时跳过。

## 配置与数据

- **配置目录**：默认 `~/.config/restdeck/`；设置环境变量 `RESTDECK_CONFIG_DIR` 可以换一个目录（空值视为未设置）。目录权限 `700`，文件权限 `600`，每次修改后立即原子写入。
  - `config.json`：仓库、计划、全局排除规则、可选的 restic 路径（`resticPath`），以及首次启动时记录的主机名（备份一律带 `--host <该值>`）。无法解析时改名为 `config.json.broken-<时间>`，以空配置启动并提示。计划的目标仓库保存在 `repos` 列表中；旧版本写的单个 `repo` 字段在读取时自动转成只有一项的列表，下次保存时只写 `repos`。
  - `tasks.json`：任务历史，最多 200 条，每条日志保留末尾 2000 行。可在「任务与日志」中删除单条、多选删除或清空当前筛选出的记录（运行中的任务除外）。
  - `excludes/`：规则较多或含 `!` 时生成的排除规则文件。
  - `instance.lock`：同一个配置目录只能打开一个 RestDeck，第二个实例只显示"RestDeck 已在运行中"提示窗口。
- **密码明文保存**：仓库密码、Access Key、Secret 以明文写在 `config.json` 中（不使用钥匙串），只靠文件权限保护。执行时通过环境变量传给 restic，不出现在命令预览、任务日志和 Toast 中。S3 仓库运行 restic 时会去掉从终端继承的 `AWS_SESSION_TOKEN`、`AWS_SECURITY_TOKEN`、`AWS_PROFILE`，只用仓库自己的 Key。
- **另存一份仓库密码**：`config.json` 是 RestDeck 中密码的唯一副本，丢了密码就无法再读取仓库里的任何备份。请把每个仓库的密码（以及 S3 的 Key）另外保存在密码管理器等可靠的地方。
- **S3 兼容存储的地址模板**（后端类型选 S3）：
  - Cloudflare R2：`s3:https://<ACCOUNT_ID>.r2.cloudflarestorage.com/<bucket>`
  - Backblaze B2：`s3:https://s3.<region>.backblazeb2.com/<bucket>`
- **本地仓库路径**（后端类型选 Local）：必须是绝对路径或以 `~/` 开头，例如 `/Volumes/<磁盘>/restic`、`~/restic-repo`。
- **完全磁盘访问权限**：备份 `~/Documents`、`~/Desktop`、照片库等目录时，macOS 要求给启动 RestDeck 的程序（例如终端）授予"完全磁盘访问权限"。RestDeck 不会申请该权限；缺少权限时 restic 报出的 `operation not permitted` 会完整显示在任务日志里。部分文件读不到时备份以"有警告"结束，并跳过本次保留策略清理。
- **关闭窗口只是隐藏**：RestDeck 常驻托盘（macOS 菜单栏 / Windows 任务栏右下角通知区域）。点窗口的关闭按钮只隐藏窗口（macOS 同时隐藏程序坞图标），正在运行的任务和定时计划照常执行；左键点托盘图标重新打开窗口，右键菜单中的「退出」是退出程序的唯一入口，macOS 的 Cmd+Q 不可用。系统不提供托盘时（部分 Linux 桌面），关闭窗口即退出程序。
- **定时计划只在程序运行期间执行**：退出程序后不再执行；错过的执行时间点（睡眠或程序未打开期间）不补跑；到点时同一计划在某个仓库上的上一次执行仍在运行或排队，本次跳过该仓库，其他仓库照常执行。
- **restic 查找顺序**：`config.json` 中的 `resticPath` → `PATH` → `/opt/homebrew/bin/restic` → `/usr/local/bin/restic`。从 Finder 启动时 `PATH` 很短，靠后两项兜底。
- **退出**：托盘菜单中的「退出」、程序坞中的"退出"、注销或关机处理相同：有任务在运行时，先向 restic 发送 SIGINT，最多等 10 秒让它退出并释放仓库锁，再把该任务记为"已停止"；排队中的任务不再执行。restic 10 秒内仍未退出时程序照常结束，仓库可能残留锁，可在「仓库管理」中执行 Unlock。

## 结构

| 路径 | 内容 |
|---|---|
| `src/RestDeck/Program.cs` | 入口：选择配置目录、单实例锁、创建 `AppStore`、安装托盘、退出时停止运行中的任务 |
| `src/RestDeck/Tray.cs`、`DockIcon.cs` | 托盘图标：关闭窗口改为隐藏，左键打开窗口、右键菜单退出；macOS 程序坞图标随窗口显隐 |
| `src/RestDeck/Shell.awaui` | 外壳：侧栏 + 顶栏 + restic 缺失提示 + 任务横幅 + 视图切换 + 弹窗/抽屉/Toast |
| `src/RestDeck/Views/` | 概览、备份计划、快照与恢复、仓库管理、任务与日志、全局排除规则 |
| `src/RestDeck/Dialogs/` | 计划编辑、恢复、仓库（连接/新建/编辑）、确认弹窗；快照文件浏览抽屉 |
| `src/RestDeck/Components/` | 侧栏、顶栏、任务横幅、状态徽标；第二个实例的提示窗口（`AlreadyRunning.awaui`） |
| `src/RestDeck/Services/AppStore.cs` | 状态（`State<T>`）、配置读写与通用行为 |
| `src/RestDeck/Services/AppStore.*.cs` | `Jobs` 任务队列、进度、停止与退出处理；`Repos` 仓库刷新、增删改与复制；`Plans` 计划（多仓库拆分执行）与保留策略；`Tasks` 任务历史的筛选、多选与删除；`Snapshots` 浏览、恢复与 Forget；`Schedule` 定时调度；`Overview` 概览统计 |
| `src/RestDeck/Services/ConfigStore.cs` | `config.json` / `tasks.json` 持久化与单实例锁（`FileConfigStore`）；内存实现 `MemoryConfigStore` |
| `src/RestDeck/Services/ResticRunner.cs` | 查找 restic、以子进程运行（凭据走环境变量、stdin 关闭）、SIGINT 停止 |
| `src/RestDeck/Services/ResticCli.cs` | restic 参数构造与命令预览、Cron 描述、路径工具 |
| `src/RestDeck/Services/ResticJson.cs` | 解析 restic 的 JSON 输出（进度、汇总、快照、统计、目录列表） |
| `src/RestDeck/Services/CronSchedule.cs` | 用 Cronos 计算下次执行时间 |
| `src/RestDeck/Services/Fmt.cs` | 字节、时长、相对时间等格式化 |
| `src/RestDeck/Services/MockData.cs`、`DemoResticRunner.cs` | 设计稿示例数据与假 restic，只供 Preview 工具和测试使用 |
| `src/RestDeck/Ui.cs` | 复用的 Tailwind 类名常量（Arc 语义 token） |
| `src/RestDeck/Fonts/` | Inter、JetBrains Mono 静态 TTF（OFL） |
| `logo.svg` | 程序 logo：嵌入程序集，用于侧栏品牌标识和窗口/程序坞图标（`AppIcons.Logo`、`AppIcons.LogoBitmap`） |
| `tests/RestDeck.Tests/` | 单元测试、headless 交互测试；`ResticRunnerTests`、`EndToEndTests`、`QuitHookTests` 在临时目录里调用真实 restic（`QuitHookTests` 把测试程序集作为子进程运行，在备份途中调用 `exit()`，模拟 Cmd+Q） |
| `tools/RestDeck.Preview/` | 无窗口截图工具；`icon` 场景导出 1024 px 程序图标（`AppIcons.LogoBitmap`），CI 打包 macOS 时使用 |
| `.github/workflows/build.yml` | CI：macOS / Windows / Linux 上装好固定版本的 restic 跑 `dotnet test`，通过后用 `awaui package` 打包 dmg、安装包 + 便携 zip、AppImage；推送 `v*` tag 时发布 GitHub Release |

## 保留策略

- 一个计划可以备份到多个仓库：每次执行按「仓库管理」中的仓库顺序，为每个仓库排一个独立任务（备份，成功后对该仓库执行保留策略）。某个仓库失败、有警告或被停止，不影响其他仓库；计划卡片按仓库分行显示各自最近一次的结果。
- 计划的每次备份都带标签 `restdeck-plan=<计划 ID>`，保留策略只对带这个标签的快照执行：`restic forget --tag restdeck-plan=<计划 ID> --keep-... --prune`。所以一个计划的策略不会删除其他计划的快照，也不会动用命令行或其他工具做的快照（它们没有这个标签），即使主机和路径相同。
- 前缀 `restdeck-plan=` 保留给 RestDeck：计划的标签不能以它开头。手工编辑 `config.json` 时，计划 ID 为空的计划照常备份但跳过保留策略清理；ID 含逗号、空白或与其他计划重复的计划不会执行。

## 排除规则

- 全局规则（左侧菜单「全局设置 → 全局排除规则」页面，改完点保存才生效）和计划规则都是每行一条，`#` 开头为注释，支持 `!` 取反。
- 最终规则 = 全局规则 + 计划规则（全局在前，重复项保留最后一次出现），见 `ResticCli.MergeExcludes`。restic 以最后一条匹配的规则为准，所以计划里可以用 `!pattern` 放行全局排除的内容。
- 合并后不超过 5 条且没有 `!` 时，预览里直接写 `--exclude`；否则写入 `~/.config/restdeck/excludes/<计划名>.exclude` 并使用 `--exclude-file`。
- restic 不展开排除规则里的 `~`，所以 RestDeck 会把规则开头的 `~/`（包括 `!~/`）换成主目录的绝对路径，预览和实际执行一致。规则中间的 `~` 原样保留。

## AwAUI 注意事项（本项目踩过的）

- **SDK 10 需要新编译器**：AwAUI.Markup 0.2.26 的 `.awaui` 源生成器依赖 Roslyn 5.12，因此项目引用了 `Microsoft.Net.Compilers.Toolset 5.12.0`。`dotnet watch` 热重载不走这个包，可能不可用。
- **样式表注册顺序**：多张 Tailwind 表里同名同特异性的规则，后注册的赢。项目设了 `AwAUITailwindRegister=false`，在 `RestDeckApp.Initialize` 里先注册 Arc 的表、最后注册应用的表，所以应用里的 `lg:grid-cols-3` 之类不会被 Arc 表里的基础类盖掉；反过来，若应用也用了某个 Arc 组件内部配合响应式变体使用的基础类（如 `DialogFooter` 的 `flex-col-reverse`），那个组件的 `sm:` 变体会输。
- **Arc 语义 token**：`Styles/app.css` 只导入 Tailwind 的 theme + utilities（preflight 由 Arc 提供），并照搬 Arc 的 `@theme inline` 映射，应用里才能写 `bg-surface`、`text-secondary`、`border-border` 等类。
- **`dark:` 跟随主题切换**：`ArcTheme.Apply(t => t.Dark(...))` 会在根上设置 `data-aw-theme` / `data-arc-theme`，`@custom-variant dark` 匹配它们，弹窗、抽屉等 portal 也能同步；侧栏的 `ThemeSwitcher` 自己切主题，再经 `OnToggle` 回写 `Store.Dark`。
- **Arc Table 的行点击**：`OnRowActivated` 只响应回车键，鼠标点击走 `SelectedIndexChanged`（概览页“最近任务”两者都接了）。多选模式下 `SelectedIdsChanged` 只返回当前行集里的选中项，快照浏览器用 `AppStore.SetExplorerDirSelection` 保留其他目录的勾选。
- **`.awaui` 没有 `<button>` 内建元素**：需要原生按钮（侧栏导航、任务列表）时用 `@using UIButton = AwAUI.UI.Button` 起别名；`@code` 里 `Button` 在 `AwA.Arc` 与 `AwAUI.UI` 间有歧义，写 `AwA.Arc.Button`。不要同时 `@using AwAUI.Controls.Primitives`，它也有 `Dialog`。
- **SVG 图标不吃 CSS `fill`**：需要填充的图标（实心播放、半透明填充的文件夹）在 `AppIcons` 里把 fill 写进 SVG。
- **类名需字面量**：Tailwind 在构建期扫描字符串字面量，插值拼出的类名不会生成，因此复用的类放在 `Ui` 常量里。
