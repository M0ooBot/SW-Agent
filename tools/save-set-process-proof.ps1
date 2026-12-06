# Observes the exact worker replacement for one disposable save-set acceptance run.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^e3saveset[0-9a-f]{14}$' })][string]$Instance,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$BridgePid,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$OriginalWorkerPid,
    [Parameter(Mandatory)][ValidateRange(1, [long]::MaxValue)][long]$OriginalWorkerStartTicks
)
$ErrorActionPreference = 'Stop'
$bin = Join-Path (Join-Path 'C:\SwAgentSpikes' $Instance) 'bin'
$bridge = Get-Process -Id $BridgePid
if ($bridge.Path -cne (Join-Path $bin 'SwAgent.Bridge.exe')) {
    throw 'The bridge is outside the exact disposable executable folder.'
}

function Read-ProcessIdentity([Diagnostics.Process]$Process) {
    @{ pid = $Process.Id; startTicks = [string]$Process.StartTime.ToUniversalTime().Ticks; image = $Process.Path }
}

$old = Get-Process -Id $OriginalWorkerPid -ErrorAction SilentlyContinue
if ($old -and $old.StartTime.ToUniversalTime().Ticks -eq $OriginalWorkerStartTicks -and !$old.HasExited) {
    throw 'The exact original worker has not exited.'
}

$children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$BridgePid AND Name='SwAgent.Host.exe'")
if ($children.Count -ne 1) { throw 'Expected exactly one replacement worker under the pinned bridge.' }
$replacement = Read-ProcessIdentity (Get-Process -Id $children[0].ProcessId)
if ($replacement.image -cne (Join-Path $bin 'worker\SwAgent.Host.exe') -or
    [long]$replacement.startTicks -le $OriginalWorkerStartTicks) {
    throw 'The exact replacement worker did not come from this disposable bridge generation.'
}
@{
    bridge = Read-ProcessIdentity $bridge
    originalExited = $true
    original = @{ pid = $OriginalWorkerPid; startTicks = [string]$OriginalWorkerStartTicks }
    replacement = $replacement
} | ConvertTo-Json -Compress -Depth 3
