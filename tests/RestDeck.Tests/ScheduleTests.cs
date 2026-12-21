using System.Globalization;
using RestDeck.Models;
using RestDeck.Services;

namespace RestDeck.Tests;

public class ScheduleTests
{
    static readonly RepoConfig R1 = new("r1", "Local", "/tmp/r1", "pw");

    static DateTimeOffset Local(int y, int mo, int d, int h, int min, int s = 0)
    {
        var dt = new DateTime(y, mo, d, h, min, s, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    static PlanConfig Plan(string id, string cron = "0 2 * * *") =>
        new(id, id, ["r1"], [FixtureHostPath.FromRoot("/src")], [], cron, new Retention(5, 0, 0, 0), []);

    sealed class Clock { public DateTimeOffset Now; }

    static (AppStore Store, FakeResticRunner Runner, Clock Clock) Create(DateTimeOffset start, params PlanConfig[] plans)
    {
        var clock = new Clock { Now = start };
        var (store, runner, _, _) = StoreFactory.Create(new AppConfig("host-a", null, [R1], plans, []), null, () => clock.Now);
        return (store, runner, clock);
    }

    static List<ResticCall> JobCalls(FakeResticRunner runner) =>
        runner.Calls.Where(c => !c.Call.Args.Contains("--no-lock")).Select(c => c.Call).ToList();

    static string NextRun(AppStore s, string id) => s.Plans.Value.Single(p => p.Id == id).NextRun;

    [Fact]
    public void Cron_next_and_validity()
    {
        Assert.Equal(Local(2026, 12, 18, 2, 0), CronSchedule.Next("0 2 * * *", Local(2026, 12, 18, 1, 0), TimeZoneInfo.Local));
        Assert.Equal(Local(2026, 12, 19, 2, 0), CronSchedule.Next("0 2 * * *", Local(2026, 12, 18, 2, 0), TimeZoneInfo.Local));
        Assert.False(CronSchedule.IsValid("0 2 *"));
        Assert.False(CronSchedule.IsValid(""));
        Assert.True(CronSchedule.IsValid("0 2 * * *"));
        Assert.Null(CronSchedule.Next("0 2 *", Local(2026, 12, 18, 1, 0), TimeZoneInfo.Local));
    }

    [Fact]
    public async Task Fires_when_due_within_window()
    {
        var (s, runner, clock) = Create(Local(2026, 12, 18, 1, 59), Plan("p1"));
        Assert.Equal("12-18 02:00", NextRun(s, "p1"));

        clock.Now = Local(2026, 12, 18, 2, 0, 20);
        s.SchedulerTick();
        await s.WhenIdle();

        Assert.Contains(JobCalls(runner), c => c.Args.Contains("backup"));
        Assert.Equal("12-19 02:00", NextRun(s, "p1"));

        s.SchedulerTick(); // the slot is spent: a second tick does not fire it again
        await s.WhenIdle();
        Assert.Single(JobCalls(runner), c => c.Args.Contains("backup"));
    }

    [Fact]
    public async Task Missed_slot_after_sleep_is_skipped()
    {
        var (s, runner, clock) = Create(Local(2026, 12, 18, 1, 59), Plan("p1"));

        clock.Now = Local(2026, 12, 18, 2, 30);
        s.SchedulerTick();
        await s.WhenIdle();

        Assert.Empty(JobCalls(runner));
        Assert.Equal("12-19 02:00", NextRun(s, "p1"));
    }

    [Fact]
    public async Task No_catch_up_on_start()
    {
        var (s, runner, _) = Create(Local(2026, 12, 18, 3, 0), Plan("p1"));

        s.SchedulerTick();
        await s.WhenIdle();

        Assert.Empty(JobCalls(runner));
        Assert.Equal("12-19 02:00", NextRun(s, "p1"));
    }

    [Fact]
    public async Task Busy_scheduled_run_is_queued()
    {
        var (s, runner, clock) = Create(Local(2026, 12, 18, 1, 59), Plan("p1"));
        runner.Hold = true;
        Assert.True(s.RunJob("check", "Repository Check", "r1"));

        clock.Now = Local(2026, 12, 18, 2, 0, 5);
        s.SchedulerTick();

        Assert.Equal(1, s.QueueLength.Value);
        runner.Release(); // the check
        runner.Release(); // the queued backup, once it starts
        runner.Release(); // and its forget
        await s.WhenIdle();
        Assert.Contains(JobCalls(runner), c => c.Args.Contains("backup"));
    }

    static int PlanBackups(FakeResticRunner runner, string planId) =>
        JobCalls(runner).Count(c => c.Args.Contains("backup") && c.Args.Contains(ResticCli.PlanTag(planId)));

    [Fact]
    public async Task Scheduled_run_of_a_plan_that_is_running_is_skipped()
    {
        var (s, runner, clock) = Create(Local(2026, 12, 18, 0, 59), Plan("p1", "0 * * * *"));
        runner.Hold = true;
        Assert.True(s.RunPlan("p1")); // a backup that outlasts the next two hourly slots

        clock.Now = Local(2026, 12, 18, 1, 0, 5);
        s.SchedulerTick();
        clock.Now = Local(2026, 12, 18, 2, 0, 5);
        s.SchedulerTick();
        Assert.Equal(0, s.QueueLength.Value);

        runner.Release(); // the backup
        runner.Release(); // its forget
        await s.WhenIdle();
        Assert.Equal(1, PlanBackups(runner, "p1"));
        Assert.Equal("12-18 03:00", NextRun(s, "p1"));
    }

    [Fact]
    public async Task Scheduled_run_of_a_plan_already_queued_is_not_queued_again()
    {
        var (s, runner, clock) = Create(Local(2026, 12, 18, 0, 59), Plan("p1", "0 * * * *"), Plan("p2", "0 5 * * *"));
        runner.Hold = true;
        Assert.True(s.RunPlan("p2"));

        clock.Now = Local(2026, 12, 18, 1, 0, 5);
        s.SchedulerTick();
        Assert.Equal(1, s.QueueLength.Value);
        clock.Now = Local(2026, 12, 18, 2, 0, 5);
        s.SchedulerTick();
        Assert.Equal(1, s.QueueLength.Value);

        for (int i = 0; i < 4; i++) runner.Release(); // p2's backup and forget, then p1's
        await s.WhenIdle();
        Assert.Equal((1, 1), (PlanBackups(runner, "p1"), PlanBackups(runner, "p2")));
    }

    [Fact]
    public async Task Invalid_cron_never_runs()
    {
        var (s, runner, clock) = Create(Local(2026, 12, 18, 1, 59), Plan("p1", "0 2 *"), Plan("p2", ""));

        Assert.All(s.Plans.Value, p => Assert.Equal(("invalid", "Cron 无效"), (p.Status, p.NextRun)));
        clock.Now = Local(2026, 12, 18, 2, 0, 5);
        s.SchedulerTick();
        await s.WhenIdle();
        Assert.Empty(JobCalls(runner));
    }

    [Fact]
    public void Saving_one_plan_keeps_other_pending_slots()
    {
        var (s, _, clock) = Create(Local(2026, 12, 18, 1, 59), Plan("p1"), Plan("p2", "0 5 * * *"));
        clock.Now = Local(2026, 12, 18, 2, 0, 10); // p1 is due but the tick has not run yet

        s.OpenPlanEditor("p2");
        s.EditPlan(d => d with { Cron = "0 6 * * *" });
        s.SavePlan();

        Assert.Equal("12-18 06:00", NextRun(s, "p2"));
        Assert.Equal("12-18 02:00", NextRun(s, "p1")); // not pushed past its pending slot
    }

    [Fact]
    public void Scheduler_is_armed_at_start_and_repeats()
    {
        var (_, _, _, fake) = StoreFactory.Create(new AppConfig("host-a", null, [R1], [Plan("p1")], []));
        // RunAll returns 0 for an empty queue, 1 when the queue drained after one callback, 2 when that callback queued another.
        Assert.Equal(2, fake.RunAll(1)); // armed at Start, and the tick queued the next one
        Assert.Equal(2, fake.RunAll(1));
    }

    [Fact]
    public void Next_run_uses_invariant_culture()
    {
        var old = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
        try
        {
            var (s, _, _) = Create(Local(2026, 12, 18, 1, 59), Plan("p1"));
            Assert.Equal("12-18 02:00", NextRun(s, "p1"));
        }
        finally { CultureInfo.CurrentCulture = old; }
    }
}
