using System;
using System.Runtime.InteropServices;

namespace RestDeck;

/// <summary>
/// Shows or hides the macOS Dock icon by switching NSApp's activationPolicy (Regular shows it, Accessory hides it; the
/// menu bar tray icon stays). On Windows a hidden window drops its taskbar button by itself; elsewhere this does nothing.
/// </summary>
internal static class DockIcon
{
    const string LibObjC = "/usr/lib/libobjc.A.dylib";
    const long PolicyRegular = 0, PolicyAccessory = 1;

    public static void SetVisible(bool visible)
    {
        if (!OperatingSystem.IsMacOS()) return;
        nint app = Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
        Send(app, sel_registerName("setActivationPolicy:"), visible ? PolicyRegular : PolicyAccessory);
    }

    [DllImport(LibObjC)] static extern nint objc_getClass(string name);
    [DllImport(LibObjC)] static extern nint sel_registerName(string name);
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint receiver, nint selector);
    [DllImport(LibObjC, EntryPoint = "objc_msgSend")] static extern byte Send(nint receiver, nint selector, long arg);
}
