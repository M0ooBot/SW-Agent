<#
.SYNOPSIS
  Copies spikes/ to C:\SwAgentSpikes\src, builds it there, and runs one spike program.

.DESCRIPTION
  The spikes are edited from WSL and built and run on Windows. dotnet and SolidWorks both prefer a local
  drive to \\wsl.localhost\..., so this script mirrors the folder it lives in to C:\SwAgentSpikes\src (bin and
  obj excluded), builds the solution there, and runs the program. C:\SwAgentSpikes\src is a copy: never edit it.

  Every run that starts SolidWorks must be announced to the user first (spikes/README.md says what appears
  on screen and for how long). -BuildOnly starts nothing.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\run.ps1 -BuildOnly
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\run.ps1 -Spike spike01
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\run.ps1 -Spike spike01 -SpikeArgs "--steps 4,5 --dialog-seconds 30"
#>
[CmdletBinding()]
param(
    # Which program to run: spike01 (spike 1, kill mid-call), fixtures (FixtureTool create), fixtures-2024
    # (FixtureTool older-part: starts SolidWorks 2024).
    [ValidateSet('spike01', 'fixtures', 'fixtures-2024')]
    [string] $Spike = 'spike01',

    # Arguments for the program, as one string, e.g. "--steps 1,2 --run-beside-existing-solidworks".
    [string] $SpikeArgs = '',

    # Copy and build only; start nothing.
    [switch] $BuildOnly,

    # Where the copy is built.
    [string] $Destination = 'C:\SwAgentSpikes\src'
)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSCommandPath

Write-Host "Copying $source -> $Destination"
# /MIR mirrors the tree; /XD keeps bin and obj out of the copy and out of the purge.
robocopy $source $Destination /MIR /XD bin obj .vs /NFL /NDL /NJH /NJS /NP | Out-Host
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

Write-Host "Building $Destination\SwAgent.Spikes.slnx (Release)"
dotnet build (Join-Path $Destination 'SwAgent.Spikes.slnx') -c Release -nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

if ($BuildOnly) { Write-Host 'Built; nothing started.'; exit 0 }

$bin = 'bin\Release\net10.0-windows'
switch ($Spike) {
    'spike01'       { $exe = Join-Path $Destination "Spike01.KillMidCall\$bin\Spike01.KillMidCall.exe"; $fixed = @() }
    'fixtures'      { $exe = Join-Path $Destination "FixtureTool\$bin\FixtureTool.exe"; $fixed = @('create') }
    'fixtures-2024' { $exe = Join-Path $Destination "FixtureTool\$bin\FixtureTool.exe"; $fixed = @('older-part') }
}
$extra = @($SpikeArgs -split '\s+' | Where-Object { $_ -ne '' })
$all = @($fixed) + $extra

Write-Host "Running $exe $($all -join ' ')"
& $exe @all
exit $LASTEXITCODE
