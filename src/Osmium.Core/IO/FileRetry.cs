using System.Runtime.InteropServices;

namespace Osmium.Core.IO;

/// <summary>
/// Antivirus scanners and indexers (e.g. Windows Defender) briefly lock files that were just written, which makes
/// an immediate rename fail with a sharing violation. Retry for up to ~3 seconds before giving up, waiting on the
/// cancellation rather than sleeping. Only those passing errors are retried; every other error (a name too long or not
/// valid, a folder that is missing, a read-only file or a folder in the way, a replace the permissions deny) fails at once.
/// </summary>
public static partial class FileRetry
{
    public static void Move(string source, string destination, bool overwrite, CancellationToken ct = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                BeforeMoveOverride?.Invoke(attempt);
                File.Move(source, destination, overwrite);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Passing(e, source, destination)
                && attempt < 30 && !ct.IsCancellationRequested && File.Exists(source) && !(File.Exists(destination) && !overwrite))
            {
                ct.WaitHandle.WaitOne(100);
            }
        }
    }

    private static readonly AsyncLocal<Action<int>?> BeforeMoveSeam = new();

    /// <summary>For tests (this async flow only): called with the attempt's number before each attempt of
    /// <see cref="Move"/>; what it throws counts as that attempt's error.</summary>
    internal static Action<int>? BeforeMoveOverride { get => BeforeMoveSeam.Value; set => BeforeMoveSeam.Value = value; }

    /// <summary>
    /// Whether the error is one that goes away by itself: on Windows a sharing or lock violation (another program has
    /// the file open), or access denied where the file in the way is held by another program or is being deleted,
    /// which is what a scanner holding the file being replaced gives; also when the name is free by the time the denial
    /// is looked into (the file being deleted there has gone), worth another attempt within the same few seconds.
    /// Access denied every time is not: a read-only file or a folder in the way, or a file or folder whose permissions
    /// refuse this replace. An allow-list: anything not named here is permanent.
    /// </summary>
    private static bool Passing(Exception e, string source, string destination)
    {
        if (!OperatingSystem.IsWindows()) return false;
        // A folder where the file should go denies access on Windows too, and always will.
        if (Directory.Exists(destination)) return false;
        if (e is UnauthorizedAccessException)
            return !ReadOnly(destination) && Probe(source) is Access.Free or Access.Held && Probe(destination) is not Access.Denied;
        const int SharingViolation = 32, LockViolation = 33;
        uint hr = unchecked((uint)e.HResult);
        return (hr & 0xFFFF0000u) == 0x80070000u && (hr & 0xFFFF) is SharingViolation or LockViolation;
    }

    private enum Access { Free, Held, Denied, Missing }

    /// <summary>
    /// Windows: whether this process may delete <paramref name="path"/> (itself, never a link's target), which a move
    /// needs of both the file moved and the file it replaces. Held: another program has it open without sharing that
    /// right, or it is being deleted; both pass. Denied: the permissions refuse it (or it cannot be told), every time.
    /// </summary>
    private static Access Probe(string path)
    {
        const uint Delete = 0x00010000, ShareAll = 7, OpenExisting = 3, OpenReparsePoint = 0x00200000;
        const int FileNotFound = 2, PathNotFound = 3, AccessDenied = 5, SharingViolation = 32, LockViolation = 33;
        const int StatusDeletePending = unchecked((int)0xC0000056);
        string full = Path.GetFullPath(path);
        if (full.Length >= 260 && !full.StartsWith(@"\\?\", StringComparison.Ordinal))
            full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        nint h = CreateFileW(full, Delete, ShareAll, 0, OpenExisting, OpenReparsePoint, 0);
        if (h != -1)
        {
            CloseHandle(h);
            return Access.Free;
        }
        int error = Marshal.GetLastPInvokeError();
        return error switch
        {
            SharingViolation or LockViolation => Access.Held,
            AccessDenied when RtlGetLastNtStatus() == StatusDeletePending => Access.Held,
            FileNotFound or PathNotFound => Access.Missing,
            _ => Access.Denied,
        };
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    /// <summary>The NT status of the last failed call on this thread, which tells a file being deleted from one the
    /// permissions refuse (both are access denied).</summary>
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ntdll.dll")]
    private static partial int RtlGetLastNtStatus();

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
