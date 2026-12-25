<#
.SYNOPSIS
  When does SolidWorks write "Input dimension value" to the registry? A probe on a disposable SolidWorks.

.DESCRIPTION
  Starts a SolidWorks of the given year (refusing while any SolidWorks runs), sets the option to the opposite of what it was
  (so "off" where it was on), reads the registry, kills that SolidWorks and reads again; then does the same with a normal
  close. On every exit it puts the value back through SolidWorks, closes normally, and checks the registry against what it
  read before starting. It writes the option only through SolidWorks; the registry is only read. A script killed outright
  runs no cleanup: run it again, or set the option under Tools > Options > System Options > General.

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
$lock = 'C:\SwAgentBuild\write-speed-measuring.lock'
$evidence = "C:\SwAgentSpikes\refusals\option-{0:yyyyMMdd-HHmmss}-{1}.jsonl" -f (Get-Date), $Year
$script:sw = $null
$script:process = $null

function Read-Registry { (Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).$name }

function Note([string] $step, $session) {
    $row = @{ step = $step; registry = (Read-Registry); solidWorks = $session; at = (Get-Date -Format o) } | ConvertTo-Json -Compress
    Write-Host $row
    Add-Content -LiteralPath $evidence -Value $row
}

function Start-SolidWorks {
    if (Get-Process SLDWORKS -ErrorAction SilentlyContinue) { throw 'A SolidWorks is already running; nothing was started.' }
    $script:sw = New-Object -ComObject $progId
    $script:process = Get-Process -Id $script:sw.GetProcessID()
    $deadline = (Get-Date).AddMinutes(5)
    while (-not $script:sw.StartupProcessCompleted) {
        if ((Get-Date) -gt $deadline) { throw 'SolidWorks did not finish starting; look for a dialog.' }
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

New-Item -ItemType Directory -Force (Split-Path $evidence) | Out-Null
New-Item -ItemType File -Path $lock -Value "option-persistence pid $PID since $(Get-Date -Format o)" | Out-Null  # fails if held
$original = $null
$registryBefore = Read-Registry
try {
    Note 'before' $null
    Start-SolidWorks
    $original = $script:sw.GetUserPreferenceToggle($toggle)
    Note 'kill: started' $original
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
            if ($null -eq $script:sw -or $script:process.HasExited) { $script:sw = $null; Start-SolidWorks }
            $script:sw.SetUserPreferenceToggle($toggle, $original)
            $held = $script:sw.GetUserPreferenceToggle($toggle)
            Close-Normally
            Note 'restored' $held
            if ($held -ne $original -or "$(Read-Registry)" -ne "$registryBefore") {
                throw ("NOT RESTORED. $key value '$name' was '$registryBefore' and is now '$(Read-Registry)'. " +
                    "Set it in SOLIDWORKS $Year under Tools > Options > System Options > General.")
            }
            Write-Host "Restored and verified: registry '$(Read-Registry)'. Evidence: $evidence"
        }
    }
    finally {
        Remove-Item -LiteralPath $lock -Force
    }
}
