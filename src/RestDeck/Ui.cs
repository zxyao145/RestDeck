using System.Globalization;

namespace RestDeck;

/// <summary>
/// Reusable Tailwind class strings (Arc semantic tokens). Kept as whole literals so AwAUI's
/// build-time Tailwind scanner generates every class (interpolated pieces are not scanned).
/// </summary>
public static class Ui
{
    /// <summary>Compact Arc badge for dense rows (tags, chips, status pills).</summary>
    public const string BadgeSm = "min-h-5 px-2 py-0 text-[11px]";
    public const string BadgeMono = "min-h-5 px-2 py-0 font-mono text-[11px]";

    public const string SectionIcon = "size-4 shrink-0 text-blue-600 dark:text-blue-400";
    public const string IconTile = "flex size-10 shrink-0 items-center justify-center rounded-xl bg-blue-50 text-blue-600 dark:bg-blue-950 dark:text-blue-400";
    public const string RemoveButton = "w-7 px-0 text-secondary hover:bg-danger-subtle hover:text-danger";
    public const string DetailTip = "max-w-xl wrap-anywhere whitespace-pre-wrap font-mono";

    /// <summary>Title row at the top of a card/panel.</summary>
    public const string PanelHeader = "flex items-center justify-between shrink-0 gap-2 border-b border-border-subtle px-4 py-3";

    /// <summary>
    /// Centers a dialog without a transform (Arc centers with -translate-x/y-1/2). AwAUI hit-tests text inputs against the
    /// untransformed layout box, so inside a translated dialog every click landed at offset 0: no drag-select, and a
    /// double-click picked the first word. The dialog's place and size on screen are unchanged.
    /// </summary>
    public const string DialogCentered = "inset-0 m-auto h-fit translate-none";

    /// <summary>Small label/value pair used in stat grids.</summary>
    public const string StatLabel = "text-xs text-secondary";

    /// <summary>JS-style number formatting (<c>${x}</c>) independent of the user's locale.</summary>
    public static string Num(double value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Storage(double gb) => gb is > 0 and < 0.01
        ? Services.Fmt.Bytes((long)System.Math.Round(gb * 1e9))
        : gb.ToString("0.##", CultureInfo.InvariantCulture) + " GB";

    public static string Fixed(double value, int digits) => value.ToString("F" + digits, CultureInfo.InvariantCulture);
}
