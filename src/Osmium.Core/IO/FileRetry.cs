namespace Osmium.Core.IO;

/// <summary>
/// Antivirus scanners and indexers (e.g. Windows Defender) briefly lock files that were just written, which makes
/// an immediate rename fail with a sharing violation. Retry for up to ~3 seconds before giving up, waiting on the
/// cancellation rather than sleeping. Only those passing errors are retried; every other error (a name too long or not
/// valid, a folder that is missing, a read-only file or a folder in the way) fails at once.
/// </summary>
public static class FileRetry
{
    public static void Move(string source, string destination, bool overwrite, CancellationToken ct = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Passing(e, destination)
                && attempt < 30 && !ct.IsCancellationRequested && File.Exists(source) && !(File.Exists(destination) && !overwrite))
            {
                ct.WaitHandle.WaitOne(100);
            }
        }
    }

    /// <summary>
    /// Whether the error is one that goes away by itself: on Windows a sharing or lock violation (another program has
    /// the file open), or access denied, which is what a scanner holding the file being replaced gives, unless the
    /// file in the way is read-only, which denies access every time. An allow-list: anything not named here is permanent.
    /// </summary>
    private static bool Passing(Exception e, string destination)
    {
        if (!OperatingSystem.IsWindows()) return false;
        // A folder where the file should go denies access on Windows too, and always will.
        if (Directory.Exists(destination)) return false;
        if (e is UnauthorizedAccessException) return !ReadOnly(destination);
        const int SharingViolation = 32, LockViolation = 33;
        uint hr = unchecked((uint)e.HResult);
        return (hr & 0xFFFF0000u) == 0x80070000u && (hr & 0xFFFF) is SharingViolation or LockViolation;
    }

    private static bool ReadOnly(string path)
    {
        try { return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Before an existing file is replaced as the user chose (Overwrite): clears its ReadOnly attribute on Windows,
    /// where a read-only file cannot be replaced. Never on a link, whose target is not the file being replaced.
    /// </summary>
    public static void AllowReplace(string target)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var info = new FileInfo(target);
            if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(target, info.Attributes & ~FileAttributes.ReadOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
