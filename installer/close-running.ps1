<#
.SYNOPSIS
  Run by an all-users setup before it changes the installation folder, and by its uninstaller before it removes it:
  closes every Osmium started from the folder, in any user's session, and says whether anything still holds a file there.
.DESCRIPTION
  Setup may run as SYSTEM (a managed deployment), where Windows' Restart Manager cannot close a program in a user's
  session. So each user who runs Osmium from the folder (the tray process -Tray, or the window process -Window, which can
  outlive a tray that crashed) is asked to quit, through a one-time scheduled task that runs the tray's '--quit' in that
  user's session: the tray exits the way its own Exit does, closing its window and canceling running jobs so that their
  part files are removed; with no tray running, '--quit' asks a window left alone to exit and ends it after ten seconds.
  This script itself ends nothing by force.

  Then every file in the folder is opened for writing without sharing. A file that cannot be opened is in use, and
  setup must not start replacing files: it would stop part way and leave two versions in the folder. Files directly in
  the folder whose names match a pattern in -Skip (comma separated, wildcards allowed) are left out: the uninstaller
  runs from the folder, and this script may too.

  Output lines: "closed: <user>" for each user whose Osmium was asked to quit and did; "checked: <n> files";
  "in use: <file>" and
  "running: <program> (<id>) for <user> in session <n>" for what is left. Exit code 0: nothing holds a file in the
  folder. 1: something does. 2: this script failed.
#>
param(
    [Parameter(Mandatory)] [string] $Folder,
    [string] $Tray = 'Osmium.App.exe',
    [string] $Window = 'Osmium.Window.exe',
    [int] $WaitSeconds = 60,
    [string] $Skip = ''
)
$env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
# Setup and the uninstaller run this script elevated. Windows PowerShell would look for a command's module in the user's
# own Documents folder first, so before any command the module path is PowerShell's own folder, which only
# administrators change, and the modules this script uses are loaded from there by full path.
$ErrorActionPreference = 'Stop'
try {
    Import-Module ([IO.Path]::Combine($PSHOME, 'Modules', 'CimCmdlets'))
    Import-Module ([IO.Path]::Combine($PSHOME, 'Modules', 'ScheduledTasks'))
    $dir = [IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\'
    $trayPath = $dir + $Tray
    $windowPath = $dir + $Window

    # Osmium's processes started from the folder: trays and windows.
    function Running {
        @(Get-CimInstance Win32_Process -Filter "Name = '$Tray' OR Name = '$Window'" |
            Where-Object { $_.ExecutablePath -and ($_.ExecutablePath -eq $trayPath -or $_.ExecutablePath -eq $windowPath) })
    }
    function Owner($process) {
        $o = Invoke-CimMethod -InputObject $process -MethodName GetOwner
        if ($o.ReturnValue -ne 0 -or -not $o.User) { return $null }
        if ($o.Domain) { "$($o.Domain)\$($o.User)" } else { $o.User }
    }

    # 1. Ask each user's Osmium to quit, as that user, in that user's session.
    $users = @(Running | ForEach-Object { Owner $_ } | Where-Object { $_ } | Sort-Object -Unique)
    $asked = @()
    foreach ($user in $users) {
        $name = 'Osmium update ' + [guid]::NewGuid().ToString('N')
        try {
            $action = New-ScheduledTaskAction -Execute $trayPath -Argument '--quit'
            $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
            Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Settings $settings | Out-Null
            Start-ScheduledTask -TaskName $name
            $asked += $user
            $deadline = (Get-Date).AddSeconds(30)
            do { Start-Sleep -Milliseconds 500 } while ((Get-ScheduledTask -TaskName $name).State -eq 'Running' -and (Get-Date) -lt $deadline)
        } catch {
            Write-Output "not asked: $user ($($_.Exception.Message))"
        } finally {
            Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
        }
    }

    # 2. Wait for the trays to finish their jobs' cancellation and exit, and for their windows to close.
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    while ((Running).Count -gt 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    $left = @(Running | ForEach-Object { Owner $_ })
    foreach ($user in $asked) { if ($left -notcontains $user) { Write-Output "closed: $user" } }

    # 3. Is any file in the folder still in use? A few tries, as a virus scanner may hold a file for a moment.
    $patterns = @($Skip -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $files = @(Get-ChildItem -LiteralPath $dir -File -Recurse -Force -ErrorAction SilentlyContinue | Where-Object {
        $file = $_
        -not ($file.DirectoryName.TrimEnd('\') + '\' -eq $dir -and @($patterns | Where-Object { $file.Name -like $_ }).Count -gt 0)
    })
    Write-Output "checked: $($files.Count) files"
    # OSMIUM_CHECK_TRACE=1 prints each file's outcome, and how this PowerShell runs.
    $trace = $env:OSMIUM_CHECK_TRACE -eq '1'
    if ($trace) {
        Write-Output "trace: PowerShell $($PSVersionTable.PSVersion), CLR $([Environment]::Version), 64-bit $([Environment]::Is64BitProcess), as $([Security.Principal.WindowsIdentity]::GetCurrent().Name)"
    }
    $busy = New-Object System.Collections.Generic.List[string]
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        $busy.Clear()
        foreach ($file in $files) {
            # A read-only file cannot be opened for writing; setup clears the attribute before replacing it.
            $access = [IO.FileAccess]::ReadWrite
            if ($file.IsReadOnly) { $access = [IO.FileAccess]::Read }
            $outcome = 'free'
            try {
                $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, $access, [IO.FileShare]::None)
                $stream.Dispose()
            } catch {
                # One catch for every error, unwrapped here: a .NET method's exception reaches PowerShell wrapped, and
                # only a file that is gone counts as free.
                $e = $_.Exception
                $chain = $e.GetType().FullName
                while ($e.InnerException) { $e = $e.InnerException; $chain += ' > ' + $e.GetType().FullName }
                if ($e -is [IO.FileNotFoundException] -or $e -is [IO.DirectoryNotFoundException]) { $outcome = "gone ($chain)" }
                else { $outcome = "in use ($chain`: $($e.Message))"; $busy.Add($file.FullName) }
            }
            if ($trace) { Write-Output "trace: try $attempt, $($file.FullName), read-only $($file.IsReadOnly), $access`: $outcome" }
        }
        if ($busy.Count -eq 0) { break }
        Start-Sleep -Seconds 1
    }
    if ($busy.Count -eq 0) { exit 0 }

    foreach ($file in $busy) { Write-Output "in use: $file" }
    # Name the programs that run from the folder or load a file from it, where Windows lets us see them.
    foreach ($p in Get-Process) {
        if ($p.Id -eq $PID) { continue }
        $paths = @()
        try { $paths = @($p.Modules | ForEach-Object { $_.FileName }) } catch { }
        if (@($paths | Where-Object { $_ -and $_.StartsWith($dir, [StringComparison]::OrdinalIgnoreCase) }).Count -eq 0) { continue }
        $cim = Get-CimInstance Win32_Process -Filter "ProcessId = $($p.Id)" -ErrorAction SilentlyContinue
        $user = if ($cim) { Owner $cim } else { $null }
        Write-Output "running: $($p.ProcessName) ($($p.Id)) for $(if ($user) { $user } else { 'another user' }) in session $($p.SessionId)"
    }
    exit 1
} catch {
    Write-Output "failed: $($_.Exception.Message)"
    exit 2
}
