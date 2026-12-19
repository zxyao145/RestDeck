using System.Globalization;

namespace RestDeck;

/// <summary>
/// Reusable Tailwind class strings from the design. Kept as whole literals so AwAUI's
/// build-time Tailwind scanner generates every class (interpolated pieces are not scanned).
/// </summary>
public static class Ui
{
    public const string Card = "rounded-lg border border-zinc-200 bg-white dark:border-zinc-800 dark:bg-zinc-900";

    // Buttons (applied as Class overrides on Shadcn <Button>; tailwind-merge drops the conflicting defaults).
    public const string BtnPrimary = "h-7 gap-1.5 rounded-md bg-zinc-900 px-3 text-xs font-medium text-white shadow-xs hover:bg-zinc-800 dark:bg-zinc-100 dark:text-zinc-900 dark:hover:bg-zinc-200";
    public const string BtnOutline = "h-7 gap-1.5 rounded-md border-zinc-200 bg-white px-3 text-xs font-medium shadow-none hover:bg-zinc-50 dark:border-zinc-700 dark:bg-zinc-800 dark:hover:bg-zinc-700";
    public const string BtnOutlineXs = "h-6 gap-1 rounded border-zinc-200 bg-white px-2.5 text-[11px] font-medium shadow-none hover:bg-zinc-50 dark:border-zinc-700 dark:bg-zinc-800 dark:hover:bg-zinc-700";
    public const string BtnOutlineXsWarn = "h-6 gap-1 rounded border-amber-300 bg-white px-2.5 text-[11px] font-medium text-amber-600 shadow-none hover:bg-zinc-50 dark:border-amber-700 dark:bg-zinc-800 dark:text-amber-400 dark:hover:bg-zinc-700";
    public const string BtnTerminal = "h-6 gap-1 rounded border border-zinc-700 bg-zinc-800 px-2 text-[11px] font-normal text-zinc-200 hover:bg-zinc-700 hover:text-zinc-200";

    // Forms
    public const string FieldLabel = "mb-1 block text-xs font-medium text-zinc-700 dark:text-zinc-300";
    public const string Input = "h-7 rounded-md border-zinc-200 bg-white px-2.5 font-mono text-xs shadow-none md:text-xs dark:border-zinc-700 dark:bg-zinc-950";
    public const string InputNumber = "h-6 rounded border-zinc-200 bg-white px-2 font-mono text-xs tabular-nums shadow-none md:text-xs dark:border-zinc-700 dark:bg-zinc-950";
    public const string Select = "h-7 w-full justify-start rounded-md border-zinc-200 bg-white py-1 pl-2.5 text-left text-xs shadow-none dark:border-zinc-700 dark:bg-zinc-950";

    // Dialog chrome
    public const string DialogHeader = "flex items-center justify-between border-b border-zinc-200 px-4 py-3 dark:border-zinc-800";
    public const string DialogFooter = "flex items-center justify-end gap-2 border-t border-zinc-200 bg-zinc-50 px-4 py-2.5 dark:border-zinc-800 dark:bg-zinc-900/50";
    public const string DialogFooterSplit = "flex items-center justify-between gap-2 border-t border-zinc-200 bg-zinc-50 px-4 py-2.5 dark:border-zinc-800 dark:bg-zinc-900/50";
    public const string CliBox = "rounded-md border border-zinc-800 bg-zinc-950 p-3 text-zinc-200";
    public const string CliCaption = "font-mono text-[10px] uppercase tracking-wider text-zinc-400";
    public const string CliText = "whitespace-pre-wrap font-mono text-[11px] leading-relaxed text-emerald-400";

    // Chips / badges
    public const string ChipMono = "rounded border-zinc-200 bg-zinc-100 px-1.5 py-0.5 font-mono text-[10px] font-normal text-zinc-600 dark:border-zinc-700 dark:bg-zinc-800 dark:text-zinc-300";
    public const string Tag = "rounded border-transparent bg-zinc-100 px-1.5 py-0.5 font-mono text-[10px] font-normal text-zinc-600 dark:bg-zinc-800 dark:text-zinc-400";
    public const string Retention = "rounded border-blue-200/60 bg-blue-50 px-1.5 py-0.5 font-mono text-[10px] font-normal text-blue-700 dark:border-blue-800/60 dark:bg-blue-950/50 dark:text-blue-300";
    public const string StatusOk = "gap-1 rounded border-emerald-200/60 bg-emerald-50 px-1.5 py-0.5 text-[10px] font-medium text-emerald-700 dark:border-emerald-800/60 dark:bg-emerald-950/60 dark:text-emerald-400";
    public const string StatusRunning = "gap-1 rounded border-amber-200/60 bg-amber-50 px-1.5 py-0.5 text-[10px] font-medium text-amber-700 dark:border-amber-800/60 dark:bg-amber-950/60 dark:text-amber-400";
    public const string StatusLocked = "gap-1 rounded border-amber-200/70 bg-amber-50 px-1.5 py-0.5 text-[10px] font-medium text-amber-700 dark:border-amber-800/70 dark:bg-amber-950/60 dark:text-amber-400";
    public const string StatusReady = "gap-1 rounded border-emerald-200/70 bg-emerald-50 px-1.5 py-0.5 text-[10px] font-medium text-emerald-700 dark:border-emerald-800/70 dark:bg-emerald-950/60 dark:text-emerald-400";

    // Tables
    public const string TableHeadRow = "border-b border-zinc-200 bg-zinc-50 hover:bg-zinc-50 dark:border-zinc-800 dark:bg-zinc-950/60 dark:hover:bg-zinc-950/60";
    public const string Th = "h-auto px-2 py-2 text-[11px] font-medium text-zinc-500";
    public const string Tr = "border-zinc-100 hover:bg-zinc-50 dark:border-zinc-800/70 dark:hover:bg-zinc-800/40";
    public const string TdMono = "px-2 py-2 font-mono text-[11px] text-zinc-600 dark:text-zinc-400";

    /// <summary>JS-style number formatting (<c>${x}</c>) independent of the user's locale.</summary>
    public static string Num(double value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Fixed(double value, int digits) => value.ToString("F" + digits, CultureInfo.InvariantCulture);
}
