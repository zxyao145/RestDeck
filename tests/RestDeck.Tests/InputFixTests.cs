using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using RestDeck.Services;

namespace RestDeck.Tests;

/// <summary>
/// Headless checks (1360×860, scale 1) for scrolling the global excludes editor, selecting text in dialog inputs, and
/// the pointer cursor on clickable elements. Elements are found by id or role, not by coordinates.
/// </summary>
[Collection("Application")]
public sealed class InputFixTests : IDisposable
{
    readonly HeadlessPlatform _platform = new() { DefaultScale = 1 };
    readonly HeadlessWindow _window;
    readonly Element _root;
    readonly UIRoot _uiRoot;
    readonly SoftwareRenderBackend _renderer = new();
    readonly ManualUIClock _clock = new();
    readonly IDisposable _session;
    readonly AppStore _store = new(new MemoryConfigStore(MockData.Config(), MockData.Tasks()), new DemoResticRunner());
    TimeSpan _ts = TimeSpan.FromSeconds(10);

    public InputFixTests()
    {
        _window = (HeadlessWindow)_platform.CreateWindow(new WindowOptions { Title = "test", Size = new Size(1360, 860) });
        var fonts = SystemFonts.CreateCollection();
        Program.RegisterFonts(fonts);
        var lifetime = new SingleViewApplicationLifetime(_window, _platform, _renderer, new DefaultTextEngine(fonts))
        {
            HostConfiguring = host => host.Root.Clock = _clock,
        };
        _session = lifetime.Attach(new RestDeckApp { Store = _store });
        _uiRoot = lifetime.Host!.Root;
        _root = _uiRoot.RootElement;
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

    void Send(RawPointerEventType type, Point p, PointerButtons changed, PointerButtons buttons, float wheelY = 0)
    {
        _ts += TimeSpan.FromMilliseconds(30);
        _window.SendPointer(new RawPointerEvent(type, PointerType.Mouse, 1, p, changed, buttons, KeyModifiers.None, _ts, 0.5f, 0, wheelY));
    }

    static IEnumerable<Element> Descendants(Element e) => e.ElementChildren.SelectMany(c => Descendants(c).Prepend(c));

    InputElement Input(string id) => Descendants(_root).OfType<InputElement>().Single(e => e.GetAttribute("id") == id);

    static Point Center(Element e)
    {
        var r = e.GetBoundingClientRect();
        return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    [Fact]
    public void Global_excludes_editor_scrolls_with_the_wheel_and_clicks_land_on_the_scrolled_line()
    {
        _store.SwitchView(ViewIds.Excludes);
        _store.EditGlobalExcludes(string.Join("\n", Enumerable.Range(1, 120).Select(i => $"rule-{i:000}/**/*.tmp")));
        Frames(6);
        var area = Input("global-excludes");
        var scroller = area.Parent!;

        var at = Center(scroller);
        Send(RawPointerEventType.Move, at, PointerButtons.None, PointerButtons.None);
        for (int i = 0; i < 5; i++)
        {
            Send(RawPointerEventType.Wheel, at, PointerButtons.None, PointerButtons.None, wheelY: -120); // pixels
            Frames(10);
        }
        Frames(40);
        Assert.True(scroller.ScrollController.OffsetY > 200, $"offset {scroller.ScrollController.OffsetY}");

        var top = scroller.GetBoundingClientRect();
        var click = new Point(top.X + 40, top.Y + 40);
        Send(RawPointerEventType.Down, click, PointerButtons.Left, PointerButtons.Left);
        Send(RawPointerEventType.Up, click, PointerButtons.Left, PointerButtons.None);
        Frames(3);
        int line = area.Value[..area.SelectionFocus].Count(c => c == '\n');
        Assert.True(line >= 10, $"caret on line {line}"); // the line under the pointer, not one near the top of the text
    }

    [Fact]
    public void Typing_at_the_end_of_a_long_excludes_list_keeps_the_caret_in_view()
    {
        _store.SwitchView(ViewIds.Excludes);
        _store.EditGlobalExcludes(string.Join("\n", Enumerable.Range(1, 120).Select(i => $"rule-{i:000}")));
        Frames(6);
        var area = Input("global-excludes");
        var scroller = area.Parent!;
        area.Focus();
        _window.TypeKey(PhysicalKey.End, KeyModifiers.Control);
        _window.TypeKey(PhysicalKey.ArrowDown, KeyModifiers.Meta);
        Frames(3);
        Assert.Equal(area.Value.Length, area.SelectionFocus);

        _window.TypeKey(PhysicalKey.Enter);
        _window.TypeText("new-rule");
        Frames(60);

        Assert.EndsWith("new-rule", area.Value);
        var sc = scroller.ScrollController;
        Assert.True(sc.MaxOffset.Y > 0 && sc.OffsetY >= sc.MaxOffset.Y - 1, $"offset {sc.OffsetY} of {sc.MaxOffset.Y}");
    }

    void DoubleClick(Point p)
    {
        Send(RawPointerEventType.Move, p, PointerButtons.None, PointerButtons.None);
        for (int i = 0; i < 2; i++)
        {
            Send(RawPointerEventType.Down, p, PointerButtons.Left, PointerButtons.Left);
            Send(RawPointerEventType.Up, p, PointerButtons.Left, PointerButtons.None);
        }
        Frames(2);
    }

    void Drag(Point from, Point to)
    {
        Send(RawPointerEventType.Move, from, PointerButtons.None, PointerButtons.None);
        Send(RawPointerEventType.Down, from, PointerButtons.Left, PointerButtons.Left);
        for (int i = 1; i <= 6; i++)
            Send(RawPointerEventType.Move, new Point(from.X + (to.X - from.X) * i / 6, from.Y), PointerButtons.None, PointerButtons.Left);
        Send(RawPointerEventType.Up, to, PointerButtons.Left, PointerButtons.None);
        Frames(2);
    }

    [Fact]
    public void Mouse_selects_text_in_a_dialog_input()
    {
        _store.SwitchView(ViewIds.Plans);
        _store.OpenPlanEditor("plan-2"); // tags "prod, docker, infra"
        Frames(40); // past the open animation
        var tags = Input("plan-tags");
        var r = tags.GetBoundingClientRect();

        DoubleClick(new Point(r.X + 60, r.Y + r.Height / 2)); // on "docker"
        Assert.Equal("docker", tags.SelectedText);

        Drag(new Point(r.X + 40, r.Y + r.Height / 2), new Point(r.X + 100, r.Y + r.Height / 2));
        Assert.True(tags.SelectionStart > 0 && tags.SelectionEnd > tags.SelectionStart, $"{tags.SelectionStart}-{tags.SelectionEnd}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_editable_repo_inputs_highlight_on_hover(bool dark)
    {
        AwA.Arc.ArcTheme.Apply(t => t.Dark(dark));
        _store.SwitchView(ViewIds.Repos);
        _store.OpenRepoEditor("prod-s3-r2");
        Frames(40);

        Input("repo-path").Focus(); // Move initial focus off the read-only name.
        Frames(15);

        foreach (string id in new[] { "repo-name", "repo-endpoint", "repo-bucket" })
        {
            var input = Input(id);
            var frame = input.Parent!;
            var idle = frame.ComputedStyle!.BorderTopColor;
            Send(RawPointerEventType.Move, Center(input), PointerButtons.None, PointerButtons.None);
            Frames(15);
            var hovered = frame.ComputedStyle!.BorderTopColor;
            if (input.ReadOnly) Assert.Equal(idle, hovered);
            else Assert.NotEqual(idle, hovered);
        }
    }

    [Fact]
    public void Edited_repo_name_and_endpoint_are_read_only_not_disabled()
    {
        _store.SwitchView(ViewIds.Repos);
        _store.OpenRepoEditor("prod-s3-r2");
        Frames(40);

        foreach (string id in new[] { "repo-name", "repo-endpoint" })
        {
            var input = Input(id);
            Assert.False(input.IsDisabled, id); // disabled inputs are dimmed to the placeholder grey and cannot be selected
            Assert.True(input.ReadOnly, id);
        }

        var endpoint = Input("repo-endpoint");
        string before = endpoint.Value;
        var r = endpoint.GetBoundingClientRect();
        DoubleClick(new Point(r.X + 30, r.Y + r.Height / 2));
        Assert.NotEqual("", endpoint.SelectedText);
        _window.TypeText("zzz");
        Frames(3);
        Assert.Equal(before, endpoint.Value);
        Assert.Equal("prod-s3-r2", _store.RepoEditor.Value!.Name);
    }
    static bool IsClickable(Element e) =>
        e.Tag == "button" || e.Role is Role.Button or Role.Tab or Role.CheckBox or Role.Switch or Role.Radio or Role.ComboBox or Role.Option or Role.MenuItem;

    /// <summary>
    /// Hovers the center of every clickable element in <paramref name="scope"/> that is actually under the pointer there
    /// (not covered, not scrolled away) and returns the ones whose window cursor is wrong: enabled → hand, disabled → not-allowed.
    /// </summary>
    List<string> CursorProblems(Element scope, string where, ref int hovered)
    {
        var pipeline = (RenderPipeline)_uiRoot.Pipeline!;
        var problems = new List<string>();
        foreach (var e in Descendants(scope).Where(IsClickable).ToList())
        {
            var r = e.GetBoundingClientRect();
            var c = Center(e);
            if (r.Width < 2 || r.Height < 2 || c.X < 0 || c.Y < 0 || c.X >= 1360 || c.Y >= 860) continue;
            if (!e.IsInclusiveAncestorOf(pipeline.HitTest(c))) continue;
            Send(RawPointerEventType.Move, c, PointerButtons.None, PointerButtons.None);
            Frames(1);
            hovered++;
            var expected = e.IsDisabled ? CursorShape.NotAllowed : CursorShape.Hand;
            if (_window.Cursor != expected)
                problems.Add($"{where}: <{e.Tag} role={e.Role}> '{e.TextContent.Trim()}' shows {_window.Cursor}, expected {expected}");
        }
        return problems;
    }

    Element Slot(string slot) => Descendants(_root).Single(e => e.GetAttribute("data-slot") == slot);

    [Fact]
    public void Last_snapshot_row_focus_ring_follows_the_table_corners()
    {
        _store.SwitchView(ViewIds.Snapshots);
        Frames(4);
        var table = Slot("arc-table");
        table.Focus();
        _window.TypeKey(PhysicalKey.End);
        Frames(4);

        var last = Descendants(table).Last(e => e.GetAttribute("data-slot") == "arc-table-row");
        Assert.Equal("true", last.GetAttribute("data-focused"));
        Assert.Equal(table.ComputedStyle!.BorderBottomLeftRadius, last.ComputedStyle!.BorderBottomLeftRadius);
        Assert.Equal(table.ComputedStyle.BorderBottomRightRadius, last.ComputedStyle.BorderBottomRightRadius);
    }

    [Fact]
    public void Every_clickable_element_shows_the_hand_cursor()
    {
        var problems = new List<string>();
        int hovered = 0;
        foreach (string view in new[] { ViewIds.Overview, ViewIds.Plans, ViewIds.Snapshots, ViewIds.Repos, ViewIds.Tasks, ViewIds.Excludes })
        {
            _store.SwitchView(view);
            Frames(10);
            problems.AddRange(CursorProblems(_root, view, ref hovered));
        }

        _store.SwitchView(ViewIds.Tasks);
        _store.SetTaskSelecting(true);
        Frames(10);
        problems.AddRange(CursorProblems(_root, "tasks (selecting)", ref hovered));
        _store.SetTaskSelecting(false);

        void Overlay(string where, string slot, Action open, Action close)
        {
            open();
            Frames(40);
            problems.AddRange(CursorProblems(Slot(slot), where, ref hovered));
            close();
            Frames(40);
        }
        Overlay("plan dialog", "arc-dialog-content", () => _store.OpenPlanEditor("plan-2"), () => _store.PlanEditor.Value = null);
        Overlay("repo dialog", "arc-dialog-content", () => _store.OpenRepoEditor(), () => _store.RepoEditor.Value = null);
        Overlay("restore dialog", "arc-dialog-content", () => _store.OpenRestore("a8f3d91c", "/etc/nginx"), () => _store.Restore.Value = null);
        Overlay("confirm dialog", "arc-dialog-content", () => _store.RequestConfirm(new ConfirmRequest("t", "d", "删除", () => { })), () => _store.CancelConfirm());
        Overlay("explorer", "arc-drawer-content", () => _store.OpenExplorer("a8f3d91c"), () => _store.CloseExplorer());

        Assert.True(hovered > 60, $"only {hovered} elements hovered"); // the scan really ran
        Assert.Empty(problems);
    }
}
