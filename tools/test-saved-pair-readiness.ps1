# Offline regression against recorded on-disk bridge status files (schema 1).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VacantStatus,
    [Parameter(Mandatory)][string]$AttachedStatus
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\saved-pair-readiness.ps1"
function Read-Status([string]$Path) {
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
}
function Read-Bridge($Status) {
    @{pid=$Status['bridge']['pid']; ticks=[string]([DateTimeOffset]::Parse($Status['bridge']['start']).UtcTicks)}
}
function ExpectRefusal([scriptblock]$Read, [string]$Reason) {
    try { & $Read | Out-Null } catch {
        if ($_.Exception.Message -like "*$Reason*") { return }
        throw
    }
    throw "The readiness check did not reject $Reason"
}
$vacant = Read-Status $VacantStatus
$attached = Read-Status $AttachedStatus
$revision = $attached['solidWorks']['revision']
$cad = @{pid=$attached['solidWorks']['pid']}
$bridge = Read-Bridge $attached
if (!$revision -or !$cad.pid -or $attached['openDocuments'] -ne 0 -or
    $null -ne $attached['solidWorks']['started'] -or $null -ne $attached['state']) {
    throw 'Supply an archived empty attached bridge marker, not an MCP status response.'
}
if (Test-SavedPairPublishedReady $vacant (Read-Bridge $vacant) $cad $revision) {
    throw 'A vacant marker was accepted.'
}
if ($attached['running'] -and (Test-SavedPairPublishedReady $attached $bridge $cad $revision)) {
    throw 'A busy attached marker was accepted.'
}
# The archived empty attachment may be busy. Clear only transient activity to exercise readiness.
foreach ($key in 'running','writeChange','pendingConfirmation') { $attached[$key] = $null }
if (!(Test-SavedPairPublishedReady $attached $bridge $cad $revision)) { throw 'The empty idle attachment was rejected.' }
ExpectRefusal { Test-SavedPairPublishedReady $attached @{pid=($bridge.pid + 1); ticks=$bridge.ticks} $cad $revision } 'exact private bridge'
ExpectRefusal { Test-SavedPairPublishedReady $attached @{pid=$bridge.pid; ticks='0'} $cad $revision } 'exact private bridge'
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge @{pid=($cad.pid + 1)} $revision } 'wrong SolidWorks'
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad '0.0.0' } 'wrong SolidWorks'
$attached['openDocuments'] = $null
if (Test-SavedPairPublishedReady $attached $bridge $cad $revision) { throw 'Unknown inventory was accepted.' }
$attached['openDocuments'] = 1
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'nonempty'
'Archived readiness schema checks passed.'
