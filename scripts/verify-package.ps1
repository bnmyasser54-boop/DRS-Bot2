#requires -Version 5.1
<#
.SYNOPSIS
    Inspects the built archives and fails when anything required is missing or anything
    forbidden (user data, secrets, runtime, unknown paths) is present.

.DESCRIPTION
    Verifies:
      * OasisManager-Lite.zip layout, official OasisBot 2.10.1 files, Bridge plugin placement,
        no CoreCLR runtime in the Manager folder, no user data anywhere.
      * OasisManager-AutoUpdate.zip contains only whitelisted Manager/Bridge files, plus
        CHANGED-FILES.txt and build-info.json.
      * update-manifest.json matches the zip (size, SHA-256), its version matches the build-info
        inside the zip, its file list matches the archive entries, and its URL is the official
        latest-update release asset.
#>
[CmdletBinding()]
param(
    [string]$LiteZip = 'artifacts\packages\OasisManager-Lite.zip',
    [string]$UpdateZip = 'artifacts\packages\OasisManager-AutoUpdate.zip',
    [string]$Manifest = 'artifacts\packages\update-manifest.json',
    [string]$ExpectedVersion = '',
    [string]$ExpectedCommit = '',
    [switch]$SkipLite
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
$LiteZip = Resolve-RepoPath $LiteZip
$UpdateZip = Resolve-RepoPath $UpdateZip
$Manifest = Resolve-RepoPath $Manifest
$ExpectedVersion = if ($ExpectedVersion) { $ExpectedVersion } else { (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim().TrimStart('v', 'V') }

$script:failures = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if ($Condition) {
        Write-Host ("PASS  " + $Message)
    } else {
        $script:failures++
        Write-Host ("FAIL  " + $Message)
    }
}

function Read-ZipEntries([string]$Path) {
    $list = @()
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $stream = $entry.Open()
            try { $sha = Get-StreamSha256 $stream } finally { $stream.Dispose() }
            $list += [pscustomobject]@{ Name = $entry.FullName.Replace('\', '/'); Size = $entry.Length; Sha256 = $sha }
        }
    } finally {
        $zip.Dispose()
    }
    return $list
}

function Get-ZipText([string]$Path, [string]$EntryName) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName.Replace('\', '/') -eq $EntryName } | Select-Object -First 1
        if (-not $entry) { return $null }
        $reader = New-Object System.IO.StreamReader($entry.Open(), [System.Text.Encoding]::UTF8)
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally {
        $zip.Dispose()
    }
}

# ================================================================ Lite package
if (-not $SkipLite) {
Assert-True (Test-Path -LiteralPath $LiteZip) "Lite package exists: $LiteZip"
if (Test-Path -LiteralPath $LiteZip) {
    Write-Host ("Inspecting {0} ({1:N0} bytes)..." -f (Split-Path $LiteZip -Leaf), (Get-Item -LiteralPath $LiteZip).Length)
    $lite = @(Read-ZipEntries $LiteZip)
    $byName = @{}
    foreach ($e in $lite) { $byName[$e.Name] = $e }

    Assert-True ($lite.Count -gt 50) ("Lite package contains {0} files" -f $lite.Count)
    $wrongRoot = @($lite | Where-Object { -not $_.Name.StartsWith('OasisManager/') })
    Assert-True ($wrongRoot.Count -eq 0) 'every entry lives under the single root folder OasisManager/'

    $requiredLite = @(
        'OasisManager/OasisManager.App.exe',
        'OasisManager/OasisManager.App.dll',
        'OasisManager/OasisManager.App.runtimeconfig.json',
        'OasisManager/OasisManager.Updater.exe',
        'OasisManager/OasisManager.Updater.dll',
        'OasisManager/OasisManager.Shared.dll',
        'OasisManager/Wpf.Ui.dll',
        'OasisManager/CommunityToolkit.Mvvm.dll',
        'OasisManager/build-info.json',
        'OasisManager/README.md',
        'OasisManager/QUICKSTART-ar.md',
        'OasisManager/Bot/OasisBot.exe',
        'OasisManager/Bot/RSBot.Core.dll',
        'OasisManager/Bot/Data/Plugins/OasisManager.Bridge.dll',
        'OasisManager/Bot/Data/Plugins/OasisManager.Shared.dll'
    )
    foreach ($name in $requiredLite) {
        Assert-True ($byName.ContainsKey($name)) "Lite contains $name"
    }

    if ($byName.ContainsKey('OasisManager/Bot/RSBot.Core.dll')) {
        Assert-True ($byName['OasisManager/Bot/RSBot.Core.dll'].Sha256 -eq 'f5b8582744ecb7034ad2922854955cc71b2fe1f6124ff864d154f9178179a4b9') 'Lite Bot/RSBot.Core.dll is the official OasisBot 2.10.1 binary'
    }
    if ($byName.ContainsKey('OasisManager/Bot/Data/Plugins/OasisManager.Shared.dll') -and $byName.ContainsKey('OasisManager/OasisManager.Shared.dll')) {
        Assert-True ($byName['OasisManager/Bot/Data/Plugins/OasisManager.Shared.dll'].Sha256 -eq $byName['OasisManager/OasisManager.Shared.dll'].Sha256) 'Bot/Data/Plugins/OasisManager.Shared.dll matches the Manager Shared assembly'
    }

    $coreClr = @($lite | Where-Object { $_.Name -match '^OasisManager/(coreclr\.dll|hostfxr\.dll|hostpolicy\.dll|System\.Private\.CoreLib\.dll|System\.Runtime\.dll)$' })
    Assert-True ($coreClr.Count -eq 0) 'Lite Manager is framework-dependent (no CoreCLR/host runtime files in the Manager folder)'

    $forbidden = @($lite | Where-Object {
            $_.Name -match '^OasisManager/(Profiles|logs|updates)/' -or
            $_.Name -eq 'OasisManager/manager-settings.json' -or
            $_.Name -eq 'OasisManager/manager-crash.log' -or
            $_.Name -match '^OasisManager/Bot/User/' -or
            $_.Name -match '^OasisManager/Bot/.+\.rs$' -or
            $_.Name -match '^OasisManager/[^/]+\.pdb$' -or
            $_.Name -match '(^|/)\.git(/|$)' -or
            $_.Name -match '^OasisManager/Runtime/' -or
            $_.Name -match '\.download$'
        })
    Assert-True ($forbidden.Count -eq 0) ("no user data, logs, profiles, PDBs or git files in the Lite package" + $(if ($forbidden.Count) { ' -> ' + (($forbidden | Select-Object -First 5 | ForEach-Object { $_.Name }) -join ', ') } else { '' }))

    $existingPlugins = @($lite | Where-Object { $_.Name -like 'OasisManager/Bot/Data/Plugins/*.dll' -and $_.Name -notmatch 'OasisManager\.(Bridge|Shared)\.dll$' })
    Assert-True ($existingPlugins.Count -ge 5) ("official OasisBot plugins are kept next to the Bridge ({0} plugin DLLs)" -f $existingPlugins.Count)

    $runtimeFiles = @($lite | Where-Object { $_.Name -like 'OasisManager/Bot/runtimes/*' })
    Assert-True ($runtimeFiles.Count -gt 0) 'official OasisBot runtime folder is included in Bot/runtimes (needed by OasisBot itself)'

    $buildInfoText = Get-ZipText $LiteZip 'OasisManager/build-info.json'
    if ($buildInfoText) {
        $bi = $buildInfoText | ConvertFrom-Json
        Assert-True ($bi.version -eq $ExpectedVersion) "Lite build-info.json version is $ExpectedVersion (found $($bi.version))"
        if ($ExpectedCommit) { Assert-True ($bi.commit -eq $ExpectedCommit) "Lite build-info.json commit is $ExpectedCommit" }
        Assert-True ($bi.botVersion -eq '2.10.1') 'Lite build-info.json records botVersion 2.10.1'
    } else {
        Assert-True $false 'Lite build-info.json is readable'
    }
}
}

# ================================================================ update package
Assert-True (Test-Path -LiteralPath $UpdateZip) "Update package exists: $UpdateZip"
Assert-True (Test-Path -LiteralPath $Manifest) "Update manifest exists: $Manifest"

if ((Test-Path -LiteralPath $UpdateZip) -and (Test-Path -LiteralPath $Manifest)) {
    Write-Host ("Inspecting {0} ({1:N0} bytes)..." -f (Split-Path $UpdateZip -Leaf), (Get-Item -LiteralPath $UpdateZip).Length)
    $update = @(Read-ZipEntries $UpdateZip)
    $updateNames = @($update | ForEach-Object { $_.Name } | Sort-Object)
    $updateByName = @{}
    foreach ($e in $update) { $updateByName[$e.Name] = $e }

    $prefixes = @('OasisManager.', 'Wpf.Ui.', 'CommunityToolkit.', 'Microsoft.', 'System.')
    $allowedNames = @('build-info.json', 'README.md', 'QUICKSTART-ar.md', 'CHANGED-FILES.txt')
    $allowedExt = @('.exe', '.dll', '.json', '.md')
    $bridgeAllowed = @('Bot/Data/Plugins/OasisManager.Bridge.dll', 'Bot/Data/Plugins/OasisManager.Shared.dll')

    $bad = @()
    foreach ($name in $updateNames) {
        if ($bridgeAllowed -contains $name) { continue }
        if ($name -match '/') { $bad += $name; continue }
        if ($allowedNames -contains $name) { continue }
        $ext = [System.IO.Path]::GetExtension($name).ToLowerInvariant()
        $okPrefix = $false
        foreach ($p in $prefixes) { if ($name.StartsWith($p, [System.StringComparison]::OrdinalIgnoreCase)) { $okPrefix = $true } }
        if (-not ($allowedExt -contains $ext -and $okPrefix)) { $bad += $name }
    }
    Assert-True ($bad.Count -eq 0) ("every update entry is whitelisted" + $(if ($bad.Count) { ' -> ' + ($bad -join ', ') } else { '' }))
    Assert-True ($updateNames -contains 'CHANGED-FILES.txt') 'update package contains CHANGED-FILES.txt'
    Assert-True ($updateNames -contains 'build-info.json') 'update package contains build-info.json'
    Assert-True ($updateNames -contains 'Bot/Data/Plugins/OasisManager.Bridge.dll') 'update package contains Bot/Data/Plugins/OasisManager.Bridge.dll'
    Assert-True ($updateNames -contains 'Bot/Data/Plugins/OasisManager.Shared.dll') 'update package contains Bot/Data/Plugins/OasisManager.Shared.dll'

    $manifestObj = (Get-Content -LiteralPath $Manifest -Raw) | ConvertFrom-Json
    Assert-True ($manifestObj.version -eq $ExpectedVersion) "manifest version is $ExpectedVersion (found $($manifestObj.version))"
    if ($ExpectedCommit) { Assert-True ($manifestObj.commit -eq $ExpectedCommit) "manifest commit is $ExpectedCommit" }
    Assert-True ([string]$manifestObj.url -eq 'https://github.com/bnmyasser54-boop/DRS-Bot2/releases/download/latest-update/OasisManager-AutoUpdate.zip') 'manifest URL is the official HTTPS latest-update asset URL'
    Assert-True ($manifestObj.sha256 -match '^[0-9a-f]{64}$') 'manifest SHA-256 is a 64-character lowercase hex string'
    $actualSha = Get-Sha256Hex $UpdateZip
    $actualSize = (Get-Item -LiteralPath $UpdateZip).Length
    Assert-True ($manifestObj.sha256 -eq $actualSha) "manifest SHA-256 matches the package ($actualSha)"
    Assert-True ([long]$manifestObj.size -eq $actualSize) "manifest size matches the package ($actualSize bytes)"

    $manifestFiles = @($manifestObj.files | Sort-Object)
    Assert-True (($manifestFiles -join '|') -eq ($updateNames -join '|')) 'manifest file list matches the archive entries exactly'

    $changedText = Get-ZipText $UpdateZip 'CHANGED-FILES.txt'
    if ($null -ne $changedText) {
        $listed = @($changedText -split "`r?`n" | Where-Object { $_.Trim() } | ForEach-Object { $_.Trim() } | Sort-Object)
        Assert-True (($listed -join '|') -eq ($updateNames -join '|')) 'CHANGED-FILES.txt lists every archive entry'
    }

    $biText = Get-ZipText $UpdateZip 'build-info.json'
    if ($biText) {
        $bi = $biText | ConvertFrom-Json
        Assert-True ($bi.version -eq $manifestObj.version) 'build-info.json inside the update matches the manifest version'
        if ($ExpectedCommit) { Assert-True ($bi.commit -eq $ExpectedCommit) "build-info.json inside the update records commit $ExpectedCommit" }
    }

    $bridgeEntry = $updateByName['Bot/Data/Plugins/OasisManager.Bridge.dll']
    Assert-True ($null -ne $bridgeEntry -and $bridgeEntry.Size -gt 1024) 'Bridge DLL inside the update is non-empty'
}

if ($script:failures -gt 0) {
    Write-Host ("Archive inspection FAILED with {0} problem(s)." -f $script:failures)
    exit 1
}
Write-Host 'Archive inspection passed.'
exit 0
