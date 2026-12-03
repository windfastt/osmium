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
dotnet publish src/Osmium.Cli -c Release -r $rid --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=$Version -o "artifacts/cli-$rid"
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
    $iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'
    if (-not (Test-Path $iscc)) {
        choco install innosetup -y --no-progress | Out-Host
    }
    & $iscc /Qp "/DAppVersion=$Version" "/DNumericVersion=$numeric" "/DArch=$Arch" installer/osmium.iss
    if ($LASTEXITCODE -ne 0) { throw 'ISCC failed' }
}
Get-ChildItem artifacts -File | Format-Table Name, Length
