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
public sealed class UiInteractionTests : IDisposable
{
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly HeadlessWindow _window;
    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly IDisposable _session;
    readonly AppStore _store = new(new Random(1));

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
    public void Sidebar_nav_switches_view()
    {
        Click(60, 170);   // "备份计划"
        Assert.Equal(ViewIds.Plans, _store.CurrentView.Value);
        Click(60, 260);   // "任务与日志"
        Assert.Equal(ViewIds.Tasks, _store.CurrentView.Value);
    }

    [Fact]
    public void Sidebar_global_excludes_item_opens_its_page()
    {
        Click(60, 323);   // sidebar "全局设置 → 全局排除规则"
        Assert.Equal(ViewIds.Excludes, _store.CurrentView.Value);
    }

    [Fact]
    public void Clicking_a_recent_operation_row_opens_its_logs()
    {
        Click(600, 576);  // third row: check / Integrity Check (TableRow @onclick)
        Assert.Equal(ViewIds.Tasks, _store.CurrentView.Value);
        Assert.Equal("task-103", _store.SelectedTaskId.Value);
    }

    [Fact]
    public void Backup_now_runs_a_job_to_completion()
    {
        int tasks = _store.Tasks.Value.Count;
        Click(1298, 22);  // "立即备份"
        Assert.NotNull(_store.ActiveJob.Value);
        Assert.Equal(tasks + 1, _store.Tasks.Value.Count);

        for (int i = 0; i < 40 && _store.ActiveJob.Value is not null; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(250));
            _platform.RunFrame();
        }
        Assert.Null(_store.ActiveJob.Value);
        Assert.Equal(Models.JobStatus.Success, _store.Tasks.Value[0].Status);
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
    public void Explorer_navigates_into_folder_and_back_via_parent_row()
    {
        _store.CurrentView.Value = ViewIds.Snapshots;
        _store.OpenExplorer("a8f3d91c");
        Frames(30);

        Click(670, 152);  // first row: "var/" folder button
        Assert.Equal("/var", _store.Explorer.Value!.CurrentPath);

        Click(1150, 152); // ".." row, outside any button (TableRow @onclick)
        Assert.Equal("/", _store.Explorer.Value!.CurrentPath);
    }
}
