#requires -Version 5.1
<#
.SYNOPSIS
    Builds the incremental auto-update package and its manifest:
      OasisManager-AutoUpdate.zip   (applied by OasisManager.Updater.exe)
      OasisManager-Update.zip       (same bytes, deliverable name)
      update-manifest.json          (version/commit/SHA-256/size/HTTPS URL/files)
      CHANGED-FILES.txt             (also stored inside the zip)

.DESCRIPTION
    Only Manager files and the two Bridge plugin DLLs can be included. Every candidate file is
    compared by SHA-256 with the same path in -BaselineZip (the previously published
    OasisManager-AutoUpdate.zip); unchanged files are left out. Without -BaselineZip all
    candidates are included.

    The entry whitelist mirrors OasisManager.Shared.UpdateApplier.IsAllowedEntry.
#>
[CmdletBinding()]
param(
    [string]$AppPublishDir = 'artifacts\app',
    [string]$UpdaterPublishDir = 'artifacts\updater',
    [string]$BridgePublishDir = 'artifacts\bridge',
    [string]$OutputDir = 'artifacts\packages',
    [string]$Version = '',
    [string]$Commit = '',
    [string]$BuiltAtUtc = '',
    [string]$DocsDir = '',
    [string]$BaselineZip = '',
    [string]$Notes = '',
    [switch]$SkipManagerFiles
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
$OutputDir = Resolve-RepoPath $OutputDir
if ($BaselineZip) { $BaselineZip = Resolve-RepoPath $BaselineZip }

$manifestUrl = 'https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/OasisManager-AutoUpdate.zip'
$releaseZipUrl = 'https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/OasisManager-AutoUpdate.zip'
$allowedPrefixes = @('OasisManager.', 'Wpf.Ui.', 'CommunityToolkit.', 'Microsoft.', 'System.')
$allowedNames = @('build-info.json', 'README.md', 'QUICKSTART-ar.md', 'CHANGED-FILES.txt')
$allowedExtensions = @('.exe', '.dll', '.json', '.md')
$bridgePrefix = 'Bot/Data/Plugins/'
$bridgeFiles = @('OasisManager.Bridge.dll', 'OasisManager.Shared.dll')

function Test-AllowedRootEntry([string]$name) {
    if ($allowedNames -contains $name) { return $true }
    $ext = [System.IO.Path]::GetExtension($name).ToLowerInvariant()
    if ($allowedExtensions -notcontains $ext) { return $false }
    foreach ($prefix in $allowedPrefixes) {
        if ($name.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

# ---------------------------------------------------------------- candidates: entry name -> bytes provider
$candidates = New-Object 'System.Collections.Generic.Dictionary[string,object]' ([System.StringComparer]::OrdinalIgnoreCase)

if (-not $SkipManagerFiles) {
    foreach ($dir in @($AppPublishDir, $UpdaterPublishDir)) {
        if (-not (Test-Path -LiteralPath $dir)) { throw "Publish folder '$dir' does not exist." }
        foreach ($file in Get-ChildItem -LiteralPath $dir -File) {
            if ($file.Extension.ToLowerInvariant() -eq '.pdb') { continue }
            if (-not (Test-AllowedRootEntry $file.Name)) {
                Write-Host ("skip (not whitelisted for updates): {0}" -f $file.Name)
                continue
            }
            $candidates[$file.Name] = @{ Kind = 'file'; Path = $file.FullName }
        }
    }

    foreach ($doc in @('README.md', 'QUICKSTART-ar.md')) {
        $docPath = Join-Path $DocsDir $doc
        if (Test-Path -LiteralPath $docPath) { $candidates[$doc] = @{ Kind = 'file'; Path = $docPath } }
    }
}

$buildInfo = [ordered]@{
    version    = $Version
    commit     = $Commit
    builtAtUtc = $BuiltAtUtc
    channel    = 'latest-update'
    botVersion = '2.10.1'
}
$buildInfoText = ($buildInfo | ConvertTo-Json) + "`n"
$candidates['build-info.json'] = @{ Kind = 'text'; Text = $buildInfoText }

foreach ($name in $bridgeFiles) {
    $source = Join-Path $BridgePublishDir $name
    if (-not (Test-Path -LiteralPath $source)) { throw "Bridge output '$source' was not found." }
    $candidates[$bridgePrefix + $name] = @{ Kind = 'file'; Path = $source }
}

# ---------------------------------------------------------------- baseline hashes
$baselineHashes = @{}
if ($BaselineZip) {
    if (Test-Path -LiteralPath $BaselineZip) {
        Write-Host "Comparing against baseline '$BaselineZip'..."
        $baseZip = [System.IO.Compression.ZipFile]::OpenRead($BaselineZip)
        try {
            foreach ($entry in $baseZip.Entries) {
                if ($entry.FullName.EndsWith('/')) { continue }
                $stream = $entry.Open()
                try { $baselineHashes[$entry.FullName.Replace('\', '/')] = Get-StreamSha256 $stream }
                finally { $stream.Dispose() }
            }
        } finally {
            $baseZip.Dispose()
        }
    } else {
        Write-Host "No baseline package at '$BaselineZip'; all candidates will be included."
    }
} else {
    Write-Host 'No baseline package given; all candidates will be included.'
}

# ---------------------------------------------------------------- select changed files
$selected = @()
foreach ($name in ($candidates.Keys | Sort-Object)) {
    if ($BaselineZip -and (Test-Path -LiteralPath $BaselineZip)) {
        $candidate = $candidates[$name]
        if ($candidate.Kind -eq 'file') {
            $hash = Get-Sha256Hex $candidate.Path
        } else {
            $bytes = [System.Text.Encoding]::UTF8.GetBytes($candidate.Text)
            $ms = New-Object System.IO.MemoryStream(,$bytes)
            try { $hash = Get-StreamSha256 $ms } finally { $ms.Dispose() }
        }
        if ($baselineHashes.ContainsKey($name) -and $baselineHashes[$name] -eq $hash) {
            continue
        }
    }
    $selected += $name
}

# The Bridge plugin DLL and the Shared assembly it loads must always travel together so an
# installed Bot/Data/Plugins folder is never left with a mismatched pair.
$bridgeEntries = @($bridgeFiles | ForEach-Object { $bridgePrefix + $_ })
if (@($selected | Where-Object { $bridgeEntries -contains $_ }).Count -gt 0) {
    foreach ($entry in $bridgeEntries) {
        if ($selected -notcontains $entry) { $selected += $entry }
    }
}

# build-info.json is always refreshed (it carries the version/commit/build time of this build).
if ($selected -notcontains 'build-info.json') { $selected += 'build-info.json' }
$selected = @($selected | Sort-Object)

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$autoZip = Join-Path $OutputDir 'OasisManager-AutoUpdate.zip'
$updateZip = Join-Path $OutputDir 'OasisManager-Update.zip'
$changedFile = Join-Path $OutputDir 'CHANGED-FILES.txt'
$manifestFile = Join-Path $OutputDir 'update-manifest.json'
foreach ($old in @($autoZip, $updateZip)) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force } }

$changedText = (($selected + 'CHANGED-FILES.txt') | Sort-Object) -join "`n"
$changedText += "`n"
Write-Utf8NoBom $changedFile $changedText

Write-Host ("Including {0} changed file(s):" -f $selected.Count)
foreach ($name in $selected) { Write-Host ("  + {0}" -f $name) }
Write-Host '  + CHANGED-FILES.txt'

# ---------------------------------------------------------------- build zip
$stamp = [DateTimeOffset]::Parse($BuiltAtUtc).UtcDateTime
$zipStream = [System.IO.File]::Open($autoZip, [System.IO.FileMode]::CreateNew)
$zip = New-Object System.IO.Compression.ZipArchive($zipStream, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($name in ($selected + 'CHANGED-FILES.txt' | Sort-Object)) {
        $entry = $zip.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = $stamp
        $entryStream = $entry.Open()
        try {
            if ($name -eq 'CHANGED-FILES.txt') {
                $bytes = [System.Text.Encoding]::UTF8.GetBytes($changedText)
                $entryStream.Write($bytes, 0, $bytes.Length)
            } else {
                $candidate = $candidates[$name]
                if ($candidate.Kind -eq 'file') {
                    $fs = [System.IO.File]::OpenRead($candidate.Path)
                    try { $fs.CopyTo($entryStream) } finally { $fs.Dispose() }
                } else {
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($candidate.Text)
                    $entryStream.Write($bytes, 0, $bytes.Length)
                }
            }
        } finally {
            $entryStream.Dispose()
        }
    }
} finally {
    $zip.Dispose()
    $zipStream.Dispose()
}

Copy-Item -LiteralPath $autoZip -Destination $updateZip -Force

$size = (Get-Item -LiteralPath $autoZip).Length
$sha = Get-Sha256Hex $autoZip
$fileList = @($selected + 'CHANGED-FILES.txt' | Sort-Object)

if (-not $Notes) {
    $short = if ($Commit.Length -ge 7) { $Commit.Substring(0, 7) } else { $Commit }
    $Notes = "Incremental update for OasisManager $Version ($short). Replaces only changed Manager files and the Bridge plugin DLLs; profiles and user data are never touched."
}

$manifest = [ordered]@{
    version    = $Version
    commit     = $Commit
    channel    = 'latest-update'
    builtAtUtc = $BuiltAtUtc
    sha256     = $sha
    size       = $size
    url        = $releaseZipUrl
    files      = $fileList
    notes      = $Notes
}
Write-Utf8NoBom $manifestFile (($manifest | ConvertTo-Json -Depth 5) + "`n")

Write-Host ("Auto-update package: {0} ({1:N0} bytes, SHA-256 {2})" -f $autoZip, $size, $sha)
Write-Host ("Manifest: {0}" -f $manifestFile)

if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "update_zip=$autoZip"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "update_size=$size"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "update_sha256=$sha"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "manifest=$manifestFile"
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "changed_files=$changedFile"
}
