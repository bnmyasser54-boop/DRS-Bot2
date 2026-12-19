#requires -Version 5.1
<#
.SYNOPSIS
    Applies (or checks) the optional OasisBot source patches in patches\*.patch against a
    checkout of the OasisBot 2.10.1 source.

.DESCRIPTION
    The patches are optional: the Manager isolates profile data with a per-profile runtime
    sandbox (hardlinks + junctions) that works with the stock official portable, no rebuild.
    Patch 0001 makes a source build honour OASISBOT_USER_ROOT directly in Kernel.UserPath.
    Patch 0002 prevents an access-denied exit-monitor registration from crashing OasisBot
    after the game client starts. Both patches require building OasisBot from source to take effect.

    The patches are verified against the pinned source commit
    333392804c241197e4b6895cb21cb3f1bf747ad5 (tag 2.10.1).

.EXAMPLE
    git submodule update --init oasisbot-src
    pwsh scripts\apply-patches.ps1 -SourceDir oasisbot-src
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourceDir,
    [string]$PatchDir = '',
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $PatchDir) { $PatchDir = Join-Path $PSScriptRoot '..\patches' }

$SourceDir = [System.IO.Path]::GetFullPath($SourceDir)
$PatchDir = [System.IO.Path]::GetFullPath($PatchDir)
if (-not (Test-Path -LiteralPath $SourceDir)) { throw "OasisBot source folder '$SourceDir' was not found." }
if (-not (Test-Path -LiteralPath $PatchDir)) { throw "Patch folder '$PatchDir' was not found." }

$patches = @(Get-ChildItem -LiteralPath $PatchDir -Filter '*.patch' -File | Sort-Object Name)
if ($patches.Count -eq 0) {
    Write-Host "No patches found in '$PatchDir'."
    exit 0
}

Push-Location $SourceDir
try {
    $ErrorActionPreference = 'Continue'
    foreach ($patch in $patches) {
        Write-Host ("Checking {0} ..." -f $patch.Name)

        & git apply --reverse --check $patch.FullName *> $null
        if ($LASTEXITCODE -eq 0) {
            Write-Host ("  already applied: {0}" -f $patch.Name)
            continue
        }

        & git apply --check $patch.FullName
        if ($LASTEXITCODE -ne 0) {
            throw ("Patch '{0}' does not apply cleanly. Make sure '{1}' is the OasisBot 2.10.1 source (commit 333392804c241197e4b6895cb21cb3f1bf747ad5)." -f $patch.Name, $SourceDir)
        }

        if ($CheckOnly) {
            Write-Host ("  applies cleanly (check only): {0}" -f $patch.Name)
        } else {
            & git apply $patch.FullName
            if ($LASTEXITCODE -ne 0) { throw ("git apply failed for '{0}'." -f $patch.Name) }
            Write-Host ("  applied: {0}" -f $patch.Name)
        }
    }
} finally {
    Pop-Location
}

Write-Host 'Patches processed successfully.'
exit 0
