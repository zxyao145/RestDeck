# ResticUI 桌面版 (rest-deck)

按 `resticui_restic.html` 设计稿，用 [AwAUI](https://github.com/AwAUI/AwAUI) 0.2.26（Shadcn + Tailwind v4 + Lucide）实现的 Restic 备份管理桌面程序。数据与任务执行沿用设计稿中的示例数据与模拟逻辑，尚未调用真实的 `restic` 命令。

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
| `src/RestDeck/Ui.cs` | 复用的 Tailwind 类名常量 |
| `src/RestDeck/Fonts/` | Inter、JetBrains Mono 静态 TTF（OFL） |

## 排除规则

- 全局规则（左侧菜单「全局设置 → 全局排除规则」页面，改完点保存才生效）和计划规则都是每行一条，`#` 开头为注释，支持 `!` 取反。
- 最终规则 = 全局规则 + 计划规则（全局在前，重复项保留最后一次出现），见 `ResticCli.MergeExcludes`。restic 以最后一条匹配的规则为准，所以计划里可以用 `!pattern` 放行全局排除的内容。
- 合并后不超过 5 条且没有 `!` 时，预览里直接写 `--exclude`；否则写入 `~/.config/resticui/excludes/<计划名>.exclude` 并使用 `--exclude-file`。

## AwAUI 注意事项（本项目踩过的）

- **SDK 10 需要新编译器**：AwAUI.Markup 0.2.26 的 `.awaui` 源生成器依赖 Roslyn 5.12，因此项目引用了 `Microsoft.Net.Compilers.Toolset 5.12.0`。`dotnet watch` 热重载不走这个包，可能不可用。
- **响应式变体会被 shadcn 样式表覆盖**：应用的 Tailwind 表先于 shadcn 表注册，若 shadcn 表里也有同名基础类（如 `flex-col`、`hidden`、`w-full`），`lg:flex-row`、`md:block` 这类同特异性的媒体查询规则会输。窗口最小宽度为 1024px（即 `lg`），因此这些地方直接写桌面布局。
- **SVG 图标不吃 CSS `fill`**：需要填充的图标（实心播放、浅蓝文件夹）在 `AppIcons` 里把 fill 写进 SVG。
- **`dark:` 跟随主题切换**：`Styles/app.css` 里的 `@custom-variant dark` 让 `dark:` 匹配 `ShadcnTheme.SetDark` 设置的 `data-aw-theme`，弹窗等 portal 也能同步。
- **类名需字面量**：Tailwind 在构建期扫描字符串字面量，插值拼出的类名不会生成，因此复用的类放在 `Ui` 常量里。
