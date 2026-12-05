# Offline regression against an archived schema 1 marker and the independent launcher proof.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AttachedStatus,
    [Parameter(Mandatory)][string]$LauncherProof
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\saved-pair-readiness.ps1"

function ExpectRefusal([scriptblock]$Read, [string]$Reason) {
    try { & $Read | Out-Null } catch {
        if ($_.Exception.Message -like "*$Reason*") { return }
        throw
    }
    throw "The readiness check did not reject $Reason"
}
function ExpectWaiting([string]$Reason) {
    if (Test-SavedPairPublishedReady $attached $bridge $cad $revision) {
        throw "The readiness check accepted $Reason"
    }
}

$proof = Get-Content -LiteralPath $LauncherProof -Raw | ConvertFrom-Json -AsHashtable
$revision = $proof['revision']
$cad = $proof['cad']
$bridge = $proof['bridge']
$attached = Read-SavedPairPublishedStatus $AttachedStatus
if (!(Test-SavedPairPublishedReady $attached $bridge $cad $revision)) {
    throw 'The archived empty idle attachment was rejected.'
}
ExpectRefusal { Test-SavedPairPublishedReady $attached @{pid=($bridge.pid + 1); ticks=$bridge.ticks} $cad $revision } 'exact private bridge'
ExpectRefusal { Test-SavedPairPublishedReady $attached @{pid=$bridge.pid; ticks=[string]([long]$bridge.ticks + 1)} $cad $revision } 'exact private bridge'
$originalStart = $attached['bridge']['start']
$utcStart = [datetime]::new([long]$bridge.ticks, [DateTimeKind]::Utc)
$offsetStart = ([DateTimeOffset]$utcStart).ToOffset([TimeSpan]::FromHours(-5))
foreach ($start in $utcStart, $utcStart.ToLocalTime(), $offsetStart.ToString('O', [Globalization.CultureInfo]::InvariantCulture)) {
    $attached['bridge']['start'] = $start
    if (!(Test-SavedPairPublishedReady $attached $bridge $cad $revision)) {
        throw 'An equivalent bridge start was rejected.'
    }
    ExpectRefusal { Test-SavedPairPublishedReady $attached @{pid=$bridge.pid; ticks=[string]($utcStart.Ticks + 1)} $cad $revision } 'exact private bridge'
}
$attached['bridge']['start'] = [datetime]::SpecifyKind($utcStart, [DateTimeKind]::Unspecified)
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'exact private bridge'
$attached['bridge']['start'] = $utcStart.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", [Globalization.CultureInfo]::InvariantCulture)
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'exact private bridge'
$attached['bridge']['start'] = $originalStart
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge @{pid=($cad.pid + 1)} $revision } 'wrong SolidWorks'
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad '0.0.0' } 'wrong SolidWorks'
$attached['schema'] = 2
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'exact private bridge'
$attached['schema'] = '1'
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'exact private bridge'
$attached['schema'] = 1
$attached['bridge']['pid'] = [string]$bridge.pid
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'exact private bridge'
$attached['bridge']['pid'] = $bridge.pid
$solidWorks = $attached['solidWorks']
$solidWorks['pid'] = [string]$cad.pid
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'wrong SolidWorks'
$solidWorks['pid'] = $cad.pid
$solidWorks['revision'] = $true
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'wrong SolidWorks'
$solidWorks['revision'] = $revision
foreach ($key in 'state','connection','health') {
    $originalValue = $solidWorks[$key]
    $solidWorks[$key] = $true
    ExpectWaiting "a non-string $key value"
    $solidWorks[$key] = $originalValue
}
$solidWorks['state'] = 'vacant'
ExpectWaiting 'a vacant marker'
$solidWorks['state'] = 'ready'
foreach ($key in 'activeDocument','running','writeChange','pendingConfirmation') {
    $attached.Remove($key)
    ExpectWaiting "a missing $key value"
    $attached[$key] = @{}
    ExpectWaiting "a populated $key value"
    $attached[$key] = $null
}
foreach ($key in 'dialog','userDialog') {
    $solidWorks.Remove($key)
    ExpectWaiting "a missing $key value"
    $solidWorks[$key] = @{}
    ExpectWaiting "a populated $key value"
    $solidWorks[$key] = $null
}
$solidWorks['notResponding'] = $null
ExpectWaiting 'unknown responsiveness'
$solidWorks['notResponding'] = $true
ExpectWaiting 'a nonresponsive application'
$solidWorks['notResponding'] = $false
foreach ($invalidCount in $null, $false, '0', 0.0, @()) {
    $attached['openDocuments'] = $invalidCount
    ExpectWaiting 'unknown or malformed inventory'
}
$attached['openDocuments'] = 1
ExpectRefusal { Test-SavedPairPublishedReady $attached $bridge $cad $revision } 'nonempty'
'Archived readiness schema and generation checks passed.'

# Regression from the verified dirty 34.0.0 public edit disposition.
$retirement = @{
    retireVerifiedScratch=$true; failure=$null; verifiedTurnRetained=$false; verifiedSplineAssemblyEditRetained=$true
    scratchRetirement=@{preflight=$true; cadExited=$true; diskVerified=$true}
    teardownErrors=@(); ownedProcessesGone=$true; cadSlotEmptyAfter=$true; inputBefore='Default'; inputAfter='Default'
    cleanTeardownVerified=$false; emptyFinalInventoryVerified=$false
}
if (!(Test-SavedPairRetirementVerified $retirement)) { throw 'Verified scratch disposal was rejected.' }
foreach ($field in 'retireVerifiedScratch','verifiedSplineAssemblyEditRetained','ownedProcessesGone','cadSlotEmptyAfter') {
    $unverified = $retirement.Clone()
    $unverified[$field] = $false
    if (Test-SavedPairRetirementVerified $unverified) { throw "Scratch disposal accepted absent $field." }
}
foreach ($field in 'preflight','cadExited','diskVerified') {
    $unverified = $retirement.Clone()
    $unverified.scratchRetirement = $retirement.scratchRetirement.Clone()
    $unverified.scratchRetirement[$field] = $false
    if (Test-SavedPairRetirementVerified $unverified) { throw "Scratch disposal accepted absent $field." }
}
foreach ($field in 'failure','teardownErrors','inputAfter') {
    $unverified = $retirement.Clone()
    $unverified[$field] = 'unexpected'
    if (Test-SavedPairRetirementVerified $unverified) { throw "Scratch disposal accepted unexpected $field." }
}
'Archived retirement disposition checks passed.'
