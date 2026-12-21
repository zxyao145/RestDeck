using RestDeck.Services;

namespace RestDeck.Tests;

public class AppStoreTests
{
    static (AppStore Store, FakeScheduler Clock) Create()
    {
        var (store, _, _, clock) = StoreFactory.Create(MockData.Config(), MockData.Tasks());
        return (store, clock);
    }

    /// <summary>Snapshots are not loaded from restic yet; seed the sample ones.</summary>
    static (AppStore Store, FakeScheduler Clock) CreateWithSnapshots()
    {
        var (store, clock) = Create();
        store.Snapshots.Value = MockData.Snapshots();
        return (store, clock);
    }

    static IEnumerable<string?> ToastTitles(AppStore s) => s.Toasts.Peek().Select(t => t.Title);

    [Fact]
    public void Filters_by_selected_repo_and_search_query()
    {
        var (s, _) = CreateWithSnapshots();
        Assert.Equal(4, s.FilteredPlans().Count);

        s.SelectedRepo.Value = "nas-sftp-home";
        Assert.Equal(["docker-volumes", "macbook-workspace"], s.FilteredPlans().Select(p => p.Name)); // docker-volumes backs up there too
        Assert.Equal(["nas-sftp-home"], s.FilteredRepos().Select(r => r.Id));

        s.SelectedRepo.Value = "all";
        s.SearchQuery.Value = "  每天 ";   // Chinese text must match (design searched JSON.stringify output)
        Assert.Equal(["docker-volumes", "macbook-workspace"], s.FilteredPlans().Select(p => p.Name));

        s.SearchQuery.Value = "A8F3";
        Assert.Equal(["a8f3d91c"], s.FilteredSnapshots().Select(x => x.Id));
    }

    [Fact]
    public void Header_title_follows_current_view()
    {
        var (s, _) = Create();
        Assert.Equal("概览 (Overview)", s.HeaderTitle);
        s.OpenTaskLogs("task-103");
        Assert.Equal("任务与日志 (Tasks & CLI)", s.HeaderTitle);
        Assert.Equal("task-103", s.SelectedTaskId.Value);
    }

    [Fact]
    public void Global_excludes_page_saves_discards_and_merges_into_the_plan_preview()
    {
        var (s, _) = Create();
        s.SwitchView(ViewIds.Excludes);
        Assert.Equal("全局排除规则 (Global Excludes)", s.HeaderTitle);
        Assert.Equal("", s.GlobalExcludesText());

        s.EditGlobalExcludes("# 系统垃圾\n.DS_Store\n\nnode_modules");
        Assert.True(s.GlobalExcludesDirty());
        Assert.Empty(s.GlobalExcludes.Value); // nothing applies until saved

        s.SaveGlobalExcludes();
        Assert.False(s.GlobalExcludesDirty());
        Assert.Equal(["# 系统垃圾", ".DS_Store", "node_modules"], s.GlobalExcludes.Value);
        Assert.Equal("# 系统垃圾\n.DS_Store\nnode_modules", s.GlobalExcludesText());

        s.EditGlobalExcludes("*.iso");
        s.DiscardGlobalExcludes();
        Assert.False(s.GlobalExcludesDirty());
        Assert.Equal("# 系统垃圾\n.DS_Store\nnode_modules", s.GlobalExcludesText());

        s.OpenPlanEditor("plan-2"); // node_modules, *.log, cache/*
        Assert.Equal([".DS_Store", "node_modules", "*.log", "cache/*"], s.PlanExcludeRules(s.PlanEditor.Value!));
        Assert.Contains(
            "  --exclude .DS_Store \\\n  --exclude node_modules \\\n  --exclude \"*.log\" \\\n  --exclude \"cache/*\" \\\n",
            s.PlanPreview(s.PlanEditor.Value!));
    }
}
