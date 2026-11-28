# Invoked by the installed bridge in a hidden Windows PowerShell process.
param(
    [Parameter(Mandatory)] [ValidateSet('Install', 'Uninstall', 'Recover')] [string] $Action,
    [Parameter(Mandatory)] [string] $Bridge,
    [Parameter(Mandatory)] [string] $DataRoot,
    [switch] $MigrateDev,
    [switch] $UpdateTrial,
    [string] $TrialToken
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$local = [Environment]::GetFolderPath('LocalApplicationData')
$dev = Join-Path $local 'SwAgent\app\SwAgent.Bridge.exe'
$taskName = 'SwAgent-Bridge-' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SwAgentRelease'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'SW-Agent.lnk'
$directory = Split-Path -Parent $Bridge
$assets = Join-Path $directory 'release-assets'
$stable = Join-Path $DataRoot 'bin'
$journal = Join-Path $DataRoot 'cache\release-startup.json'
$launcher = Join-Path $stable 'start-release.ps1'
$powershell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
. (Join-Path $directory 'agent-setup\lib\process.ps1')
. (Join-Path $directory 'agent-setup\lib\task.ps1')
$startupArguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $launcher)
$launchArguments = ($startupArguments | ForEach-Object { ConvertTo-CommandLineArgument $_ }) -join ' '
$linkArguments = '-WindowStyle Hidden ' + $launchArguments
$run = '"' + $powershell + '" ' + $linkArguments
$destinations = [ordered]@{
    'SwAgent.Shim.exe' = Join-Path $stable 'SwAgent.Shim.exe'
    'SwAgent.Monitor.exe' = Join-Path $stable 'SwAgent.Monitor.exe'
    'start-release.ps1' = $launcher
    'shortcut' = $shortcut
}
$linkShell = New-Object -ComObject WScript.Shell

function Get-Run {
    if (Test-Path -LiteralPath $runKey) {
        $value = (Get-ItemProperty -LiteralPath $runKey).PSObject.Properties['SwAgent']
        if ($null -ne $value) { $value.Value }
    }
}

function Test-ReleaseTask($Task) {
    if ($null -eq $Task) { return $false }
    $actions = @($Task.Actions)
    $actions.Count -eq 1 -and $actions[0].Execute -ieq $powershell -and $actions[0].Arguments -ieq "$launchArguments -StartedByTask"
}

function Remove-ReleaseTask {
    try { $task = Get-ScheduledTask -TaskPath '\' -TaskName $taskName -ErrorAction Stop }
    catch {
        if ($_.FullyQualifiedErrorId -eq 'CmdletizationQuery_NotFound,Get-ScheduledTask') { return }
        throw
    }
    if (Test-ReleaseTask $task) {
        Unregister-ScheduledTask -TaskPath '\' -TaskName $taskName -Confirm:$false -ErrorAction Stop
    }
}

function Test-ReleaseShortcut {
    if (-not (Test-Path -LiteralPath $shortcut -PathType Leaf)) { return $false }
    $link = $linkShell.CreateShortcut($shortcut)
    $link.TargetPath -ieq $powershell -and $link.Arguments -ieq $linkArguments
}

function Set-Run([string] $Value) {
    if ($Value) {
        if (-not (Test-Path -LiteralPath $runKey)) { New-Item -Path $runKey -Force | Out-Null }
        Set-ItemProperty -LiteralPath $runKey -Name SwAgent -Value $Value
    }
    elseif ($null -ne (Get-Run)) { Remove-ItemProperty -LiteralPath $runKey -Name SwAgent }
}

function Write-Journal($State) {
    $next = "$journal.next"
    $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $State -Depth 5 -Compress))
    $stream = [IO.File]::Open($next, [IO.FileMode]::Create)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) }
    finally { $stream.Dispose() }
    if (Test-Path -LiteralPath $journal) { [IO.File]::Replace($next, $journal, [NullString]::Value) }
    else { [IO.File]::Move($next, $journal) }
}

function Get-Change([string] $Name, [string] $Token) {
    if (-not $destinations.Contains($Name) -or $Token -cnotmatch '^[0-9a-f]{32}$') {
        throw 'Invalid release startup transaction.'
    }
    $target = $destinations[$Name]
    $incoming = "$target.swagent-new-$Token"
    if ($Name -eq 'shortcut') { $incoming += '.lnk' }
    @{ Target = $target; Incoming = $incoming; Backup = "$target.swagent-old-$Token" }
}

# The journal is written before touching active paths. The presence of a backup or incoming file
# identifies which atomic replacement ran, even if the process vanished between operations.
function Recover-Startup {
    if (-not (Test-Path -LiteralPath $journal)) { return }
    $state = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
    if (-not $state.Committed) {
        $currentTask = Get-BridgeTask $taskName
        if ($state.ChangeTask -and ((Test-ReleaseTask $currentTask) -or -not $currentTask)) {
            if ($state.OldTaskXml) { Register-BridgeTask $taskName $state.OldTaskXml }
            elseif ($currentTask) { [void](Unregister-BridgeTask $taskName) }
        }
        if ($state.ChangeRun -and (Get-Run) -ieq $run) { Set-Run $state.OldRun }
    }
    foreach ($entry in $state.Files) {
        $change = Get-Change $entry.Name $state.Token
        if (-not $state.Committed) {
            if (Test-Path -LiteralPath $change.Backup) {
                if (Test-Path -LiteralPath $change.Target) { [IO.File]::Replace($change.Backup, $change.Target, [NullString]::Value) }
                else { [IO.File]::Move($change.Backup, $change.Target) }
            }
            elseif (-not $entry.HadOriginal -and -not (Test-Path -LiteralPath $change.Incoming) -and
                    (Test-Path -LiteralPath $change.Target) -and
                    (Get-FileHash -LiteralPath $change.Target).Hash -ceq $entry.NewHash) {
                Remove-Item -LiteralPath $change.Target -Force
            }
        }
        if (Test-Path -LiteralPath $change.Incoming) { Remove-Item -LiteralPath $change.Incoming -Force }
    }
    Remove-Item -LiteralPath $journal -Force
}

function Clear-StartupCopies {
    # Only this installer's precisely named transaction siblings are disposable. A busy old shim
    # may keep a backup open until its client session ends. Try again at the next start/repair.
    foreach ($target in $destinations.Values) {
        $parent = Split-Path -Parent $target
        $name = [regex]::Escape((Split-Path -Leaf $target))
        foreach ($item in @(Get-ChildItem -LiteralPath $parent -File -ErrorAction SilentlyContinue)) {
            if ($item.Name -cmatch "^$name\.swagent-(old|new)-[0-9a-f]{32}(\.lnk)?$") {
                Remove-Item -LiteralPath $item.FullName -Force -ErrorAction SilentlyContinue
            }
        }
    }
    if (Test-Path -LiteralPath "$journal.next") { Remove-Item -LiteralPath "$journal.next" -Force }
}


function Remove-ReleaseStartup {
    $steps = [ordered]@{
        'startup recovery' = { Recover-Startup; Clear-StartupCopies }
        'logon entry' = { if ((Get-Run) -ieq $run) { Set-Run '' } }
        'scheduled task' = { Remove-ReleaseTask }
        'Start menu shortcut' = { if (Test-ReleaseShortcut) { Remove-Item -LiteralPath $shortcut -Force } }
        'provisioning marker' = {
            $marker = Join-Path $DataRoot 'cache\release-provisioned'
            if (Test-Path -LiteralPath $marker -PathType Leaf) { Remove-Item -LiteralPath $marker -Force }
        }
    }
    $errors = @{}
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    # Give every step one attempt before retrying. Recheck ownership on each attempt.
    do {
        $errors.Clear()
        foreach ($name in $steps.Keys) {
            try { & $steps[$name] }
            catch { $errors[$name] = $_.Exception.Message }
        }
        if (-not $errors.Count) { return }
        if ($elapsed.ElapsedMilliseconds -lt 7000) { Start-Sleep -Milliseconds 350 }
    } while ($elapsed.ElapsedMilliseconds -lt 7000)
    $failures = foreach ($name in $errors.Keys) { "$($name): $($errors[$name])" }
    throw "Could not remove all SW-Agent startup resources: $($failures -join ', ')"
}

function Invoke-Lifecycle {
    if ($Action -eq 'Uninstall') {
        Remove-ReleaseStartup
        return
    }
    Recover-Startup
    Clear-StartupCopies
    if ($Action -eq 'Recover') { return }
    $oldRun = Get-Run
    $oldTask = Get-BridgeTask $taskName

    $knownTask = Test-ReleaseTask $oldTask
    $knownLink = Test-ReleaseShortcut
    if ($UpdateTrial -and ($oldRun -ine $run -or -not $knownTask -or $oldTask.State -eq 'Disabled' -or
            -not $knownLink -or -not (Test-Path -LiteralPath $launcher -PathType Leaf))) {
        throw 'The release startup registrations need repair before an update can activate.'
    }
    $devRun = '"' + $dev + '"'
    if ($oldRun -and $oldRun -ine $run -and (-not $MigrateDev -or $oldRun -ine $devRun)) {
        throw 'Another installation owns the SW-Agent logon entry.'
    }
    if ($oldTask -and -not $knownTask) {
        $oldActions = @($oldTask.Actions)
        if (-not $MigrateDev -or $oldActions.Count -ne 1 -or $oldActions[0].Execute -ine $dev -or
            $oldActions[0].Arguments -ine '--started-by-task') {
            throw 'Another installation owns the SW-Agent scheduled task.'
        }
    }
    if ((Test-Path -LiteralPath $shortcut) -and -not $knownLink) { throw 'Another application owns the SW-Agent Start menu shortcut.' }

    New-Item -ItemType Directory -Path $stable, (Split-Path -Parent $journal) -Force | Out-Null
    $changeTask = -not $UpdateTrial -and (-not $knownTask -or $oldTask.State -eq 'Disabled')
    $changeRun = -not $UpdateTrial -and $oldRun -ine $run
    $oldTaskXml = if ($changeTask -and $oldTask) { Export-ScheduledTask -TaskPath '\' -TaskName $taskName }
    $state = [ordered]@{
        Token = [guid]::NewGuid().ToString('N')
        Committed = $false
        ChangeTask = $changeTask
        ChangeRun = $changeRun
        OldTaskXml = $oldTaskXml
        OldRun = $oldRun
        Files = @()
    }

    try {
        $files = @('SwAgent.Shim.exe', 'SwAgent.Monitor.exe')
        if (-not $UpdateTrial) { $files += 'start-release.ps1'; if (-not $knownLink) { $files += 'shortcut' } }
        foreach ($name in $files) {
            $change = Get-Change $name $state.Token
            $hadOriginal = Test-Path -LiteralPath $change.Target -PathType Leaf
            if ($name -eq 'shortcut') {
                $link = $linkShell.CreateShortcut($change.Incoming)
                $link.TargetPath = $powershell
                $link.Arguments = $linkArguments
                $link.IconLocation = "$Bridge,0"
                $link.WorkingDirectory = $stable
                $link.Description = 'Start SW-Agent'
                $link.Save()
            }
            else {
                $source = Join-Path $assets $name
                if ($hadOriginal -and (Get-FileHash -LiteralPath $change.Target).Hash -ceq (Get-FileHash -LiteralPath $source).Hash) { continue }
                Copy-Item -LiteralPath $source -Destination $change.Incoming
            }
            $state.Files += @{ Name = $name; HadOriginal = $hadOriginal; NewHash = (Get-FileHash -LiteralPath $change.Incoming).Hash }
        }
        Write-Journal $state
        foreach ($entry in $state.Files) {
            $change = Get-Change $entry.Name $state.Token
            if ($entry.HadOriginal) { [IO.File]::Replace($change.Incoming, $change.Target, $change.Backup) }
            else { [IO.File]::Move($change.Incoming, $change.Target) }
        }
        if ($changeTask) {
            $xml = New-BridgeTaskXml -TaskName $taskName -Sid ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) `
                -BridgeExe $powershell -Arguments ($startupArguments + '-StartedByTask') `
                -Description 'Starts the installed SW-Agent on demand.'
            Register-BridgeTask $taskName $xml
        }
        if ($changeRun) { Set-Run $run }
        if (-not (Test-ReleaseTask (Get-BridgeTask $taskName)) -or (Get-Run) -ine $run -or -not (Test-ReleaseShortcut)) {
            throw 'Windows did not retain the new startup registrations.'
        }
        $state.Committed = $true
        Write-Journal $state
    }
    catch {
        $failure = $_
        try { Recover-Startup; Clear-StartupCopies }
        catch { throw "Startup configuration failed: $failure. Retry to recover startup: $_" }
        throw $failure
    }
    Recover-Startup
    Clear-StartupCopies

    # Surface the tray cleanup action in Add/Remove Programs.
    if (-not $UpdateTrial -and (Test-Path -LiteralPath $uninstallKey)) {
        Set-ItemProperty -LiteralPath $uninstallKey -Name Comments `
            -Value 'Before uninstalling, open the SW-Agent tray and choose Remove agent setup to unregister your agent clients.' `
            -ErrorAction SilentlyContinue
    }
}

$mutex = [Threading.Mutex]::new($false, "Local\SwAgent.ReleaseStartup.$taskName")
$held = $false
try {
    try { $held = $mutex.WaitOne(5000) }
    catch [Threading.AbandonedMutexException] { $held = $true }
    if (-not $held) { throw 'Another SW-Agent process is configuring startup.' }
    if ($UpdateTrial -and $TrialToken) {
        $trialState = Join-Path (Split-Path -Parent $directory) '.sw-agent-update'
        $request = Join-Path $trialState 'request.json'
        if ($TrialToken -cnotmatch '^[0-9a-f]{32}$' -or [IO.File]::Exists((Join-Path $trialState 'aborting')) -or
            -not [IO.File]::Exists($request) -or ([IO.File]::ReadAllText($request) | ConvertFrom-Json).Token -cne $TrialToken) {
            throw 'The application update trial was interrupted.'
        }
    }
    Invoke-Lifecycle
}
finally {
    if ($held) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
