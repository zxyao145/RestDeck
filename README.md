# ResticUI 桌面版 (rest-deck)

按 `resticui_restic.html` 设计稿的布局，用 [AwAUI](https://github.com/AwAUI/AwAUI) 0.2.26 + [AwA.Arc](https://github.com/AwAUI/AwA.Arc) 0.1.17（Tailwind v4 + Lucide）实现的 Restic 备份管理桌面程序，视觉采用 Arc 原生风格（Neutral 强调色、Compact 密度）。数据与任务执行沿用设计稿中的示例数据与模拟逻辑，尚未调用真实的 `restic` 命令。

## 运行

```sh
dotnet run --project src/RestDeck              # 启动桌面程序
dotnet run --project src/RestDeck -- --devtools # 同时打开 F12 DevTools
dotnet test                                     # 单元测试 + headless 交互测试
dotnet run --project tools/RestDeck.Preview -- out overview plans+plan snapshots+explorer+dark
                                                # 无窗口渲染 PNG 截图（场景见 tools/RestDeck.Preview/Program.cs）
```

需要 .NET SDK 10（`global.json`）。

## 结构

| 路径 | 内容 |
|---|---|
| `src/RestDeck/Shell.awaui` | 外壳：侧栏 + 顶栏 + 任务横幅 + 视图切换 + 弹窗/抽屉/Toast |
| `src/RestDeck/Views/` | 概览、备份计划、快照与恢复、仓库管理、任务与日志、全局排除规则 |
| `src/RestDeck/Dialogs/` | 计划编辑、恢复、添加仓库弹窗；快照文件浏览抽屉 |
| `src/RestDeck/Services/AppStore.cs` | 全部状态（`State<T>`）与行为，含模拟任务引擎 |
| `src/RestDeck/Services/MockData.cs` | 设计稿示例数据 |
| `src/RestDeck/Services/ResticCli.cs` | 等效 CLI 命令预览、Cron 描述、路径工具 |
| `src/RestDeck/Ui.cs` | 复用的 Tailwind 类名常量（Arc 语义 token） |
| `src/RestDeck/Fonts/` | Inter、JetBrains Mono 静态 TTF（OFL） |

## 排除规则

- 全局规则（左侧菜单「全局设置 → 全局排除规则」页面，改完点保存才生效）和计划规则都是每行一条，`#` 开头为注释，支持 `!` 取反。
- 最终规则 = 全局规则 + 计划规则（全局在前，重复项保留最后一次出现），见 `ResticCli.MergeExcludes`。restic 以最后一条匹配的规则为准，所以计划里可以用 `!pattern` 放行全局排除的内容。
- 合并后不超过 5 条且没有 `!` 时，预览里直接写 `--exclude`；否则写入 `~/.config/resticui/excludes/<计划名>.exclude` 并使用 `--exclude-file`。

## AwAUI 注意事项（本项目踩过的）

- **SDK 10 需要新编译器**：AwAUI.Markup 0.2.26 的 `.awaui` 源生成器依赖 Roslyn 5.12，因此项目引用了 `Microsoft.Net.Compilers.Toolset 5.12.0`。`dotnet watch` 热重载不走这个包，可能不可用。
- **样式表注册顺序**：多张 Tailwind 表里同名同特异性的规则，后注册的赢。项目设了 `AwAUITailwindRegister=false`，在 `RestDeckApp.Initialize` 里先注册 Arc 的表、最后注册应用的表，所以应用里的 `lg:grid-cols-3` 之类不会被 Arc 表里的基础类盖掉；反过来，若应用也用了某个 Arc 组件内部配合响应式变体使用的基础类（如 `DialogFooter` 的 `flex-col-reverse`），那个组件的 `sm:` 变体会输。
- **Arc 语义 token**：`Styles/app.css` 只导入 Tailwind 的 theme + utilities（preflight 由 Arc 提供），并照搬 Arc 的 `@theme inline` 映射，应用里才能写 `bg-surface`、`text-secondary`、`border-border` 等类。
- **`dark:` 跟随主题切换**：`ArcTheme.Apply(t => t.Dark(...))` 会在根上设置 `data-aw-theme` / `data-arc-theme`，`@custom-variant dark` 匹配它们，弹窗、抽屉等 portal 也能同步；侧栏的 `ThemeSwitcher` 自己切主题，再经 `OnToggle` 回写 `Store.Dark`。
- **Arc Table 的行点击**：`OnRowActivated` 只响应回车键，鼠标点击走 `SelectedIndexChanged`（概览页“最近任务”两者都接了）。多选模式下 `SelectedIdsChanged` 只返回当前行集里的选中项，快照浏览器用 `AppStore.SetExplorerDirSelection` 保留其他目录的勾选。
- **`.awaui` 没有 `<button>` 内建元素**：需要原生按钮（侧栏导航、任务列表）时用 `@using UIButton = AwAUI.UI.Button` 起别名；`@code` 里 `Button` 在 `AwA.Arc` 与 `AwAUI.UI` 间有歧义，写 `AwA.Arc.Button`。不要同时 `@using AwAUI.Controls.Primitives`，它也有 `Dialog`。
- **SVG 图标不吃 CSS `fill`**：需要填充的图标（实心播放、半透明填充的文件夹）在 `AppIcons` 里把 fill 写进 SVG。
- **类名需字面量**：Tailwind 在构建期扫描字符串字面量，插值拼出的类名不会生成，因此复用的类放在 `Ui` 常量里。
