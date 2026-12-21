<#
.SYNOPSIS
  Builds Osmium for Windows into one program folder: the tray process (src/Osmium.Tray, Osmium.App.exe) and the window
  (src/Osmium.Ui, Osmium.Window.exe) as native code, the command-line tool (src/Osmium.Cli, osmium.exe, self-contained),
  the native encoders when they were built, the licences and notices; then a standalone single-file CLI, a portable ZIP
  and the Inno Setup installer. The folder is checked: every file it must hold, no debug symbols, the executables'
  static imports (native code), nothing that the installer removes as a leftover of an earlier version, and file sizes
  are listed.
.EXAMPLE
  pwsh build/publish.ps1                       # x64, version from Directory.Build.props
  pwsh build/publish.ps1 -Arch arm64 -Version 1.2.3
  pwsh build/publish.ps1 -FolderOnly -Mode fallback
#>
param(
    [ValidateSet('x64', 'arm64')] [string] $Arch = 'x64',
    [string] $Version = '',
    # aot: both executables as native code (every release). fallback: both ReadyToRun and self-contained, sharing the
    # CLI's runtime files (a stand-by should the native build fail). A self-contained composite build of the window
    # would compile the runtime into its composite image and rewrite the runtime files the others ship.
    [ValidateSet('aot', 'fallback')] [string] $Mode = 'aot',
    # The program folder and its checks only: no standalone CLI, portable ZIP or installer.
    [switch] $FolderOnly,
    [switch] $SkipInstaller,
    # The native encoders (native/README.md, artifacts/native/win-<arch>) must be in the folder.
    [switch] $RequireNativeEncoders
)
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')

if (-not $Version) {
    $Version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version | Select-Object -First 1
}
$numeric = (($Version -split '-')[0] -split '\+')[0]
while (($numeric -split '\.').Count -lt 4) { $numeric += '.0' }
$rid = "win-$Arch"
$out = "artifacts/publish/$rid"
$stage = "artifacts/publish-stage/$rid"
Remove-Item -Recurse -Force $out, $stage -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $out, $stage | Out-Null
$nuget = 'https://api.nuget.org/v3/index.json'

Write-Host "== Publishing Osmium $Version ($rid, $Mode)"
# The two executables' packages are pinned by their committed lock files: a locked restore from nuget.org checks them.
foreach ($p in 'src/Osmium.Tray', 'src/Osmium.Ui') {
    dotnet restore $p --locked-mode --source $nuget
    if ($LASTEXITCODE -ne 0) { throw "the locked restore of $p failed" }
}
# Each project is published into a folder of its own, then the folders are merged: a file two of them ship must be the
# same file, so no publish can overwrite another's runtime or libraries unnoticed.
function Publish([string] $project, [string[]] $extra) {
    $name = Split-Path -Leaf $project
    $dir = Join-Path $stage $name
    $log = "artifacts/publish-$name-$rid.log"
    # An explicit list of strings: one argument per element, nothing empty.
    $publishArgs = [System.Collections.Generic.List[string]]::new()
    $publishArgs.AddRange([string[]]@('publish', $project, '-c', 'Release', '-r', $rid, '-o', $dir, "-p:Version=$Version"))
    $publishArgs.AddRange([string[]]$extra)
    Write-Host "dotnet $($publishArgs -join ' ')"
    & dotnet @publishArgs 2>&1 | Tee-Object -FilePath $log | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
    if (Select-String -Path $log -Pattern 'warning IL' -Quiet) { throw "IL warnings in the publish of $project (see $log)" }
    $dir
}
# The publish of a runtime restores for that runtime and, for native code, the compiler, whose packages follow the
# SDK: it writes its own lock file under obj instead of rewriting the committed one; the packages it shares with the
# locked restore above were checked there.
$appArgs = @("-p:NuGetLockFilePath=obj/publish.packages.lock.json", '--source', $nuget)
if ($Mode -eq 'aot') { $trayArgs = $appArgs + '-p:PublishAot=true'; $windowArgs = $trayArgs }
else { $trayArgs = $appArgs + @('-p:PublishReadyToRun=true', '-p:SelfContained=true'); $windowArgs = $trayArgs }
$parts = @(
    (Publish 'src/Osmium.Tray' $trayArgs),
    (Publish 'src/Osmium.Ui' $windowArgs),
    (Publish 'src/Osmium.Cli' @('--self-contained', '-p:PublishReadyToRun=true')))
# Debug symbols are not part of a release: the folder, the portable ZIP and the installer carry none.
$clashes = @()
foreach ($part in $parts) {
    $root = (Resolve-Path $part).Path
    foreach ($f in Get-ChildItem -LiteralPath $root -Recurse -File) {
        if ($f.Extension -eq '.pdb') { continue }
        $rel = [IO.Path]::GetRelativePath($root, $f.FullName)
        $to = Join-Path $out $rel
        if (Test-Path -LiteralPath $to) {
            if ((Get-FileHash -LiteralPath $to).Hash -ne (Get-FileHash -LiteralPath $f.FullName).Hash) { $clashes += "$rel ($(Split-Path -Leaf $part))" }
            continue
        }
        New-Item -ItemType Directory -Force (Split-Path -Parent $to) | Out-Null
        Copy-Item -LiteralPath $f.FullName $to
    }
}
if ($clashes.Count -gt 0) { throw "files that two publishes ship differently: $($clashes -join ', ')" }

Write-Host '== License files'
# Every download carries Osmium's license, the third-party notices and the .NET runtime's own license and notices: the
# CLI ships the runtime, and the native executables are compiled from it.
# Setup's license page reads a text file as ANSI unless it starts with a UTF-8 byte order mark, and the license has
# characters beyond ASCII: the folder's copy, which setup shows, gets the mark. The text stays the same.
Set-Content "$out/LICENSE.txt" -Value (Get-Content LICENSE -Raw -Encoding utf8) -Encoding utf8BOM -NoNewline
Copy-Item THIRD-PARTY-NOTICES.md "$out/THIRD-PARTY-NOTICES.txt"
$packages = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$runtimeConfig = Get-Content "$out/osmium.runtimeconfig.json" -Raw | ConvertFrom-Json
$netcore = $runtimeConfig.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App' | Select-Object -First 1
if (-not $netcore) { throw 'Could not find the bundled .NET runtime version in osmium.runtimeconfig.json' }
$pack = Join-Path $packages "microsoft.netcore.app.runtime.$rid/$($netcore.version)"
foreach ($f in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
    if (-not (Test-Path (Join-Path $pack $f))) { throw "Missing $f in the .NET runtime pack at $pack" }
}
Copy-Item (Join-Path $pack 'LICENSE.TXT') "$out/dotnet-LICENSE.txt"
Copy-Item (Join-Path $pack 'THIRD-PARTY-NOTICES.TXT') "$out/dotnet-THIRD-PARTY-NOTICES.txt"
# The native executables carry the runtime of the native compiler's version: it must be the runtime these notices
# name (the CLI's).
if ($Mode -eq 'aot') {
    foreach ($p in 'src/Osmium.Tray', 'src/Osmium.Ui') {
        $lock = Get-Content "$p/obj/publish.packages.lock.json" -Raw | ConvertFrom-Json
        # @() keeps one version an array: a pipeline that yields a single string assigns the string itself.
        $compilers = @(@(foreach ($target in $lock.dependencies.PSObject.Properties) {
            foreach ($package in $target.Value.PSObject.Properties) {
                if ($package.Name -like '*Microsoft.DotNet.ILCompiler') { $package.Value.resolved }
            }
        }) | Sort-Object -Unique)
        if ($compilers.Count -eq 0) { throw "$p's publish used no native compiler package" }
        if ($compilers.Count -ne 1 -or $compilers[0] -ne $netcore.version) {
            throw "$p was compiled by the native compiler $($compilers -join ', '), not of the runtime $($netcore.version) whose notices ship"
        }
        Write-Host "$p`: native compiler $($compilers[0]), runtime $($netcore.version)"
    }
}
if (-not $FolderOnly) {
    # The single-file CLI is attached to releases on its own; its license files are attached next to it.
    Copy-Item "$out/LICENSE.txt", "$out/THIRD-PARTY-NOTICES.txt", "$out/dotnet-LICENSE.txt", "$out/dotnet-THIRD-PARTY-NOTICES.txt" artifacts/
}

Write-Host '== Checks of the program folder'
$required = @('Osmium.App.exe', 'Osmium.Window.exe', 'osmium.exe', 'Osmium.Core.dll',
    'libSkiaSharp.dll', 'libHarfBuzzSharp.dll', 'av_libglesv2.dll',
    'Assets/Fonts/Anybody-OFL.txt', 'Assets/Fonts/InstrumentSans-OFL.txt', 'Assets/Fonts/MartianMono-OFL.txt',
    'LICENSE.txt', 'THIRD-PARTY-NOTICES.txt', 'dotnet-LICENSE.txt', 'dotnet-THIRD-PARTY-NOTICES.txt')
$native = "osmium_native-$Arch.dll"
if ($RequireNativeEncoders) { $required += $native }
$missing = @($required | Where-Object { -not (Test-Path -LiteralPath (Join-Path $out $_)) })
if ($missing.Count -gt 0) { throw "the program folder lacks: $($missing -join ', ')" }
$symbols = @(Get-ChildItem $out -Recurse -File -Filter *.pdb)
if ($symbols.Count -gt 0) { throw "debug symbols in the program folder: $($symbols.Name -join ', ')" }
# The native encoders, when there, are exactly the library native/ built: Osmium.Core loads no other.
if (Test-Path -LiteralPath (Join-Path $out $native)) {
    $built = (Get-Content "artifacts/native/$rid/build-info.txt" | Where-Object { $_ -like 'sha256=*' }) -replace '^sha256=', ''
    $copied = (Get-FileHash -Algorithm SHA256 (Join-Path $out $native)).Hash.ToLowerInvariant()
    if ($built -ne $copied) { throw "$native is not the library that was built ($copied, expected $built)" }
    Write-Host "$native`: $copied, as built"
} else { Write-Host "note  no native encoders in this build: Osmium uses its built-in encoders" }
# The installer deletes the files an earlier version shipped and this one does not: none of them may be in the folder.
# (A folder it removes when empty may be: the new files are copied after the deletions.)
$iss = Get-Content installer/osmium.iss
$inDelete = $false
$deleted = @(foreach ($line in $iss) {
    if ($line -match '^\[(.+)\]\s*$') { $inDelete = $Matches[1] -eq 'InstallDelete'; continue }
    if ($inDelete -and $line -match '^Type:\s*files;\s*Name:\s*"\{app\}\\([^"]+)"') { $Matches[1] }
})
if ($deleted.Count -eq 0) { throw 'installer/osmium.iss has no [InstallDelete] entries' }
# A fallback build's tray is a .NET program again and ships the three files of its own that 0.1.1 also shipped: setup
# deletes them before it copies the new ones, so they are expected there.
$expected = if ($Mode -eq 'fallback') { @('Osmium.App.dll', 'Osmium.App.deps.json', 'Osmium.App.runtimeconfig.json') } else { @() }
$shipped = @($deleted | Where-Object { $expected -notcontains $_ -and (Test-Path -Path (Join-Path $out $_)) })
if ($shipped.Count -gt 0) { throw "the installer would delete files this build ships: $($shipped -join ', ')" }
# Native code: each executable's static imports are KnownDLLs or API sets, and what it delay-loads is a System32 library
# (Windows resolves static imports before Main restricts the search order; src/NativeImports.props).
if ($Mode -eq 'aot') {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $dumpbin = & $vswhere -latest -products * -find 'VC\Tools\MSVC\**\bin\Host*\*\dumpbin.exe' | Select-Object -First 1
    if (-not $dumpbin) { throw 'dumpbin was not found' }
    $known = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\KnownDLLs').PSObject.Properties |
        Where-Object { $_.Name -notlike 'PS*' } | ForEach-Object { "$($_.Value)".ToLowerInvariant() }
    $bad = @()
    # Build logs go to artifacts/logs, away from the files a release collects from artifacts/.
    New-Item -ItemType Directory -Force artifacts/logs | Out-Null
    Remove-Item "artifacts/logs/imports-$rid.txt" -ErrorAction SilentlyContinue
    foreach ($exe in 'Osmium.App.exe', 'Osmium.Window.exe') {
        $lines = & $dumpbin /nologo /imports (Join-Path $out $exe)
        $lines | Out-File -Append "artifacts/logs/imports-$rid.txt"
        # dumpbin lists the static imports, then (if any) the delay-load imports, each block under its own heading.
        $section = ''
        $static = @(); $delay = @()
        foreach ($line in $lines) {
            if ($line -match 'Section contains the following delay load imports') { $section = 'delay'; continue }
            if ($line -match 'Section contains the following imports') { $section = 'static'; continue }
            if ($line -match '^\s*Summary\s*$') { $section = ''; continue }
            if ($line -match '^\s{4}(\S+\.dll)\s*$') {
                $d = $Matches[1].ToLowerInvariant()
                if ($section -eq 'static') { $static += $d } elseif ($section -eq 'delay') { $delay += $d }
            }
        }
        if ($static.Count -eq 0) { $bad += "$exe (dumpbin listed no imports)" }
        foreach ($d in ($static | Sort-Object -Unique)) {
            if ($known -contains $d -or $d -like 'api-ms-win-*' -or $d -like 'ext-ms-win-*') { Write-Host "ok    $exe imports $d" }
            else { Write-Host "FAIL  $exe imports $d statically (neither a KnownDLL nor an API set)"; $bad += "$exe -> $d" }
        }
        foreach ($d in ($delay | Sort-Object -Unique)) {
            if (Test-Path (Join-Path "$env:SystemRoot\System32" $d)) { Write-Host "delay $exe delay-loads $d (System32)" }
            else { Write-Host "FAIL  $exe delay-loads $d, which is not a System32 library"; $bad += "$exe -> $d (delay)" }
        }
    }
    if ($bad.Count -gt 0) { throw "static imports outside KnownDLLs and API sets: $($bad -join ', ')" }
}
$files = @(Get-ChildItem $out -Recurse -File)
$files | Sort-Object Length -Descending | Select-Object -First 25 |
    Format-Table @{ n = 'File'; e = { [IO.Path]::GetRelativePath((Resolve-Path $out).Path, $_.FullName) } }, Length | Out-Host
Write-Host ("{0} files, {1:N1} MiB; Osmium.App.exe {2:N1} MiB, Osmium.Window.exe {3:N1} MiB" -f $files.Count,
    (($files | Measure-Object Length -Sum).Sum / 1MB), ((Get-Item "$out/Osmium.App.exe").Length / 1MB), ((Get-Item "$out/Osmium.Window.exe").Length / 1MB))
if ($FolderOnly) { return }

# The standalone CLI is compressed: about half the download, for a short decompression at each start. The CLI in the
# installer and the portable ZIP is not single-file and starts without it.
dotnet publish src/Osmium.Cli -c Release -r $rid --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:Version=$Version -o "artifacts/cli-$rid"
if ($LASTEXITCODE -ne 0) { throw 'single-file CLI publish failed' }
Move-Item -Force "artifacts/cli-$rid/osmium.exe" "artifacts/osmium-$Version-$rid.exe"

Write-Host '== Portable ZIP'
# One top-level folder, so that unpacking never mixes Osmium's files into a folder that holds other programs' DLLs.
$portableRoot = "artifacts/portable-$rid"
$portable = "$portableRoot/Osmium"
Remove-Item -Recurse -Force $portableRoot -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $portableRoot | Out-Null
Copy-Item -Recurse $out $portable
New-Item -ItemType Directory -Force "$portable/icons" | Out-Null
Copy-Item assets/archive.ico, assets/osmium.ico "$portable/icons/"
Set-Content "$portable/osmium.portable" 'Data is stored in .\data next to the executable.'
Compress-Archive -Force -Path $portable -DestinationPath "artifacts/Osmium-$Version-$rid-portable.zip"

if (-not $SkipInstaller) {
    Write-Host '== Installer'
    # One Inno Setup version builds every installer, and always the copy checked here: its Chocolatey package is
    # downloaded, checked against the SHA-256 below and installed from that file (the package carries the installer),
    # over any Inno Setup already there, the same version included. Then the installed compiler must report that version.
    $innoVersion = '6.7.1'
    $innoPackageSha256 = 'A0DAD33DB33099D9CD2B89AC2D08B5D70C589B15118CED3B95F469F044F99950'
    $iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    # The Inno Setup version next to $exe, as x.y.z, or '' when no source names one or the sources disagree. Inno
    # Setup's own executables may carry 0.0.0.0 as their version, so that value counts as no version; Windows' entry
    # for the installation counts only when it points at the folder of $exe. Each source is printed with its value.
    function InnoVersion($exe) {
        if (-not (Test-Path $exe)) { Write-Host "  ${exe}: not there"; return '' }
        $dir = (Split-Path -Parent (Get-Item $exe).FullName).TrimEnd('\')
        $sources = [ordered]@{}
        foreach ($file in $exe, (Join-Path $dir 'Compil32.exe')) {
            if (-not (Test-Path $file)) { continue }
            $info = (Get-Item $file).VersionInfo
            $name = Split-Path -Leaf $file
            $sources["$name file version"] = $info.FileVersion
            $sources["$name product version"] = $info.ProductVersion
        }
        foreach ($root in 'HKLM:\SOFTWARE\WOW6432Node', 'HKLM:\SOFTWARE', 'HKCU:\SOFTWARE') {
            $key = "$root\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1"
            $entry = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
            if (-not $entry) { continue }
            $location = "$($entry.InstallLocation)".TrimEnd('\')
            if ($location -and $location -eq $dir) { $sources["$key DisplayVersion"] = $entry.DisplayVersion }
            else { Write-Host "  $key is for '$location', not '$dir'" }
        }
        $found = @()
        foreach ($source in $sources.Keys) {
            $value = "$($sources[$source])".Trim()
            $version = ''
            if ($value -match '^(\d+)\.(\d+)\.(\d+)(?:\.\d+)?$' -and "$($Matches[1])$($Matches[2])$($Matches[3])" -notmatch '^0+$') {
                $version = "$([int]$Matches[1]).$([int]$Matches[2]).$([int]$Matches[3])"
                $found += $version
            }
            Write-Host "  ${source}: '$value'$(if ($version) { " -> $version" } else { ' (no version)' })"
        }
        $distinct = @($found | Sort-Object -Unique)
        if ($distinct.Count -eq 1) { return $distinct[0] }
        if ($distinct.Count -gt 1) { Write-Host "  the sources disagree: $($distinct -join ', ')" }
        ''
    }
    Write-Host "Installing Inno Setup $innoVersion from its checked package"
    $feed = Join-Path ([IO.Path]::GetTempPath()) "osmium-innosetup-$innoVersion"
    Remove-Item -Recurse -Force $feed -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force $feed | Out-Null
    $package = Join-Path $feed "innosetup.$innoVersion.nupkg"
    # A download that fails is tried again a few times; whatever arrives is checked against the pinned hash below.
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -UseBasicParsing "https://community.chocolatey.org/api/v2/package/innosetup/$innoVersion" -OutFile $package
            break
        } catch {
            if ($attempt -ge 4) { throw }
            Write-Host "  download attempt $attempt failed: $($_.Exception.Message)"
            Start-Sleep -Seconds (5 * $attempt)
        }
    }
    $hash = (Get-FileHash -Algorithm SHA256 $package).Hash
    if ($hash -ne $innoPackageSha256) { throw "The Inno Setup $innoVersion package has SHA-256 $hash, not $innoPackageSha256" }
    Write-Host "  the package's SHA-256 is $hash, as pinned"
    choco install innosetup --version $innoVersion --source $feed --allow-downgrade --force -y --no-progress | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "choco could not install Inno Setup $innoVersion" }
    $installed = InnoVersion $iscc
    if (-not $installed -or $installed -ne $innoVersion) {
        throw "Inno Setup is '$installed' after installing Inno Setup $innoVersion"
    }
    # The script itself also stops under any compiler but $innoVersion, by the version the compiler reports.
    & $iscc /Qp "/DAppVersion=$Version" "/DRequiredInnoVersion=$innoVersion" "/DNumericVersion=$numeric" "/DArch=$Arch" installer/osmium.iss
    if ($LASTEXITCODE -ne 0) { throw 'ISCC failed' }
}
Get-ChildItem artifacts -File | Format-Table Name, Length
