using System;
using System.IO;
using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.DevTools;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.UI;
using RestDeck.Services;

namespace RestDeck;

public static class Program
{
    public static int Main(string[] args)
    {
        bool preferGpu = Array.IndexOf(args, "--software") < 0;
        bool openDevTools = Array.IndexOf(args, "--devtools") >= 0;

        return AwAppBuilder.Create()
            .UsePlatformDetect()
            .UseGpuRenderer(preferGpu)
            .ConfigureFonts(RegisterFonts)
            .ConfigureHost((host, ctx) =>
            {
                var panel = DevToolsPanel.Attach(host, ctx.Platform, ctx.Renderer, ctx.TextEngine);
                if (openDevTools) panel.Open();
            })
            .Run<RestDeckApp>(args);
    }

    /// <summary>
    /// Bundled Inter + JetBrains Mono (static TTFs, as the design specifies). Generic families are remapped
    /// because Arc's preflight sets the root font-family; CJK still falls back to PingFang SC.
    /// </summary>
    public static void RegisterFonts(FontCollection fonts)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "Fonts");
        foreach (var file in Directory.EnumerateFiles(dir, "*.ttf"))
            fonts.RegisterFile(file);
        foreach (var generic in new[] { "-apple-system", "BlinkMacSystemFont", "system-ui", "ui-sans-serif", "sans-serif" })
            fonts.SetGenericFamily(generic, "Inter");
        foreach (var generic in new[] { "ui-monospace", "SFMono-Regular", "monospace" })
            fonts.SetGenericFamily(generic, "JetBrains Mono");
    }
}

public sealed class RestDeckApp : Application
{
    /// <summary>Optional pre-built store (used by headless previews); otherwise created on the UI thread.</summary>
    public AppStore? Store { get; init; }

    public override void Initialize()
    {
        // Arc sheets first; the app sheet last so its utilities win same-specificity ties.
        ArcControls.Register();
        ArcTablesControls.Register();
        TailwindStyles.Register();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Not wired to the on-disk config and the real restic runner yet: starts empty and every call succeeds.
        var store = Store ?? new AppStore(new MemoryConfigStore(), new DemoResticRunner());
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = "ResticUI — Restic 备份管理控制台",
                    Size = new Size(1360, 860),
                    MinWidth = 1024,
                    MinHeight = 640,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                })
                {
                    Content = new Shell { Store = store },
                };
                break;
            case SingleViewApplicationLifetime singleView:
                singleView.MainView = new Shell { Store = store };
                break;
        }
    }
}
