<#
.SYNOPSIS
  Builds Osmium for Windows: co-publishes the tray app and the CLI (self-contained, one shared runtime),
  a standalone single-file CLI, a portable ZIP and the Inno Setup installer.
.EXAMPLE
  pwsh build/publish.ps1                       # x64, version from Directory.Build.props
  pwsh build/publish.ps1 -Arch arm64 -Version 1.2.3
#>
param(
    [ValidateSet('x64', 'arm64')] [string] $Arch = 'x64',
    [string] $Version = '',
    [switch] $SkipInstaller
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
Remove-Item -Recurse -Force $out -ErrorAction SilentlyContinue

Write-Host "== Publishing Osmium $Version ($rid)"
foreach ($p in 'src/Osmium.App', 'src/Osmium.Cli') {
    dotnet publish $p -c Release -r $rid --self-contained -p:PublishReadyToRun=true -p:Version=$Version -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $p" }
}
# Debug symbols are not part of a release: the folder, the portable ZIP and the installer carry none.
Get-ChildItem $out -Recurse -File -Filter *.pdb | ForEach-Object { Remove-Item -Force $_.FullName }
# The standalone CLI is compressed: about half the download, for a short decompression at each start. The CLI in the
# installer and the portable ZIP is not single-file and starts without it.
dotnet publish src/Osmium.Cli -c Release -r $rid --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:Version=$Version -o "artifacts/cli-$rid"
if ($LASTEXITCODE -ne 0) { throw 'single-file CLI publish failed' }
Move-Item -Force "artifacts/cli-$rid/osmium.exe" "artifacts/osmium-$Version-$rid.exe"

Write-Host '== License files'
# Every download carries Osmium's license, the third-party notices and the .NET runtime's own license and notices
# (the builds are self-contained, so the runtime ships inside them).
Copy-Item LICENSE "$out/LICENSE.txt"
Copy-Item THIRD-PARTY-NOTICES.md "$out/THIRD-PARTY-NOTICES.txt"
$packages = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$runtimeConfig = Get-Content "$out/Osmium.App.runtimeconfig.json" -Raw | ConvertFrom-Json
$netcore = $runtimeConfig.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App' | Select-Object -First 1
if (-not $netcore) { throw 'Could not find the bundled .NET runtime version in Osmium.App.runtimeconfig.json' }
$pack = Join-Path $packages "microsoft.netcore.app.runtime.$rid/$($netcore.version)"
foreach ($f in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
    if (-not (Test-Path (Join-Path $pack $f))) { throw "Missing $f in the .NET runtime pack at $pack" }
}
Copy-Item (Join-Path $pack 'LICENSE.TXT') "$out/dotnet-LICENSE.txt"
Copy-Item (Join-Path $pack 'THIRD-PARTY-NOTICES.TXT') "$out/dotnet-THIRD-PARTY-NOTICES.txt"
# The single-file CLI is attached to releases on its own; its license files are attached next to it.
Copy-Item "$out/LICENSE.txt", "$out/THIRD-PARTY-NOTICES.txt", "$out/dotnet-LICENSE.txt", "$out/dotnet-THIRD-PARTY-NOTICES.txt" artifacts/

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
