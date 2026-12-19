#requires -Version 5.1
<#
.SYNOPSIS
    Downloads and verifies the official OasisBot 2.10.1 Portable zip and extracts it.

.DESCRIPTION
    The portable archive is LZMA-compressed, so 7-Zip (7z.exe) is required; Expand-Archive and
    tar.exe cannot read it. The zip and the extracted RSBot.Core.dll are verified against the
    pinned SHA-256 hashes before anything is used.

    Nothing is downloaded when the destination already contains a verified extraction.
#>
[CmdletBinding()]
param(
    [string]$Destination = '',
    [string]$CacheDir = '',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $Destination) { $Destination = Join-Path $PSScriptRoot '..\.botref\bot' }
if (-not $CacheDir) { $CacheDir = Join-Path $PSScriptRoot '..\.cache' }

$Pin = [ordered]@{
    Version        = '2.10.1'
    Commit         = '333392804c241197e4b6895cb21cb3f1bf747ad5'
    ReleaseUrl     = 'https://github.com/Silkroad-Developer-Community/OasisBot/releases/tag/2.10.1'
    PortableUrl    = 'https://github.com/Silkroad-Developer-Community/OasisBot/releases/download/2.10.1/OasisBot-Portable-2.10.1.zip'
    PortableSha256 = '80837c76f0146782b18a77ad4d58988df0b408487913c315b314e346df065a84'
    CoreDllSha256  = 'f5b8582744ecb7034ad2922854955cc71b2fe1f6124ff864d154f9178179a4b9'
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-ExtractedBot([string]$Dir) {
    if (-not (Test-Path -LiteralPath (Join-Path $Dir 'OasisBot.exe'))) { return $false }
    $core = Join-Path $Dir 'RSBot.Core.dll'
    if (-not (Test-Path -LiteralPath $core)) { return $false }
    if (-not (Test-Path -LiteralPath (Join-Path $Dir 'Data\Plugins'))) { return $false }
    return ((Get-Sha256 $core) -eq $Pin.CoreDllSha256)
}

function Find-7Zip {
    $cmd = Get-Command '7z.exe' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($candidate in @(
            (Join-Path $env:ProgramFiles '7-Zip\7z.exe'),
            (Join-Path ${env:ProgramFiles(x86)} '7-Zip\7z.exe'))) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) { return $candidate }
    }
    throw '7z.exe was not found. Install 7-Zip (https://www.7-zip.org/) so the LZMA-compressed OasisBot Portable zip can be extracted.'
}

$Destination = [System.IO.Path]::GetFullPath($Destination)
$CacheDir = [System.IO.Path]::GetFullPath($CacheDir)

if (-not $Force -and (Test-ExtractedBot $Destination)) {
    Write-Host "OasisBot $($Pin.Version) Portable is already present and verified at '$Destination'."
    exit 0
}

New-Item -ItemType Directory -Force -Path $CacheDir | Out-Null
$zipPath = Join-Path $CacheDir ("OasisBot-Portable-{0}.zip" -f $Pin.Version)

$needDownload = $true
if (Test-Path -LiteralPath $zipPath) {
    if ((Get-Sha256 $zipPath) -eq $Pin.PortableSha256) {
        $needDownload = $false
        Write-Host "Using cached archive '$zipPath' (SHA-256 verified)."
    } else {
        Write-Host 'Cached archive hash mismatch; downloading again.'
        Remove-Item -LiteralPath $zipPath -Force
    }
}

if ($needDownload) {
    Write-Host "Downloading OasisBot $($Pin.Version) Portable from $($Pin.PortableUrl) ..."
    $tmpZip = "$zipPath.part"
    if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force }
    $oldProgress = $ProgressPreference
    $ProgressPreference = 'SilentlyContinue'
    try {
        Invoke-WebRequest -Uri $Pin.PortableUrl -OutFile $tmpZip -UseBasicParsing -Headers @{ 'User-Agent' = 'OasisManager-build' }
    } finally {
        $ProgressPreference = $oldProgress
    }
    $actual = Get-Sha256 $tmpZip
    if ($actual -ne $Pin.PortableSha256) {
        Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
        throw "Downloaded OasisBot Portable zip has an unexpected SHA-256 ($actual). Expected $($Pin.PortableSha256)."
    }
    Move-Item -LiteralPath $tmpZip -Destination $zipPath -Force
    Write-Host 'Downloaded archive SHA-256 verified.'
}

$sevenZip = Find-7Zip
$extractRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('oasisbot-extract-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $extractRoot | Out-Null
try {
    & $sevenZip x $zipPath ("-o{0}" -f $extractRoot) -y | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7z.exe failed to extract '$zipPath' (exit code $LASTEXITCODE)." }

    $exe = Get-ChildItem -LiteralPath $extractRoot -Recurse -Filter 'OasisBot.exe' -File | Select-Object -First 1
    if (-not $exe) { throw "OasisBot.exe was not found inside '$zipPath'." }
    $botRoot = $exe.Directory.FullName
    if (-not (Test-ExtractedBot $botRoot)) {
        throw 'Extracted OasisBot folder failed verification (RSBot.Core.dll missing or hash mismatch).'
    }

    if (Test-Path -LiteralPath $Destination) {
        Remove-Item -LiteralPath $Destination -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path (Split-Path $Destination -Parent) | Out-Null
    Copy-Item -LiteralPath $botRoot -Destination $Destination -Recurse -Force
} finally {
    if (Test-Path -LiteralPath $extractRoot) { Remove-Item -LiteralPath $extractRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

if (-not (Test-ExtractedBot $Destination)) {
    throw "OasisBot extraction to '$Destination' did not produce a verified folder."
}

Write-Host "OasisBot $($Pin.Version) Portable extracted and verified at '$Destination'."
