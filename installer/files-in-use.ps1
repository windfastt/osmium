<#
.SYNOPSIS
  Run by an all-users setup and uninstaller after close-running.ps1, before they change the installation folder: asks
  Windows' Restart Manager which processes, in any session, use a file in the folder.
.DESCRIPTION
  A check independent of close-running.ps1's open check. Restart Manager lists the processes that have a file open or
  loaded, also in other users' sessions; it is only asked, never told to close anything. Its functions are declared in
  memory: nothing is compiled, since a compiler writes its output to the user's temporary folder before loading it.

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
$env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
# Setup and the uninstaller run this script elevated. Windows PowerShell would look for a command's module in the user's
# own Documents folder first, so before any command the module path is PowerShell's own folder, which only
# administrators change.
$ErrorActionPreference = 'Stop'
try {
    # Restart Manager's functions, declared in an assembly that exists only in memory.
    $assembly = [Reflection.Emit.AssemblyBuilder]::DefineDynamicAssembly(
        (New-Object Reflection.AssemblyName 'OsmiumRestartManager'), [Reflection.Emit.AssemblyBuilderAccess]::Run)
    $builder = $assembly.DefineDynamicModule('OsmiumRestartManager').DefineType('OsmiumRestartManager', 'Public, Class, Sealed, Abstract')
    $uintRef = [uint32].MakeByRefType()
    $functions = [ordered]@{
        RmStartSession      = @($uintRef, [int], [Text.StringBuilder])
        RmEndSession        = @([uint32])
        RmRegisterResources = @([uint32], [uint32], [string[]], [uint32], [IntPtr], [uint32], [IntPtr])
        RmGetList           = @([uint32], $uintRef, $uintRef, [IntPtr], $uintRef)
    }
    foreach ($name in $functions.Keys) {
        $method = $builder.DefinePInvokeMethod($name, 'rstrtmgr.dll', [Reflection.MethodAttributes]'Public, Static, PinvokeImpl',
            [Reflection.CallingConventions]::Standard, [int], [Type[]] $functions[$name],
            [Runtime.InteropServices.CallingConvention]::Winapi, [Runtime.InteropServices.CharSet]::Unicode)
        $method.SetImplementationFlags([Reflection.MethodImplAttributes]::PreserveSig)
    }
    $rm = $builder.CreateType()

    # RM_PROCESS_INFO: process id at 0 (with its start time, 12 bytes), the program's name in 256 UTF-16 characters at
    # 12, the service's in 64 at 524, then application type, status, session id at 660 and restartable: 668 bytes.
    $infoSize = 668

    # One line per process using any of the files: "program (process id) in session n".
    function Users([string[]] $group) {
        [uint32] $session = 0
        $e = $rm::RmStartSession([ref] $session, 0, (New-Object Text.StringBuilder 33))
        if ($e -ne 0) { throw "RmStartSession failed with $e" }
        $buffer = [IntPtr]::Zero
        try {
            for ($at = 0; $at -lt $group.Count; $at += 500) {
                [string[]] $batch = @($group[$at..([Math]::Min($at + 499, $group.Count - 1))])
                $e = $rm::RmRegisterResources($session, [uint32] $batch.Count, $batch, 0, [IntPtr]::Zero, 0, [IntPtr]::Zero)
                if ($e -ne 0) { throw "RmRegisterResources failed with $e" }
            }
            [uint32] $needed = 0
            [uint32] $count = 0
            [uint32] $reasons = 0
            for ($tries = 0; ; $tries++) {
                $e = $rm::RmGetList($session, [ref] $needed, [ref] $count, $buffer, [ref] $reasons)
                if ($e -eq 0) { break }
                if ($e -ne 234 -or $tries -ge 5) { throw "RmGetList failed with $e" }
                if ($buffer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::FreeHGlobal($buffer) }
                $count = $needed + 4
                $buffer = [Runtime.InteropServices.Marshal]::AllocHGlobal([int] ($count * $infoSize))
            }
            for ($i = 0; $i -lt $count; $i++) {
                $info = [IntPtr] ($buffer.ToInt64() + $i * $infoSize)
                $id = [Runtime.InteropServices.Marshal]::ReadInt32($info, 0)
                $program = [Runtime.InteropServices.Marshal]::PtrToStringUni([IntPtr] ($info.ToInt64() + 12))
                $inSession = [Runtime.InteropServices.Marshal]::ReadInt32($info, 660)
                "$program ($id) in session $inSession"
            }
        } finally {
            if ($buffer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::FreeHGlobal($buffer) }
            [void] $rm::RmEndSession($session)
        }
    }

    # The files some process uses, at most $max of them: groups Restart Manager reports in use are halved until single
    # files remain. Asked only after the whole folder was reported in use.
    function FilesInUse([string[]] $all, [int] $max) {
        $found = New-Object System.Collections.Generic.List[string]
        $groups = New-Object System.Collections.Generic.Stack[object]
        $groups.Push($all)
        while ($groups.Count -gt 0 -and $found.Count -lt $max) {
            [string[]] $group = $groups.Pop()
            if (@(Users $group).Count -eq 0) { continue }
            if ($group.Count -eq 1) { $found.Add($group[0]); continue }
            $half = [int] [Math]::Floor($group.Count / 2)
            $groups.Push([string[]] @($group[$half..($group.Count - 1)]))
            $groups.Push([string[]] @($group[0..($half - 1)]))
        }
        $found
    }

    $dir = [IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\'
    $patterns = @($Skip -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $files = @(Get-ChildItem -LiteralPath $dir -File -Recurse -Force | Where-Object {
        $file = $_
        -not ($file.DirectoryName.TrimEnd('\') + '\' -eq $dir -and @($patterns | Where-Object { $file.Name -like $_ }).Count -gt 0)
    } | ForEach-Object { $_.FullName })
    Write-Output "registered: $($files.Count) files"
    if ($files.Count -eq 0) { exit 0 }
    $users = @(Users $files | Where-Object { $_ -notlike "* ($PID) in session *" })
    if ($users.Count -eq 0) { exit 0 }
    foreach ($user in $users) { Write-Output "used by: $user" }
    foreach ($file in FilesInUse $files 20) { Write-Output "in use: $file" }
    exit 1
} catch {
    Write-Output "failed: $($_.Exception.Message)"
    exit 2
}
