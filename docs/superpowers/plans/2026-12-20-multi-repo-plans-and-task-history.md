# 多仓库计划、任务历史管理、复制仓库与输入框修复 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 计划可备份到多个仓库（各仓库独立执行与显示），任务历史可筛选/删除，仓库可复制，并修复输入框、滚动与光标问题。

**Architecture:** `PlanConfig.Repo` → `Repos`；一次计划执行在 `AppStore.Plans` 里拆成每仓库一个 `JobSpec`，任务引擎不变。计划卡片的每仓库状态由 `RebuildPlans` 从任务历史算出。任务历史的筛选、多选与删除状态放在 `AppStore`（新文件 `AppStore.Tasks.cs`），视图只绑定。

**Tech Stack:** .NET 10、AwAUI 0.2.26、AwA.Arc 0.1.17（`MultiSelect`、`Checkbox`、`Select`）、xUnit。

**Spec:** `docs/superpowers/specs/2026-12-20-multi-repo-plans-and-task-history-design.md`

## Global Constraints

- Tailwind 类名写成完整字面量（`Ui.cs` 说明）；字号不低于 14px（`app.css` 已统一）。
- `State<T>` 只在 UI 线程写；后台工作经 `AppStore.Ui`。
- 用户可见文案用中文，沿用现有措辞风格；确认一律走 `RequestConfirm`。
- 每个任务结束时 `dotnet test` 全绿（真实 restic 集成测试在本机可用时一并跑）。
- 不改任务引擎"同一时间只跑一个任务"的语义。

## Review Focus

1. 手工编辑的 config 中计划引用了不存在的仓库：该仓库的任务应记为失败（"仓库 X 不存在"），同计划其他仓库照常执行 → Task 2 测试 `Missing_repo_fails_only_its_own_job`。
2. 两仓库计划执行时用户点"停止"：只停当前仓库的任务，排队的下一个仓库照常开始 → Task 2 测试 `Stopping_one_repo_does_not_cancel_the_next`。
3. 确认框打开期间有新任务开始运行：清空/批量删除执行时重新排除运行中的任务 → Task 3 测试 `Running_task_is_never_deleted`。
4. 删除当前选中的任务记录：详情回落到列表第一条，`SelectedTaskId` 不指向已删记录 → Task 3 测试 `Deleting_selected_task_clears_selection`。
5. 复制名称冲突：`x-copy` 已存在时得到 `x-copy-2` → Task 4 测试 `Copy_name_is_unique`。

---

### Task 1: 配置模型 `Repos` 与旧配置迁移

**Files:**
- Modify: `src/RestDeck/Services/ConfigStore.cs`（`PlanConfig`、`LoadConfig`）
- Modify: 所有 `new PlanConfig(` 调用处（`AppStore.Plans.cs`、`MockData.cs`、`tests/.../ConfigStoreTests.cs`、`QuitHookTests.cs`、`PlanTests.cs` 的 `Plan(...)` helper 等）——本任务只做到编译通过、行为等价（单仓库 = 单元素列表）
- Test: `tests/RestDeck.Tests/ConfigStoreTests.cs`

**Interfaces:**
- Produces: `PlanConfig(string Id, string Name, IReadOnlyList<string> Repos, IReadOnlyList<string> Paths, IReadOnlyList<string> Excludes, string Cron, Retention Retention, IReadOnlyList<string> Tags)`；`[JsonPropertyName("repo")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LegacyRepo { get; init; }`。

- [ ] **Step 1: 测试** `Legacy_repo_field_loads_as_single_repo_list`：写入含 `"repo":"r1"`、无 `repos` 的 config.json → `Plans[0].Repos == ["r1"]`，`LegacyRepo == null`；`SaveConfig` 后文件文本含 `"repos"` 且不含 `"repo":`。`Repos_wins_over_legacy_repo`：两者都有 → 取 `repos`，并去重、去空。
- [ ] **Step 2: 运行确认失败**（编译失败即可）。
- [ ] **Step 3: 实现**：改 `PlanConfig`；`LoadConfig` 中 `Repos = p.Repos 非空 ? Items(p.Repos).Where(非空).Distinct() : (LegacyRepo 非空 ? [LegacyRepo] : [])`，`LegacyRepo = null`。其他代码暂用 `plan.Repos[0]` / `[repo]` 维持旧行为。
- [ ] **Step 4: `dotnet test` 全绿。**
- [ ] **Step 5: Commit** `feat(plans): store plan target repos as a list with legacy repo migration`

### Task 2: 多仓库执行、计划编辑与计划卡片

**Files:**
- Modify: `src/RestDeck/Services/AppStore.Plans.cs`、`AppStore.Jobs.cs`（`JobSpec`、`Begin`、`HasJobForPlan`）、`AppStore.Schedule.cs`、`AppStore.Repos.cs`（`RemoveRepo`/`RemoveBlocker`）、`AppStore.cs`（`FilteredPlans`）、`AppStore.Overview.cs`（计划健康）
- Modify: `src/RestDeck/Models/Models.cs`（`BackupPlan`、新 `PlanRepoStatus`）
- Modify: `src/RestDeck/Views/PlansView.awaui`、`src/RestDeck/Dialogs/PlanDialog.awaui`、`src/RestDeck/Services/MockData.cs`（至少一个两仓库计划及其两条任务）
- Test: `tests/RestDeck.Tests/PlanTests.cs`、`ScheduleTests.cs`、`RepoManagementTests.cs`、`OverviewTests.cs`

**Interfaces:**
- Produces:
  - `PlanDraft`：`string Repo` → `IReadOnlyList<string> Repos`。
  - `record PlanRepoStatus(string RepoId, string Status, string LastRun, string? TaskId, string DataAdded)`；`Status ∈ {"ok","warning","failed","never"}`。
  - `BackupPlan`：`string Repo` → `IReadOnlyList<PlanRepoStatus> Repos`；去掉 `LastRun`；`Status` 为全部仓库中最差的（`invalid` 仍优先）。
  - `AppStore.PlanRows(BackupPlan p) : IReadOnlyList<PlanRepoStatus>`（按 `SelectedRepo` 过滤）；`AppStore.PlanStatusInScope(BackupPlan p) : string`。
  - `JobSpec(..., string? PlanId, Func<...> Body, string? HistoryPlanId = null)`：任务记录的 `PlanId = spec.PlanId ?? spec.HistoryPlanId`；预演用 `HistoryPlanId`。
  - `RunPlan(string planId, bool scheduled = false, string? onlyRepo = null) : bool`；`DryRunPlan(string planId) : bool`；`HasJobForPlan(string planId, string repoId)`。
  - 计划卡片的"执行历史"按钮在 Task 3 中添加。

- [ ] **Step 1: 测试**（`PlanTests`/`ScheduleTests`/`RepoManagementTests`/`OverviewTests`）：
  - `Run_now_queues_one_job_per_repo_in_config_order`：计划 `Repos=[r2,r1]`，config 仓库顺序 r1,r2 → 两条任务按 r1、r2 执行，每条 backup 的 `-r` 对应各自仓库，forget 只在各自仓库。
  - `One_repo_failing_does_not_affect_the_other`：r1 backup 退出码 1 → r1 任务 Failed、无 forget；r2 任务 Success 且执行 forget。
  - `Stopping_one_repo_does_not_cancel_the_next`（Review Focus 2）。
  - `Missing_repo_fails_only_its_own_job`（Review Focus 1）：`Repos=["gone","r1"]` → gone 任务 Failed 日志含"仓库 gone 不存在"，r1 Success。
  - `Queued_job_for_removed_repo_is_cancelled`：排队期间把 r2 从计划中去掉 → r2 任务 Cancelled，日志"计划已不再备份到仓库 r2，任务取消"，未调用 restic。（替换原"目标仓库已更改"测试。）
  - `Scheduled_run_skips_only_the_busy_repo`：r1 的任务在跑时定时到点 → 只为 r2 排队。
  - `Quick_backup_in_repo_scope_runs_only_that_repo`：SelectedRepo=r2 → 只有包含 r2 的计划、只在 r2 上执行。
  - `Plan_card_rows_and_worst_status`：任务历史 r1 Success、r2 Failed → `Repos` 两行状态 ok/failed，`Status=="failed"`；预演任务（Type `backup --dry-run`）不改变行；SelectedRepo=r1 时 `PlanRows` 只有 r1、`PlanStatusInScope=="ok"`。
  - `Dry_run_task_carries_plan_id_but_is_not_a_plan_run`：预演任务记录 `PlanId==plan.Id`；定时到点时不被预演阻塞。
  - `Editor_multi_repo_save_and_validation`：Repos 为空 → "请选择目标仓库"；`Repos=[r2,r1]` 保存后为 `[r1,r2]`；预览含 `# → r1` 与 `# → r2` 两段。
  - `Remove_repo_only_target_is_blocked_shared_target_is_detached`：仓库是某计划唯一目标 → toast 拒绝；只是部分目标 → 确认文案含"将从计划 X 中移除该仓库"，确认后计划 Repos 去掉它。
  - `Overview_plan_health_uses_scope_status`。
- [ ] **Step 2: 运行确认失败。**
- [ ] **Step 3: 实现**（要点）：
  - `RepoOrder(PlanConfig)`：先按 `_config.Repos` 顺序取计划中存在的仓库，再追加计划中但 config 中不存在的 id。`ToConfig(d)` 改为实例方法，`Repos` 按 config 顺序并只保留存在的仓库。
  - `RunPlan`：手动时第一个仓库 `EnqueueJob(scheduled:false)`，失败即返回 false；其余 `scheduled:true`。定时时对每个仓库 `HasJobForPlan(plan.Id, repo)` 为真则跳过该仓库。
  - `PlanJob`：`!plan.Repos.Contains(repoId)` → 日志 + `Cancelled`；其余检查不变；仓库缺失沿用 `RepoMissing` 抛出 → Failed。
  - `RebuildPlans`：每个仓库取 `PlanId==p.Id && Repo==repo && Type==PlanRunType && Status!=Running` 的第一条。`DataAdded` 为该任务的 `DataAdded`。最差顺序：failed > warning > ok > never。
  - `FilteredPlans`：`SelectedRepo=="all" || p.Repos.Any(r => r.RepoId == sel)`。
  - `PlanPreview`：每个仓库一段，以 `# → <id>` 开头，段间空行。
  - `PlanDialog`：`<MultiSelect Options Values="@d.Repos" ValuesChanged MaxVisibleChips="3" IsClearable="false" Size="ControlSize.Small" Class="w-full" Placeholder="选择一个或多个仓库" />`。
  - `PlansView`：去掉标题行 `→ repo` 徽标与"上次"一行；底部按 `Store.PlanRows(p)` 渲染每仓库一行（状态点、仓库名、状态文字 成功/有警告/失败/从未执行、`LastRun`、`新增 {DataAdded}` 或失败时"点击查看日志"）；有 `TaskId` 的行是 `AwAUI.UI.Button`（`cursor-pointer`），点击 `Store.OpenTaskLogs(TaskId)`；左上状态点用 `PlanStatusInScope`。
- [ ] **Step 4: `dotnet test` 全绿；`dotnet run --project tools/RestDeck.Preview -- <scratch> plans plans+plan` 出图并目视检查多仓库卡片与弹窗。**
- [ ] **Step 5: Commit** `feat(plans): back up one plan to multiple repositories`

### Task 3: 任务历史筛选、多选删除、清空与"执行历史"入口

**Files:**
- Create: `src/RestDeck/Services/AppStore.Tasks.cs`
- Modify: `src/RestDeck/Services/AppStore.cs`（`OpenTaskLogs`、`SwitchView` 移至或调用新文件逻辑）、`src/RestDeck/Views/TasksView.awaui`、`src/RestDeck/Views/PlansView.awaui`（"执行历史"按钮）
- Test: `tests/RestDeck.Tests/TaskHistoryTests.cs`（新）

**Interfaces:**
- Produces（`AppStore`）：`State<string> TaskPlanFilter`（"all" 或计划 id）、`State<bool> TaskSelecting`、`State<IReadOnlyList<string>> SelectedTaskIds`；`IReadOnlyList<TaskRecord> TaskHistory()`（`FilteredTasks()` + 计划筛选）；`void OpenPlanHistory(string planId)`；`void OpenTaskLogs(string taskId)`（改）；`void SetTaskSelecting(bool on)`；`void ToggleTaskSelected(string id)`；`void SelectAllTasks()`；`void DeleteTask(string id)`；`void DeleteSelectedTasks()`；`void ClearTaskHistory()`。

- [ ] **Step 1: 测试**（`TaskHistoryTests`）：
  - `Plan_filter_includes_dry_runs_and_combines_with_repo_scope`。
  - `Open_plan_history_sets_filter_and_view`。
  - `Open_task_logs_makes_task_visible`：计划筛选为别的计划、搜索词不匹配 → 跳转后筛选=该任务计划、搜索清空、`SelectedTaskId`=该任务；无计划 id 的任务 → 筛选 "all"；`SelectedRepo` 不变。
  - `Delete_single_asks_then_deletes_and_saves`：确认标题"删除 1 条执行记录？"；接受后 `Tasks` 与 `MemoryConfigStore.Tasks` 都不含它；计划卡片行回落到更早一次。
  - `Clear_deletes_only_filtered_records`。
  - `Select_all_then_delete_selected`：全选只含可删记录；删除后退出多选、已选清空。
  - `Running_task_is_never_deleted`（Review Focus 3）：确认框打开后开始一个任务并把它加入 ids → 接受后运行中的仍在。
  - `Deleting_selected_task_clears_selection`（Review Focus 4）。
  - `Leaving_tasks_view_exits_selection_mode`。
- [ ] **Step 2: 运行确认失败。**
- [ ] **Step 3: 实现**：删除统一走私有 `RemoveTasks(IReadOnlyCollection<string> ids)`（执行时重新排除 `Running`，写 `Tasks`、`SaveTaskHistory()`、`RebuildPlans()`、从 `SelectedTaskIds` 去掉、`SelectedTaskId` 指向已删时置 null，toast "已删除 N 条执行记录"）。确认文案：标题 `删除 {n} 条执行记录？`，正文 `删除后无法恢复。正在运行的任务不会被删除。`，按钮 `删除`；n 为 0 时不弹框，toast "没有可删除的记录"。`SwitchView` 离开 Tasks 时 `SetTaskSelecting(false)`。
  - `TasksView`：标题 `执行历史 ({shown} / {total})` + `选择`/`清空`按钮；下方两个 `Select`（计划：`全部计划` + config 计划；仓库：绑定 `SelectedRepo`，选项同侧栏）；多选模式每行前加 `Checkbox`（运行中的行不显示），点击行切换选中；底部 `全选`、`删除所选 ({n})`、`完成`；详情区标题栏加 `删除`（运行中禁用）。
  - `PlansView`：加"执行历史"按钮 → `Store.OpenPlanHistory(p.Id)`。
- [ ] **Step 4: `dotnet test` 全绿；Preview 出 `tasks` 图目视检查。**
- [ ] **Step 5: Commit** `feat(tasks): filter, multi-select delete and clear task history`

### Task 4: 复制仓库

**Files:**
- Modify: `src/RestDeck/Services/AppStore.Repos.cs`、`src/RestDeck/Dialogs/RepoDialog.awaui`、`src/RestDeck/Views/ReposView.awaui`
- Test: `tests/RestDeck.Tests/RepoManagementTests.cs`

**Interfaces:**
- Produces：`RepoDraft.CopyOf { get; init; } : string?`；`AppStore.OpenRepoCopy(string repoId)`。

- [ ] **Step 1: 测试** `Copy_prefills_every_field_in_create_mode`（S3 与 SFTP 各一：Type、Uri、Endpoint/Bucket/RepoPath、AK/SK、SshKeyPath、Password 与原仓库一致；`Mode==Create`；`Name=="<id>-copy"`；`CopyOf==<id>`）；`Copy_name_is_unique`（Review Focus 5）；`Copy_saves_like_add`（Create 模式调用 `init`，成功后 config 多一个仓库，原仓库不变）。
- [ ] **Step 2: 运行确认失败。**
- [ ] **Step 3: 实现**：`OpenRepoCopy` 参照 `OpenRepoEditor(string)`，`Mode=Create`；名称依次试 `-copy`、`-copy-2`……；对话框标题 `CopyOf` 非空时 `复制仓库: {CopyOf}`；`ReposView` 在"编辑"后加"复制"按钮。
- [ ] **Step 4: `dotnet test` 全绿。**
- [ ] **Step 5: Commit** `feat(repos): duplicate a repository into a prefilled add dialog`

### Task 5: 全局排除规则可滚动

**Files:** Modify `src/RestDeck/Views/GlobalExcludesView.awaui`；Test `tests/RestDeck.Tests/UiInteractionTests.cs`（或新 `InputFixTests.cs`，同样 `[Collection("Application")]` headless 挂载）。

- [ ] **Step 1: 测试** `Global_excludes_textarea_scrolls_with_the_wheel`：Excludes 视图，`GlobalExcludes` 设 120 行；在 textarea 中部发送滚轮事件 → 包裹容器（textarea 的父元素）的滚动偏移 > 0。
- [ ] **Step 2: 运行确认失败。**
- [ ] **Step 3: 实现**（spec §8.1）：外包 `div.flex.min-h-0.flex-1.flex-col.overflow-y-auto`；textarea 类改为 `grow shrink-0 field-sizing-content resize-none ...`。在 `Edit` 中插入点位于末尾时将滚动区滚到底（按 AwAUI 可用 API）。
- [ ] **Step 4: 测试通过；Preview `excludes+globals` 出图目视检查。**
- [ ] **Step 5: Commit** `fix(excludes): make the global excludes editor scrollable`

### Task 6: 对话框输入框可选中文字；只读字段不再发灰

**Files:** Modify `src/RestDeck/Dialogs/PlanDialog.awaui`、`RepoDialog.awaui`、`RestoreDialog.awaui`、`ConfirmDialog.awaui`；Test 同 Task 5 文件。

- [ ] **Step 1: 测试** `Double_click_in_dialog_input_selects_the_word`：打开计划编辑弹窗，标签输入框值 `prod, docker`，在 "docker" 上双击 → 输入元素选区为 "docker"。`Edit_repo_name_and_endpoint_are_read_only_not_disabled`：仓库编辑弹窗中两个输入框未禁用、只读。
- [ ] **Step 2: 运行确认失败。**
- [ ] **Step 3: 实现**（spec §8.2、§8.3）：四个 `DialogContent` 加 `inset-0 m-auto h-fit translate-none`；RepoDialog 两字段改 `ReadOnly="@(d.Mode == RepoEditorMode.Edit)" Disabled="@d.Busy"`。
- [ ] **Step 4: 全部测试通过（现有 UI 测试坐标不受影响）。**
- [ ] **Step 5: Commit** `fix(dialogs): fix text selection in dialog inputs and read-only repo fields`

### Task 7: 手型光标兜底与回归测试

**Files:** Modify `src/RestDeck/Styles/app.css`；Test 同 Task 5 文件。

- [ ] **Step 1: 测试** `Every_clickable_element_shows_the_hand_cursor`：遍历 6 个视图与计划/仓库/恢复/确认弹窗，对每个带点击处理且可见的元素悬停（`HeadlessWindow.Cursor`）：启用 → `CursorShape.Hand`，禁用 → `CursorShape.NotAllowed`。
- [ ] **Step 2: 运行**（预期已通过；作为回归保护）。
- [ ] **Step 3: 实现**（spec §8.4）：`app.css` 加 `@layer base` 兜底规则。
- [ ] **Step 4: 测试通过。**
- [ ] **Step 5: Commit** `style(ui): ensure a pointer cursor on every clickable element`

### Task 8: 文档

**Files:** `README.md`（「配置与数据」中 config.json 的 `repos`、旧 `repo` 自动迁移；「保留策略」按仓库分别执行；任务历史可删除）。

- [ ] **Step 1:** 更新 README 相应段落。
- [ ] **Step 2: Commit** `docs: describe multi-repo plans and task history management`
