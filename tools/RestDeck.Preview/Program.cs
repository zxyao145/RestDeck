using AwAUI;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using RestDeck;
using RestDeck.Services;

// Usage: RestDeck.Preview <out-dir> [scene ...]
// scene = <view>[+dark][+globals][+draft][+missing][+select][+plan|+explorer|+restore|+repo|+copy|+confirm|+job]   e.g. overview  plans+dark  tasks+select
//       | icon   the 1024 px window/Dock icon (AppIcons.LogoBitmap), used by CI for the macOS app bundle
string outDir = args.Length > 0 ? args[0] : "preview";
string[] scenes = args.Length > 1 ? args[1..] : ["overview", "plans", "snapshots", "repos", "tasks"];

foreach (var scene in scenes)
{
    if (scene == "icon")
    {
        string iconPath = Path.GetFullPath(Path.Combine(outDir, "icon.png"));
        Directory.CreateDirectory(outDir);
        using (var icon = AppIcons.LogoBitmap(1024)) PngCodec.Save(icon, iconPath);
        Console.WriteLine(iconPath);
        continue;
    }
    var parts = scene.Split('+');
    var store = new AppStore(new MemoryConfigStore(MockData.Config(), MockData.Tasks()), new DemoResticRunner());
    store.CurrentView.Value = parts[0];
    store.Dark.Value = parts.Contains("dark");
    string path = Render(store, parts, Path.Combine(outDir, scene.Replace('+', '_') + ".png"));
    Console.WriteLine(path);
}

static string Render(AppStore store, string[] parts, string outPath, int w = 1360, int h = 860)
{
    var platform = new HeadlessPlatform { DefaultScale = 1 };
    var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions { Title = "preview", Size = new Size(w, h) });
    using var renderer = new SoftwareRenderBackend();
    var clock = new ManualUIClock();
    var fonts = SystemFonts.CreateCollection();
    RestDeck.Program.RegisterFonts(fonts);
    var lifetime = new SingleViewApplicationLifetime(window, platform, renderer, new DefaultTextEngine(fonts))
    {
        HostConfiguring = host =>
        {
            host.Root.Clock = clock;
            host.Root.Diagnostic += d => Console.Error.WriteLine(d);
        },
    };
    using var session = lifetime.Attach(new RestDeckApp { Store = store });

    void Frames(int n)
    {
        for (int i = 0; i < n; i++) { clock.Advance(platform.FrameInterval); platform.RunFrame(); }
    }

    Frames(4);
    // Open overlays after mount so the shell has wired the scheduler and theme.
    if (parts.Contains("globals")) store.GlobalExcludes.Value = ["# 系统与编辑器", ".DS_Store", "Thumbs.db", "*.swp", "# 依赖与缓存", "node_modules", ".cache"];
    if (parts.Contains("draft")) store.EditGlobalExcludes(store.GlobalExcludesText() + "\n*.iso\n!/home/dev/.cache/keep");
    if (parts.Contains("plan")) store.OpenPlanEditor("plan-2");
    if (parts.Contains("explorer")) { store.OpenExplorer("a8f3d91c"); store.NavigateExplorer("/var/lib/docker/volumes"); store.ToggleExplorerItem("/var/lib/docker/volumes/grafana.db", true); }
    if (parts.Contains("restore")) store.OpenRestore("a8f3d91c", "/etc/nginx, /var/backups");
    if (parts.Contains("repo")) store.OpenRepoEditor();
    if (parts.Contains("copy")) store.OpenRepoCopy("prod-s3-r2");
    if (parts.Contains("select")) { store.SetTaskSelecting(true); store.ToggleTaskSelected("task-101"); store.ToggleTaskSelected("task-103"); }
    if (parts.Contains("missing")) store.ResticMissing.Value = true;
    if (parts.Contains("confirm")) store.RequestConfirm(new ConfirmRequest("删除备份计划 docker-volumes？", "只删除计划配置，已产生的快照会保留。", "删除", () => { }));
    // DemoResticRunner finishes jobs at once, so show a running backup directly.
    if (parts.Contains("job"))
        store.ActiveJob.Value = new ActiveJob("task-preview", "backup", "docker-volumes", "prod-s3-r2", 42,
            "/var/lib/docker/volumes/pgdata_prod/base_dump_20261219.sql.zst", "42% · 118.4 MiB/s · ETA 00:41");
    Frames(30);

    var fb = window.Framebuffer ?? throw new InvalidOperationException("No frame was rendered.");
    string full = Path.GetFullPath(outPath);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    PngCodec.Save(fb, full);
    return full;
}
