<#
.SYNOPSIS
  Run by an all-users setup and uninstaller after close-running.ps1, before they change the installation folder: asks
  Windows' Restart Manager which processes, in any session, use a file in the folder.
.DESCRIPTION
  A check independent of close-running.ps1's open check. Restart Manager lists the processes that have a file open or
  loaded, also in other users' sessions; it is only asked, never told to close anything.

  Files directly in the folder whose names match a pattern in -Skip (comma separated, wildcards allowed) are left out:
  the uninstaller runs from the folder, and these scripts may too.

  Output lines: "registered: <n> files"; when a process uses a file, "used by: <program> (<process id>) in session <n>"
  for each process and "in use: <file>" for each file it uses (at most 20, found by halving the list).
  Exit code 0: no process uses a file in the folder. 1: some do. 2: this script failed.
#>
param(
    [Parameter(Mandatory)] [string] $Folder,
    [string] $Skip = ''
)
$ErrorActionPreference = 'Stop'
try {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class OsmiumFilesInUse
{
    [StructLayout(LayoutKind.Sequential)]
    struct RM_UNIQUE_PROCESS { public int dwProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll")]
    static extern int RmEndSession(uint session);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint session, uint files, string[] names, uint applications, IntPtr processes, uint services, string[] serviceNames);
    [DllImport("rstrtmgr.dll")]
    static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[] info, out uint rebootReasons);

    const int MoreData = 234;

    /// <summary>One line per process using any of the files: "program (process id) in session n".</summary>
    public static List<string> Users(string[] files)
    {
        uint session;
        int e = RmStartSession(out session, 0, new StringBuilder(33));
        if (e != 0) throw new InvalidOperationException("RmStartSession failed with " + e);
        try
        {
            for (int at = 0; at < files.Length; at += 500)
            {
                var batch = new string[Math.Min(500, files.Length - at)];
                Array.Copy(files, at, batch, 0, batch.Length);
                e = RmRegisterResources(session, (uint)batch.Length, batch, 0, IntPtr.Zero, 0, null);
                if (e != 0) throw new InvalidOperationException("RmRegisterResources failed with " + e);
            }
            RM_PROCESS_INFO[] info = new RM_PROCESS_INFO[0];
            uint count = 0, needed, reasons;
            for (int tries = 0; ; tries++)
            {
                e = RmGetList(session, out needed, ref count, info, out reasons);
                if (e == 0) break;
                if (e != MoreData || tries >= 5) throw new InvalidOperationException("RmGetList failed with " + e);
                info = new RM_PROCESS_INFO[needed + 4];
                count = (uint)info.Length;
            }
            var users = new List<string>();
            for (int i = 0; i < count; i++)
                users.Add(info[i].strAppName + " (" + info[i].Process.dwProcessId + ") in session " + info[i].TSSessionId);
            return users;
        }
        finally { RmEndSession(session); }
    }

    /// <summary>The files some process uses, at most <paramref name="max"/> of them: groups that Restart Manager
    /// reports in use are halved until single files remain. Asked only after the whole folder was reported in use.</summary>
    public static List<string> FilesInUse(string[] files, int max)
    {
        var found = new List<string>();
        var groups = new Stack<string[]>();
        groups.Push(files);
        while (groups.Count > 0 && found.Count < max)
        {
            string[] group = groups.Pop();
            if (Users(group).Count == 0) continue;
            if (group.Length == 1) { found.Add(group[0]); continue; }
            int half = group.Length / 2;
            var second = new string[group.Length - half];
            Array.Copy(group, half, second, 0, second.Length);
            var first = new string[half];
            Array.Copy(group, 0, first, 0, half);
            groups.Push(second);
            groups.Push(first);
        }
        return found;
    }
}
'@

    $dir = [IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\'
    $patterns = @($Skip -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $files = @(Get-ChildItem -LiteralPath $dir -File -Recurse -Force | Where-Object {
        $file = $_
        -not ($file.DirectoryName.TrimEnd('\') + '\' -eq $dir -and @($patterns | Where-Object { $file.Name -like $_ }).Count -gt 0)
    } | ForEach-Object { $_.FullName })
    Write-Output "registered: $($files.Count) files"
    if ($files.Count -eq 0) { exit 0 }
    $users = @([OsmiumFilesInUse]::Users([string[]] $files) | Where-Object { $_ -notlike "* ($PID) in session *" })
    if ($users.Count -eq 0) { exit 0 }
    foreach ($user in $users) { Write-Output "used by: $user" }
    foreach ($file in [OsmiumFilesInUse]::FilesInUse([string[]] $files, 20)) { Write-Output "in use: $file" }
    exit 1
} catch {
    Write-Output "failed: $($_.Exception.Message)"
    exit 2
}
