#requires -Version 5.1
<#
.SYNOPSIS
Test the release lifecycle with disposable Windows startup registrations and application stubs.
.DESCRIPTION
The scratch folder must be missing. The test retains its files for inspection and removes its
uniquely named registry key and scheduled task. It does not launch or install SW-Agent.
#>
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $ScratchRoot)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$fixture = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot)
if (Test-Path -LiteralPath $fixture) { throw "Choose a new scratch folder: $fixture" }
$runKey = 'HKCU:\Software\SwAgentReleaseLifecycleTest-' + [guid]::NewGuid().ToString('N')
$taskName = 'SwAgentReleaseLifecycleTest-' + [guid]::NewGuid().ToString('N')
$assets = Join-Path $fixture 'new\release-assets'
$lib = Join-Path $fixture 'new\agent-setup\lib'
$bridge = Join-Path $fixture 'new\SwAgent.Bridge.exe'
$dev = Join-Path $fixture 'SwAgent\app\SwAgent.Bridge.exe'
$bin = Join-Path $fixture 'bin'
$shortcut = Join-Path $fixture 'SW-Agent-test.lnk'
$scriptPath = Join-Path $assets 'release-lifecycle.ps1'
function Assert($Condition, [string] $Message) { if (-not $Condition) { throw $Message } }
try {
    New-Item -ItemType Directory -Force -Path $assets, $lib, $bin, (Split-Path -Parent $dev) | Out-Null
    foreach ($name in 'process.ps1','task.ps1','bridge-task.xml') { Copy-Item -LiteralPath (Join-Path $Repo "tools\lib\$name") -Destination $lib }
    . (Join-Path $lib 'process.ps1')
    . (Join-Path $lib 'task.ps1')
    $src = Get-Content -LiteralPath (Join-Path $Repo 'tools\lib\release-lifecycle.ps1') -Raw
    $src = $src.Replace('HKCU:\Software\Microsoft\Windows\CurrentVersion\Run', $runKey).
        Replace('HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SwAgentRelease', "$runKey\Uninstall").
        Replace('$local = [Environment]::GetFolderPath(''LocalApplicationData'')', '$local = $DataRoot').
        Replace("'SwAgent-Bridge-' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value", "'$taskName'").
        Replace('$shortcut = Join-Path ([Environment]::GetFolderPath(''Programs'')) ''SW-Agent.lnk''', '$shortcut = Join-Path $DataRoot ''SW-Agent-test.lnk''')
    if ($src -match "GetFolderPath\('Programs'\)") { throw 'Could not isolate the Start menu shortcut.' }
    Set-Content -LiteralPath $scriptPath -Value $src
    Set-Content -LiteralPath $dev -Value 'dev application preserved'
    Set-Content -LiteralPath (Join-Path $fixture 'history.txt') -Value 'history'
    Set-Content -LiteralPath (Join-Path $bin 'SwAgent.Shim.exe') -Value 'dev shim'
    Set-Content -LiteralPath (Join-Path $assets 'SwAgent.Shim.exe') -Value 'new shim'
    Set-Content -LiteralPath (Join-Path $assets 'start-release.ps1') -Value 'new launcher'
    New-Item -Path $runKey -Force | Out-Null
    $devRun = '"' + $dev + '"'
    Set-ItemProperty -LiteralPath $runKey -Name SwAgent -Value $devRun
    Set-ItemProperty -LiteralPath $runKey -Name Preserved -Value 'untouched'
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    Register-BridgeTask $taskName (New-BridgeTaskXml -TaskName $taskName -Sid $sid -BridgeExe $dev -Arguments @('--started-by-task') -Description 'Disposable dev action')
    $failed = $false
    try { & $scriptPath -Action Install -Bridge $bridge -DataRoot $fixture } catch { $failed = $true }
    Assert $failed 'Implicit dev takeover unexpectedly succeeded.'
    $failed = $false
    try { & $scriptPath -Action Install -Bridge $bridge -DataRoot $fixture -MigrateDev } catch { $failed = $true }
    Assert $failed 'Missing staged monitor unexpectedly succeeded.'
    Assert ((Get-ItemProperty -LiteralPath $runKey).SwAgent -eq $devRun) 'Failed migration lost the existing Run entry.'
    Assert ((Get-BridgeTask $taskName).Actions[0].Execute -eq $dev) 'Failed migration lost the existing task.'
    Assert ((Get-Content -LiteralPath (Join-Path $bin 'SwAgent.Shim.exe')) -eq 'dev shim') 'Failed migration lost the shim.'
    Assert (@(Get-ChildItem -LiteralPath $bin -File).Count -eq 1) 'Failed migration left temporary copies.'
    Set-Content -LiteralPath (Join-Path $assets 'SwAgent.Monitor.exe') -Value 'new monitor'
    $journal = Join-Path $fixture 'cache\release-startup.json'
    $crashScript = Join-Path $assets 'crash-install.ps1'
    $crash = $src.Replace('$state.Committed = $true', 'Stop-Process -Id $PID -Force')
    if ($crash -ceq $src) { throw 'Could not arrange interruption at the commit boundary.' }
    Set-Content -LiteralPath $crashScript -Value $crash
    $winps = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $crashed = Invoke-Process -FilePath $winps -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $crashScript,
        '-Action', 'Install', '-Bridge', $bridge, '-DataRoot', $fixture, '-MigrateDev')
    Assert ($crashed.ExitCode -ne 0 -and (Test-Path -LiteralPath $journal)) 'Interrupted migration did not leave a durable transaction.'
    Assert ((Get-ItemProperty -LiteralPath $runKey).SwAgent -match 'start-release\.ps1') 'Interruption occurred before the Run entry changed.'
    & $scriptPath -Action Recover -Bridge $bridge -DataRoot $fixture
    Assert ((Get-ItemProperty -LiteralPath $runKey).SwAgent -eq $devRun) 'Recovery did not restore the old Run entry.'
    Assert ((Get-BridgeTask $taskName).Actions[0].Execute -eq $dev) 'Recovery did not restore the old task.'
    Assert ((Get-Content -LiteralPath (Join-Path $bin 'SwAgent.Shim.exe')) -eq 'dev shim') 'Recovery did not restore the old shim.'
    Assert (-not (Test-Path -LiteralPath $journal) -and -not (Test-Path -LiteralPath $shortcut)) 'Recovery left startup debris.'
    & $scriptPath -Action Install -Bridge $bridge -DataRoot $fixture -MigrateDev
    & $scriptPath -Action Install -Bridge $bridge -DataRoot $fixture
    Assert ((Get-ItemProperty -LiteralPath $runKey).SwAgent -match 'start-release\.ps1') 'Startup did not switch.'
    Assert ((Get-BridgeTask $taskName).Actions[0].Arguments -match 'start-release\.ps1.*-StartedByTask') 'Task did not switch.'
    $linkShell = New-Object -ComObject WScript.Shell
    Assert ($linkShell.CreateShortcut($shortcut).Arguments -match 'start-release\.ps1') 'Shortcut did not switch.'
    Assert ((Get-Content -LiteralPath (Join-Path $bin 'SwAgent.Shim.exe')) -eq 'new shim') 'Shim did not switch.'
    Set-Content -LiteralPath (Join-Path $assets 'start-release.ps1') -Value 'next release launcher'
    Set-Content -LiteralPath (Join-Path $assets 'SwAgent.Shim.exe') -Value 'next release shim'
    & $scriptPath -Action Install -Bridge $bridge -DataRoot $fixture -UpdateTrial
    Assert ((Get-Content -LiteralPath (Join-Path $bin 'start-release.ps1')) -eq 'new launcher') 'Update trial changed its recovery launcher.'
    Assert ((Get-Content -LiteralPath (Join-Path $bin 'SwAgent.Shim.exe')) -eq 'next release shim') 'Update trial did not refresh the stable shim.'
    $faultScript = Join-Path $assets 'fault-uninstall.ps1'
    $source = 'if ((Get-Run) -ieq $run) { Set-Run '''' }'
    $permanent = $src.Replace($source, 'throw ''injected logon deletion failure''').Replace('7000', '1000')
    Assert ($permanent -match 'injected logon deletion failure') 'Could not inject uninstall failure.'
    Set-Content -LiteralPath $faultScript -Value $permanent
    $failed = $false
    try { & $faultScript -Action Uninstall -Bridge $bridge -DataRoot $fixture }
    catch { $failed = $_.Exception.Message -match 'injected logon deletion failure' }
    Assert $failed 'Uninstall did not report the failed logon deletion.'
    Assert ($null -eq (Get-BridgeTask $taskName)) 'Logon cleanup failure prevented task cleanup.'
    Assert (-not (Test-Path -LiteralPath $shortcut)) 'Logon cleanup failure prevented shortcut cleanup.'
    & $scriptPath -Action Install -Bridge $bridge -DataRoot $fixture
    $transient = $src.Replace($source, @'
if (-not (Test-Path -LiteralPath (Join-Path $DataRoot 'first-uninstall-attempt'))) {
    New-Item -ItemType File -Path (Join-Path $DataRoot 'first-uninstall-attempt') | Out-Null
    throw 'injected transient logon deletion failure'
}
if ((Get-Run) -ieq $run) { Set-Run '' }
'@)
    Set-Content -LiteralPath $faultScript -Value $transient
    & $faultScript -Action Uninstall -Bridge $bridge -DataRoot $fixture
    Assert ($null -eq (Get-ItemProperty -LiteralPath $runKey -Name SwAgent -ErrorAction SilentlyContinue)) 'Uninstall left startup.'
    Assert ($null -eq (Get-BridgeTask $taskName)) 'Uninstall left task.'
    Assert (-not (Test-Path -LiteralPath $shortcut)) 'Uninstall left shortcut.'
    Assert ((Get-ItemProperty -LiteralPath $runKey).Preserved -eq 'untouched') 'Uninstall lost an unrelated Run entry.'
    Assert ((Get-Content -LiteralPath (Join-Path $fixture 'history.txt')) -eq 'history') 'Uninstall lost history.'
    Assert ((Get-Content -LiteralPath $dev) -eq 'dev application preserved') 'Uninstall lost the legacy app.'
    Set-ItemProperty -LiteralPath $runKey -Name SwAgent -Value $devRun
    Register-BridgeTask $taskName (New-BridgeTaskXml -TaskName $taskName -Sid $sid -BridgeExe $dev -Arguments @('--started-by-task') -Description 'Independent dev action')
    $foreignLink = $linkShell.CreateShortcut($shortcut)
    $foreignLink.TargetPath = $dev
    $foreignLink.Save()
    & $scriptPath -Action Uninstall -Bridge $bridge -DataRoot $fixture
    Assert ((Get-ItemProperty -LiteralPath $runKey).SwAgent -eq $devRun) 'Uninstall removed a foreign Run value.'
    Assert ((Get-BridgeTask $taskName).Actions[0].Execute -eq $dev) 'Uninstall removed a foreign task.'
    Assert ($linkShell.CreateShortcut($shortcut).TargetPath -eq $dev) 'Uninstall removed a foreign shortcut.'
    $orphan = Invoke-Process -FilePath $winps -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
        (Join-Path $repo 'tools\lib\start-release.ps1'), '-StartedByTask') -Environment @{ LOCALAPPDATA = $fixture }
    Assert ($orphan.ExitCode -eq 0 -and -not $orphan.StdErr) 'Orphaned release startup did not exit quietly.'
    'PASS: isolated Windows startup migration, failure and process interruption recovery, update trial, repair and uninstall.'
}
finally {
    Unregister-ScheduledTask -TaskPath '\' -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    if ($runKey -match '^HKCU:\\Software\\SwAgentReleaseLifecycleTest-[0-9a-f]{32}$' -and (Test-Path -LiteralPath $runKey)) { Remove-Item -LiteralPath $runKey }
}
