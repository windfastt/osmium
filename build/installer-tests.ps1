<#
.SYNOPSIS
  Installs, upgrades and uninstalls Osmium with its setup program on this Windows machine and checks what each step
  leaves behind: per user, for all users (refused outside Program Files, replacing a per-user copy, with and without
  the firewall task, into a folder of its own inside Program Files), silently as SYSTEM while Osmium runs (its tray and
  window, or a window left alone after its tray ended), and over Osmium 0.1.1 while it runs, per user and as SYSTEM for
  all users; after each all-users install, that standard users cannot change the installed files. Meant for a
  disposable machine such as a CI runner: it changes HKCU, HKLM, PATH and the firewall, and removes Osmium at the end.
.PARAMETER PreviousSetupName
  The 0.1.1 setup to upgrade over, as released (the x64 one by default; the ARM64 one on an ARM64 machine).
.PARAMETER PreviousSha256
  The SHA-256 published with that setup; it runs only when the downloaded file has it.
.EXAMPLE
  pwsh build/installer-tests.ps1 -Setup artifacts/installer/Osmium-1.2.3-win-x64-setup.exe
.EXAMPLE
  pwsh build/installer-tests.ps1 -Setup artifacts/installer/Osmium-1.2.3-win-arm64-setup.exe `
    -PreviousSetupName Osmium-0.1.1-win-arm64-setup.exe -PreviousSha256 45E274825588734A1EE077F3A0CE4E73464866615935F45F18F41CC30E00CC31
#>
param(
    [Parameter(Mandatory)] [string] $Setup,
    [ValidatePattern('^Osmium-0\.1\.1-win-(x64|arm64)-setup\.exe$')] [string] $PreviousSetupName = 'Osmium-0.1.1-win-x64-setup.exe',
    [ValidatePattern('^[0-9A-Fa-f]{64}$')] [string] $PreviousSha256 = '688440FE5449382D5448CF66A1A38474FDFB1E42377789445AFB383977012B5E'
)
$ErrorActionPreference = 'Stop'

$work = 'C:\osmium-installer-tests'
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $work | Out-Null
# A copy at a path without spaces, so the SYSTEM task's command line needs no quoting.
$setupExe = Join-Path $work 'setup.exe'
Copy-Item $Setup $setupExe

$appId = '{4D1B6E1C-7A0F-4E7B-9C1E-2B6F0A9E5D31}_is1'
$uninstallKey = "Software\Microsoft\Windows\CurrentVersion\Uninstall\$appId"
$runKey = 'Software\Microsoft\Windows\CurrentVersion\Run'
$perUserDir = Join-Path $env:LOCALAPPDATA 'Programs\Osmium'
$allUsersDir = Join-Path $env:ProgramFiles 'Osmium'
$uacOff = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name EnableLUA -ErrorAction SilentlyContinue).EnableLUA -eq 0
Write-Host "User Account Control is $(if ($uacOff) { 'off' } else { 'on' }); this shell runs as $([Security.Principal.WindowsIdentity]::GetCurrent().Name)"

$failures = [Collections.Generic.List[string]]::new()
function Check([bool] $ok, [string] $what) {
    if ($ok) { Write-Host "  ok: $what" } else { Write-Host "::error::$what"; $failures.Add($what) }
}
# Standard users may read and run an all-users install, never change it: no file or folder in $dir, $dir included, may
# give Everyone, INTERACTIVE, Authenticated Users or Users a right to change it, inherited or not. Reading the ACLs works
# whatever User Account Control is set to.
function CheckNoStandardWrite([string] $dir, [string] $after) {
    if (-not (Test-Path -LiteralPath $dir)) { Check $false "after $after, $dir is not there to read its ACLs"; return }
    $writeRights = [Security.AccessControl.FileSystemRights]'WriteData, AppendData, WriteExtendedAttributes, WriteAttributes, DeleteSubdirectoriesAndFiles, Delete, ChangePermissions, TakeOwnership'
    $standard = 'S-1-1-0', 'S-1-5-4', 'S-1-5-11', 'S-1-5-32-545' # Everyone, INTERACTIVE, Authenticated Users, Users
    $items = @(Get-Item -LiteralPath $dir -Force) + @(Get-ChildItem -LiteralPath $dir -Recurse -Force)
    $changeable = @($items | Where-Object {
        $rules = (Get-Acl -LiteralPath $_.FullName).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        @($rules | Where-Object { $_.AccessControlType -eq 'Allow' -and $standard -contains $_.IdentityReference.Value -and ($_.FileSystemRights -band $writeRights) }).Count -gt 0
    })
    Check ($changeable.Count -eq 0) "after $after, standard users cannot change any of the $($items.Count) files and folders in $dir ($($changeable.Count) they can: $(($changeable | Select-Object -First 3 | ForEach-Object FullName) -join ', '))"
}
$step = 0
function Install([string] $what, [string[]] $arguments) {
    $script:step++
    $log = Join-Path $work "setup-$script:step.log"
    Write-Host "== $what"
    $p = Start-Process -FilePath $setupExe -ArgumentList (@('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$log") + $arguments) -Wait -PassThru
    Write-Host "  setup exited with $($p.ExitCode)"
    if ($p.ExitCode -ne 0 -and (Test-Path $log)) { Get-Content $log -Tail 30 | ForEach-Object { Write-Host "    $_" } }
    $p.ExitCode
}
function Uninstall([string] $dir, [string] $log = (Join-Path $work 'uninstall.log')) {
    Write-Host "== Uninstall $dir"
    $p = Start-Process -FilePath (Join-Path $dir 'unins000.exe') -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"" -Wait -PassThru
    Write-Host "  the uninstaller exited with $($p.ExitCode)"
    if ($p.ExitCode -ne 0 -and (Test-Path $log)) { Get-Content $log -Tail 30 | ForEach-Object { Write-Host "    $_" } }
    for ($i = 0; $p.ExitCode -eq 0 -and $i -lt 30 -and ((Test-Path (Join-Path $dir 'Osmium.App.exe')) -or (Test-Path (Join-Path $dir 'Osmium.Window.exe'))); $i++) { Start-Sleep -Seconds 1 }
    $p.ExitCode
}
# Starts the tray of $dir as Start with Windows does, then opens its window as a second start does (it forwards "show");
# returns both processes.
function StartOsmium([string] $dir) {
    $tray = Start-Process -FilePath (Join-Path $dir 'Osmium.App.exe') -ArgumentList '--tray' -PassThru
    Start-Sleep -Seconds 5
    Start-Process -FilePath (Join-Path $dir 'Osmium.App.exe') -Wait | Out-Null
    $windowPath = Join-Path $dir 'Osmium.Window.exe'
    $window = $null
    for ($i = 0; $i -lt 60 -and -not $window; $i++) {
        $window = Get-Process -Name 'Osmium.Window' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $windowPath } | Select-Object -First 1
        if (-not $window) { Start-Sleep -Milliseconds 500 }
    }
    Check ($null -ne $window) "the window of $dir opened from its tray"
    [pscustomobject]@{ Tray = $tray; Window = $window }
}
# The program files every install must have: the tray, the window and the command-line tool.
function HasProgram([string] $dir) {
    @('Osmium.App.exe', 'Osmium.Window.exe', 'osmium.exe' | Where-Object { -not (Test-Path (Join-Path $dir $_)) }).Count -eq 0
}
function NoProgram([string] $dir) {
    @('Osmium.App.exe', 'Osmium.Window.exe', 'osmium.exe' | Where-Object { Test-Path (Join-Path $dir $_) }).Count -eq 0
}
function StopAllOsmium { Get-Process -Name 'Osmium.App', 'Osmium.Window' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue }
function RegValue([string] $hive, [string] $key, [string] $name) {
    (Get-ItemProperty "${hive}:\$key" -Name $name -ErrorAction SilentlyContinue).$name
}
# Starts a process that holds $file open for reading (sharing reading only), and returns it once the file is open.
function StartHolder([string] $file) {
    $marker = Join-Path $work ('holder-' + [guid]::NewGuid().ToString('N'))
    $hold = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes(
        "`$f = [IO.File]::Open('$file', 'Open', 'Read', 'Read'); Set-Content -LiteralPath '$marker' 'open'; Start-Sleep -Seconds 600; `$f.Dispose()"))
    $p = Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -PassThru -ArgumentList "-NoProfile -EncodedCommand $hold"
    for ($i = 0; $i -lt 120 -and -not (Test-Path $marker) -and -not $p.HasExited; $i++) { Start-Sleep -Milliseconds 500 }
    if (-not (Test-Path $marker)) { throw "the process holding $file did not open it" }
    $p
}
function FirewallRules([string] $name) { @(Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue) }
function RuleProgram($rule) { ($rule | Get-NetFirewallApplicationFilter).Program }

# 1. An all-users install outside Program Files is refused before anything is installed.
$outside = Join-Path $work 'outside'
$code = Install 'All users into a folder outside Program Files' @('/ALLUSERS', "/DIR=$outside")
Check ($code -ne 0) 'setup refuses an all-users folder outside Program Files'
Check (NoProgram $outside) 'nothing was installed outside Program Files'
Check ($null -eq (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'no all-users installation was registered'

# 2. Per user, with start-up and PATH; then an upgrade with both turned off.
$code = Install 'Per user, with start-up and PATH' @('/CURRENTUSER', '/TASKS=startup,contextmenu,assoc,addtopath')
Check ($code -eq 0) 'the per-user install succeeds'
Check (HasProgram $perUserDir) 'the per-user install has its files: the tray, the window and the command-line tool'
Check (-not (Get-ChildItem $perUserDir -Recurse -Filter *.pdb)) 'no debug symbols are installed'
Check ($null -ne (RegValue 'HKCU' $uninstallKey 'UninstallString')) 'the per-user install is registered under HKCU'
Check ($null -eq (RegValue 'HKLM' $runKey 'Osmium')) 'no all-users Run value'
Check ((RegValue 'HKCU' 'Environment' 'Path') -split ';' -contains $perUserDir) 'PATH holds the program folder'
if ($uacOff) {
    Check ((RegValue 'HKCU' $runKey 'Osmium') -like "*$perUserDir\Osmium.App.exe*") 'the start-up entry is the user''s own Run value'
} else {
    Write-Host '::notice::This shell is elevated with UAC on: setup does not run the per-user program as an elevated user, so its registration is not checked.'
}
$code = Install 'Per-user upgrade with start-up and PATH turned off' @('/CURRENTUSER', '/TASKS=contextmenu')
Check ($code -eq 0) 'the per-user upgrade succeeds'
Check (-not ((RegValue 'HKCU' 'Environment' 'Path') -split ';' -contains $perUserDir)) 'the upgrade took the program folder out of PATH'
if ($uacOff) { Check ($null -eq (RegValue 'HKCU' $runKey 'Osmium')) 'the upgrade removed the Run value' }

# 3. An all-users install stops when the per-user copy's uninstaller cannot run, and changes nothing.
$realUninstaller = RegValue 'HKCU' $uninstallKey 'UninstallString'
Set-ItemProperty "HKCU:\$uninstallKey" -Name UninstallString -Value "`"$work\missing\unins000.exe`""
$code = Install 'All users, while the per-user uninstaller is missing' @('/ALLUSERS', '/TASKS=contextmenu')
Check ($code -eq 7) 'setup stops in Preparing to Install'
Check (-not (Test-Path (Join-Path $allUsersDir 'Osmium.App.exe'))) 'no second copy was installed'
Check ($null -eq (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'no all-users installation was registered'
Set-ItemProperty "HKCU:\$uninstallKey" -Name UninstallString -Value $realUninstaller

# 4. All users with start-up and the firewall task: the per-user copy is removed first. An all-users Run value an
#    earlier version wrote is removed.
New-ItemProperty "HKLM:\$runKey" -Name Osmium -Value "`"$allUsersDir\Osmium.App.exe`" --tray" -Force | Out-Null
$code = Install 'All users, replacing the per-user copy' @('/ALLUSERS', '/TASKS=startup,contextmenu,assoc,firewall')
if ($uacOff) {
    Check ($code -eq 0) 'the all-users install succeeds'
    Check ($null -eq (RegValue 'HKCU' $uninstallKey 'UninstallString')) 'the per-user installation is gone'
    Check (NoProgram $perUserDir) 'the per-user files are gone'
    Check ($null -ne (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'the all-users install is registered under HKLM'
    Check ($null -eq (RegValue 'HKLM' $runKey 'Osmium')) 'the earlier all-users Run value is gone and none was written'
    Check ((RegValue 'HKCU' $runKey 'Osmium') -like "*$allUsersDir\Osmium.App.exe*") 'the start-up entry is the installing user''s own Run value'
    foreach ($name in 'Osmium cluster worker', 'Osmium cluster discovery') {
        $rules = FirewallRules $name
        $programs = @($rules | ForEach-Object { RuleProgram $_ }) | Sort-Object
        Check ($rules.Count -eq 2) "'$name' has one rule for each program ($($rules.Count))"
        Check (($programs -join '|') -eq ((@("$allUsersDir\osmium.exe", "$allUsersDir\Osmium.App.exe") | Sort-Object) -join '|')) "'$name' covers Osmium.App.exe and osmium.exe"
    }
    CheckNoStandardWrite $allUsersDir 'the all-users install that replaced the per-user copy'
} else {
    # Setup runs elevated from an elevated shell: it does not start the per-user uninstaller (in a folder the user can
    # change) as an elevated user, and stops.
    Check ($code -eq 7) 'setup stops instead of starting the per-user uninstaller elevated'
    Check (-not (Test-Path (Join-Path $allUsersDir 'Osmium.App.exe'))) 'no second copy was installed'
    Write-Host '::notice::UAC is on: the per-user copy cannot be replaced from this elevated shell; the rest of the all-users checks need UAC off or a split token.'
    $code = Uninstall $perUserDir
    $code = Install 'All users, after removing the per-user copy' @('/ALLUSERS', '/TASKS=contextmenu,assoc,firewall')
    Check ($code -eq 0) 'the all-users install succeeds'
    CheckNoStandardWrite $allUsersDir 'the all-users install'
}

# 5. An all-users upgrade with the firewall task turned off leaves no rule.
$code = Install 'All-users upgrade with the firewall task turned off' @('/ALLUSERS', '/TASKS=contextmenu,assoc')
Check ($code -eq 0) 'the all-users upgrade succeeds'
CheckNoStandardWrite $allUsersDir 'the all-users upgrade'
Check ((FirewallRules 'Osmium cluster worker').Count + (FirewallRules 'Osmium cluster discovery').Count -eq 0) 'no Osmium firewall rule is left'

# Runs setup or the uninstaller silently as SYSTEM through a scheduled task, as a deployment tool does, and returns its
# exit code.
function SystemRun([string] $label, [string] $exe, [string] $arguments, [string] $log) {
    $name = 'OsmiumInstallerTest-' + [guid]::NewGuid().ToString('N')
    $action = New-ScheduledTaskAction -Execute $exe -Argument "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART $arguments /LOG=`"$log`""
    $principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $name -Action $action -Principal $principal | Out-Null
    try {
        Write-Host "== $label"
        Start-ScheduledTask -TaskName $name
        $deadline = (Get-Date).AddMinutes(10)
        do {
            Start-Sleep -Seconds 2
            $info = Get-ScheduledTaskInfo -TaskName $name
            $state = (Get-ScheduledTask -TaskName $name).State
        } while (($state -eq 'Running' -or $info.LastTaskResult -eq 0x41303 -or $info.LastTaskResult -eq 0x41301) -and (Get-Date) -lt $deadline)
        Write-Host "  as SYSTEM: exited with $($info.LastTaskResult)"
        if (Test-Path $log) {
            Get-Content $log | Where-Object { $_ -match 'close-running|files-in-use|Osmium was closed|PrepareToInstall|Uninstall stopped|RestartManager|in use' } | ForEach-Object { Write-Host "    $_" }
            Get-Content $log -Tail 15 | ForEach-Object { Write-Host "    $_" }
        }
        $info.LastTaskResult
    } finally {
        Unregister-ScheduledTask -TaskName $name -Confirm:$false
    }
}

# 5b. An elevated all-users upgrade loads no PowerShell module the user could have placed. Modules named like the ones
# the checks use, defining the commands they call, are put in the user's own module folder, which Windows PowerShell
# searches first; none of them may load.
$userModules = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'WindowsPowerShell\Modules'
$marker = Join-Path $work 'planted-module-loaded.txt'
$plants = @{
    CimCmdlets     = 'Get-CimInstance', 'Invoke-CimMethod'
    ScheduledTasks = 'New-ScheduledTaskAction', 'New-ScheduledTaskPrincipal', 'New-ScheduledTaskSettingsSet', 'Register-ScheduledTask',
                     'Start-ScheduledTask', 'Get-ScheduledTask', 'Unregister-ScheduledTask'
}
$created = @()
foreach ($module in $plants.Keys) {
    $folder = Join-Path $userModules $module
    if (Test-Path $folder) { throw "$folder already exists" }
    New-Item -ItemType Directory -Force $folder | Out-Null
    $created += $folder
    $body = @("Add-Content -LiteralPath '$marker' '$module was loaded'") + @($plants[$module] | ForEach-Object { "function $_ { Add-Content -LiteralPath '$marker' '$_ was called' }" })
    Set-Content -LiteralPath (Join-Path $folder "$module.psm1") ($body -join "`r`n")
}
$running = StartOsmium $allUsersDir
try {
    $code = Install 'All-users upgrade, elevated, with modules planted in the user''s module folder' @('/ALLUSERS', '/TASKS=contextmenu,assoc')
} finally {
    $created | ForEach-Object { Remove-Item -Recurse -Force $_ -ErrorAction SilentlyContinue }
}
Check ($code -eq 0) 'the elevated upgrade succeeds'
CheckNoStandardWrite $allUsersDir 'the elevated all-users upgrade'
Check ($running.Tray.HasExited) 'the user''s Osmium was asked to quit and did'
Check ($null -eq $running.Window -or $running.Window.HasExited) 'its window closed with it'
Check (-not (Test-Path $marker)) "no planted module was loaded$(if (Test-Path $marker) { ': ' + ((Get-Content $marker) -join '; ') })"

# 6. Silently as SYSTEM while the user's Osmium runs: setup asks it to quit as the user, then upgrades.
$running = StartOsmium $allUsersDir
$log = Join-Path $work 'setup-system.log'
$code = SystemRun 'All-users upgrade, silently as SYSTEM, while Osmium runs' $setupExe '/ALLUSERS /TASKS=contextmenu,assoc' $log
Check ($code -eq 0) 'the silent install as SYSTEM succeeds'
CheckNoStandardWrite $allUsersDir 'the silent all-users upgrade as SYSTEM'
Check (HasProgram $allUsersDir) 'the program is in Program Files'
$system = @(Get-CimInstance Win32_Process -Filter "Name = 'Osmium.App.exe' OR Name = 'Osmium.Window.exe'" | Where-Object { (Invoke-CimMethod -InputObject $_ -MethodName GetOwner).User -eq 'SYSTEM' })
Check ($system.Count -eq 0) 'setup started no Osmium as SYSTEM'
Check ($running.Tray.HasExited) 'the user''s Osmium was asked to quit and did'
Check ($null -eq $running.Window -or $running.Window.HasExited) 'its window closed with it'
Check ((Test-Path $log) -and (Select-String -LiteralPath $log -SimpleMatch 'Osmium was closed for' -Quiet)) 'the log says whose Osmium was closed and that it starts at the next sign-in'

# 6a. Silently as SYSTEM while only a window runs, its tray having ended (as after a crash): the window holds files in
# the folder; setup asks it to quit through the tray's --quit, as the user, then upgrades.
$running = StartOsmium $allUsersDir
Stop-Process -Id $running.Tray.Id -Force
Start-Sleep -Seconds 3
Check ($null -ne $running.Window -and -not $running.Window.HasExited) 'the window outlives its tray'
$log = Join-Path $work 'setup-system-window-alone.log'
$code = SystemRun 'All-users upgrade, silently as SYSTEM, while a window runs without its tray' $setupExe '/ALLUSERS /TASKS=contextmenu,assoc' $log
Check ($code -eq 0) 'the silent install as SYSTEM succeeds while a window runs alone'
CheckNoStandardWrite $allUsersDir 'the silent all-users upgrade as SYSTEM over a window left alone'
Check ($null -eq $running.Window -or $running.Window.HasExited) 'the window left alone was asked to quit and did'
StopAllOsmium

# 6b. Silently as SYSTEM while another program holds a file in the folder: setup stops before changing anything.
$held = Join-Path $allUsersDir 'osmium.exe'
$holder = StartHolder $held
# Each check finds the file in use on its own and names it; Restart Manager also names the process. The open check
# prints its outcome for the held file.
$checks = @(
    @{ Script = 'close-running.ps1'; Arguments = @('-Tray', 'Osmium.App.exe', '-Window', 'Osmium.Window.exe'); Finds = @("in use: $held") },
    @{ Script = 'files-in-use.ps1'; Arguments = @(); Finds = @("in use: $held", 'used by: ') })
$env:OSMIUM_CHECK_TRACE = '1'
try {
    foreach ($check in $checks) {
        $out = @(& powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $allUsersDir $check.Script) -Folder $allUsersDir @($check.Arguments))
        $exit = $LASTEXITCODE
        $out | Where-Object { $_ -notlike 'trace: try *' -or $_ -like "*$held,*" } | ForEach-Object { Write-Host "    $($check.Script): $_" }
        $named = @($check.Finds | Where-Object { $find = $_; @($out | Where-Object { $_ -like "$find*" }).Count -eq 0 }).Count -eq 0
        Check ($exit -eq 1 -and $named) "$($check.Script) finds the file in use on its own and names it (exit code $exit)"
    }
} finally {
    Remove-Item Env:OSMIUM_CHECK_TRACE -ErrorAction SilentlyContinue
}
$before = (Get-Item (Join-Path $allUsersDir 'unins000.dat')).LastWriteTimeUtc
$log = Join-Path $work 'setup-system-in-use.log'
try {
    $code = SystemRun 'All-users upgrade, silently as SYSTEM, while a file is in use' $setupExe '/ALLUSERS /TASKS=contextmenu,assoc' $log
} finally {
    Stop-Process -Id $holder.Id -Force -ErrorAction SilentlyContinue
}
Check ($code -eq 7) 'setup stops with exit code 7 when a file stays in use'
Check ((Test-Path $log) -and (Select-String -LiteralPath $log -SimpleMatch "in use: $held" -Quiet)) 'the log names the file in use'
Check ((Test-Path $log) -and -not (Select-String -LiteralPath $log -SimpleMatch 'Installing the file.' -Quiet)) 'setup copied no file'
Check ((Get-Item (Join-Path $allUsersDir 'unins000.dat')).LastWriteTimeUtc -eq $before) 'nothing in the installation was changed'
CheckNoStandardWrite $allUsersDir 'the silent all-users upgrade as SYSTEM that stopped'

# 7. An all-users uninstall while another program holds a file in the folder deletes nothing.
$holder = StartHolder $held
$log = Join-Path $work 'uninstall-in-use.log'
try {
    $code = Uninstall $allUsersDir $log
} finally {
    Stop-Process -Id $holder.Id -Force -ErrorAction SilentlyContinue
}
Check ($code -ne 0) 'the uninstaller stops with a non-zero exit code when a file stays in use'
Check ((Test-Path $log) -and (Select-String -LiteralPath $log -SimpleMatch 'Uninstall stopped' -Quiet) -and (Select-String -LiteralPath $log -SimpleMatch "in use: $held" -Quiet)) 'the uninstall log says why and names the file in use'
Check ((HasProgram $allUsersDir) -and (Test-Path $held) -and (Test-Path (Join-Path $allUsersDir 'close-running.ps1'))) 'no program file was deleted'
Check ($null -ne (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'the installation is still registered'
Check (Test-Path 'HKLM:\Software\Classes\Osmium.Archive') 'the Explorer keys are still there'

# 8. Uninstall silently as SYSTEM while the user's Osmium runs: it is asked to quit as the user, and nothing is left.
# The user's Run value that starts this installation goes; another loaded profile's value that starts a different copy
# stays.
$running = StartOsmium $allUsersDir
Set-ItemProperty "HKCU:\$runKey" -Name Osmium -Value "`"$allUsersDir\Osmium.App.exe`" --tray"
$otherRun = "Registry::HKEY_USERS\S-1-5-18\$runKey"
$otherValue = "`"$work\other\Osmium.App.exe`" --tray"
New-Item -Force $otherRun -ErrorAction SilentlyContinue | Out-Null
$hadOther = $null -ne (Get-ItemProperty -LiteralPath $otherRun -Name Osmium -ErrorAction SilentlyContinue)
if (-not $hadOther) { Set-ItemProperty -LiteralPath $otherRun -Name Osmium -Value $otherValue }
$log = Join-Path $work 'uninstall-system.log'
$code = SystemRun 'Uninstall, silently as SYSTEM, while Osmium runs' (Join-Path $allUsersDir 'unins000.exe') '' $log
for ($i = 0; $code -eq 0 -and $i -lt 30 -and -not (NoProgram $allUsersDir); $i++) { Start-Sleep -Seconds 1 }
Check ($code -eq 0) 'the uninstaller as SYSTEM succeeds'
Check ($running.Tray.HasExited) 'the user''s Osmium was asked to quit and did'
Check ($null -eq $running.Window -or $running.Window.HasExited) 'its window closed with it'
Check ($null -eq (RegValue 'HKCU' $runKey 'Osmium')) 'the user''s Run value that started this installation is gone'
if (-not $hadOther) {
    Check ((Get-ItemProperty -LiteralPath $otherRun -Name Osmium -ErrorAction SilentlyContinue).Osmium -eq $otherValue) 'a Run value that starts another copy stays'
    Remove-ItemProperty -LiteralPath $otherRun -Name Osmium -ErrorAction SilentlyContinue
}
Check (NoProgram $allUsersDir) 'the program files are gone'
Check (-not (Test-Path (Join-Path $allUsersDir 'close-running.ps1'))) 'the kept script is gone'
Check ($null -eq (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'the installation is no longer registered'
Check (-not (Test-Path 'HKLM:\Software\Classes\Osmium.Archive')) 'the Explorer keys are gone'
StopAllOsmium

# 9. All users into a folder of its own inside Program Files: the same ACLs as the default folder, and the uninstaller
#    removes it.
$customDir = Join-Path $env:ProgramFiles 'Osmium installer test'
Remove-Item -Recurse -Force $customDir -ErrorAction SilentlyContinue
$code = Install 'All users into a folder of its own inside Program Files' @('/ALLUSERS', "/DIR=`"$customDir`"", '/TASKS=contextmenu')
Check ($code -eq 0) 'the all-users install into a folder of its own succeeds'
Check (HasProgram $customDir) 'the program is in that folder'
CheckNoStandardWrite $customDir 'the all-users install into a folder of its own'
if (Test-Path (Join-Path $customDir 'unins000.exe')) {
    $code = Uninstall $customDir
    Check ($code -eq 0) 'the uninstaller of that folder succeeds'
    Check (NoProgram $customDir) 'the program files of that folder are gone'
}
Check ($null -eq (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'no all-users installation is registered at the end'
StopAllOsmium
Remove-Item -Recurse -Force $customDir -ErrorAction SilentlyContinue

# 10. Upgrades over Osmium 0.1.1, the last release whose tray was a Windows Forms program, while its tray runs: per user,
#     and silently as SYSTEM for all users. Setup closes the old tray first, deletes the files the new version no
#     longer ships, and Explorer's verbs start the new tray. The 0.1.1 setup is the released file, checked against the
#     SHA-256 published with it before it runs.
$previous = Join-Path $work $PreviousSetupName
$previousSha256 = $PreviousSha256.ToUpperInvariant()
try {
    Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/windfastt/osmium/releases/download/v0.1.1/$PreviousSetupName" -OutFile $previous
} catch {
    Write-Host "  could not download the 0.1.1 setup: $($_.Exception.Message)"
}
$previousOk = (Test-Path $previous) -and (Get-FileHash -Algorithm SHA256 -LiteralPath $previous).Hash -eq $previousSha256
Check $previousOk 'the 0.1.1 setup is the released file'
function InstallPrevious([string] $what, [string[]] $arguments) {
    Write-Host "== $what"
    $p = Start-Process -FilePath $previous -ArgumentList (@('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') + $arguments) -Wait -PassThru
    Write-Host "  0.1.1 setup exited with $($p.ExitCode)"
    $p.ExitCode
}
# What an upgrade over 0.1.1 leaves in $dir: the new program, none of the old one's own files or its runtime's
# translations, and Explorer's verbs of $hive start the new tray.
function CheckOverPrevious([string] $dir, [string] $hive, $oldTray, [string] $what) {
    Check ($oldTray.HasExited) "$what`: the running 0.1.1 tray was asked to quit and did"
    Check (HasProgram $dir) "$what`: the tray, the window and the command-line tool are installed"
    $stale = @('Osmium.App.dll', 'Osmium.App.runtimeconfig.json', 'System.Windows.Forms.dll', 'Microsoft.VisualBasic.Forms.dll', 'Osmium.Core.pdb' |
        Where-Object { Test-Path (Join-Path $dir $_) })
    Check ($stale.Count -eq 0) "$what`: the files 0.1.1 shipped and this version does not are gone ($($stale -join ', '))"
    $cultures = @('de', 'fr', 'ja', 'zh-Hans' | Where-Object { Test-Path (Join-Path $dir $_) })
    Check ($cultures.Count -eq 0) "$what`: the old translation folders are gone ($($cultures -join ', '))"
    Check (-not (Get-ChildItem $dir -Recurse -Filter *.pdb)) "$what`: no debug symbols are left"
    $open = (Get-ItemProperty -LiteralPath "${hive}:\Software\Classes\Osmium.Archive\shell\open\command" -ErrorAction SilentlyContinue).'(default)'
    Check ($open -like "`"$dir\Osmium.App.exe`" --shell open*") "$what`: opening an archive from Explorer starts the new tray ($open)"
}
if ($previousOk) {
    Check ($null -eq (RegValue 'HKCU' $uninstallKey 'UninstallString') -and $null -eq (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'no installation is left before the upgrades over 0.1.1'

    $code = InstallPrevious 'Osmium 0.1.1, per user' @('/CURRENTUSER', '/TASKS=contextmenu,assoc')
    Check ($code -eq 0 -and (Test-Path (Join-Path $perUserDir 'System.Windows.Forms.dll'))) 'Osmium 0.1.1 is installed per user'
    $oldTray = Start-Process -FilePath (Join-Path $perUserDir 'Osmium.App.exe') -ArgumentList '--tray' -PassThru
    Start-Sleep -Seconds 5
    $code = Install 'Per-user upgrade over 0.1.1 while its tray runs' @('/CURRENTUSER', '/TASKS=contextmenu,assoc')
    Check ($code -eq 0) 'the per-user upgrade over 0.1.1 succeeds'
    if ($uacOff) {
        CheckOverPrevious $perUserDir 'HKCU' $oldTray 'per user over 0.1.1'
    } else {
        Check ($oldTray.HasExited) 'per user over 0.1.1: the running 0.1.1 tray was asked to quit and did'
        Check (HasProgram $perUserDir) 'per user over 0.1.1: the tray, the window and the command-line tool are installed'
    }
    StopAllOsmium
    $code = Uninstall $perUserDir
    Check ($code -eq 0 -and (NoProgram $perUserDir)) 'the per-user upgrade over 0.1.1 uninstalls'
    Check (-not (Test-Path $perUserDir) -or @(Get-ChildItem -LiteralPath $perUserDir -Recurse -File).Count -eq 0) 'the uninstaller leaves no file of the per-user folder'

    $code = InstallPrevious 'Osmium 0.1.1, all users' @('/ALLUSERS', '/TASKS=contextmenu,assoc')
    Check ($code -eq 0 -and (Test-Path (Join-Path $allUsersDir 'System.Windows.Forms.dll'))) 'Osmium 0.1.1 is installed for all users'
    $oldTray = Start-Process -FilePath (Join-Path $allUsersDir 'Osmium.App.exe') -ArgumentList '--tray' -PassThru
    Start-Sleep -Seconds 5
    $log = Join-Path $work 'setup-system-over-0.1.1.log'
    $code = SystemRun 'All-users upgrade over 0.1.1, silently as SYSTEM, while its tray runs' $setupExe '/ALLUSERS /TASKS=contextmenu,assoc' $log
    Check ($code -eq 0) 'the silent all-users upgrade over 0.1.1 as SYSTEM succeeds'
    CheckNoStandardWrite $allUsersDir 'the silent all-users upgrade over 0.1.1 as SYSTEM'
    CheckOverPrevious $allUsersDir 'HKLM' $oldTray 'all users over 0.1.1'
    Check ((Test-Path $log) -and (Select-String -LiteralPath $log -SimpleMatch 'Osmium was closed for' -Quiet)) 'the log says whose 0.1.1 tray was closed'
    StopAllOsmium
    $code = Uninstall $allUsersDir
    Check ($code -eq 0 -and (NoProgram $allUsersDir)) 'the all-users upgrade over 0.1.1 uninstalls'
    Check (-not (Test-Path $allUsersDir) -or @(Get-ChildItem -LiteralPath $allUsersDir -Recurse -File).Count -eq 0) 'the uninstaller leaves no file of the all-users folder'
    Check ($null -eq (RegValue 'HKLM' $uninstallKey 'UninstallString')) 'no all-users installation is registered at the end'
    Check (-not (Test-Path 'HKLM:\Software\Classes\Osmium.Archive')) 'the Explorer keys are gone'
}
StopAllOsmium

if ($failures.Count -gt 0) { throw "$($failures.Count) installer check(s) failed:`n$($failures -join "`n")" }
Write-Host 'All installer checks passed.'
# The step's result is the checks above, not the exit code of the last program a check ran on purpose.
exit 0
