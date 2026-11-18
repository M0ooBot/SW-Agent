<#
.SYNOPSIS
  Spike 7 (bridge start and shim life from WSL): builds the stand-ins, and registers, shows or removes the
  on-demand scheduled task \SwAgentSpike07 that starts the stand-in bridge.

.DESCRIPTION
  Nothing here touches SolidWorks. Registering the task is a change on the user's machine, so it is its own explicit
  action, never part of a build, and -Action Unregister undoes it. Everything lives under the spikes root
  (C:\SwAgentSpikes, or SWAGENT_SPIKES_ROOT), inside the folders the harness allows there (SpikePaths.Owned). The task
  starts the bridge with --root <root> (Task Scheduler gives it the user's environment, not this one's), so Build,
  Register and spike07_wsl.py must all run with the same root:

    <root>\src\                      the mirrored, built spikes (run.ps1 -BuildOnly)
    <root>\state\spike07\bridge\     the stand-in bridge the task starts (a copy, so rebuilding never breaks the task)
    <root>\state\spike07\shim-aot\   the Native AOT shim, if it could be published
    <root>\state\spike07\shim-jit\   the same shim as a JIT build (the fallback; it does not answer the AOT question)
    <root>\runs\spike07\             every log (bridge-<pid>.jsonl, shim-<tag>.jsonl, wsl-<time>.jsonl)

  Actions:
    Build       run.ps1 -BuildOnly, copy the bridge and the JIT shim, and try the Native AOT publish of the shim. The
                AOT publish needs the MSVC linker (Visual Studio "Desktop development with C++", or the C++ build
                tools); without it the script says so and goes on with the JIT shim.
    Register    register \SwAgentSpike07 from SwAgentSpike07.xml for the current user (no elevation needed). Refuses if
                a task of that name exists.
    Status      show the task, its last run, and its XML as registered.
    Unregister  delete \SwAgentSpike07 (that task only) first, whatever any bridge does; then ask any running stand-in
                bridge to stop, and only warn if one keeps running (it exits by itself after the task's --minutes).

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File spikes\Spike07\spike07.ps1 -Action Build
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Build', 'Register', 'Status', 'Unregister')]
    [string] $Action,

    # How long a started bridge waits before exiting by itself (it also exits on "Spike07.Shim stop-bridge").
    [ValidateRange(1, 120)]
    [int] $BridgeMinutes = 10
)

$ErrorActionPreference = 'Stop'
$TaskName = 'SwAgentSpike07'
$here = Split-Path -Parent $PSCommandPath
$root = if ($env:SWAGENT_SPIKES_ROOT) { $env:SWAGENT_SPIKES_ROOT } else { 'C:\SwAgentSpikes' }
$root = [System.IO.Path]::GetFullPath($root).TrimEnd('\')
$spike = Join-Path $root 'state\spike07'
$bridgeDir = Join-Path $spike 'bridge'
$bridgeExe = Join-Path $bridgeDir 'Spike07.Bridge.exe'
$bin = 'bin\Release\net10.0-windows'

function Get-SpikeTask { Get-ScheduledTask -TaskPath '\' -TaskName $TaskName -ErrorAction SilentlyContinue }

# The --minutes the registered task starts the bridge with (what a running bridge actually waits), or $null.
function Get-RegisteredBridgeMinutes {
    $task = Get-SpikeTask
    if (-not $task) { return $null }
    foreach ($a in @($task.Actions)) {
        if ("$($a.Arguments)" -match '--minutes\s+(\d+)') { return [int]$Matches[1] }
    }
    return $null
}

# Asks every running stand-in bridge to stop and waits up to 10 s each; throws if one is still running.
function Stop-Bridges([object] $minutes) {
    $running = @(Get-Process -Name 'Spike07.Bridge' -ErrorAction SilentlyContinue)
    if ($running.Count -eq 0) { return }
    $shim = @((Join-Path $spike 'shim-aot\Spike07.Shim.exe'), (Join-Path $spike 'shim-jit\Spike07.Shim.exe')) |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if ($shim) { & $shim stop-bridge --tag 'ps-stop-bridge' 2>$null | Out-Null }
    $running | ForEach-Object { $_.WaitForExit(10000) | Out-Null }
    $left = @(Get-Process -Name 'Spike07.Bridge' -ErrorAction SilentlyContinue)
    if ($left.Count -gt 0) {
        $when = if ($null -ne $minutes) { "within $minutes minutes of its start (the task's --minutes)" } else { "when the --minutes it was started with have passed" }
        throw "A stand-in bridge is still running (PID $($left.Id -join ', ')); it exits by itself $when."
    }
}

function Copy-Folder([string] $from, [string] $to) {
    if (-not (Test-Path -LiteralPath $from)) { throw "$from is missing: did the build succeed?" }
    New-Item -ItemType Directory -Force -Path $to | Out-Null
    robocopy $from $to /MIR /NFL /NDL /NJH /NJS /NP | Out-Host
    if ($LASTEXITCODE -ge 8) { throw "robocopy $from -> $to failed with exit code $LASTEXITCODE" }
}

switch ($Action) {
    'Build' {
        & (Join-Path (Split-Path -Parent $here) 'run.ps1') -BuildOnly
        if ($LASTEXITCODE -ne 0) { throw "run.ps1 -BuildOnly failed with exit code $LASTEXITCODE" }
        $src = Join-Path $root 'src'
        Stop-Bridges (Get-RegisteredBridgeMinutes) # a running bridge locks its exe
        Copy-Folder (Join-Path $src "Spike07.Bridge\$bin") $bridgeDir
        Copy-Folder (Join-Path $src "Spike07.Shim\$bin") (Join-Path $spike 'shim-jit')

        $aot = Join-Path $spike 'shim-aot'
        # A shim left by an earlier publish must not stand in for this build's (spike07_wsl.py prefers shim-aot).
        if (Test-Path -LiteralPath $aot) { Remove-Item -LiteralPath $aot -Recurse -Force }
        Write-Host "Publishing the shim with Native AOT to $aot"
        dotnet publish (Join-Path $src 'Spike07.Shim\Spike07.Shim.csproj') -c Release -r win-x64 -o $aot -nologo | Out-Host
        if ($LASTEXITCODE -eq 0) {
            Write-Host "Native AOT shim: $aot\Spike07.Shim.exe"
        } else {
            Write-Warning ("The Native AOT publish failed (exit $LASTEXITCODE). If the error above is 'Platform linker not found', " +
                "the MSVC linker is missing: install Visual Studio's 'Desktop development with C++' workload (or the C++ " +
                "build tools) and run this again. Until then spike07_wsl.py can run the JIT shim " +
                "($spike\shim-jit\Spike07.Shim.exe), which does not answer the Native AOT question.")
        }
        Write-Host "Bridge for the task: $bridgeExe"
        # The JIT fallback is a successful build: do not pass on the failed publish's exit code.
        exit 0
    }

    'Register' {
        if (Get-SpikeTask) { throw "A task \$TaskName exists already. Run -Action Unregister first (or -Action Status to look at it)." }
        if (-not (Test-Path -LiteralPath $bridgeExe -PathType Leaf)) { throw "$bridgeExe is missing: run -Action Build first." }
        $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $esc = { param($s) [System.Security.SecurityElement]::Escape($s) }
        $xml = Get-Content -Raw -Encoding UTF8 (Join-Path $here 'SwAgentSpike07.xml')
        $xml = $xml.Replace('{{USER_SID}}', (& $esc $sid))
        $xml = $xml.Replace('{{BRIDGE_EXE}}', (& $esc $bridgeExe))
        $xml = $xml.Replace('{{BRIDGE_DIR}}', (& $esc $bridgeDir))
        $xml = $xml.Replace('{{BRIDGE_MINUTES}}', "$BridgeMinutes")
        # The bridge is told the root: Task Scheduler starts it with the user's environment, not this one.
        $xml = $xml.Replace('{{SPIKES_ROOT}}', (& $esc $root))
        # Only real placeholder names count: the file's own comments may mention braces.
        $left = @([regex]::Matches($xml, '\{\{[A-Z_]+\}\}') | ForEach-Object Value | Select-Object -Unique)
        if ($left.Count -gt 0) { throw "SwAgentSpike07.xml has placeholders spike07.ps1 does not fill in: $($left -join ', ')." }
        Register-ScheduledTask -TaskPath '\' -TaskName $TaskName -Xml $xml | Out-Null
        Write-Host "Registered \$TaskName for $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) ($sid): starts $bridgeExe on demand, logging under $root."
        Write-Host "Remove it with: spike07.ps1 -Action Unregister"
    }

    'Status' {
        $task = Get-SpikeTask
        if (-not $task) { Write-Host "No task \$TaskName is registered."; exit 0 }
        $task | Format-List TaskPath, TaskName, State, Description | Out-Host
        Get-ScheduledTaskInfo -TaskPath '\' -TaskName $TaskName | Format-List LastRunTime, LastTaskResult, NumberOfMissedRuns | Out-Host
        Export-ScheduledTask -TaskPath '\' -TaskName $TaskName | Out-Host
        $bridges = @(Get-Process -Name 'Spike07.Bridge' -ErrorAction SilentlyContinue)
        Write-Host "Stand-in bridges running: $(if ($bridges.Count) { $bridges.Id -join ', ' } else { 'none' })"
    }

    'Unregister' {
        # The task goes first, whatever a bridge does: removing it must never depend on stopping one.
        $minutes = Get-RegisteredBridgeMinutes
        if (Get-SpikeTask) {
            Unregister-ScheduledTask -TaskPath '\' -TaskName $TaskName -Confirm:$false
            Write-Host "Removed \$TaskName."
        } else {
            Write-Host "No task \$TaskName is registered; nothing to remove."
        }
        try { Stop-Bridges $minutes }
        catch { Write-Warning "$_" }
    }
}
