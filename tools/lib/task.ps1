# The bridge's scheduled task and quit event (SPEC/02 sections 11.1, 11.3, 15), dot-sourced by
# tools/dev-install.ps1 (tools/test-dev-install.ps1 checks them). Task Scheduler is used as the user, with no
# elevation: a task at the root folder that runs as the user with an interactive token.

# SwAgent-Bridge-<SID>[-<instance>] (SwAgent.Core's Endpoints.BridgeTaskName).
function Get-BridgeTaskName([string] $Sid, [string] $Instance) {
    $name = "SwAgent-Bridge-$Sid"
    if ($Instance) { $name += "-$Instance" }
    $name
}

# Local\SwAgent.Bridge.Quit.<SID>[-<instance>] (Endpoints.BridgeQuitEventName).
function Get-BridgeQuitEventName([string] $Sid, [string] $Instance) {
    $name = "Local\SwAgent.Bridge.Quit.$Sid"
    if ($Instance) { $name += "-$Instance" }
    $name
}

# Local\SwAgent.Bridge.<SID>[-<instance>] (Endpoints.BridgeMutexName).
function Get-BridgeMutexName([string] $Sid, [string] $Instance) {
    $name = "Local\SwAgent.Bridge.$Sid"
    if ($Instance) { $name += "-$Instance" }
    $name
}

# The task action's arguments: the product's is --started-by-task; a test instance's are --instance <name>
# --test-headless and the test's own, which must name --sw-pid, --test-allow or --test-allow-none, so a test
# task can never attach to any SolidWorks (SPEC/02 section 2).
function Get-BridgeTaskArguments([string] $Instance, [string[]] $TaskArguments) {
    $given = @($TaskArguments | Where-Object { $null -ne $_ })
    if (-not $Instance) {
        if ($given.Count -gt 0) { throw '-TaskArguments is for a test instance; the product task always runs the bridge with --started-by-task.' }
        return , @('--started-by-task')
    }
    $guarded = @($given | Where-Object { $_ -in @('--sw-pid', '--test-allow', '--test-allow-none') })
    if ($guarded.Count -eq 0) {
        throw "A test instance's task must limit its worker to SolidWorks the test owns: -TaskArguments must contain --sw-pid, --test-allow or --test-allow-none (SPEC/02 section 2). Got: '$($given -join ' ')'."
    }
    , (@('--instance', $Instance, '--test-headless') + $given)
}

# The task XML from tools/lib/bridge-task.xml, every placeholder filled in, XML-escaped.
function New-BridgeTaskXml {
    param(
        [Parameter(Mandatory = $true)] [string] $TaskName,
        [Parameter(Mandatory = $true)] [string] $Sid,
        [Parameter(Mandatory = $true)] [string] $BridgeExe,
        [Parameter(Mandatory = $true)] [AllowEmptyCollection()] [string[]] $Arguments,
        [Parameter(Mandatory = $true)] [string] $Description,
        [string] $TemplatePath = (Join-Path $PSScriptRoot 'bridge-task.xml')
    )
    $values = [ordered]@{
        TASK_NAME        = $TaskName
        DESCRIPTION      = $Description
        DATE             = [DateTime]::Now.ToString('s', [System.Globalization.CultureInfo]::InvariantCulture)
        USER_SID         = $Sid
        BRIDGE_EXE       = $BridgeExe
        BRIDGE_ARGUMENTS = (@($Arguments | ForEach-Object { ConvertTo-CommandLineArgument $_ }) -join ' ')
        BRIDGE_DIR       = (Split-Path -Parent $BridgeExe)
    }
    $xml = [System.IO.File]::ReadAllText($TemplatePath)
    foreach ($name in $values.Keys) {
        $xml = $xml.Replace("{{$name}}", [System.Security.SecurityElement]::Escape([string] $values[$name]))
    }
    $left = @([regex]::Matches($xml, '\{\{[A-Z_]+\}\}') | ForEach-Object { $_.Value } | Select-Object -Unique)
    if ($left.Count -gt 0) { throw "$TemplatePath has placeholders this script does not fill in: $($left -join ', ')." }
    $xml
}

function Get-BridgeTask([string] $TaskName) {
    Get-ScheduledTask -TaskPath '\' -TaskName $TaskName -ErrorAction SilentlyContinue
}

# Registers (or replaces) the task at the root folder, as the user, enabled.
function Register-BridgeTask([string] $TaskName, [string] $Xml) {
    Register-ScheduledTask -TaskPath '\' -TaskName $TaskName -Xml $Xml -Force | Out-Null
}

# Removes the task; $false when there was none.
function Unregister-BridgeTask([string] $TaskName) {
    if (-not (Get-BridgeTask $TaskName)) { return $false }
    Unregister-ScheduledTask -TaskPath '\' -TaskName $TaskName -Confirm:$false
    $true
}

# Disables the task so no shim starts the old bridge during a swap (its shims say "being updated"). Returns
# whether it was enabled before (and so must be enabled again).
function Disable-BridgeTask([string] $TaskName) {
    $task = Get-BridgeTask $TaskName
    if (-not $task -or $task.State -eq 'Disabled') { return $false }
    Disable-ScheduledTask -TaskPath '\' -TaskName $TaskName | Out-Null
    $true
}

# Enables the task when it exists and is disabled (whoever disabled it: this run, or an earlier one that was
# killed before it could enable it again). Returns whether it did.
function Enable-BridgeTask([string] $TaskName) {
    $task = Get-BridgeTask $TaskName
    if (-not $task -or $task.State -ne 'Disabled') { return $false }
    Enable-ScheduledTask -TaskPath '\' -TaskName $TaskName | Out-Null
    $true
}

function Test-NamedMutex([string] $Name) {
    $mutex = $null
    try {
        if ([System.Threading.Mutex]::TryOpenExisting($Name, [ref] $mutex)) {
            $mutex.Dispose()
            return $true
        }
    }
    catch [System.UnauthorizedAccessException] {
        return $true  # it exists
    }
    $false
}

# Quits a running bridge through its quit event and waits for its mutex to go (SPEC/02 section 11.3).
# Returns 'not-running', 'stopped', or 'no-event' (a bridge that does not listen: a Phase A one); throws when
# it has not quit within the timeout. A bridge creates its event right after its mutex, so one that is just
# starting has the mutex a moment before the event: the event is looked for during -EventWaitSeconds before
# the bridge counts as one without it.
function Stop-BridgeByEvent {
    param(
        [Parameter(Mandatory = $true)] [string] $EventName,
        [Parameter(Mandatory = $true)] [string] $MutexName,
        [int] $TimeoutSeconds = 60,
        [double] $EventWaitSeconds = 5
    )
    if (-not (Test-NamedMutex $MutexName)) { return 'not-running' }
    $quit = $null
    $eventDeadline = [DateTime]::UtcNow.AddSeconds($EventWaitSeconds)
    while (-not [System.Threading.EventWaitHandle]::TryOpenExisting($EventName, [ref] $quit)) {
        if (-not (Test-NamedMutex $MutexName)) { return 'not-running' }  # it ended meanwhile
        if ([DateTime]::UtcNow -ge $eventDeadline) { return 'no-event' }
        Start-Sleep -Milliseconds 100
    }
    try { [void] $quit.Set() } finally { $quit.Dispose() }
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    while ((Test-NamedMutex $MutexName) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 200 }
    if (Test-NamedMutex $MutexName) {
        throw "SW-Agent did not quit within $TimeoutSeconds s of its quit event. A SolidWorks dialog may be holding a call it waits for: answer the dialog in SolidWorks, then run the install again."
    }
    'stopped'
}
