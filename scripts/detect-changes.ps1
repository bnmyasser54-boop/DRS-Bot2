#requires -Version 5.1
<#
.SYNOPSIS
    Classifies changed repository files to decide what the build has to rebuild.

.DESCRIPTION
    Rules (from the task requirements):
      * App / Updater / Shared changes          -> Manager update (publish Manager + updater)
      * Bridge / Shared changes                 -> Bridge update (rebuild Bridge plugin DLLs)
      * Patches, packaging scripts, workflows,  -> full rebuild (Manager + Bridge + packages)
        OasisBot pin or build props
      * Documentation-only changes              -> no binary rebuild

    Without -Files the script compares -Base and -Head with git diff. When -Base is missing or
    an all-zero SHA (first push / new branch) a full rebuild is requested.

    Outputs (also appended to $env:GITHUB_OUTPUT when set):
      manager, bridge, full, docs_only, run_tests, build
#>
[CmdletBinding()]
param(
    [string[]]$Files,
    [string]$Base,
    [string]$Head = 'HEAD',
    [switch]$ForceFull,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function New-ChangeSet {
    return [ordered]@{
        manager   = $false
        bridge    = $false
        full      = $false
        docs_only = $false
        run_tests = $false
        build     = $false
    }
}

function Get-ChangeSet {
    param([string[]]$Changed, [bool]$ForceFullBuild)

    $result = New-ChangeSet
    if ($ForceFullBuild) {
        $result.manager = $true; $result.bridge = $true; $result.full = $true; $result.run_tests = $true; $result.build = $true
        return $result
    }

    $normalized = @()
    foreach ($f in @($Changed)) {
        if ([string]::IsNullOrWhiteSpace($f)) { continue }
        $n = $f.Trim().Replace('\', '/')
        while ($n.StartsWith('./')) { $n = $n.Substring(2) }
        $normalized += $n
    }

    if ($normalized.Count -eq 0) {
        return $result
    }

    $docsOnly = $true
    $unknown = $false
    $tests = $false

    foreach ($path in $normalized) {
        $isDoc = ($path -eq 'README.md' -or $path -eq 'QUICKSTART-ar.md' -or $path -eq '.gitignore' -or
                  $path -eq '.gitattributes' -or $path -like 'docs/*' -or $path -like 'docs\*')
        if (-not $isDoc) { $docsOnly = $false }

        if ($path -like 'src/OasisManager.App/*' -or $path -like 'src/OasisManager.Updater/*') {
            $result.manager = $true
        } elseif ($path -like 'src/OasisManager.Bridge/*') {
            $result.bridge = $true
        } elseif ($path -like 'src/OasisManager.Shared/*') {
            $result.manager = $true
            $result.bridge = $true
        } elseif ($path -like 'tests/*') {
            $tests = $true
        } elseif ($path -like 'patches/*' -or $path -like 'scripts/*' -or $path -like '.github/*' -or
                  $path -eq 'Directory.Build.props' -or $path -eq 'VERSION' -or $path -eq '.gitmodules' -or
                  $path -eq 'OASISBOT_REF.json' -or $path -eq 'OasisManager.sln') {
            $result.full = $true
        } elseif ($isDoc) {
            # documentation only: no binary action
        } else {
            # Conservative: an unrecognised path (submodule, new packaging file, ...) triggers a full rebuild.
            $unknown = $true
        }
    }

    if ($unknown) { $result.full = $true }
    if ($result.full) {
        $result.manager = $true
        $result.bridge = $true
        $tests = $true
    }

    $result.docs_only = ($docsOnly -and -not $result.manager -and -not $result.bridge -and -not $result.full)
    $result.run_tests = ($tests -or $result.manager -or $result.bridge -or $result.full)
    $result.build = ($result.manager -or $result.bridge -or $result.full)
    return $result
}

function Write-Outputs {
    param($Set, [string[]]$Changed)

    if ($Changed) {
        Write-Host ('Changed files: ' + ($Changed -join ', '))
    }
    foreach ($key in @('manager', 'bridge', 'full', 'docs_only', 'run_tests', 'build')) {
        $value = if ($Set[$key]) { 'true' } else { 'false' }
        Write-Host ("{0}={1}" -f $key, $value)
        if ($env:GITHUB_OUTPUT) {
            Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value ("{0}={1}" -f $key, $value)
        }
    }
}

if ($SelfTest) {
    $cases = @(
        @{ Name = 'App change -> manager only'; Files = @('src/OasisManager.App/MainWindow.xaml'); Expect = @{ manager = $true; bridge = $false; full = $false; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Updater change -> manager only'; Files = @('src/OasisManager.Updater/Program.cs'); Expect = @{ manager = $true; bridge = $false; full = $false; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Bridge change -> bridge only'; Files = @('src/OasisManager.Bridge/OasisBotBridgeHandler.cs'); Expect = @{ manager = $false; bridge = $true; full = $false; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Shared change -> manager + bridge'; Files = @('src/OasisManager.Shared/Protocol/ProtocolMessages.cs'); Expect = @{ manager = $true; bridge = $true; full = $false; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Patch change -> full'; Files = @('patches/0001-respect-OASISBOT_USER_ROOT.patch'); Expect = @{ manager = $true; bridge = $true; full = $true; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Workflow change -> full'; Files = @('.github/workflows/ci.yml'); Expect = @{ manager = $true; bridge = $true; full = $true; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Script change -> full'; Files = @('scripts/package-lite.ps1'); Expect = @{ manager = $true; bridge = $true; full = $true; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Docs only -> no rebuild'; Files = @('README.md', 'docs/install.md'); Expect = @{ manager = $false; bridge = $false; full = $false; docs_only = $true; run_tests = $false; build = $false } },
        @{ Name = 'Docs + app -> manager, not docs only'; Files = @('README.md', 'src/OasisManager.App/App.xaml.cs'); Expect = @{ manager = $true; bridge = $false; full = $false; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Tests only -> tests, no build'; Files = @('tests/OasisManager.Tests/UpdateTests.cs'); Expect = @{ manager = $false; bridge = $false; full = $false; docs_only = $false; run_tests = $true; build = $false } },
        @{ Name = 'Unknown path -> full'; Files = @('some-new-packaging-thing.txt'); Expect = @{ manager = $true; bridge = $true; full = $true; docs_only = $false; run_tests = $true; build = $true } },
        @{ Name = 'Empty change set -> nothing'; Files = @(); Expect = @{ manager = $false; bridge = $false; full = $false; docs_only = $false; run_tests = $false; build = $false } }
    )

    $failed = 0
    foreach ($case in $cases) {
        $actual = Get-ChangeSet -Changed $case.Files -ForceFullBuild $false
        $ok = $true
        foreach ($key in $case.Expect.Keys) {
            if ([bool]$actual[$key] -ne [bool]$case.Expect[$key]) { $ok = $false }
        }
        if ($ok) {
            Write-Host ("PASS  " + $case.Name)
        } else {
            $failed++
            Write-Host ("FAIL  " + $case.Name)
            Write-Host ("      expected: " + (($case.Expect.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' '))
            Write-Host ("      actual:   " + (($actual.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' '))
        }
    }

    $forced = Get-ChangeSet -Changed @('README.md') -ForceFullBuild $true
    if ($forced.full -and $forced.manager -and $forced.bridge -and -not $forced.docs_only) {
        Write-Host 'PASS  Forced full build'
    } else {
        $failed++
        Write-Host 'FAIL  Forced full build'
    }

    if ($failed -gt 0) {
        Write-Host ("detect-changes self-test: {0} failure(s)" -f $failed)
        exit 1
    }
    Write-Host ("detect-changes self-test: all {0} cases passed" -f ($cases.Count + 1))
    exit 0
}

$changed = @()
if ($PSBoundParameters.ContainsKey('Files')) {
    $changed = @($Files)
} else {
    if ([string]::IsNullOrWhiteSpace($Base) -or $Base -match '^0+$') {
        Write-Host 'No usable base commit; requesting a full rebuild.'
        $set = Get-ChangeSet -Changed @('force-full') -ForceFullBuild $true
        Write-Outputs -Set $set -Changed @()
        exit 0
    }
    $changed = @(& git diff --name-only --diff-filter=ACMRD $Base $Head 2>$null)
    if ($LASTEXITCODE -ne 0) {
        Write-Host 'git diff failed; requesting a full rebuild.'
        $set = Get-ChangeSet -Changed @('force-full') -ForceFullBuild $true
        Write-Outputs -Set $set -Changed @()
        exit 0
    }
}

$set = Get-ChangeSet -Changed $changed -ForceFullBuild ([bool]$ForceFull)
Write-Outputs -Set $set -Changed $changed
exit 0
