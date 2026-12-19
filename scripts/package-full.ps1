#requires -Version 5.1
<#
.SYNOPSIS
    Optional explicit Full Portable build: self-contained x86 Manager (with the .NET 8 runtime)
    plus the official OasisBot 2.10.1 Portable and the Bridge plugin -> OasisManager-Full-Portable.zip

.DESCRIPTION
    Only run this when a self-contained package is explicitly wanted: the download is roughly
    150+ MB larger than the Lite package. The layout inside the zip is identical to the Lite
    package; the Manager folder simply also contains the .NET runtime.
#>
[CmdletBinding()]
param(
    [string]$OutputDir = 'artifacts\packages',
    [string]$BotDir = '.botref\bot',
    [string]$Version = '',
    [string]$Commit = '',
    [string]$BuiltAtUtc = '',
    [string]$DocsDir = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
$Version = if ($Version) { $Version } else { (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim() }
$Version = $Version.Trim().TrimStart('v', 'V')
$Commit = if ($Commit) { $Commit } else { 'local' }
$BuiltAtUtc = if ($BuiltAtUtc) { $BuiltAtUtc } else { [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ') }

$appOut = Join-Path $root 'artifacts\full\app'
$updaterOut = Join-Path $root 'artifacts\full\updater'
$packagesOut = Resolve-RepoPath $OutputDir
$botDirFull = Resolve-RepoPath $BotDir

foreach ($dir in @($appOut, $updaterOut)) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

Write-Host 'Publishing self-contained Manager (win-x86)...'
& dotnet publish (Join-Path $root 'src\OasisManager.App\OasisManager.App.csproj') -c Release -r win-x86 --self-contained true `
    "-p:Version=$Version" -p:Platform=x86 -o $appOut --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish of OasisManager.App failed.' }

Write-Host 'Publishing self-contained Updater (win-x86)...'
& dotnet publish (Join-Path $root 'src\OasisManager.Updater\OasisManager.Updater.csproj') -c Release -r win-x86 --self-contained true `
    "-p:Version=$Version" -p:Platform=x86 -o $updaterOut --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish of OasisManager.Updater failed.' }

& (Join-Path $PSScriptRoot 'package-lite.ps1') -AppPublishDir $appOut -UpdaterPublishDir $updaterOut `
    -BridgePublishDir 'artifacts\bridge' -BotDir $botDirFull -OutputDir $packagesOut `
    -Version $Version -Commit $Commit -BuiltAtUtc $BuiltAtUtc -DocsDir $(if ($DocsDir) { $DocsDir } else { $root }) `
    -PackageName 'OasisManager-Full-Portable.zip' -Channel 'full'
if ($LASTEXITCODE -ne 0) { throw 'Full Portable packaging failed.' }
