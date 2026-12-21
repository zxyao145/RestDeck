using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;

namespace RestDeck.Tests;

/// <summary>
/// Runs a plain main window through AwAUI's real desktop lifetime on the headless platform, with <see cref="Tray"/>
/// installed when the window's host is ready, as RestDeckApp does. <see cref="HeadlessWindow.Close"/> is the close button:
/// it asks the window to close with <see cref="WindowCloseReason.UserClosing"/>, as the native button does.
/// Application.Current is process-wide, so every class that starts an app shares one (serial) collection.
/// </summary>
[Collection("Application")]
public sealed class TrayTests
{
    readonly HeadlessPlatform _platform = new();
    readonly List<bool> _dock = []; // every setDockVisible call, in order

    sealed class WindowApp : Application
    {
        public override void OnFrameworkInitializationCompleted()
        {
            if (Lifetime is DesktopApplicationLifetime desktop)
                desktop.MainWindow = new Window(new WindowOptions { Size = new Size(400, 300) });
        }
    }

    /// <summary>
    /// Runs <paramref name="scenario"/> on the UI thread once the main window is up, then shuts the app down with -1
    /// (a no-op when the scenario already ended it). Returns the app's exit code.
    /// </summary>
    int Run(bool withTray, Action<HeadlessWindow, HeadlessTrayIcon?> scenario) =>
        AwAppBuilder.Create()
            .UsePlatform(_platform)
            .UseSoftwareRenderer()
            .UseDefaultTextEngine()
            .ConfigureHost((_, _) =>
            {
                var desktop = (DesktopApplicationLifetime)Application.Current!.Lifetime!;
                var tray = Tray.Install(desktop, withTray ? _platform.TrayIcons : null, _platform.AppMenuBar, _dock.Add);
                _platform.Dispatcher.Post(() =>
                {
                    scenario(_platform.Windows[0], (HeadlessTrayIcon?)tray);
                    desktop.Shutdown(-1);
                });
            })
            .RunApplication(new WindowApp());

    [Fact]
    public void ClosingTheWindowHidesItAndTheDockIcon()
    {
        bool closed = true, visible = true;
        Run(withTray: true, (window, _) =>
        {
            window.Close();
            closed = window.IsClosed;
            visible = window.IsVisible;
        });

        Assert.False(closed);
        Assert.False(visible);
        Assert.Equal([false], _dock);
    }

    [Fact]
    public void ClickingTheTrayIconShowsTheHiddenWindowAndTheDockIcon()
    {
        bool visible = false;
        Run(withTray: true, (window, tray) =>
        {
            window.Close();
            tray!.RaiseClick();
            visible = window.IsVisible;
        });

        Assert.True(visible);
        Assert.Equal([false, true], _dock);
    }

    [Fact]
    public void QuitInTheTrayMenuExitsTheApp()
    {
        HeadlessWindow? main = null;
        int exitCode = Run(withTray: true, (window, tray) =>
        {
            main = window;
            tray!.Menu!.Items.Single(i => i.Text == "退出").RaiseClick();
        });

        Assert.Equal(0, exitCode); // the menu's own shutdown, not the -1 fallback
        Assert.True(main!.IsClosed);
    }

    [Fact]
    public void QuitInTheAppMenuIsDisabled()
    {
        Run(withTray: true, (_, _) => { });

        var quit = Assert.Single(_platform.AppMenuBar.Menu!.Items);
        Assert.Equal(NativeMenuItemRole.Quit, quit.Role);
        Assert.False(quit.IsEnabled);
    }

    [Fact]
    public void WithoutATrayClosingTheWindowExitsTheApp()
    {
        bool closed = false;
        int exitCode = Run(withTray: false, (window, tray) =>
        {
            Assert.Null(tray);
            window.Close();
            closed = window.IsClosed;
        });

        Assert.True(closed);
        Assert.Equal(0, exitCode); // closing the last window ended the app before the -1 fallback
        Assert.Empty(_dock);
        Assert.Null(_platform.AppMenuBar.Menu);
    }
}
