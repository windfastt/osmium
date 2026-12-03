using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Osmium.Ui.Pages.Parts;

/// <summary>
/// Puts a secret (the cluster key) on the clipboard so that Windows keeps it out of clipboard history and cloud
/// clipboard sync and clipboard monitors skip it: in one clipboard write, the text beside the formats
/// ExcludeClipboardContentFromMonitorProcessing, CanIncludeInClipboardHistory = 0 and CanUploadToCloudClipboard = 0.
/// Elsewhere (Linux test runs) the plain text only.
/// </summary>
internal static partial class SecretClipboard
{
    /// <summary>The formats written beside the text on Windows.</summary>
    public static IReadOnlyList<string> ExclusionFormats { get; } =
        ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    /// <summary>Tests and the self-test: receives the text and the formats instead of the clipboard.</summary>
    internal static Action<string, IReadOnlyList<string>>? Seam { get; set; }

    /// <summary>Copies <paramref name="secret"/>; false when the clipboard could not be opened (another program holds it).</summary>
    public static async Task<bool> CopyAsync(TopLevel? owner, string secret)
    {
        if (Seam is { } seam)
        {
            seam(secret, OperatingSystem.IsWindows() ? ExclusionFormats : []);
            return true;
        }
        if (OperatingSystem.IsWindows()) return CopyWindows(secret);
        if (owner?.Clipboard is not { } clipboard) return false;
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, secret);
        return true;
    }

    private const uint CF_UNICODETEXT = 13, GMEM_MOVEABLE = 0x0002;

    private static bool CopyWindows(string secret)
    {
        // The clipboard can be held by another program for a moment.
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(0)) break;
            if (attempt == 9) return false;
            Thread.Sleep(20);
        }
        try
        {
            if (!EmptyClipboard()) return false;
            if (!SetText(secret)) return false;
            SetDword(ExclusionFormats[0], 0);
            SetDword(ExclusionFormats[1], 0);
            SetDword(ExclusionFormats[2], 0);
            return true;
        }
        finally { CloseClipboard(); }
    }

    private static unsafe bool SetText(string text)
    {
        nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
        nint h = GlobalAlloc(GMEM_MOVEABLE, bytes);
        if (h == 0) return false;
        char* p = (char*)GlobalLock(h);
        if (p == null) { GlobalFree(h); return false; }
        try
        {
            text.AsSpan().CopyTo(new Span<char>(p, text.Length));
            p[text.Length] = '\0';
        }
        finally { GlobalUnlock(h); }
        if (SetClipboardData(CF_UNICODETEXT, h) != 0) return true;
        GlobalFree(h);
        return false;
    }

    private static unsafe void SetDword(string format, uint value)
    {
        uint id = RegisterClipboardFormatW(format);
        if (id == 0) return;
        nint h = GlobalAlloc(GMEM_MOVEABLE, sizeof(uint));
        if (h == 0) return;
        uint* p = (uint*)GlobalLock(h);
        if (p == null) { GlobalFree(h); return; }
        *p = value;
        GlobalUnlock(h);
        if (SetClipboardData(id, h) == 0) GlobalFree(h);
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetClipboardData(uint format, nint data);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterClipboardFormatW(string format);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalLock(nint h);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint h);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint h);
}
