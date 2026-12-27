<#
.SYNOPSIS
  Copies spikes/ to C:\SwAgentSpikes\src, builds it there, and runs one spike program.

.DESCRIPTION
  The spikes are edited from WSL and built and run on Windows. dotnet and SolidWorks both prefer a local
  drive to \\wsl.localhost\..., so this script mirrors the folder it lives in to <spikes root>\src (bin and
  obj excluded), builds the solution there, and runs the program. The spikes root is C:\SwAgentSpikes, or
  the folder in the environment variable SWAGENT_SPIKES_ROOT (the programs use the same one). The copy is
  made with robocopy /MIR, which deletes whatever else is in the destination, so the destination is fixed
  to that one dedicated folder and refused if it holds anything but an earlier copy. Never edit the copy.

  Every argument after the named ones goes to the program unchanged, quoting included:
    run.ps1 -Spike spike01 --steps 4,5 --dialog-seconds 30
    run.ps1 -Spike fixtures --out "C:\some folder"

  Every run that starts SolidWorks must be announced to the user first (spikes/README.md says what appears
  on screen and for how long). -BuildOnly starts nothing.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\run.ps1 -BuildOnly
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\run.ps1 -Spike spike01
#>
# No [CmdletBinding()]: it would add common parameters (-OutVariable, ...) that swallow program options such as --out.
param(
    # Which program to run: spike01 (spike 1, kill mid-call), spike02 (spike 2, undo: needs the user unless
    # --edits api), spike03 (spike 3, SaveAs copy and replace), spike04 (spike 4, user-busy detection: needs the user),
    # spike05 (spike 5, hidden documents and the user: needs the user), spike06 (spike 6, input hold-off: needs the
    # user), spike08 (spike 8, WSL filesystem paths: needs --wsl-root), fixtures (FixtureTool create), fixtures-2024
    # (FixtureTool older-part: starts SolidWorks 2024). Spike 7 has its own script, Spike07\spike07.ps1.
    # spike12 (SPEC/12, change notices against the full read; needs the whole repository).
    [ValidateSet('spike01', 'spike02', 'spike03', 'spike04', 'spike05', 'spike06', 'spike08', 'spike09', 'spike11', 'spike12', 'spike13', 'spike15', 'spike51', 'fixtures', 'fixtures-2024')]
    [string] $Spike = 'spike01',

    # Copy and build only; start nothing.
    [switch] $BuildOnly
)

$ErrorActionPreference = 'Stop'
# Invoked with "& run.ps1 ..." from a PowerShell prompt, "--steps 4,5" arrives as an array (4, 5): join it back
# with commas, as typed. Through -File (from PowerShell, cmd or WSL) it arrives as the string "4,5" already. Everything else is passed as its string, quoting kept.
$programArgs = @(foreach ($a in $args) {
    if ($a -is [System.Array]) { (@($a) | ForEach-Object { "$_" }) -join ',' } else { "$a" }
})
$source = Split-Path -Parent $PSCommandPath

# spike12 compiles against the product worker (..\src), so it is built where it lies, in a whole checkout on a local drive,
# and not from the mirror of spikes\ alone.
if ($Spike -eq 'spike12') {
    if (-not (Test-Path -LiteralPath (Join-Path $source '..\src\SwAgent.Host\SwAgent.Host.csproj') -PathType Leaf)) {
        throw "spike12 needs the whole repository: run the run.ps1 of a full copy of it on a local drive (C:\SwAgentBuild\<branch>\spikes)."
    }
    # Another agent's timing must not share the PC with a build.
    if (Test-Path -LiteralPath 'C:\SwAgentBuild\write-speed-measuring.lock') {
        throw 'C:\SwAgentBuild\write-speed-measuring.lock exists: a measurement is running. Build and run again when it is gone.'
    }
    $project = Join-Path $source 'Spike12.ChangeNotices\Spike12.ChangeNotices.csproj'
    dotnet build $project -c Release -nologo -m:2 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
    if ($BuildOnly) { Write-Host 'Built; nothing started.'; exit 0 }
    & (Join-Path $source 'Spike12.ChangeNotices\bin\Release\net10.0-windows\win-x64\Spike12.ChangeNotices.exe') @programArgs
    exit $LASTEXITCODE
}

$root = if ($env:SWAGENT_SPIKES_ROOT) { $env:SWAGENT_SPIKES_ROOT } else { 'C:\SwAgentSpikes' }
$root = [System.IO.Path]::GetFullPath($root).TrimEnd('\')
if ($root.Length -le 3) { throw "The spikes root '$root' is a drive root; refusing to mirror into it." }
# The same rule the programs apply (SpikePaths): the root must provably be the spikes' own. It carries the marker
# .swagent-spikes-root, written only into a root that is missing, empty, or holds nothing but this script's own
# mirror in src; and it holds nothing but state, runs, fixtures and src.
$marker = Join-Path $root '.swagent-spikes-root'
$entries = @(if (Test-Path -LiteralPath $root -PathType Container) { Get-ChildItem -Force -LiteralPath $root })
if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) {
    $onlyOurMirror = ($entries.Count -eq 1) -and ($entries[0].Name -eq 'src') -and
                     (Test-Path -LiteralPath (Join-Path $root 'src\SwAgent.Spikes.slnx') -PathType Leaf)
    if ($entries.Count -gt 0 -and -not $onlyOurMirror) {
        throw "The spikes root '$root' is not empty and has no .swagent-spikes-root, so it cannot be told apart from a folder of yours (it holds $(($entries | Select-Object -First 5 | ForEach-Object Name) -join ', ')); point SWAGENT_SPIKES_ROOT at a new or empty folder."
    }
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    Set-Content -LiteralPath $marker -Value "SW-Agent spikes root, claimed $((Get-Date).ToUniversalTime().ToString('o')) by run.ps1." -Encoding UTF8
    $entries = @(Get-ChildItem -Force -LiteralPath $root)
}
$others = @($entries | Where-Object { @('state', 'runs', 'fixtures', 'src', '.swagent-spikes-root') -notcontains $_.Name })
if ($others.Count -gt 0) {
    throw "The spikes root '$root' holds $(($others | Select-Object -First 5 | ForEach-Object Name) -join ', '), which the spikes did not make; point SWAGENT_SPIKES_ROOT at a new or empty folder."
}
$destination = Join-Path $root 'src'
if ((Test-Path -LiteralPath $destination) -and
    @(Get-ChildItem -Force -LiteralPath $destination).Count -gt 0 -and
    -not (Test-Path -LiteralPath (Join-Path $destination 'SwAgent.Spikes.slnx') -PathType Leaf)) {
    throw "$destination is not empty and is not an earlier copy of spikes/ (no SwAgent.Spikes.slnx); refusing to mirror over it."
}

Write-Host "Copying $source -> $destination"
# /MIR mirrors the tree; /XD keeps bin and obj out of the copy and out of the purge.
robocopy $source $destination /MIR /XD bin obj .vs /NFL /NDL /NJH /NJS /NP | Out-Host
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

# The product files a spike compiles in unchanged (Spike51.EventSink: the worker's event sink). The mirror holds spikes/ alone, so
# they are copied into its _product folder, which the spike's project prefers when it is there; /MIR above purged the last copy.
$productFiles = @('SwAgent.Host\Interop\SolidWorksEvents.cs')
$productSource = Join-Path (Split-Path -Parent $source) 'src'
foreach ($relative in $productFiles) {
    $from = Join-Path $productSource $relative
    if (-not (Test-Path -LiteralPath $from -PathType Leaf)) { throw "The product file $from that a spike compiles is missing." }
    $to = Join-Path (Join-Path $destination '_product') $relative
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $to) | Out-Null
    Copy-Item -LiteralPath $from -Destination $to -Force
}

Write-Host "Building $destination\SwAgent.Spikes.slnx (Release)"
dotnet build (Join-Path $destination 'SwAgent.Spikes.slnx') -c Release -nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

if ($BuildOnly) { Write-Host 'Built; nothing started.'; exit 0 }

$bin = 'bin\Release\net10.0-windows'
switch ($Spike) {
    'spike01'       { $exe = Join-Path $destination "Spike01.KillMidCall\$bin\Spike01.KillMidCall.exe"; $fixed = @() }
    'spike02'       { $exe = Join-Path $destination "Spike02.Undo\$bin\Spike02.Undo.exe"; $fixed = @() }
    'spike03'       { $exe = Join-Path $destination "Spike03.SaveAsCopy\$bin\Spike03.SaveAsCopy.exe"; $fixed = @() }
    'spike04'       { $exe = Join-Path $destination "Spike04.UserBusy\$bin\Spike04.UserBusy.exe"; $fixed = @() }
    'spike05'       { $exe = Join-Path $destination "Spike05.HiddenDocs\$bin\Spike05.HiddenDocs.exe"; $fixed = @() }
    'spike06'       { $exe = Join-Path $destination "Spike06.HoldOff\$bin\Spike06.HoldOff.exe"; $fixed = @() }
    'spike08'       { $exe = Join-Path $destination "Spike08.WslPaths\$bin\Spike08.WslPaths.exe"; $fixed = @() }
    'spike09'       { $exe = Join-Path $destination "Spike09.Assembly\$bin\Spike09.Assembly.exe"; $fixed = @() }
    'spike11'       { $exe = Join-Path $destination "Spike11.Safety\$bin\Spike11.Safety.exe"; $fixed = @() }
    'spike13'       { $exe = Join-Path $destination "Spike13.Refusals\$bin\Spike13.Refusals.exe"; $fixed = @() }
    'spike15'       { $exe = Join-Path $destination "Spike15.SketchLinks\$bin\Spike15.SketchLinks.exe"; $fixed = @() }
    'spike51'       { $exe = Join-Path $destination "Spike51.EventSink\$bin\Spike51.EventSink.exe"; $fixed = @() }
    'fixtures'      { $exe = Join-Path $destination "FixtureTool\$bin\FixtureTool.exe"; $fixed = @('create') }
    'fixtures-2024' { $exe = Join-Path $destination "FixtureTool\$bin\FixtureTool.exe"; $fixed = @('older-part') }
}
$all = @($fixed) + $programArgs

Write-Host "Running $exe $($all -join ' ')"
& $exe @all
exit $LASTEXITCODE
