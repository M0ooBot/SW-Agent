[CmdletBinding()]
param([switch] $StartedByTask, [switch] $FirstRunAgentSetup)

$ErrorActionPreference = 'Stop'
$install = Join-Path $env:LOCALAPPDATA 'SwAgentRelease'
if (-not (Test-Path -LiteralPath (Join-Path $install 'Update.exe') -PathType Leaf)) { return }
$transaction = Join-Path $install '.sw-agent-update'
$request = Join-Path $transaction 'request.json'
if (Test-Path -LiteralPath $request) {
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $powershell -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File (Join-Path $transaction 'apply-release.ps1')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
$bridge = Join-Path $install 'current\SwAgent.Bridge.exe'
if (-not (Test-Path -LiteralPath $bridge -PathType Leaf)) { return }
if ($StartedByTask) { Start-Process -FilePath $bridge -ArgumentList '--started-by-task' }
elseif ($FirstRunAgentSetup) { Start-Process -FilePath $bridge -ArgumentList '--first-run-agent-setup' }
else { Start-Process -FilePath $bridge }
