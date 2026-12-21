using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class TaskHistoryTests
{
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");
    static readonly RepoConfig R2 = new("r2", "Local", "/tmp/r2", "pw");

    static PlanConfig Plan(string id, params string[] repos) =>
        new(id, id + "-name", repos, ["/src"], [], "0 2 * * *", new Retention(5, 0, 0, 0), []);

    static TaskRecord Task(string id, string? planId, string repo, JobStatus status, string type = "backup") =>
        new(id, type, planId ?? "Repository Check", repo, status, "2026-12-18 02:00:00", "1s", "0 B", "restic " + type,
            new TaskStats(0, 0, 0, 0, "0 B", "0 B"), "", planId);

    /// <summary>Newest first: t5 p2@r1, t4 p1 dry run @r2, t3 p1@r2 failed, t2 check @r1 (no plan), t1 p1@r1.</summary>
    static (AppStore Store, FakeResticRunner Runner, MemoryConfigStore Config) Create()
    {
        var (store, runner, config, _) = StoreFactory.Create(
            new AppConfig("h", null, [R1, R2], [Plan("p1", "r1", "r2"), Plan("p2", "r1")], []),
            [
                Task("t5", "p2", "r1", JobStatus.Success),
                Task("t4", "p1", "r2", JobStatus.Success, "backup --dry-run"),
                Task("t3", "p1", "r2", JobStatus.Failed),
                Task("t2", null, "r1", JobStatus.Success, "check"),
                Task("t1", "p1", "r1", JobStatus.Success),
            ]);
        return (store, runner, config);
    }

    static string[] Ids(IEnumerable<TaskRecord> tasks) => tasks.Select(t => t.Id).ToArray();
    static IEnumerable<string?> Toasts(AppStore s) => s.Toasts.Peek().Select(t => t.Title);

    [Fact]
    public void Plan_filter_includes_dry_runs_and_combines_with_repo_scope()
    {
        var (s, _, _) = Create();
        Assert.Equal("all", s.TaskPlanFilter.Value);
        Assert.Equal(["t5", "t4", "t3", "t2", "t1"], Ids(s.TaskHistory()));

        s.TaskPlanFilter.Value = "p1";
        Assert.Equal(["t4", "t3", "t1"], Ids(s.TaskHistory()));

        s.SelectedRepo.Value = "r2";
        Assert.Equal(["t4", "t3"], Ids(s.TaskHistory()));

        s.TaskPlanFilter.Value = "all";
        Assert.Equal(["t4", "t3"], Ids(s.TaskHistory()));
        Assert.Equal(5, s.Tasks.Value.Count); // filters never drop records
    }

    [Fact]
    public void Plan_filter_does_not_change_the_overview()
    {
        var (s, _, _) = Create();
        s.TaskPlanFilter.Value = "p2";
        Assert.Equal(5, s.FilteredTasks().Count);
    }

    [Fact]
    public void Filter_of_a_deleted_plan_falls_back_to_all_plans()
    {
        var (s, _, _) = Create();
        s.OpenPlanHistory("p2");
        Assert.Equal(["t5"], Ids(s.TaskHistory()));

        s.DeletePlan("p2");
        s.AcceptConfirm();

        Assert.Equal("all", s.TaskPlanFilter.Value);
        Assert.Equal(["t5", "t4", "t3", "t2", "t1"], Ids(s.TaskHistory()));
    }

    [Fact]
    public void Filter_naming_a_plan_no_longer_in_the_config_shows_every_record()
    {
        var (s, _, _) = Create();
        s.TaskPlanFilter.Value = "p2";
        s.UpdateConfig(c => c with { Plans = c.Plans.Where(p => p.Id != "p2").ToArray() }); // gone some other way
        Assert.Equal(5, s.TaskHistory().Count);
    }

    [Fact]
    public async Task A_job_that_starts_while_the_clear_confirmation_is_open_is_kept()
    {
        var (s, runner, _) = Create();
        runner.Hold = true;
        s.ClearTaskHistory();
        Assert.Equal("删除 5 条执行记录？", s.Confirm.Value!.Title);

        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        string running = s.Tasks.Value[0].Id;
        s.AcceptConfirm();

        Assert.Equal([running], Ids(s.Tasks.Value));
        runner.Release();
        await s.WhenIdle();
    }

    [Fact]
    public void Open_plan_history_sets_filter_and_view()
    {
        var (s, _, _) = Create();
        s.SwitchView(ViewIds.Tasks);
        s.SetTaskSelecting(true);

        s.OpenPlanHistory("p2");

        Assert.Equal(ViewIds.Tasks, s.CurrentView.Value);
        Assert.Equal("p2", s.TaskPlanFilter.Value);
        Assert.Equal(["t5"], Ids(s.TaskHistory()));
        Assert.False(s.TaskSelecting.Value);
    }

    [Fact]
    public void Open_task_logs_makes_task_visible()
    {
        var (s, _, _) = Create();
        s.SelectedRepo.Value = "r2";
        s.TaskPlanFilter.Value = "p2";
        s.SearchQuery.Value = "zzz";

        s.OpenTaskLogs("t3");

        Assert.Equal((ViewIds.Tasks, "t3", "p1", "", "r2"),
            (s.CurrentView.Value, s.SelectedTaskId.Value, s.TaskPlanFilter.Value, s.SearchQuery.Value, s.SelectedRepo.Value));
        Assert.Contains("t3", Ids(s.TaskHistory()));

        s.SelectedRepo.Value = "all";
        s.SearchQuery.Value = "check";
        s.OpenTaskLogs("t2"); // no plan: every plan; a search that already shows it stays
        Assert.Equal(("all", "check"), (s.TaskPlanFilter.Value, s.SearchQuery.Value));
    }

    [Fact]
    public void Open_task_logs_of_a_deleted_plan_shows_all_plans()
    {
        var (s, _, _) = Create();
        s.Tasks.Value = [Task("t9", "gone", "r1", JobStatus.Success), .. s.Tasks.Value];
        s.TaskPlanFilter.Value = "p1";
        s.OpenTaskLogs("t9");
        Assert.Equal("all", s.TaskPlanFilter.Value);
        Assert.Contains("t9", Ids(s.TaskHistory()));
    }

    [Fact]
    public void Delete_single_asks_then_deletes_and_saves()
    {
        var (s, _, config) = Create();
        Assert.Equal("failed", s.Plans.Value.Single(p => p.Id == "p1").Repos[1].Status);

        s.DeleteTask("t3");
        Assert.Equal("删除 1 条执行记录？", s.Confirm.Value!.Title);
        Assert.Equal("删除", s.Confirm.Value.ActionLabel);
        Assert.Equal(5, s.Tasks.Value.Count); // nothing happens before the confirmation

        s.AcceptConfirm();
        Assert.Equal(["t5", "t4", "t2", "t1"], Ids(s.Tasks.Value));
        Assert.Equal(["t5", "t4", "t2", "t1"], Ids(config.Tasks));
        Assert.Equal("never", s.Plans.Value.Single(p => p.Id == "p1").Repos[1].Status); // the card falls back (the dry run does not count)
        Assert.Contains("已删除 1 条执行记录", Toasts(s));
    }

    [Fact]
    public void Clear_deletes_only_filtered_records()
    {
        var (s, _, config) = Create();
        s.TaskPlanFilter.Value = "p1";

        s.ClearTaskHistory();
        Assert.Equal("删除 3 条执行记录？", s.Confirm.Value!.Title);
        s.AcceptConfirm();

        Assert.Equal(["t5", "t2"], Ids(s.Tasks.Value));
        Assert.Equal(["t5", "t2"], Ids(config.Tasks));
    }

    [Fact]
    public void Clear_with_nothing_to_delete_says_so()
    {
        var (s, _, _) = Create();
        s.SearchQuery.Value = "no such task";
        s.ClearTaskHistory();
        Assert.Null(s.Confirm.Value);
        Assert.Contains("没有可删除的记录", Toasts(s));
    }

    [Fact]
    public void Select_all_then_delete_selected()
    {
        var (s, _, _) = Create();
        s.SwitchView(ViewIds.Tasks);
        s.TaskPlanFilter.Value = "p1";
        s.SetTaskSelecting(true);

        s.SelectAllTasks();
        Assert.Equal(["t4", "t3", "t1"], s.SelectedTaskIds.Value);
        s.ToggleTaskSelected("t4");
        Assert.Equal(["t3", "t1"], s.SelectedTaskIds.Value);

        s.DeleteSelectedTasks();
        Assert.Equal("删除 2 条执行记录？", s.Confirm.Value!.Title);
        s.AcceptConfirm();

        Assert.Equal(["t5", "t4", "t2"], Ids(s.Tasks.Value));
        Assert.False(s.TaskSelecting.Value);
        Assert.Empty(s.SelectedTaskIds.Value);
    }

    [Fact]
    public void Selected_records_hidden_by_a_filter_are_not_deleted()
    {
        var (s, _, _) = Create();
        s.SwitchView(ViewIds.Tasks);
        s.SetTaskSelecting(true);
        s.ToggleTaskSelected("t1");
        s.ToggleTaskSelected("t5");

        s.TaskPlanFilter.Value = "p2"; // t1 is out of sight now
        Assert.Equal(["t5"], s.VisibleSelectedTaskIds());
        s.DeleteSelectedTasks();
        Assert.Equal("删除 1 条执行记录？", s.Confirm.Value!.Title);
        s.AcceptConfirm();
        Assert.Equal(["t4", "t3", "t2", "t1"], Ids(s.Tasks.Value));
    }

    [Fact]
    public async Task Running_task_is_never_deleted()
    {
        var (s, runner, _) = Create();
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));
        string running = s.Tasks.Value[0].Id;

        s.DeleteTask(running);
        Assert.Null(s.Confirm.Value);

        s.SetTaskSelecting(true);
        s.ToggleTaskSelected(running);
        Assert.Empty(s.SelectedTaskIds.Value);
        s.SelectAllTasks();
        Assert.DoesNotContain(running, s.SelectedTaskIds.Value);

        s.ClearTaskHistory();
        Assert.Equal("删除 5 条执行记录？", s.Confirm.Value!.Title);
        s.AcceptConfirm();
        Assert.Equal([running], Ids(s.Tasks.Value));

        runner.Release();
        await s.WhenIdle();
        Assert.Equal(JobStatus.Success, s.Tasks.Value.Single().Status);
    }

    [Fact]
    public void Deleting_selected_task_clears_selection()
    {
        var (s, _, _) = Create();
        s.SelectedTaskId.Value = "t3";
        s.DeleteTask("t3");
        s.AcceptConfirm();
        Assert.Null(s.SelectedTaskId.Value);

        s.SelectedTaskId.Value = "t1";
        s.DeleteTask("t5");
        s.AcceptConfirm();
        Assert.Equal("t1", s.SelectedTaskId.Value); // another record's deletion keeps the selection
    }

    [Fact]
    public void Leaving_tasks_view_exits_selection_mode()
    {
        var (s, _, _) = Create();
        s.SwitchView(ViewIds.Tasks);
        s.SetTaskSelecting(true);
        s.ToggleTaskSelected("t1");
        Assert.Equal(["t1"], s.SelectedTaskIds.Value);

        s.SwitchView(ViewIds.Plans);
        Assert.False(s.TaskSelecting.Value);
        Assert.Empty(s.SelectedTaskIds.Value);
    }
}
