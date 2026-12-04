# Drives the real WPF notification and confirmation for one pinned acceptance job.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Release','Stop','ForceNotification','ConfirmForce')][string]$Action,
    [Parameter(Mandatory)][ValidatePattern('^e3ownedstop[0-9a-f]{12}$')][string]$Instance,
    [Parameter(Mandatory)][int]$BridgePid,
    [Parameter(Mandatory)][int]$CadPid,
    [Parameter(Mandatory)][long]$CadStartTicks,
    [Parameter(Mandatory)][ValidatePattern('^c_[A-Z0-9]{26}$')][string]$ChangeId,
    [ValidateRange(1,300)][int]$WaitForStageSeconds = 50
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$automation = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]
$title = "SW-Agent ($Instance)"
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$Instance"
$entered = Join-Path $data "owned-stop-acceptance\$ChangeId.entered"
$statusPath = Join-Path $data 'status.json'
$notification = 'actual WPF hold notification'

function Wait-For([scriptblock]$Probe, [string]$Description, [int]$Seconds = 12) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Probe
        if ($null -ne $result) { return $result }
        Start-Sleep -Milliseconds 30
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "Could not observe $Description on the exact disposable bridge."
}

function Read-Job {
    $snapshot = Get-Content -Raw -LiteralPath $statusPath | ConvertFrom-Json
    if ($snapshot.bridge.pid -eq $BridgePid -and $snapshot.solidWorks.pid -eq $CadPid -and
        $snapshot.writeChange.changeId -ceq $ChangeId -and $snapshot.running.id -cmatch '^j_[A-Z0-9]{26}$') {
        return $snapshot.running.id
    }
}

function Find-Named($Parent, $SearchScope, [string]$Name, $ControlType, [bool]$MatchPid) {
    $named = [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $Name)
    $typed = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, $ControlType)
    $condition = [System.Windows.Automation.AndCondition]::new($named, $typed)
    if ($MatchPid) {
        $owned = [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $BridgePid)
        $condition = [System.Windows.Automation.AndCondition]::new($condition, $owned)
    }
    $element = $Parent.FindFirst($SearchScope, $condition)
    if ($null -ne $element -and $element.Current.IsEnabled -and !$element.Current.IsOffscreen) {
        return $element
    }
}

function Find-Window([string]$Name) {
    Find-Named $automation::RootElement $scope::Children $Name ([System.Windows.Automation.ControlType]::Window) $true
}

function Find-Button([string]$WindowName, [string]$Name) {
    $window = Find-Window $WindowName
    if ($null -ne $window) {
        Find-Named $window $scope::Descendants $Name ([System.Windows.Automation.ControlType]::Button) $false
    }
}

$cad = Get-Process -Id $CadPid
if ($cad.ProcessName -ne 'SLDWORKS' -or $cad.StartTime.ToUniversalTime().Ticks -ne $CadStartTicks) {
    throw 'The disposable CAD generation does not match.'
}
[void](Wait-For { if (Test-Path -LiteralPath $entered -PathType Leaf) { $true } } 'the armed stage' )
$job = Wait-For { Read-Job } 'the armed job'
$buttonName = switch ($Action) {
    Release { 'Release input' }
    Stop { 'Stop now' }
    default { 'Force stop' }
}
$windowName = $title
$cost = $null
if ($Action -eq 'ConfirmForce') {
    $notification = 'actual WPF force-stop confirmation'
    $windowName = $title + " $([char]0x2014) Force stop"
    $review = Wait-For { Find-Window $windowName } 'the force-stop confirmation'
    $type = [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::Text)
    $cost = @($review.FindAll($scope::Descendants, $type) | ForEach-Object { $_.Current.Name }) -join ' '
    if ($cost -notmatch 'ends the worker' -or $cost -notmatch 'loses its ownership records' -or
        $cost -notmatch 'check SolidWorks and close any unsaved parts and assemblies') {
        throw "The actual confirmation did not explain the cost: $cost"
    }
    [void](Wait-For { Find-Button $windowName 'Cancel' } 'the confirmation Cancel button')
}
if ($Action -eq 'ForceNotification') {
    [void](Wait-For {
        $window = Find-Window $title
        if ($null -ne $window) {
            Find-Named $window $scope::Descendants ("Stopping" + [char]0x2026) ([System.Windows.Automation.ControlType]::Text) $false
        }
    } 'the Stopping notification')
}
$button = Wait-For { Find-Button $windowName $buttonName } "$windowName / $buttonName"
if ((Read-Job) -cne $job) { throw 'The selected job changed before invocation.' }
$pressed = [DateTimeOffset]::UtcNow
$button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
if ($Action -eq 'Release') {
    [void](Wait-For { if ($null -eq (Find-Window $title)) { $true } } 'the released notification dismissal')
}
@{action=$Action; jobId=$job; changeId=$ChangeId; source=$notification; cost=$cost;
    invokedAt=$pressed.ToString('o')} | ConvertTo-Json -Compress
