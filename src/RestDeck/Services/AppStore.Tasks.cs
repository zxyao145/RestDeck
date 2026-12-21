using System;
using System.Collections.Generic;
using System.Linq;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>The task history page: its plan filter, multi-select, and deleting records.</summary>
public sealed partial class AppStore
{
    /// <summary>The task list's plan filter: "all" or a plan id. It applies to the task list only, not to the overview.</summary>
    public State<string> TaskPlanFilter { get; } = new("all");

    /// <summary>True while the task list shows checkboxes for deleting several records.</summary>
    public State<bool> TaskSelecting { get; } = new(false);

    /// <summary>The checked records, in list order; a running task is never among them.</summary>
    public State<IReadOnlyList<string>> SelectedTaskIds { get; } = new((IReadOnlyList<string>)[]);

    /// <summary>
    /// The task list: the sidebar's repo scope and the header search (<see cref="FilteredTasks"/>), then the plan filter.
    /// A filter naming a plan that is no longer in the config shows every plan, as its dropdown would.
    /// </summary>
    public IReadOnlyList<TaskRecord> TaskHistory()
    {
        string plan = TaskPlanFilter.Value;
        var tasks = FilteredTasks();
        return plan == "all" || _config.Plans.All(p => p.Id != plan) ? tasks : tasks.Where(t => t.PlanId == plan).ToArray();
    }

    /// <summary>"执行历史" on a plan card: the task list with only that plan's runs and dry runs.</summary>
    public void OpenPlanHistory(string planId) => Reactive.Batch(() =>
    {
        SetTaskSelecting(false);
        TaskPlanFilter.Value = planId;
        SwitchView(ViewIds.Tasks);
    });

    /// <summary>
    /// Shows one task's log, making sure the list shows the task: the plan filter becomes its plan (or every plan), and a
    /// search that hides it is cleared. The repo scope is left alone; callers only link to tasks inside it.
    /// </summary>
    public void OpenTaskLogs(string taskId) => Reactive.Batch(() =>
    {
        var task = Tasks.Peek().FirstOrDefault(t => t.Id == taskId);
        if (task is not null)
        {
            string? plan = task.PlanId;
            TaskPlanFilter.Value = plan is not null && _config.Plans.Any(p => p.Id == plan) ? plan : "all";
            if (!MatchQuery(task.SearchText)) SearchQuery.Value = string.Empty;
        }
        SelectedTaskId.Value = taskId;
        SwitchView(ViewIds.Tasks);
    });

    public void SetTaskSelecting(bool on) => Reactive.Batch(() =>
    {
        TaskSelecting.Value = on;
        SelectedTaskIds.Value = [];
    });

    public void ToggleTaskSelected(string taskId)
    {
        if (!TaskSelecting.Peek() || IsRunning(taskId)) return;
        var ids = SelectedTaskIds.Peek();
        var next = ids.Contains(taskId) ? ids.Where(i => i != taskId) : ids.Append(taskId);
        SelectedTaskIds.Value = InListOrder(next.ToHashSet());
    }

    /// <summary>Checks every record the list shows, except a running task.</summary>
    public void SelectAllTasks()
    {
        if (!TaskSelecting.Peek()) return;
        SelectedTaskIds.Value = Deletable(TaskHistory());
    }

    public void DeleteTask(string taskId)
    {
        if (Tasks.Peek().FirstOrDefault(t => t.Id == taskId) is not { Status: not JobStatus.Running } task) return;
        ConfirmDelete([task.Id]);
    }

    /// <summary>The checked records the list still shows; a filter changed after checking may hide some, and those are never deleted.</summary>
    public IReadOnlyList<string> VisibleSelectedTaskIds()
    {
        var shown = TaskHistory().Select(t => t.Id).ToHashSet();
        return SelectedTaskIds.Value.Where(shown.Contains).ToArray();
    }

    public void DeleteSelectedTasks() => ConfirmDelete(VisibleSelectedTaskIds());

    /// <summary>"清空": deletes every record the list shows now (plan filter, repo scope and search), except a running task.</summary>
    public void ClearTaskHistory() => ConfirmDelete(Deletable(TaskHistory()));

    bool IsRunning(string taskId) => Tasks.Peek().Any(t => t.Id == taskId && t.Status == JobStatus.Running);

    static IReadOnlyList<string> Deletable(IEnumerable<TaskRecord> tasks) =>
        tasks.Where(t => t.Status != JobStatus.Running).Select(t => t.Id).ToArray();

    IReadOnlyList<string> InListOrder(IReadOnlySet<string> ids) => Tasks.Peek().Where(t => ids.Contains(t.Id)).Select(t => t.Id).ToArray();

    void ConfirmDelete(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
        {
            Toast("没有可删除的记录", ToastTone.Amber);
            return;
        }
        RequestConfirm(new ConfirmRequest($"删除 {ids.Count} 条执行记录？", "删除后无法恢复。正在运行的任务不会被删除。", "删除",
            () => RemoveTasks(ids.ToHashSet())));
    }

    /// <summary>
    /// Deletes the records and saves the history. A task that is running by now is kept: its job still writes to it. The
    /// plan cards are rebuilt, since a card's latest run may be gone; multi-select ends.
    /// </summary>
    void RemoveTasks(IReadOnlySet<string> ids) => Reactive.Batch(() =>
    {
        var before = Tasks.Peek();
        var kept = before.Where(t => !ids.Contains(t.Id) || t.Status == JobStatus.Running).ToArray();
        int removed = before.Count - kept.Length;
        Tasks.Value = kept;
        if (SelectedTaskId.Peek() is { } sel && kept.All(t => t.Id != sel)) SelectedTaskId.Value = null;
        SetTaskSelecting(false);
        SaveTaskHistory();
        RebuildPlans();
        Toast($"已删除 {removed} 条执行记录", ToastTone.Emerald);
    });
}
