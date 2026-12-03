using System.Runtime.InteropServices;

namespace Osmium.Ui.Host;

/// <summary>
/// Renders what this process put on the clipboard into the clipboard itself, so it stays after the process ends. Works
/// on the UI thread with no window open, because the clipboard's data object belongs to the thread, not a window.
/// </summary>
internal static partial class ClipboardFlush
{
    /// <summary>The HRESULT of OleFlushClipboard; S_OK also when this process does not own the clipboard.</summary>
    public static int Flush()
    {
        try { return OleFlushClipboard(); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return e.HResult; }
    }

    [LibraryImport("ole32.dll")]
    private static partial int OleFlushClipboard();
}
