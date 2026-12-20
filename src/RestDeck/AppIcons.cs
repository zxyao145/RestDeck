using System;
using System.IO;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Render;
using AwAUI.Svg;

namespace RestDeck;

/// <summary>
/// Lucide icons (tag 1.56.0) the design uses that the curated AwAUI.Icons.Lucide set does not ship.
/// In 1.56 "unlock" is named "lock-open", "trash-2" is "trash" and "history" is "rotate-ccw-clock".
/// </summary>
public static class AppIcons
{
    // AwAUI's SVG renderer reads fill from the document, not from CSS (fill-current has no effect),
    // so filled variants bake the fill into the document.
    static SvgDocument L(string body, string fill = "none") => SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"24\" height=\"24\" viewBox=\"0 0 24 24\" fill=\"" + fill + "\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\">" + body + "</svg>");

    public static readonly SvgDocument ShieldCheck = L("""<path d="M20 13c0 5-3.5 7.5-7.66 8.95a1 1 0 0 1-.67-.01C7.5 20.5 4 18 4 13V6a1 1 0 0 1 1-1c2 0 4.5-1.2 6.24-2.72a1.17 1.17 0 0 1 1.52 0C14.51 3.81 17 5 19 5a1 1 0 0 1 1 1z"/><path d="m9 12 2 2 4-4"/>""");
    public static readonly SvgDocument HardDrive = L("""<path d="M10 16h.01"/><path d="M2.212 11.577a2 2 0 0 0-.212.896V18a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-5.527a2 2 0 0 0-.212-.896L18.55 5.11A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11z"/><path d="M21.946 12.013H2.054"/><path d="M6 16h.01"/>""");
    public static readonly SvgDocument Database = L("""<ellipse cx="12" cy="5" rx="9" ry="3"/><path d="M3 5V19A9 3 0 0 0 21 19V5"/><path d="M3 12A9 3 0 0 0 21 12"/>""");
    public static readonly SvgDocument CalendarClock = L("""<path d="M16 14v2.2l1.6 1"/><path d="M16 2v3"/><path d="M21 7.338V5a2 2 0 00-2-2H5a2 2 0 00-2 2v14a2 2 0 002 2h2.338"/><path d="M3 9h5.859"/><path d="M8 2v3"/><circle cx="16" cy="16" r="6"/>""");
    public static readonly SvgDocument Terminal = L("""<path d="M12 19h8"/><path d="m4 17 6-6-6-6"/>""");
    public static readonly SvgDocument RotateCcw = L("""<path d="M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8"/><path d="M3 3v5h5"/>""");
    public static readonly SvgDocument Unlock = L("""<rect width="18" height="11" x="3" y="11" rx="2" ry="2"/><path d="M7 11V7a5 5 0 0 1 9.9-1"/>""");
    public static readonly SvgDocument Lock = L("""<rect width="18" height="11" x="3" y="11" rx="2" ry="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>""");
    public static readonly SvgDocument Trash2 = L("""<path d="M10 11v6"/><path d="M14 11v6"/><path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6"/><path d="M3 6h18"/><path d="M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2"/>""");
    public static readonly SvgDocument Play = L("""<path d="M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z"/>""");
    public static readonly SvgDocument PlayFilled = L("""<path d="M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z"/>""", "currentColor");
    /// <summary>Design: folder icon with "fill-blue-500/20" — a 20% tint of the stroke colour.</summary>
    public static readonly SvgDocument FolderTinted = L("""<path fill-opacity="0.2" fill="currentColor" d="M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z"/>""");
    public static readonly SvgDocument Activity = L("""<path d="M22 12h-2.48a2 2 0 0 0-1.93 1.46l-2.35 8.36a.25.25 0 0 1-.48 0L9.24 2.18a.25.25 0 0 0-.48 0l-2.35 8.36A2 2 0 0 1 4.49 12H2"/>""");
    public static readonly SvgDocument History = L("""<path d="M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l4 2"/>""");
    public static readonly SvgDocument FileText = L("""<path d="M6 22a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h8a2.4 2.4 0 0 1 1.704.706l3.588 3.588A2.4 2.4 0 0 1 20 8v12a2 2 0 0 1-2 2z"/><path d="M14 2v5a1 1 0 0 0 1 1h5"/><path d="M10 9H8"/><path d="M16 13H8"/><path d="M16 17H8"/>""");
    public static readonly SvgDocument Layers = L("""<path d="M12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83z"/><path d="M2 12a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 12"/><path d="M2 17a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 17"/>""");
    public static readonly SvgDocument Clock = L("""<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>""");
    public static readonly SvgDocument Scissors = L("""<circle cx="6" cy="6" r="3"/><path d="M8.12 8.12 12 12"/><path d="M20 4 8.12 15.88"/><circle cx="6" cy="18" r="3"/><path d="M14.8 14.8 20 20"/>""");
    public static readonly SvgDocument Plug = L("""<path d="M12 22v-5"/><path d="M15 8V2"/><path d="M17 8a1 1 0 0 1 1 1v4a4 4 0 0 1-4 4h-4a4 4 0 0 1-4-4V9a1 1 0 0 1 1-1z"/><path d="M9 8V2"/>""");
    public static readonly SvgDocument CornerLeftUp = L("""<path d="M14 9 9 4 4 9"/><path d="M20 20h-7a4 4 0 0 1-4-4V4"/>""");

    /// <summary>The RestDeck logo (repo-root <c>logo.svg</c>, embedded); its colours are baked into the document.</summary>
    public static readonly SvgDocument Logo = LoadLogo();

    static SvgDocument LoadLogo()
    {
        using var stream = typeof(AppIcons).Assembly.GetManifestResourceStream("RestDeck.logo.svg")
            ?? throw new InvalidOperationException("Embedded resource RestDeck.logo.svg is missing.");
        using var reader = new StreamReader(stream);
        return SvgDocument.Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// The logo rasterized to a square bitmap for the window/Dock icon. The tile is inset 100/1024 per side on a
    /// transparent background (Apple's app icon grid), so it is the same size as the other icons in the Dock.
    /// </summary>
    public static Bitmap LogoBitmap(int size)
    {
        using var backend = new SoftwareRenderBackend();
        using var target = backend.CreateOffscreenTarget(new PixelSize(size, size), 1.0);
        var options = new RenderOptions(Color.Transparent);
        float inset = size * 100 / 1024f;
        var tile = new Rect(inset, inset, size - 2 * inset, size - 2 * inset);
        target.Render(Logo.ToDisplayList(tile, SvgRenderOptions.Default), in options);
        var pixels = new byte[size * size * 4];
        target.ReadPixels(new PixelRect(0, 0, size, size), pixels, PixelFormat.Rgba8888);
        var icon = new Bitmap(new PixelSize(size, size), PixelFormat.Rgba8888);
        for (int y = 0; y < size; y++)
            pixels.AsSpan(y * size * 4, size * 4).CopyTo(icon.GetRow(y));
        return icon;
    }

    /// <summary>Sidebar icon per nav item id (design: layout-dashboard, calendar-clock, history, database, terminal).</summary>
    public static SvgDocument ForNav(string id) => id switch
    {
        "plans" => CalendarClock,
        "snapshots" => History,
        "repos" => Database,
        "tasks" => Terminal,
        _ => AwAUI.Icons.Lucide.LucideIcons.LayoutDashboard,
    };
}
