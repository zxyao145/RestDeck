using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using RestDeck.Models;

namespace RestDeck.Services;

/// <summary>
/// The plan dialog's form. <see cref="Id"/> is fixed when the dialog opens, so the plan tag in the preview is the one the
/// saved plan runs with. <see cref="Error"/> is the last validation failure; the next edit clears it.
/// </summary>
public sealed record PlanDraft(
    string Id, bool IsNew, string Name, string Repo, string Paths, string Excludes, string Tags, string Cron,
    int KeepLast, int KeepDaily, int KeepWeekly, int KeepMonthly, string? Error = null);

/// <summary>A plan's restic calls exactly as a run executes them; the dialog preview renders these same calls.</summary>
internal sealed record PlanCalls(ResticCall Backup, ResticCall? Forget, IReadOnlyList<string> ExcludeRules, string? ExcludeFile);

public sealed partial class AppStore
{
    const string PlanRunType = "backup";
    const string PlanDryRunType = "backup --dry-run";
    const string SkippedForgetMessage = "备份有文件无法读取（退出码 3），本次跳过保留策略清理";
    static readonly string PlanTagPrefix = ResticCli.PlanTag(string.Empty); // "restdeck-plan="

    // ---------------------------------------------------------------- plan cards

    /// <summary>Plan cards from the config; status and last run come from each plan's latest finished task.</summary>
    void RebuildPlans()
    {
        var tasks = Tasks.Peek();
        RefreshSchedule();
        Plans.Value = _config.Plans
            .Select(p =>
            {
                var last = tasks.FirstOrDefault(t => t.PlanId == p.Id && t.Status != JobStatus.Running);
                bool valid = CronSchedule.IsValid(p.Cron);
                return new BackupPlan(p.Id, p.Name, p.Repo, p.Paths, p.Excludes, p.Cron, ResticCli.DescribeCron(p.Cron),
                    p.Retention, p.Tags, valid ? PlanStatus(last) : "invalid", last is null ? "从未执行" : RelativeTime(last.Time), NextRunText(p));
            })
            .ToArray();
    }

    static string PlanStatus(TaskRecord? last) => last?.Status switch
    {
        null => "never",
        JobStatus.Success => "ok",
        JobStatus.Failed => "failed",
        _ => "warning", // exit 3, a failed forget, or stopped by the user
    };

    string RelativeTime(string localTime)
    {
        try { return Fmt.Relative(Fmt.ParseLocalTime(localTime), _now()); }
        catch (FormatException) { return localTime; }
    }

    // ---------------------------------------------------------------- editor

    /// <summary>Opens the editor on a saved plan, or (no id) on a blank plan for the first repo; without a repo there is nothing to back up to.</summary>
    public void OpenPlanEditor(string? planId = null)
    {
        if (planId is not null)
        {
            if (_config.Plans.FirstOrDefault(x => x.Id == planId) is not { } p) return;
            PlanEditor.Value = new PlanDraft(p.Id, false, p.Name, p.Repo, string.Join('\n', p.Paths), string.Join('\n', p.Excludes),
                string.Join(", ", p.Tags), p.Cron, p.Retention.Last, p.Retention.Daily, p.Retention.Weekly, p.Retention.Monthly);
            return;
        }
        if (_config.Repos.Count == 0)
        {
            Toast("请先添加仓库", ToastTone.Amber);
            return;
        }
        PlanEditor.Value = new PlanDraft(NewPlanId(), true, "", _config.Repos[0].Id, "", "", "", "0 2 * * *", 5, 7, 4, 12);
    }

    /// <summary>
    /// <c>plan-&lt;unix ms&gt;</c>, bumped past ids already in use. The id becomes the snapshot tag that scopes the plan's
    /// retention policy, so two plans must never share one, even with a frozen clock.
    /// </summary>
    string NewPlanId()
    {
        string? open = PlanEditor.Peek()?.Id;
        for (long ms = _now().ToUnixTimeMilliseconds(); ; ms++)
        {
            string id = "plan-" + ms;
            if (id != open && _config.Plans.All(p => p.Id != id)) return id;
        }
    }

    /// <summary>Applies the change and drops the last validation message, which may no longer apply.</summary>
    public void EditPlan(Func<PlanDraft, PlanDraft> change)
    {
        if (PlanEditor.Peek() is { } d) PlanEditor.Value = change(d) with { Error = null };
    }

    public IReadOnlyList<string> PlanExcludeRules(PlanDraft d) => ExcludeRulesFor(GlobalExcludes.Value, ResticCli.SplitLines(d.Excludes));

    /// <summary>A plan's final exclude rules (see <see cref="ResticCli.MergeExcludes"/>), with <c>~/</c> expanded as restic will not.</summary>
    static IReadOnlyList<string> ExcludeRulesFor(IEnumerable<string> globalLines, IEnumerable<string> planLines) =>
        ResticCli.MergeExcludes(
            globalLines.Select(r => ResticCli.ExpandExcludeHome(r, ResticCli.Home)),
            planLines.Select(r => ResticCli.ExpandExcludeHome(r, ResticCli.Home)));

    /// <summary>What a run of the draft would execute, from the same calls <see cref="RunPlan"/> builds.</summary>
    public string PlanPreview(PlanDraft d)
    {
        if (_config.Repos.FirstOrDefault(r => r.Id == d.Repo) is not { } repo) return "# 请选择目标仓库";
        var calls = BuildPlanCalls(ToConfig(d), repo);
        return ResticCli.PlanPreview(calls.Backup, calls.Forget, calls.ExcludeRules, calls.ExcludeFile);
    }

    static PlanConfig ToConfig(PlanDraft d) => new(d.Id, d.Name.Trim(), d.Repo, ResticCli.SplitLines(d.Paths), ResticCli.SplitLines(d.Excludes),
        d.Cron.Trim(), new Retention(d.KeepLast, d.KeepDaily, d.KeepWeekly, d.KeepMonthly), ResticCli.SplitCommas(d.Tags));

    /// <summary>Saves a valid draft and closes the dialog; otherwise the dialog stays open with the reason in <see cref="PlanDraft.Error"/>.</summary>
    public void SavePlan()
    {
        if (PlanEditor.Peek() is not { } d) return;
        var plan = ToConfig(d);
        if (ValidatePlan(plan) is { } error)
        {
            PlanEditor.Value = d with { Error = error };
            return;
        }

        Reactive.Batch(() =>
        {
            if (!TryUpdateConfig(cfg => cfg with
            {
                Plans = cfg.Plans.Any(p => p.Id == plan.Id)
                    ? cfg.Plans.Select(p => p.Id == plan.Id ? plan : p).ToArray()
                    : [.. cfg.Plans, plan],
            })) return; // the dialog stays open for a retry
            PlanEditor.Value = null;
            Toast($"备份计划 {plan.Name} 已保存", ToastTone.Emerald);
        });
    }

    /// <summary>Why the plan cannot be saved, or null. An invalid cron is allowed: such a plan is saved but never scheduled.</summary>
    string? ValidatePlan(PlanConfig plan)
    {
        if (plan.Name.Length == 0) return "请填写计划名称";
        if (_config.Plans.Any(p => p.Id != plan.Id && string.Equals(p.Name, plan.Name, StringComparison.OrdinalIgnoreCase))) return "计划名称已存在";
        if (_config.Repos.All(r => r.Id != plan.Repo)) return "请选择目标仓库";
        return PathError(plan.Paths) ?? TagError(plan.Tags);
    }

    /// <summary>restic stores a relative path as given, which later restores cannot match: only absolute and <c>~/</c> paths are accepted.</summary>
    static string? PathError(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "请至少填写一个源路径";
        return paths.FirstOrDefault(p => !ResticCli.IsUsablePath(p)) is { } bad ? $"源路径必须是绝对路径或以 ~/ 开头：{bad}" : null;
    }

    /// <summary>
    /// The plan prefix is reserved: a user tag carrying it would put this plan's snapshots under another plan's retention
    /// policy. restic splits a <c>--tag</c> value on commas and trims the pieces, so every piece is checked.
    /// </summary>
    static string? TagError(IReadOnlyList<string> tags) =>
        tags.SelectMany(t => t.Split(',')).Any(t => t.Trim().StartsWith(PlanTagPrefix, StringComparison.Ordinal))
            ? "标签不能以 restdeck-plan= 开头（该前缀保留给 RestDeck）"
            : null;

    /// <summary>
    /// After confirmation, removes the plan from the config and drops its queued runs. Its snapshots stay in the repo,
    /// and a run already in progress finishes normally.
    /// </summary>
    public void DeletePlan(string planId)
    {
        if (_config.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan) return;
        RequestConfirm(new ConfirmRequest($"删除备份计划 {plan.Name}？",
            "只删除计划配置，已产生的快照会保留；排队中尚未开始的执行会一并取消。", "删除", () =>
            {
                if (!TryUpdateConfig(c => c with { Plans = c.Plans.Where(p => p.Id != planId).ToArray() })) return;
                RemoveQueued(spec => spec.PlanId == planId);
                Toast($"备份计划 {plan.Name} 已删除", ToastTone.Emerald);
            }));
    }

    // ---------------------------------------------------------------- running

    /// <summary>
    /// A plan's backup and forget calls. Both carry the plan tag: the backup adds it and the forget only considers snapshots
    /// that have it, so a plan's policy never removes another plan's snapshots or ones made outside RestDeck.
    /// </summary>
    PlanCalls BuildPlanCalls(PlanConfig plan, RepoConfig repo)
    {
        var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);
        var rules = ExcludeRulesFor(_config.GlobalExcludes, plan.Excludes);
        string? file = ResticCli.NeedsExcludeFile(rules) ? _configStore.ExcludeFilePath(plan.Name) : null;
        var paths = plan.Paths.Select(p => ResticCli.ExpandHome(p, ResticCli.Home)).ToArray();
        return new PlanCalls(
            ResticCli.Backup(repoArgs, _config.Host, plan.Id, paths, rules, file, plan.Tags),
            ResticCli.ForgetPlan(repoArgs, plan.Id, plan.Retention),
            rules, file);
    }

    /// <summary>
    /// True when the plan's scope tag could be another plan's: restic stores <c>--tag "restdeck-plan=p1,x"</c> as
    /// <c>restdeck-plan=p1</c> and <c>x</c>, trims <c>"restdeck-plan=p1 "</c> to <c>restdeck-plan=p1</c>, and two plans
    /// with one id write the same tag. Generated ids never alias; a hand-edited config may hold one that does.
    /// </summary>
    bool AliasesAnotherPlan(PlanConfig plan) =>
        !string.IsNullOrEmpty(plan.Id) && (plan.Id.Contains(',') || plan.Id.Any(char.IsWhiteSpace) || _config.Plans.Count(p => p.Id == plan.Id) > 1);

    /// <summary>
    /// True when the plan's id can scope a forget to the plan's own snapshots. A null or empty id (a plan without "id"
    /// in config.json) cannot: its tag is <c>restdeck-plan=</c> alone, which no valid plan's tag equals.
    /// </summary>
    bool IsForgetScopeSafe(PlanConfig plan) => !string.IsNullOrEmpty(plan.Id) && !AliasesAnotherPlan(plan);

    static string UnsafeScopeMessage(PlanConfig plan) => $"计划 {plan.Name} 的 ID 无效或重复，已跳过保留策略清理";

    /// <summary>
    /// Runs the plan as one job: backup, then the plan's forget --prune only if the backup fully succeeded.
    /// A scheduled run queues behind a running job, and is skipped (no toast) while a run of the same plan runs or waits,
    /// so slots that pass during a long backup never pile up. A manual run is refused while busy.
    /// False when neither started nor queued.
    /// </summary>
    public bool RunPlan(string planId, bool scheduled = false)
    {
        if (_config.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan) return false;
        if (scheduled && HasJobForPlan(plan.Id)) return false;
        return EnqueueJob(new JobSpec(PlanRunType, plan.Name, plan.Repo, plan.Id, run => PlanJob(run, planId, plan.Repo)), scheduled);
    }

    /// <summary>
    /// "预演执行": the plan's backup with --dry-run as a manual job, refused while busy. It writes nothing to the repo and skips
    /// the retention policy. The task carries no plan id, so it is never a run of the plan: the plan card's status and last
    /// run, the overview chart and the scheduler's duplicate check all ignore it.
    /// </summary>
    public bool DryRunPlan(string planId)
    {
        if (_config.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan) return false;
        return EnqueueJob(new JobSpec(PlanDryRunType, plan.Name, plan.Repo, null, run => PlanJob(run, planId, plan.Repo, dryRun: true)), scheduled: false);
    }

    async Task<JobStatus> PlanJob(JobRun run, string planId, string repoId, bool dryRun = false)
    {
        // Up to the first await this runs on the UI thread as the job starts. A run that waited in the queue uses the plan as
        // saved now, so a policy the user loosened or removed meanwhile is never applied.
        if (_config.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan)
        {
            run.Log("计划已删除，任务取消");
            return JobStatus.Cancelled;
        }
        if (plan.Repo != repoId) // the job is bound to the repo it was queued for
        {
            run.Log("计划的目标仓库已更改，请重新执行");
            return JobStatus.Failed;
        }
        if (PathError(plan.Paths) is { } invalid) // a hand-edited config can hold paths the editor rejects
        {
            run.Log(invalid);
            return JobStatus.Failed;
        }
        if (TagError(plan.Tags) is { } reserved) // and tags it rejects, which would put this plan under another plan's policy
        {
            run.Log(reserved);
            return JobStatus.Failed;
        }
        if (AliasesAnotherPlan(plan)) // even the backup would write another plan's scope tag
        {
            run.Log($"计划 {plan.Name} 的 ID 无效或重复，请修改 config.json 后再执行");
            return JobStatus.Failed;
        }
        var repo = _config.Repos.FirstOrDefault(r => r.Id == plan.Repo) ?? throw new InvalidOperationException(RepoMissing(plan.Repo));
        var calls = BuildPlanCalls(plan, repo);
        bool scopeSafe = IsForgetScopeSafe(plan);
        if (calls.ExcludeFile is not null) _configStore.WriteExcludeFile(plan.Name, calls.ExcludeRules); // regenerated before every run

        if (dryRun)
        {
            run.Log("预演执行（--dry-run）：不写入仓库，不执行保留策略清理");
            var preview = await run.Restic(calls.Backup with { Args = [.. calls.Backup.Args, "--dry-run"] }, json: true);
            return StatusForExit(preview.ExitCode);
        }

        var backup = await run.Restic(calls.Backup, json: true);
        var status = StatusForExit(backup.ExitCode);
        if (status != JobStatus.Success)
        {
            // Exit 3 saved a snapshot that misses files: forgetting now could push complete snapshots out of the policy.
            if (backup.ExitCode == ResticExit.Incomplete) run.Log(SkippedForgetMessage);
            return status;
        }
        if (calls.Forget is null) return status; // no retention policy
        if (!scopeSafe)
        {
            run.Log(UnsafeScopeMessage(plan));
            return JobStatus.Warning;
        }

        // After a stop, Restic returns exit 130 without starting the forget.
        var forget = await run.Restic(calls.Forget, json: false);
        switch (forget.ExitCode)
        {
            case ResticExit.Ok: return JobStatus.Success;
            case ResticExit.Interrupted: return JobStatus.Cancelled;
            default:
                run.Log($"保留策略清理失败（退出码 {forget.ExitCode}），本次备份已保存");
                return JobStatus.Warning;
        }
    }

    /// <summary>"立即备份": every plan in the sidebar's repo scope ("all" = every plan), the first now and the rest queued behind it.</summary>
    public void TriggerQuickBackup()
    {
        string scope = SelectedRepo.Peek();
        var plans = _config.Plans.Where(p => scope == "all" || p.Repo == scope).ToArray();
        if (plans.Length == 0)
        {
            Toast("当前范围内没有备份计划，请先创建", ToastTone.Amber);
            return;
        }
        if (!RunPlan(plans[0].Id)) return; // busy or restic missing; EnqueueJob said why
        foreach (var p in plans.Skip(1)) RunPlan(p.Id, scheduled: true);
    }

    /// <summary>Policy prune needs one selected repo: on "all" it would prune every repo, including slow and billed remote ones.</summary>
    public bool CanRunPolicyPrune => SelectedRepo.Value != "all";

    /// <summary>
    /// On the selected repo: each plan's tag-scoped forget (without --prune), then one prune. A plan whose id cannot scope
    /// a forget is skipped and makes the job a warning. Stops at the first restic call that does not succeed.
    /// </summary>
    public void RunPolicyPrune()
    {
        string repoId = SelectedRepo.Peek();
        if (repoId == "all")
        {
            Toast("请先在左侧选择一个仓库", ToastTone.Amber);
            return;
        }
        EnqueueJob(new JobSpec("forget --prune", "Policy Prune", repoId, null, async run =>
        {
            // The config is read before the first await, on the UI thread, as the job starts.
            var repo = _config.Repos.FirstOrDefault(r => r.Id == repoId) ?? throw new InvalidOperationException(RepoMissing(repoId));
            var repoArgs = ResticCli.RepoArgs(repo, ResticCli.Home);
            var plans = _config.Plans.Where(p => p.Repo == repoId).Select(p => (Plan: p, ScopeSafe: IsForgetScopeSafe(p))).ToArray();
            bool skipped = false;
            foreach (var (plan, scopeSafe) in plans)
            {
                if (ResticCli.ForgetPlan(repoArgs, plan.Id, plan.Retention, prune: false) is not { } forget)
                {
                    run.Log($"计划 {plan.Name} 未设置保留策略，跳过");
                    continue;
                }
                if (!scopeSafe)
                {
                    run.Log(UnsafeScopeMessage(plan));
                    skipped = true;
                    continue;
                }
                var result = await run.Restic(forget, json: false);
                if (result.ExitCode != ResticExit.Ok) return StatusForExit(result.ExitCode);
            }
            var prune = await run.Restic(ResticCli.Call(repoArgs, "prune"), json: false);
            var status = StatusForExit(prune.ExitCode);
            return skipped && status == JobStatus.Success ? JobStatus.Warning : status;
        }), scheduled: false);
    }
}
