<#
.SYNOPSIS
    Exercises build-knowledge-package.ps1's replace and refusal paths in a scratch folder.

.DESCRIPTION
    Runs the build script in a child Windows PowerShell against <ScratchRoot>\skills, seeded with a
    copy of an already built package plus a marker file, and reports for each case whether the
    package folder changed, whether anything was nested or left in staging, and whether a temporary
    folder leaked. The failure cases hold a file open (with no sharing) in the staged new package,
    in the old package, or both, so the directory renames fail. Never point it at a real skills
    folder: it deletes <ScratchRoot> when done.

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
$clone = $Clone
$root = $ScratchRoot
$skills = Join-Path $root 'skills'
$version = Split-Path -Leaf $SourcePackage
$dest = Join-Path $skills $version
$source = $SourcePackage
$stagingRoot = "$skills.staging"

function Fingerprint([string] $dir) {
    if (-not (Test-Path -LiteralPath $dir)) { return '<missing>' }
    (Get-ChildItem -LiteralPath $dir -Recurse -File | Sort-Object FullName | ForEach-Object {
        $_.FullName.Substring($dir.Length) + ' ' + (Get-FileHash -LiteralPath $_.FullName).Hash }) -join "|"
}

function Reset-Old([string] $packageVersion = $version, [switch] $NoManifest) {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    New-Item -ItemType Directory -Path $skills | Out-Null
    Copy-Item -LiteralPath $source -Destination $dest -Recurse
    Set-Content -LiteralPath (Join-Path $dest 'old-marker.txt') -Value 'old package'
    $manifest = Join-Path $dest 'package.json'
    if ($NoManifest) { Remove-Item -LiteralPath $manifest }
    elseif ($packageVersion -ne $version) { (Get-Content -LiteralPath $manifest -Raw) -replace [regex]::Escape($version), $packageVersion | Set-Content -LiteralPath $manifest -NoNewline }
}

function Run([string] $name, [switch] $Force, [switch] $LockStaged, [switch] $LockOld) {
    Write-Host "=== $name"
    $tempBefore = @(Get-ChildItem -LiteralPath $env:TEMP -Filter 'swagent-knowledge-*' -Directory).Count
    $before = Fingerprint $dest
    $oldLock = $null
    if ($LockOld) { $oldLock = [IO.File]::Open((Join-Path $dest 'old-marker.txt'), 'Open', 'Read', 'None'); Write-Host '    (harness) locked old-marker.txt in the old package' }
    $childArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script, '-Clone', $clone, '-SkillsDir', $skills, '-Python', $Python)
    if ($Force) { $childArgs += '-Force' }
    $log = Join-Path $env:TEMP ('harness-' + [guid]::NewGuid().ToString('N'))
    $p = Start-Process powershell.exe -ArgumentList $childArgs -NoNewWindow -PassThru -RedirectStandardOutput "$log.out" -RedirectStandardError "$log.err"
    $null = $p.Handle  # keeps the handle so ExitCode is available after exit
    $stagedLock = $null
    while (-not $p.HasExited) {
        if ($LockStaged -and -not $stagedLock -and (Test-Path -LiteralPath $stagingRoot)) {
            foreach ($candidate in [IO.Directory]::GetFiles($stagingRoot, 'package.json', 'AllDirectories')) {
                if ($candidate -like '*-replaced*') { continue }
                try { $stagedLock = [IO.File]::Open($candidate, 'Open', 'Read', 'None'); Write-Host "    (harness) locked staged $candidate"; break } catch { }
            }
        }
        Start-Sleep -Milliseconds 5
    }
    $p.WaitForExit()
    if ($oldLock) { $oldLock.Dispose() }
    if ($stagedLock) { $stagedLock.Dispose() }
    Get-Content "$log.out", "$log.err" | ForEach-Object { Write-Host "    | $_" }
    Remove-Item "$log.out", "$log.err"
    $after = Fingerprint $dest
    $staged = if (Test-Path -LiteralPath $stagingRoot) { (Get-ChildItem -LiteralPath $stagingRoot | ForEach-Object Name) -join ', ' } else { '<no staging folder>' }
    $nested = @(Get-ChildItem -LiteralPath $dest -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '0.0.0+*' }).Count
    $tempAfter = @(Get-ChildItem -LiteralPath $env:TEMP -Filter 'swagent-knowledge-*' -Directory).Count
    Write-Host "    exit code: $($p.ExitCode)"
    Write-Host "    package folder unchanged: $($before -eq $after); old marker: $(Test-Path -LiteralPath (Join-Path $dest 'old-marker.txt')); package.json: $(Test-Path -LiteralPath (Join-Path $dest 'package.json')); nested package folders: $nested"
    Write-Host "    staging after the run: $staged; temp folders leaked: $($tempAfter - $tempBefore)"
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
}

Reset-Old -packageVersion '0.0.0+0000000'
Run '1. no -Force, folder holds another version'
Reset-Old -NoManifest
Run '2. no -Force, folder has no package.json'
Reset-Old
Run '3. -Force, a staged file locked (new package cannot be renamed in)' -Force -LockStaged
Reset-Old
Run '4. -Force, a file in the old package locked (old package cannot be renamed aside)' -Force -LockOld
Reset-Old
Run '5. -Force, both locked' -Force -LockStaged -LockOld
Reset-Old
Run '6. -Force, nothing locked' -Force
Run '7. no -Force, package already there'
Remove-Item -LiteralPath $root -Recurse -Force
