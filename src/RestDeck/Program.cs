using System;
using System.IO;
using System.Runtime.InteropServices;
using AwA.Arc;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.UI;
using RestDeck.Components;
using RestDeck.Services;

namespace RestDeck;

public static class Program
{
    public static int Main(string[] args)
    {
        bool preferGpu = Array.IndexOf(args, "--software") < 0;
        bool openDevTools = Array.IndexOf(args, "--devtools") >= 0;

        var config = new FileConfigStore(ConfigDir(Environment.GetEnvironmentVariable("RESTDECK_CONFIG_DIR")));
        // One instance per config dir: a second would run every schedule twice and race on config.json. Held until Main returns.
        using var instanceLock = config.TryAcquireInstanceLock();

        return AwAppBuilder.Create()
            .UseGpuRenderer(preferGpu)
            .ConfigureFonts(RegisterFonts)
            // Does nothing outside Debug: AwAUI switches diagnostics off there, and attaching the panel directly would throw.
            .UseDevToolsPanel(o => o.OpenOnAttach = openDevTools)
            .ConfigureHost((_, ctx) => (Application.Current as RestDeckApp)?.InstallTray(ctx.Platform))
            .RunApplication(instanceLock is null ? new AlreadyRunningApp() : new RestDeckApp { ConfigStore = config }, args);
    }

    /// <summary>The <c>RESTDECK_CONFIG_DIR</c> value when it is set and not empty, else <c>~/.config/restdeck</c>.</summary>
    internal static string ConfigDir(string? env) => env is { Length: > 0 } dir ? dir : FileConfigStore.DefaultDir();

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
    /// <summary>Optional pre-built store (used by headless previews and tests); otherwise created on the UI thread over <see cref="ConfigStore"/>.</summary>
    public AppStore? Store { get; init; }

    /// <summary>The on-disk config and task history the app's own store uses when <see cref="Store"/> is null.</summary>
    public IConfigStore? ConfigStore { get; init; }

    AppStore? _store;
    TrayIcon? _tray;

    public override void Initialize()
    {
        // Arc sheets first; the app sheet last so its utilities win same-specificity ties.
        ArcControls.Register();
        ArcTablesControls.Register();
        TailwindStyles.Register();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppStore store = null!;
        // The runner looks the restic path up in the store's config on every call, so a changed path applies at once.
        store = Store ?? new AppStore(ConfigStore ?? throw new InvalidOperationException("RestDeckApp needs a Store or a ConfigStore."),
            new ProcessResticRunner(() => store.ResticPathOverride));
        _store = store;
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                if (OperatingSystem.IsMacOS()) TerminateHook.Register(store.Shutdown); // before Start launches any restic
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = "RestDeck — Restic 备份管理控制台",
                    Size = new Size(1360, 860),
                    MinWidth = 1024,
                    MinHeight = 640,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                    Icon = AppIcons.LogoBitmap(512), // window/taskbar icon; on macOS the Dock icon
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

    /// <summary>Called from each window host's configuration; installs <see cref="Tray"/> once, for the main window.</summary>
    public void InstallTray(PlatformBackend platform)
    {
        if (_tray is not null || Lifetime is not DesktopApplicationLifetime desktop) return;
        _tray = Tray.Install(desktop, platform.GetService<TrayIconProvider>(),
            OperatingSystem.IsMacOS() ? platform.GetService<NativeMenuBar>() : null, DockIcon.SetVisible);
    }

    /// <summary>
    /// Quitting from the tray menu (or closing the window where there is no tray) ends here: stops a running job (SIGINT,
    /// so restic releases its lock) and records it as cancelled before the process ends. Quitting through AppKit (Dock,
    /// logout) skips this; <see cref="TerminateHook"/> covers it.
    /// </summary>
    public override void OnExit(int exitCode)
    {
        _tray?.Dispose();
        _store?.Shutdown();
    }
}

/// <summary>
/// Runs an action when AppKit's <c>terminate:</c> (Cmd+Q, Dock Quit, logout) is about to end the process. terminate:
/// calls native <c>exit()</c> from the run loop, so <see cref="RestDeckApp.OnExit"/> never runs and .NET raises no
/// ProcessExit; before that it posts NSApplicationWillTerminateNotification on the main thread, while the runtime is
/// intact and AwAUI's dispatcher sees the UI thread. Managed code cannot run inside exit() (an atexit handler): macOS has
/// torn down the main thread's runtime state by then, and .NET 11 fails fast when that thread re-enters the runtime.
/// Quitting from the tray stops the run loop instead (AwAUI's Exit sends stop:), so OnExit covers it; the action must
/// still be idempotent.
/// </summary>
internal static class TerminateHook
{
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    static Action? s_action;

    [DllImport(ObjC)]
    static extern IntPtr objc_getClass(string name);

    [DllImport(ObjC)]
    static extern IntPtr sel_registerName(string name);

    [DllImport(ObjC)]
    static extern IntPtr objc_allocateClassPair(IntPtr superclass, string name, nint extraBytes);

    [DllImport(ObjC)]
    static extern void objc_registerClassPair(IntPtr cls);

    [DllImport(ObjC)]
    static extern unsafe byte class_addMethod(IntPtr cls, IntPtr sel, delegate* unmanaged<IntPtr, IntPtr, IntPtr, void> imp, string types);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    static extern IntPtr Send(IntPtr receiver, IntPtr sel);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    static extern void Send(IntPtr receiver, IntPtr sel, IntPtr observer, IntPtr selector, IntPtr name, IntPtr obj);

    /// <summary>Call once per process; the action is held for the life of the process.</summary>
    public static unsafe void Register(Action action)
    {
        if (s_action is not null) throw new InvalidOperationException("TerminateHook is already registered.");
        s_action = action;
        IntPtr appKit = NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit");
        IntPtr name = Marshal.ReadIntPtr(NativeLibrary.GetExport(appKit, "NSApplicationWillTerminateNotification"));
        IntPtr cls = objc_allocateClassPair(objc_getClass("NSObject"), "RestDeckTerminateObserver", 0);
        IntPtr selector = sel_registerName("applicationWillTerminate:");
        class_addMethod(cls, selector, &OnWillTerminate, "v@:@");
        objc_registerClassPair(cls);
        IntPtr observer = Send(Send(cls, sel_registerName("alloc")), sel_registerName("init")); // never released: observes until exit
        IntPtr center = Send(objc_getClass("NSNotificationCenter"), sel_registerName("defaultCenter"));
        Send(center, sel_registerName("addObserver:selector:name:object:"), observer, selector, name, IntPtr.Zero);
    }

    [UnmanagedCallersOnly]
    static void OnWillTerminate(IntPtr self, IntPtr cmd, IntPtr notification)
    {
        try { s_action?.Invoke(); }
        catch (Exception) { } // an exception escaping here would abort the process instead of letting it exit
    }
}

/// <summary>What a second instance shows instead of the console while another one holds the config dir; closing it exits.</summary>
public sealed class AlreadyRunningApp : Application
{
    public override void Initialize()
    {
        ArcControls.Register();
        TailwindStyles.Register();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is not DesktopApplicationLifetime desktop) return;
        desktop.MainWindow = new Window(new WindowOptions
        {
            Title = "RestDeck",
            Size = new Size(420, 160),
            Resizable = false,
            StartupLocation = WindowStartupLocation.CenterScreen,
            Icon = AppIcons.LogoBitmap(512),
        })
        {
            Content = new AlreadyRunning(),
        };
    }
}
