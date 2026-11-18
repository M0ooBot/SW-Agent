<#
.SYNOPSIS
    Checks build-knowledge-package.ps1's replace and refusal paths in a scratch folder.

.DESCRIPTION
    Runs the build script in a child Windows PowerShell against <ScratchRoot>\skills, seeded with a
    copy of an already built package plus a marker file, and checks each case against its expected
    outcome: exit code, whether the package folder changed, whether the marker and package.json are
    there, no package folder nested inside it, what the staging folder holds afterwards, and no
    temporary folder leaked. The failure cases hold a file open (with no sharing) in the staged new
    package, in the old package, or both, so the directory renames fail; a case whose staged lock
    was never taken fails. Exits 1 when any check fails.

    <ScratchRoot> is created by the harness and marked with a file of its own; an existing folder
    without that marker is refused, and the folder is deleted when the run ends. The source package
    must be the one knowledge.pin names (its package.json is checked).

.EXAMPLE
    tools\test-build-knowledge-package.ps1 -ScratchRoot C:\SwAgentBuild\scratch-knowledge -Clone C:\SwAgentBuild\cache\SW-Macro-Database -SourcePackage C:\SwAgentBuild\knowledge\0.0.0+ddb14e8
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $ScratchRoot,
    [Parameter(Mandatory = $true)] [string] $Clone,
    [Parameter(Mandatory = $true)] [string] $SourcePackage,
    [string] $Python = 'python'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script = Join-Path $PSScriptRoot 'build-knowledge-package.ps1'
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot).TrimEnd('\', '/')
$source = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SourcePackage).TrimEnd('\', '/')
$ownMarker = Join-Path $root '.swagent-build-knowledge-harness'
$skills = Join-Path $root 'skills'
$stagingRoot = "$skills.staging"
$newline = [string][char]10

# The version the build script will build, from knowledge.pin; the source package must be it.
$pin = (Get-Content -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'knowledge.pin') -Raw).Trim()
if ($pin -cnotmatch '^[0-9a-f]{40}$') { throw "knowledge.pin must hold one 40-hex-digit commit id (got '$pin')." }
$version = '0.0.0+' + $pin.Substring(0, 7)
$sourceVersion = (Get-Content -LiteralPath (Join-Path $source 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
if (-not ($sourceVersion -ceq $version)) {
    throw "$source is package '$sourceVersion'; knowledge.pin names $version. Build that one first (build-knowledge-package.ps1)."
}
$dest = Join-Path $skills $version

if ((Test-Path -LiteralPath $root) -and -not (Test-Path -LiteralPath $ownMarker -PathType Leaf)) {
    throw "$root exists and was not made by this harness (no $(Split-Path -Leaf $ownMarker)); give a new or harness-made -ScratchRoot. It is deleted at the end."
}

function Fingerprint([string] $dir) {
    if (-not (Test-Path -LiteralPath $dir)) { return '<missing>' }
    (Get-ChildItem -LiteralPath $dir -Recurse -File | Sort-Object FullName | ForEach-Object {
        $_.FullName.Substring($dir.Length) + ' ' + (Get-FileHash -LiteralPath $_.FullName).Hash }) -join '|'
}

function Reset-Scratch([string] $packageVersion = $version, [switch] $NoManifest) {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    New-Item -ItemType Directory -Path $skills | Out-Null
    Set-Content -LiteralPath $ownMarker -Value 'Made by tools\test-build-knowledge-package.ps1; deleted when it ends.'
    Copy-Item -LiteralPath $source -Destination $dest -Recurse
    Set-Content -LiteralPath (Join-Path $dest 'old-marker.txt') -Value 'old package'
    $manifest = Join-Path $dest 'package.json'
    if ($NoManifest) { Remove-Item -LiteralPath $manifest }
    elseif ($packageVersion -ne $version) { (Get-Content -LiteralPath $manifest -Raw) -replace [regex]::Escape($version), $packageVersion | Set-Content -LiteralPath $manifest -NoNewline }
}

$results = New-Object System.Collections.Generic.List[object]

# Runs one case and checks it. Staging: 'none' (no staging folder after the run), 'run' (exactly
# one folder of a run: the staged package a held lock kept), or the names that must remain.
function Test-Case {
    param(
        [string] $Name, [switch] $Force, [switch] $LockStaged, [switch] $LockOld,
        [int] $ExitCode, [bool] $Changed, [bool] $Marker, [bool] $Manifest, [object] $Staging = 'none',
        [string] $OutputContains
    )
    Write-Host "=== $Name"
    $tempBefore = @(Get-ChildItem -LiteralPath $env:TEMP -Filter 'swagent-knowledge-*' -Directory).Count
    $before = Fingerprint $dest
    $oldLock = $null
    if ($LockOld) { $oldLock = [IO.File]::Open((Join-Path $dest 'old-marker.txt'), 'Open', 'Read', 'None') }
    $childArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script, '-Clone', $Clone, '-SkillsDir', $skills, '-Python', $Python)
    if ($Force) { $childArgs += '-Force' }
    $log = Join-Path $env:TEMP ('swagent-harness-' + [guid]::NewGuid().ToString('N'))
    $p = Start-Process powershell.exe -ArgumentList $childArgs -NoNewWindow -PassThru -RedirectStandardOutput "$log.out" -RedirectStandardError "$log.err"
    $null = $p.Handle  # keeps the handle so ExitCode is readable after exit
    $stagedLock = $null
    while (-not $p.HasExited) {
        if ($LockStaged -and -not $stagedLock -and (Test-Path -LiteralPath $stagingRoot)) {
            foreach ($candidate in [IO.Directory]::GetFiles($stagingRoot, 'package.json', 'AllDirectories')) {
                if ($candidate -like '*-replaced*') { continue }
                try { $stagedLock = [IO.File]::Open($candidate, 'Open', 'Read', 'None'); break } catch { }
            }
        }
        Start-Sleep -Milliseconds 5
    }
    $p.WaitForExit()
    $lockTaken = $null -ne $stagedLock
    if ($oldLock) { $oldLock.Dispose() }
    if ($stagedLock) { $stagedLock.Dispose() }
    $output = (Get-Content "$log.out", "$log.err" -ErrorAction SilentlyContinue) -join $newline
    Remove-Item "$log.out", "$log.err" -ErrorAction SilentlyContinue

    $after = Fingerprint $dest
    $stagingNames = @(if (Test-Path -LiteralPath $stagingRoot) { Get-ChildItem -LiteralPath $stagingRoot -Force | ForEach-Object Name })
    $nested = @(Get-ChildItem -LiteralPath $dest -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '0.0.0+*' -or $_.Name -like '*-replaced' }).Count
    $tempLeaked = @(Get-ChildItem -LiteralPath $env:TEMP -Filter 'swagent-knowledge-*' -Directory).Count - $tempBefore
    $markerThere = Test-Path -LiteralPath (Join-Path $dest 'old-marker.txt')
    $manifestThere = Test-Path -LiteralPath (Join-Path $dest 'package.json')

    $failures = New-Object System.Collections.Generic.List[string]
    if ($p.ExitCode -ne $ExitCode) { $failures.Add("exit code $($p.ExitCode), expected $ExitCode") }
    if (($before -ne $after) -ne $Changed) { $failures.Add("package folder changed: $($before -ne $after), expected $Changed") }
    if ($markerThere -ne $Marker) { $failures.Add("old marker present: $markerThere, expected $Marker") }
    if ($manifestThere -ne $Manifest) { $failures.Add("package.json present: $manifestThere, expected $Manifest") }
    if ($nested -ne 0) { $failures.Add("$nested folder(s) nested inside the package folder") }
    if ($tempLeaked -ne 0) { $failures.Add("$tempLeaked temporary folder(s) leaked") }
    if ($LockStaged -and -not $lockTaken) { $failures.Add('the staged lock was never taken, so the case did not test what it says') }
    if ($Staging -eq 'none') {
        if ($stagingNames.Count -ne 0) { $failures.Add("staging holds: $($stagingNames -join ', '); expected no staging folder") }
    } elseif ($Staging -eq 'run') {
        $runFolder = '^' + [regex]::Escape($version) + '-[0-9a-f]{32}$'
        if (-not ($stagingNames.Count -eq 1 -and $stagingNames[0] -match $runFolder)) { $failures.Add("staging holds: $($stagingNames -join ', '); expected one run's staged folder") }
    } elseif ((@($Staging) -join '|') -ne (($stagingNames | Sort-Object) -join '|')) {
        $failures.Add("staging holds: $($stagingNames -join ', '); expected $(@($Staging) -join ', ')")
    }
    if ($OutputContains -and -not $output.Contains($OutputContains)) { $failures.Add("the output does not say: $OutputContains") }

    if ($failures.Count -eq 0) {
        Write-Host '    PASS'
    } else {
        foreach ($f in $failures) { Write-Host "    FAIL: $f" }
        $output -split $newline | ForEach-Object { Write-Host "    | $_" }
    }
    $results.Add([pscustomobject]@{ Case = $Name; Passed = ($failures.Count -eq 0) })
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
}

try {
    Reset-Scratch -packageVersion '0.0.0+0000000'
    Test-Case '1. no -Force, the folder holds another version' -ExitCode 1 -Changed $false -Marker $true -Manifest $true -OutputContains 'Re-run with -Force'
    Reset-Scratch -NoManifest
    Test-Case '2. no -Force, the folder has no package.json' -ExitCode 1 -Changed $false -Marker $true -Manifest $false -OutputContains 'has no package.json'
    Reset-Scratch
    Test-Case '3. -Force, a staged file locked (the new package cannot be renamed in)' -Force -LockStaged -ExitCode 1 -Changed $false -Marker $true -Manifest $true -Staging 'run' -OutputContains 'the previous one is back'
    Reset-Scratch
    Test-Case '4. -Force, a file in the old package locked (it cannot be renamed aside)' -Force -LockOld -ExitCode 1 -Changed $false -Marker $true -Manifest $true
    Reset-Scratch
    Test-Case '5. -Force, both locked' -Force -LockStaged -LockOld -ExitCode 1 -Changed $false -Marker $true -Manifest $true -Staging 'run'
    Reset-Scratch
    Test-Case '6. -Force, nothing locked' -Force -ExitCode 0 -Changed $true -Marker $false -Manifest $true
    Test-Case '7. no -Force, the package is already there' -ExitCode 0 -Changed $false -Marker $false -Manifest $true -OutputContains 'already at'
    New-Item -ItemType Directory -Path (Join-Path $stagingRoot 'left-by-another-run') | Out-Null
    Test-Case '8. an earlier run''s staging entry is named and left alone' -ExitCode 0 -Changed $false -Marker $false -Manifest $true -Staging @('left-by-another-run') -OutputContains 'left-by-another-run'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
}

Write-Host ''
$results | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
$failed = @($results | Where-Object { -not $_.Passed }).Count
if ($failed -gt 0) {
    Write-Host "$failed of $($results.Count) cases failed."
    exit 1
}
Write-Host "All $($results.Count) cases passed."
exit 0
