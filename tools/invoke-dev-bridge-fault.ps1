<#
.SYNOPSIS
Ends the exact isolated Debug bridge during a guarded two-child restore.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^[a-z0-9][a-z0-9-]{0,31}$' })][string]$Instance,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$BridgePid,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$SolidWorksProcessId,
    [Parameter(Mandatory)][long]$SolidWorksStartTicks,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^j_[A-Z0-9]{26}$' })][string]$JobId,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^c_[A-Z0-9]{26}$' })][string]$ChangeId
)
$ErrorActionPreference = 'Stop'
$local = [Environment]::GetFolderPath('LocalApplicationData')
$data = Join-Path $local "SwAgentData-$Instance"
$target = Join-Path $local "SwAgent-$Instance\app\SwAgent.Bridge.exe"

function Assert-ExactRun {
    $status = Get-Content -Raw -LiteralPath (Join-Path $data 'status.json') | ConvertFrom-Json
    $sw = Get-Process -Id $SolidWorksProcessId
    if ($status.bridge.pid -ne $BridgePid -or $status.solidWorks.pid -ne $SolidWorksProcessId -or
        $sw.ProcessName -ne 'SLDWORKS' -or $sw.StartTime.ToUniversalTime().Ticks -ne $SolidWorksStartTicks -or
        $status.running.id -cne $JobId -or $status.writeChange.changeId -cne $ChangeId -or
        $status.writeChange.stage -cne 'acting') {
        throw 'The exact loaded restore is not at its guarded act boundary.'
    }
    $marker = Join-Path $data "backups\$ChangeId\in-place-intent.json"
    $event = @(
        Get-ChildItem -LiteralPath (Join-Path $data 'logs') -Filter 'worker-*.log' |
            Select-String -SimpleMatch "$ChangeId`: first-replacement"
    )
    if (!(Test-Path -LiteralPath $marker -PathType Leaf) -or $event.Count -ne 1) {
        throw 'The exact durable loaded restore has not recorded one first replacement.'
    }
}

Assert-ExactRun
$bridge = Get-Process -Id $BridgePid
$parent = Get-CimInstance Win32_Process -Filter "ProcessId=$BridgePid"
$children = @(Get-CimInstance Win32_Process -Filter "Name='SwAgent.Host.exe' AND ParentProcessId=$BridgePid")
if ($bridge.Path -ne $target -or $children.Count -ne 1 -or
    $parent.CommandLine -notmatch ('(?:^|\s)--instance\s+' + [regex]::Escape($Instance) + '(?:\s|$)') -or
    $parent.CommandLine -notmatch '(?:^|\s)--test-approve-writes(?:\s|$)') {
    throw 'The stopped executable or native worker is outside the installed disposable Debug scope.'
}
$worker = Get-Process -Id $children[0].ProcessId
if ($worker.Path -ne (Join-Path (Split-Path $target) 'worker\SwAgent.Host.exe')) {
    throw 'The native worker does not belong to the exact isolated bridge.'
}
$bridgeHandle = $bridge.SafeHandle
$workerHandle = $worker.SafeHandle
if ($bridgeHandle.IsInvalid -or $workerHandle.IsInvalid) { throw 'The exact process handles could not be pinned.' }
Assert-ExactRun
$started = [DateTimeOffset]::UtcNow
$bridge.Kill()
if (!$bridge.WaitForExit(5000) -or !$worker.WaitForExit(10000)) {
    throw 'The isolated Bridge death and worker teardown did not both complete.'
}
@{ action = 'bridge-interruption'; bridgePid = $BridgePid; workerPid = $worker.Id; jobId = $JobId;
   changeId = $ChangeId; utc = $started.ToString('O') } | ConvertTo-Json -Compress
