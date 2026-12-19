#requires -Version 5.1
<#
.SYNOPSIS
    Builds the Lite (framework-dependent, x86) portable package: OasisManager-Lite.zip

.DESCRIPTION
    Layout inside the zip:
      OasisManager/
        OasisManager.App.exe, OasisManager.App.dll, ... Manager dependencies ...
        OasisManager.Updater.exe, OasisManager.Updater.dll, ...
        build-info.json
        README.md
        QUICKSTART-ar.md
        Bot/
          OasisBot.exe, OasisBot.dll, RSBot.Core.dll, ... official OasisBot 2.10.1 files ...
          Data/Plugins/OasisManager.Bridge.dll
          Data/Plugins/OasisManager.Shared.dll
          ... existing OasisBot plugins ...
    No CoreCLR runtime is bundled for the Manager (Lite requires the .NET 8 Desktop Runtime x86).
    The Bot folder is the untouched official OasisBot 2.10.1 Portable plus the two Bridge DLLs.
    No user data, profiles, logs or secrets are ever packaged.
#>
[CmdletBinding()]
param(
    [string]$AppPublishDir = 'artifacts\app',
    [string]$UpdaterPublishDir = 'artifacts\updater',
    [string]$BridgePublishDir = 'artifacts\bridge',
    [string]$BotDir = '.botref\bot',
    [string]$OutputDir = 'artifacts\packages',
    [string]$Version = '',
    [string]$Commit = '',
    [string]$BuiltAtUtc = '',
    [string]$DocsDir = '',
    [string]$PackageName = 'OasisManager-Lite.zip',
    [string]$Channel = 'lite'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
$Version = if ($Version) { $Version } else { (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim() }
$Version = $Version.Trim().TrimStart('v', 'V')
$Commit = if ($Commit) { $Commit } else { 'local' }
$BuiltAtUtc = if ($BuiltAtUtc) { $BuiltAtUtc } else { [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ') }
$DocsDir = if ($DocsDir) { Resolve-RepoPath $DocsDir } else { $root }

$AppPublishDir = Resolve-RepoPath $AppPublishDir
$UpdaterPublishDir = Resolve-RepoPath $UpdaterPublishDir
$BridgePublishDir = Resolve-RepoPath $BridgePublishDir
$BotDir = Resolve-RepoPath $BotDir
$OutputDir = Resolve-RepoPath $OutputDir

foreach ($required in @(
        (Join-Path $AppPublishDir 'OasisManager.App.exe'),
        (Join-Path $AppPublishDir 'OasisManager.App.dll'),
        (Join-Path $UpdaterPublishDir 'OasisManager.Updater.exe'),
        (Join-Path $BridgePublishDir 'OasisManager.Bridge.dll'),
        (Join-Path $BridgePublishDir 'OasisManager.Shared.dll'),
        (Join-Path $BotDir 'OasisBot.exe'),
        (Join-Path $BotDir 'RSBot.Core.dll'),
        (Join-Path $BotDir 'Data\Plugins'))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Required build input was not found: '$required'. Run the build steps first (and scripts\fetch-oasisbot.ps1 for the Bot folder)."
    }
}

$coreHash = Get-Sha256Hex (Join-Path $BotDir 'RSBot.Core.dll')
$expectedCoreHash = 'f5b8582744ecb7034ad2922854955cc71b2fe1f6124ff864d154f9178179a4b9'
if ($coreHash -ne $expectedCoreHash) {
    throw "The Bot folder is not the official OasisBot 2.10.1 Portable (RSBot.Core.dll SHA-256 $coreHash)."
}
foreach ($doc in @('README.md', 'QUICKSTART-ar.md')) {
    if (-not (Test-Path -LiteralPath (Join-Path $DocsDir $doc))) { throw "Documentation file '$doc' was not found in '$DocsDir'." }
}

$stageRoot = Join-Path $root 'artifacts\_stage\lite'
if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
$managerDir = Join-Path $stageRoot 'OasisManager'
New-Item -ItemType Directory -Force -Path $managerDir | Out-Null

Write-Host 'Staging Manager files...'
Copy-FilesFiltered -SourceDir $AppPublishDir -DestinationDir $managerDir
Copy-FilesFiltered -SourceDir $UpdaterPublishDir -DestinationDir $managerDir

Write-Host 'Staging Bot folder (official OasisBot 2.10.1 Portable + Bridge plugin)...'
$stageBot = Join-Path $managerDir 'Bot'
Copy-Item -LiteralPath $BotDir -Destination $stageBot -Recurse -Force
$stagePlugins = Join-Path $stageBot 'Data\Plugins'
New-Item -ItemType Directory -Force -Path $stagePlugins | Out-Null
Copy-Item -LiteralPath (Join-Path $BridgePublishDir 'OasisManager.Bridge.dll') -Destination (Join-Path $stagePlugins 'OasisManager.Bridge.dll') -Force
Copy-Item -LiteralPath (Join-Path $BridgePublishDir 'OasisManager.Shared.dll') -Destination (Join-Path $stagePlugins 'OasisManager.Shared.dll') -Force

Copy-Item -LiteralPath (Join-Path $DocsDir 'README.md') -Destination (Join-Path $managerDir 'README.md') -Force
Copy-Item -LiteralPath (Join-Path $DocsDir 'QUICKSTART-ar.md') -Destination (Join-Path $managerDir 'QUICKSTART-ar.md') -Force

$buildInfo = [ordered]@{
    version    = $Version
    commit     = $Commit
    builtAtUtc = $BuiltAtUtc
    channel    = $Channel
    botVersion = '2.10.1'
}
Write-Utf8NoBom (Join-Path $managerDir 'build-info.json') (($buildInfo | ConvertTo-Json) + "`n")

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$zipPath = Join-Path $OutputDir $PackageName
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

Write-Host "Creating $PackageName ..."
[System.IO.Compression.ZipFile]::CreateFromDirectory($managerDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $true)

$size = (Get-Item -LiteralPath $zipPath).Length
$sha = Get-Sha256Hex $zipPath
Write-Host ("Lite package: {0} ({1:N0} bytes, SHA-256 {2})" -f $zipPath, $size, $sha)

if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "lite_zip=$zipPath"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "lite_size=$size"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "lite_sha256=$sha"
}
