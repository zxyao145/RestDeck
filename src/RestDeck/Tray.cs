using System;
using AwAUI.Platform;
using AwAUI.UI;

namespace RestDeck;

/// <summary>
/// Keeps RestDeck running in the background so schedules keep firing: a tray icon (Windows notification area / macOS menu
/// bar) that is always shown, left click shows the main window, its right-click menu holds the only way to quit.
/// </summary>
internal static class Tray
{
    /// <summary>
    /// Installs the tray once the main window exists. From then on the close button only hides the window (and the Dock
    /// icon). Without a <paramref name="provider"/> nothing changes and closing the window still quits, since a hidden
    /// window could not be brought back. <paramref name="appMenuBar"/> (the macOS app menu, null elsewhere) gets a disabled
    /// Quit, so Cmd+Q does not quit either.
    /// </summary>
    public static TrayIcon? Install(DesktopApplicationLifetime desktop, TrayIconProvider? provider, NativeMenuBar? appMenuBar, Action<bool> setDockVisible)
    {
        if (provider is null || desktop.MainWindow is not { } window) return null;

        var tray = provider.Create();
        tray.Icon = AppIcons.LogoBitmap(64);
        tray.ToolTip = "RestDeck";
        tray.ClickBehavior = TrayIconClickBehavior.ClickOpensActionRightClickOpensMenu;
        tray.Menu = new NativeMenu { Items = { new NativeMenuItem("退出", () => desktop.Shutdown()) } };
        tray.Clicked += () =>
        {
            setDockVisible(true);
            window.BringToFront();
        };

        window.ClosingRequested += e =>
        {
            if (e.Reason != WindowCloseReason.UserClosing) return;
            e.Cancel = true;
            window.Hide();
            setDockVisible(false);
        };

        if (appMenuBar is not null)
            appMenuBar.Menu = new NativeMenu { Items = { new NativeMenuItem { Role = NativeMenuItemRole.Quit, IsEnabled = false } } };
        return tray;
    }
}
