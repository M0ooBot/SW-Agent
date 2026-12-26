<#
.SYNOPSIS
  When does SolidWorks write "Input dimension value" to the registry? A probe on a disposable SolidWorks.

.DESCRIPTION
  Starts a SolidWorks of the given year (refusing while any SolidWorks runs), sets the option to the opposite of what it was
  (so "off" where it was on), reads the registry, kills that SolidWorks and reads again; then does the same with a normal
  close. The value before the first
  change is saved to a file, which the next run takes first and which goes only after a verified restore. On every exit it
  puts the value back through SolidWorks, closes normally, and checks the registry against what it
  read before starting. It writes the option only through SolidWorks; the registry is only read. A script killed outright
  runs no cleanup: run it again (it restores from the saved file), or set the option under Tools > Options > System Options > General.

  Holds the measuring lock. Evidence: C:\SwAgentSpikes\refusals\option-<time>-<year>.jsonl

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\option-persistence.ps1 -Year 2026
#>
param([Parameter(Mandatory)][ValidateSet('2026', '2024')][string] $Year)

$ErrorActionPreference = 'Stop'
$progId = @{ '2026' = 'SldWorks.Application.34'; '2024' = 'SldWorks.Application.32' }[$Year]
$toggle = 10  # swUserPreferenceToggle_e.swInputDimValOnCreate
$key = "HKCU:\Software\SolidWorks\SOLIDWORKS $Year\General"
$name = 'Input Value On Dimension Creation'
$menu = "SOLIDWORKS $Year, Tools > Options > System Options > General > Input dimension value"
$lock = 'C:\SwAgentBuild\write-speed-measuring.lock'
$folder = 'C:\SwAgentSpikes\refusals'
$saved = "$folder\option-original-$Year.json"
$evidence = "$folder\option-{0:yyyyMMdd-HHmmss}-{1}.jsonl" -f (Get-Date), $Year
$script:sw = $null
$script:process = $null

function Read-Registry { (Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).$name }

function Note([string] $step, $session) {
    $row = @{ step = $step; registry = (Read-Registry); solidWorks = $session; at = (Get-Date -Format o) } | ConvertTo-Json -Compress
    Write-Host $row
    Add-Content -LiteralPath $evidence -Value $row
}

# Only a SolidWorks this call provably started is ever touched: none ran before, exactly one runs after, it is the one the
# automation object names, and it began after the launch.
function Start-SolidWorks {
    if (Get-Process SLDWORKS -ErrorAction SilentlyContinue) { throw 'A SolidWorks is already running; nothing was started.' }
    $launched = Get-Date
    $application = New-Object -ComObject $progId
    $own = $application.GetProcessID()
    $running = @(Get-Process SLDWORKS -ErrorAction SilentlyContinue)
    if ($running.Count -ne 1 -or $running[0].Id -ne $own -or $running[0].StartTime -lt $launched) {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($application)
        throw "SolidWorks PID $own cannot be shown to be this script's own; it was not touched."
    }
    $script:sw = $application
    $script:process = $running[0]
    $deadline = $launched.AddMinutes(5)
    while (-not $script:sw.StartupProcessCompleted) {
        if ((Get-Date) -gt $deadline) { throw "SolidWorks PID $own did not finish starting; look for a dialog in it, then close it." }
        Start-Sleep -Seconds 2
    }
    $script:sw.Visible = $true
}

# Waits for the process this script started to end; a close that hangs is reported, not forced.
function Close-Normally {
    $script:sw.ExitApp()
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($script:sw)
    $script:sw = $null
    [GC]::Collect(); [GC]::WaitForPendingFinalizers()
    if (-not $script:process.WaitForExit(180000)) { throw "SolidWorks PID $($script:process.Id) did not exit; close it by hand." }
}

# Only the process this script started: its handle, not a process id that could have been reused.
function Stop-Outright {
    $script:process.Kill()
    $script:process.WaitForExit()
    $script:sw = $null
}

New-Item -ItemType Directory -Force $folder | Out-Null

# A lock of an earlier run of this script whose process is gone is taken over, so that running again always works.
if (Test-Path -LiteralPath $lock) {
    $holder = Get-Content -LiteralPath $lock -Raw
    if ($holder -notmatch '^option-persistence pid (\d+) ' -or (Get-Process -Id $Matches[1] -ErrorAction SilentlyContinue)) {
        throw "The measuring lock is held: $holder"
    }
    Remove-Item -LiteralPath $lock -Force
}
New-Item -ItemType File -Path $lock -Value "option-persistence pid $PID since $(Get-Date -Format o)" | Out-Null

$original = $null
$registryBefore = Read-Registry
try {
    # What an earlier run saved and never verified as restored is the owner's value, not what reads now.
    if (Test-Path -LiteralPath $saved) {
        $kept = Get-Content -LiteralPath $saved -Raw | ConvertFrom-Json
        # An empty or damaged file must not read as OFF.
        if ($kept.value -isnot [bool]) {
            throw "$saved does not say whether the option was on or off. Check it in $menu, then delete the file."
        }
        $original = $kept.value
        $registryBefore = $kept.registry
        Write-Host "An earlier run did not verify its restore: the value to put back is '$original' from $saved."
    }
    Note 'before' $null
    Start-SolidWorks
    if ($null -eq $original) {
        $original = [bool] $script:sw.GetUserPreferenceToggle($toggle)
        # Written aside and renamed, so that the file is whole or absent.
        @{ value = $original; registry = $registryBefore } | ConvertTo-Json -Compress | Set-Content -LiteralPath "$saved.tmp"
        Move-Item -LiteralPath "$saved.tmp" -Destination $saved -Force
    }
    Note 'kill: started' $script:sw.GetUserPreferenceToggle($toggle)
    $script:sw.SetUserPreferenceToggle($toggle, -not $original)
    Note 'kill: option changed, SolidWorks running' $script:sw.GetUserPreferenceToggle($toggle)
    Stop-Outright
    Start-Sleep -Seconds 5
    Note 'kill: after the kill' $null

    Start-SolidWorks
    Note 'close: started' $script:sw.GetUserPreferenceToggle($toggle)
    $script:sw.SetUserPreferenceToggle($toggle, -not $original)
    Note 'close: option changed, SolidWorks running' $script:sw.GetUserPreferenceToggle($toggle)
    Close-Normally
    Note 'close: after a normal close' $null
}
finally {
    try {
        if ($null -ne $original) {
            try {
                if ($null -eq $script:sw -or $script:process.HasExited) { $script:sw = $null; Start-SolidWorks }
                $script:sw.SetUserPreferenceToggle($toggle, $original)
                $held = [bool] $script:sw.GetUserPreferenceToggle($toggle)
                Close-Normally
                Note 'restored' $held
                if ($held -ne $original -or "$(Read-Registry)" -ne "$registryBefore") {
                    throw "the registry reads '$(Read-Registry)', was '$registryBefore'"
                }
                # One opened meanwhile read the flipped value and may write it back when it closes.
                if (Get-Process SLDWORKS -ErrorAction SilentlyContinue) {
                    throw "another SolidWorks is running and may write the other value when it closes; close it and run this again"
                }
                Remove-Item -LiteralPath $saved -Force
                Write-Host "Restored and verified: registry '$(Read-Registry)'. Evidence: $evidence"
            }
            catch {
                $value = if ($original) { 'ON' } else { 'OFF' }
                Write-Host "NOT RESTORED: 'Input dimension value' must be $value. Set it in $menu, or run this script again ($saved keeps the value). Reason: $_"
                throw
            }
        }
    }
    finally {
        Remove-Item -LiteralPath $lock -Force
    }
}
