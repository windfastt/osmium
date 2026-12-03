namespace Osmium.Desktop.Theming;

/// <summary>
/// The main window's navigation rail: its pages in today's order (Ctrl+1 to Ctrl+8), the pages pinned at the bottom,
/// and when it narrows to icons only. All sizes are in device-independent pixels (1/96 inch), so the compact threshold
/// is the same at every display scaling.
/// </summary>
public static class RailLayout
{
    /// <summary>The rail's width, and its width when compact (icons only).</summary>
    public const double Width = 216, CompactWidth = 56;

    /// <summary>Below this client width the rail is compact.</summary>
    public const double CompactBelow = 1000;

    /// <summary>Item height and the inset around each item.</summary>
    public const double ItemHeight = 36, Inset = 4;

    /// <summary>Every page, in navigation order.</summary>
    public static IReadOnlyList<string> Pages { get; } = ["Compress", "Jobs", "Archives", "Lab", "Rules", "Cluster", "Settings", "Log"];

    /// <summary>The pages pinned in the rail's bottom group, under a divider.</summary>
    public static IReadOnlyList<string> BottomGroup { get; } = ["Settings", "Log"];

    /// <summary>Whether the rail is compact for a client width in DIPs.</summary>
    public static bool IsCompact(double clientWidthDips) => clientWidthDips < CompactBelow;

    /// <summary>Whether the rail is compact for a client width in physical pixels at a display scaling (1.0 = 96 DPI).</summary>
    public static bool IsCompact(int clientWidthPixels, double scaling) => IsCompact(clientWidthPixels / scaling);

    /// <summary>The page Ctrl+<paramref name="digit"/> opens (1 to 8), or null.</summary>
    public static string? PageForShortcut(int digit) => digit >= 1 && digit <= Pages.Count ? Pages[digit - 1] : null;
}
