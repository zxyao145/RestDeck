using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>
/// Mounts the real app in AwAUI's headless platform (1360×860, scale 1) and clicks through it.
/// Coordinates come from the headless render of that layout, which is deterministic.
/// </summary>
[Collection("Application")]
public sealed class UiInteractionTests : IDisposable
{
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly HeadlessWindow _window;
    readonly Element _rootElement;
    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly IDisposable _session;
    readonly AppStore _store = new(new MemoryConfigStore(UiConfig(), MockData.Tasks()), new DemoResticRunner());

    static AppConfig UiConfig()
    {
        var demo = MockData.Config();
        return demo with
        {
            Plans = demo.Plans.Select(plan => plan with { Paths = plan.Paths.Select(FixtureHostPath.FromRoot).ToArray() }).ToArray(),
        };
    }

    public UiInteractionTests()
    {
        _window = (HeadlessWindow)_platform.CreateWindow(new WindowOptions { Title = "test", Size = new Size(1360, 860) });
        var fonts = SystemFonts.CreateCollection();
        Program.RegisterFonts(fonts);
        var lifetime = new SingleViewApplicationLifetime(_window, _platform, _renderer, new DefaultTextEngine(fonts))
        {
            HostConfiguring = host => host.Root.Clock = _clock,
        };
        _session = lifetime.Attach(new RestDeckApp { Store = _store });
        _rootElement = lifetime.Host!.Root.RootElement;
        Frames(4);
    }

    public void Dispose()
    {
        _session.Dispose();
        _renderer.Dispose();
    }

    void Frames(int n)
    {
        for (int i = 0; i < n; i++)
        {
            _clock.Advance(_platform.FrameInterval);
            _platform.RunFrame();
        }
    }

    void Click(float x, float y)
    {
        var p = new Point(x, y);
        Send(RawPointerEventType.Move, p, PointerButtons.None, PointerButtons.None);
        Send(RawPointerEventType.Down, p, PointerButtons.Left, PointerButtons.Left);
        Send(RawPointerEventType.Up, p, PointerButtons.Left, PointerButtons.None);
        Frames(3);
    }

    void Send(RawPointerEventType type, Point p, PointerButtons changed, PointerButtons buttons) =>
        _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, p, changed, buttons, KeyModifiers.None, TimeSpan.Zero, 0.5f, 0, 0));

    [Fact]
    public void Mount_starts_the_store_and_ui_posts_run_on_the_ui_thread_next_frame()
    {
        Assert.Equal(MockData.Config().Repos.Select(r => r.Id), _store.Repos.Value.Select(r => r.Id));
        Assert.False(_store.ResticMissing.Value);

        var post = Assert.IsType<Action<Action>>(_store.UiPost);
        int uiThread = Environment.CurrentManagedThreadId;
        int? ranOn = null;
        var worker = new Thread(() => post(() => ranOn = Environment.CurrentManagedThreadId));
        worker.Start();
        worker.Join();
        Assert.Null(ranOn);

        Frames(1);
        Assert.Equal(uiThread, ranOn);
    }

    static IEnumerable<Element> Descendants(Element element) =>
        element.ElementChildren.SelectMany(child => Descendants(child).Prepend(child));

    void ClickText(string text)
    {
        var r = Descendants(_rootElement).OfType<TextElement>()
            .Single(e => e.TextContent == text).GetBoundingClientRect();
        Click(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    float FontSizeOf(string text) => Descendants(_rootElement).OfType<TextElement>()
        .Single(element => element.TextContent == text).ComputedStyle!.FontSize;

    [Fact]
    public void App_typography_uses_the_default_and_minimum_sizes()
    {
        Assert.Equal(15f, _rootElement.ElementChildren[0].ComputedStyle!.FontSize);
        Assert.Equal(14f, FontSizeOf("备份计划"));
        Assert.Equal(15f, FontSizeOf("Plans"));
        Assert.Equal(14f, FontSizeOf("当前仓库上下文"));
        Assert.Equal(14f, FontSizeOf("最近 7 次备份的扫描量与实际写入量"));
        var search = Assert.Single(Descendants(_rootElement).OfType<InputElement>());
        Assert.True(search.ComputedStyle!.FontSize >= 14f);
    }

    [Fact]
    public void Sidebar_shows_the_restic_version_only_when_available()
    {
        Assert.Contains("restic 0.20.0 已就绪", _rootElement.TextContent);

        _store.ResticMissing.Value = true;
        Frames(2);
        Assert.Contains("未找到 restic", _rootElement.TextContent);
        Assert.DoesNotContain("restic 0.20.0", _rootElement.TextContent);

        _store.ResticVersion.Value = null;
        _store.ResticMissing.Value = false;
        Frames(2);
        Assert.Contains("restic 已就绪", _rootElement.TextContent);
    }

    [Fact]
    public void Sidebar_nav_switches_view()
    {
        Click(60, 186);   // "备份计划"
        Assert.Equal(ViewIds.Plans, _store.CurrentView.Value);
        Click(60, 296);   // "任务与日志"
        Assert.Equal(ViewIds.Tasks, _store.CurrentView.Value);
    }

    [Fact]
    public void Sidebar_global_excludes_item_opens_its_page()
    {
        Click(60, 371);   // sidebar "全局设置 → 全局排除规则"
        Assert.Equal(ViewIds.Excludes, _store.CurrentView.Value);
    }

    [Fact]
    public void Clicking_a_recent_operation_row_opens_its_logs()
    {
        ClickText("Integrity Check");
        Assert.Equal(ViewIds.Tasks, _store.CurrentView.Value);
        Assert.Equal("task-103", _store.SelectedTaskId.Value);
    }

    [Fact]
    public void Storage_distribution_is_relative_to_the_visible_repositories()
    {
        Assert.Contains("60.5%", _rootElement.TextContent); // 86.4 GB of 142.8 GB
        _store.SelectedRepo.Value = "prod-s3-r2";
        Frames(4);
        Assert.Contains("100.0%", _rootElement.TextContent);
    }

    [Fact]
    public void Snapshot_restore_button_keeps_the_filtered_snapshot_and_root_path()
    {
        _store.SwitchView(ViewIds.Snapshots);
        _store.SearchQuery.Value = "7c2e104b";
        Frames(4);
        ClickText("恢复");

        Assert.Equal("7c2e104b", _store.Restore.Value!.SnapshotId);
        Assert.Equal("/", _store.Restore.Value.Include);
    }

    [Fact]
    public void Selecting_a_task_for_deletion_keeps_the_displayed_log()
    {
        _store.SwitchView(ViewIds.Tasks);
        Frames(4);
        ClickText("Integrity Check");
        Assert.Equal("task-103", _store.SelectedTaskId.Value);
        ClickText("选择");
        ClickText("macbook-workspace");
        Assert.Equal(["task-104"], _store.SelectedTaskIds.Value);
        Assert.Equal("task-103", _store.SelectedTaskId.Value);
    }

    [Fact]
    public void Long_paths_and_excludes_keep_the_plan_actions_in_place()
    {
        _store.SwitchView(ViewIds.Plans);
        Frames(4);
        Rect RunButton() => Descendants(_rootElement).OfType<TextElement>()
            .First(e => e.TextContent == "立即执行").GetBoundingClientRect();
        var before = RunButton();

        string path = "/projects/" + new string('a', 120);
        _store.UpdateConfig(c => c with
        {
            Plans = [c.Plans[0] with { Paths = [path], Excludes = [path + "/cache", path + "/tmp"] }],
        });
        Frames(4);

        Assert.Equal(before, RunButton());
    }

    [Fact]
    public void Plan_log_link_opens_the_failed_repo_task()
    {
        _store.SwitchView(ViewIds.Plans);
        _store.SearchQuery.Value = "docker-volumes";
        Frames(4);

        // The other target has never run, so only the failed repo offers a log.
        ClickText("查看日志");

        Assert.Equal(ViewIds.Tasks, _store.CurrentView.Value);
        Assert.Equal("task-100", _store.SelectedTaskId.Value);
    }

    [Fact]
    public void Backup_now_runs_a_job_to_completion()
    {
        int tasks = _store.Tasks.Value.Count;
        Click(1298, 22);  // "立即备份": with "all" selected, every plan runs, the first now and the rest queued behind it
        Assert.True(_store.Tasks.Value.Count > tasks);

        // DemoResticRunner finishes at once; the job's UI updates land on the following frames.
        for (int i = 0; i < 40 && _store.ActiveJob.Value is not null; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(250));
            _platform.RunFrame();
        }
        Assert.Null(_store.ActiveJob.Value);
        Assert.Equal(0, _store.QueueLength.Value);
        var runs = _store.Tasks.Value.Take(_store.Tasks.Value.Count - tasks).ToArray();
        var expected = MockData.Config().Plans.SelectMany(p => p.Repos.Select(r => (p.Id, r))).Reverse(); // one job per plan repo, newest first
        Assert.Equal(expected, runs.Select(t => (t.PlanId!, t.Repo)));
        Assert.All(runs, t => Assert.Equal(Models.JobStatus.Success, t.Status));
    }

    [Fact]
    public void Theme_toggle_switches_dark_mode()
    {
        Click(194, 836);
        Assert.True(_store.Dark.Value);
        Click(194, 836);
        Assert.False(_store.Dark.Value);
    }

    [Fact]
    public void Confirm_dialog_cancels_or_runs_the_action()
    {
        int runs = 0;
        var request = new ConfirmRequest("删除备份计划 docker-volumes？", "只删除计划配置，已产生的快照会保留。", "删除", () => runs++);

        _store.RequestConfirm(request);
        Frames(30);
        Click(784, 468);  // "取消"
        Assert.Null(_store.Confirm.Value);
        Assert.Equal(0, runs);

        _store.RequestConfirm(request);
        Frames(30);
        Click(840, 468);  // "删除"
        Assert.Null(_store.Confirm.Value);
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Explorer_selects_navigates_into_folder_and_back_up()
    {
        _store.CurrentView.Value = ViewIds.Snapshots;
        _store.SearchQuery.Value = "a8f3d91c";
        Frames(4);
        ClickText("浏览");
        Assert.Equal("a8f3d91c", _store.Explorer.Value!.SnapshotId);
        Frames(30);

        Click(643, 184);  // first row checkbox ("var/")
        Assert.Equal(["/var"], _store.Explorer.Value!.Selected);

        Click(700, 184);  // first row: "var/" folder button; must not toggle the row's selection
        Assert.Equal("/var", _store.Explorer.Value!.CurrentPath);
        Assert.Equal(["/var"], _store.Explorer.Value!.Selected);

        Click(633, 100);  // toolbar "上级目录" button
        Assert.Equal("/", _store.Explorer.Value!.CurrentPath);
    }
}
