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
    string Id, bool IsNew, string Name, IReadOnlyList<string> Repos, string Paths, string Excludes, string Tags, string Cron,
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

    /// <summary>
    /// Plan cards from the config: one row per target repo, from the plan's latest finished backup there (dry runs
    /// excluded); the card status is the worst row.
    /// </summary>
    void RebuildPlans()
    {
        var tasks = Tasks.Peek();
        RefreshSchedule();
        Plans.Value = _config.Plans
            .Select(p =>
            {
                var rows = RepoOrder(p).Select(repo =>
                {
                    var last = tasks.FirstOrDefault(t => t.PlanId == p.Id && t.Repo == repo && t.Type == PlanRunType && t.Status != JobStatus.Running);
                    return last is null
                        ? new PlanRepoStatus(repo, "never", "从未执行", null, "")
                        : new PlanRepoStatus(repo, PlanStatus(last), RelativeTime(last.Time), last.Id, last.DataAdded);
                }).ToArray();
                bool valid = CronSchedule.IsValid(p.Cron);
                return new BackupPlan(p.Id, p.Name, rows, p.Paths, p.Excludes, p.Cron, ResticCli.DescribeCron(p.Cron),
                    p.Retention, p.Tags, valid ? WorstStatus(rows) : "invalid", NextRunText(p));
            })
            .ToArray();
    }

    /// <summary>The card's repo rows in the sidebar's repo scope: on one repo, only that repo's row.</summary>
    public IReadOnlyList<PlanRepoStatus> PlanRows(BackupPlan plan)
    {
        string scope = SelectedRepo.Value;
        return scope == "all" ? plan.Repos : plan.Repos.Where(r => r.RepoId == scope).ToArray();
    }

    /// <summary>The card's status dot in the sidebar's repo scope: the worst of <see cref="PlanRows"/>; "invalid" for a bad cron.</summary>
    public string PlanStatusInScope(BackupPlan plan) => plan.Status == "invalid" ? "invalid" : WorstStatus(PlanRows(plan));

    static string WorstStatus(IEnumerable<PlanRepoStatus> rows) =>
        rows.Select(r => r.Status).MaxBy(StatusRank) ?? "never";

    static int StatusRank(string status) => status switch
    {
        "failed" => 3,
        "warning" or "stopped" => 2,
        "ok" => 1,
        _ => 0,
    };

    /// <summary>
    /// The plan's repos in the config's repo order, which is also the order a run backs them up in; ids that are not in
    /// the config (a hand-edited plan) come last, and their jobs fail with <see cref="RepoMissing"/>.
    /// </summary>
    IReadOnlyList<string> RepoOrder(PlanConfig plan) =>
        [.. _config.Repos.Select(r => r.Id).Where(plan.Repos.Contains), .. plan.Repos.Where(id => _config.Repos.All(r => r.Id != id))];

    static string PlanStatus(TaskRecord? last) => last?.Status switch
    {
        null => "never",
        JobStatus.Success => "ok",
        JobStatus.Failed => "failed",
        JobStatus.Cancelled => "stopped",
        _ => "warning", // exit 3 or a failed forget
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
            PlanEditor.Value = new PlanDraft(p.Id, false, p.Name, RepoOrder(p), string.Join('\n', p.Paths), string.Join('\n', p.Excludes),
                string.Join(", ", p.Tags), p.Cron, p.Retention.Last, p.Retention.Daily, p.Retention.Weekly, p.Retention.Monthly);
            return;
        }
        if (_config.Repos.Count == 0)
        {
            Toast("请先添加仓库", ToastTone.Amber);
            return;
        }
        PlanEditor.Value = new PlanDraft(NewPlanId(), true, "", [_config.Repos[0].Id], "", "", "", "0 2 * * *", 5, 7, 4, 12);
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

    /// <summary>What a run of the draft would execute on each repo, from the same calls <see cref="RunPlan"/> builds; one section per repo.</summary>
    public string PlanPreview(PlanDraft d)
    {
        var plan = ToConfig(d);
        if (plan.Repos.Count == 0) return "# 请选择目标仓库";
        return string.Join("\n\n", plan.Repos.Select(id =>
        {
            var calls = BuildPlanCalls(plan, _config.Repos.First(r => r.Id == id));
            return $"# → {id}\n" + ResticCli.PlanPreview(calls.Backup, calls.Forget, calls.ExcludeRules, calls.ExcludeFile);
        }));
    }

    /// <summary>The draft as a plan; its repos are the selected ones that exist, in the config's repo order.</summary>
    PlanConfig ToConfig(PlanDraft d) => new(d.Id, d.Name.Trim(), _config.Repos.Select(r => r.Id).Where(d.Repos.Contains).ToArray(), ResticCli.SplitLines(d.Paths), ResticCli.SplitLines(d.Excludes),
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
        if (plan.Repos.Count == 0) return "请选择目标仓库";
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
                RemoveQueued(spec => spec.PlanId == planId || spec.HistoryPlanId == planId); // runs and dry runs
                if (TaskPlanFilter.Peek() == planId) TaskPlanFilter.Value = "all";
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
    /// Runs the plan on each of its repos (<see cref="RepoOrder"/>; only <paramref name="onlyRepo"/> when given) as one job
    /// per repo: backup, then the plan's forget --prune on that repo only if its backup fully succeeded. Each job succeeds or
    /// fails on its own. A manual run is refused while busy; otherwise its first repo starts and the rest queue behind it.
    /// A scheduled run queues every repo, skipping (no toast) a repo whose run of this plan already runs or waits, so slots
    /// that pass during a long backup never pile up. False when no job was started or queued.
    /// </summary>
    public bool RunPlan(string planId, bool scheduled = false, string? onlyRepo = null)
    {
        if (_config.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan) return false;
        return EnqueuePlanJobs(plan, scheduled, onlyRepo, repo => new JobSpec(PlanRunType, plan.Name, repo, plan.Id, run => PlanJob(run, planId, repo)));
    }

    /// <summary>
    /// "预演执行": the plan's backup with --dry-run on each of its repos, as manual jobs like <see cref="RunPlan"/>. It writes
    /// nothing to the repos and skips the retention policy. Its tasks carry the plan id for the plan's history
    /// (<see cref="JobSpec.HistoryPlanId"/>) but are never runs of the plan: the plan card, the overview chart and the
    /// scheduler's duplicate check all ignore them.
    /// </summary>
    public bool DryRunPlan(string planId)
    {
        if (_config.Plans.FirstOrDefault(p => p.Id == planId) is not { } plan) return false;
        return EnqueuePlanJobs(plan, scheduled: false, onlyRepo: null,
            repo => new JobSpec(PlanDryRunType, plan.Name, repo, null, run => PlanJob(run, planId, repo, dryRun: true), HistoryPlanId: plan.Id));
    }

    bool EnqueuePlanJobs(PlanConfig plan, bool scheduled, string? onlyRepo, Func<string, JobSpec> job)
    {
        if (plan.Repos.Count == 0) // only a hand-edited config can hold one; the editor requires a repo
        {
            if (!scheduled) Toast($"计划 {plan.Name} 没有目标仓库，请编辑计划后再执行", ToastTone.Amber);
            return false;
        }
        var repos = RepoOrder(plan).Where(r => onlyRepo is null || r == onlyRepo);
        if (scheduled) repos = repos.Where(r => !HasJobForPlan(plan.Id, r));
        bool any = false;
        foreach (string repo in repos.ToArray())
        {
            // A manual run starts its first repo now (or is refused while busy); its other repos queue behind it.
            if (EnqueueJob(job(repo), scheduled || any)) any = true;
            else if (!any) return false;
        }
        return any;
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
        if (!plan.Repos.Contains(repoId)) // the repo was taken out of the plan while the job waited
        {
            run.Log($"计划已不再备份到仓库 {repoId}，任务取消");
            return JobStatus.Cancelled;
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
        var repo = _config.Repos.FirstOrDefault(r => r.Id == repoId) ?? throw new InvalidOperationException(RepoMissing(repoId));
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

    /// <summary>
    /// "立即备份": every plan in the sidebar's repo scope, the first job now and the rest queued behind it. On "all", each
    /// plan runs on all its repos; on one repo, the plans that back up to it run on that repo only.
    /// </summary>
    public void TriggerQuickBackup()
    {
        string scope = SelectedRepo.Peek();
        string? only = scope == "all" ? null : scope;
        var plans = _config.Plans.Where(p => p.Repos.Count > 0 && (only is null || p.Repos.Contains(only))).ToArray();
        if (plans.Length == 0)
        {
            Toast("当前范围内没有备份计划，请先创建", ToastTone.Amber);
            return;
        }
        if (!RunPlan(plans[0].Id, onlyRepo: only)) return; // busy or restic missing; EnqueueJob said why
        foreach (var p in plans.Skip(1)) RunPlan(p.Id, scheduled: true, onlyRepo: only);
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
            var plans = _config.Plans.Where(p => p.Repos.Contains(repoId)).Select(p => (Plan: p, ScopeSafe: IsForgetScopeSafe(p))).ToArray();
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
