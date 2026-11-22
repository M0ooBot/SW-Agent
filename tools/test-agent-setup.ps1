<#
.SYNOPSIS
    Exercise the installed SW-Agent tray setup window with real Windows and WSL CLIs.
.DESCRIPTION
    Run on Windows in the interactive desktop after running dev-install.ps1 with a
    fresh Debug -Instance beginning phasef4, -SkipTask, -SkipWsl, -SkipWindowsClaude,
    and -SkipWindowsCodex. Start that instance with --test-allow-none and supply
    its process ID. For the refresh pass, rerun the same dev install with
    -KnowledgeZip, restart the bridge, and specify -ExpectedPackage.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [ValidatePattern('^phasef4[a-z0-9-]{1,23}$')] [string] $Instance,
    [Parameter(Mandatory = $true)] [int] $BridgePid,
    [ValidateSet('Setup', 'Refresh', 'Remove')] [string] $Action = 'Setup',
    [string] $Distro = 'Ubuntu',
    [string] $ExpectedPackage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib\process.ps1')
. (Join-Path $PSScriptRoot 'lib\claude.ps1')
. (Join-Path $PSScriptRoot 'lib\codex.ps1')

$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$exe = Join-Path $localAppData "SwAgent-$Instance\app\SwAgent.Bridge.exe"
$root = Join-Path $localAppData "SwAgentData-$Instance"
if ((Get-Process -Id $BridgePid).Path -ine $exe) { throw "Bridge PID $BridgePid does not run '$exe'." }

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class AgentSetupTrayTest {
    public delegate bool Visit(IntPtr window, IntPtr unused);
    [DllImport("user32")] public static extern bool EnumWindows(Visit visitor, IntPtr unused);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
}
"@

function Find-Element($Parent, $Property, $Value) {
    $condition = New-Object System.Windows.Automation.PropertyCondition ($Property, $Value)
    $Parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-For([scriptblock] $Find, [string] $What, [int] $Seconds = 12) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $found = & $Find
        if ($found) { return $found }
        Start-Sleep -Milliseconds 100
    }
    throw "Timed out waiting for $What."
}

function Invoke-Control($Control) {
    $Control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# Deliver Explorer's normal right-click notification to the test instance's NotifyIcon
# window without moving the physical pointer. Then use accessible UI patterns.
$visit = [AgentSetupTrayTest+Visit] {
    param($window, $unused)
    [uint32] $owner = 0
    [void] [AgentSetupTrayTest]::GetWindowThreadProcessId($window, [ref] $owner)
    if ($owner -eq $BridgePid) {
        $class = New-Object Text.StringBuilder 128
        [void] [AgentSetupTrayTest]::GetClassName($window, $class, $class.Capacity)
        if ($class.ToString() -like 'WindowsForms10.Window.*') {
            [void] [AgentSetupTrayTest]::PostMessage($window, 0x800, [IntPtr] 1, [IntPtr] 0x205)
        }
    }
    return $true
}

$desktop = [System.Windows.Automation.AutomationElement]::RootElement
$name = [System.Windows.Automation.AutomationElement]::NameProperty
$id = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
[void] [AgentSetupTrayTest]::EnumWindows($visit, [IntPtr]::Zero)
$menu = Wait-For { Find-Element $desktop $name ('Agent setup' + [char] 0x2026) } 'the tray menu'
if ($menu.Current.ProcessId -ne $BridgePid) { throw 'The tray menu belongs to another process.' }
Invoke-Control $menu
$window = Wait-For { Find-Element $desktop $name "SW-Agent setup ($Instance)" } 'the tray setup window'
$labels = @('Claude Code on Windows', 'Codex on Windows', "Claude Code on WSL $([char] 0x00b7) $Distro", "Codex on WSL $([char] 0x00b7) $Distro")
if ($Action -eq 'Remove') { $labels = @($labels[3]) }
foreach ($label in $labels) {
    $control = Wait-For {
        $box = Find-Element $window $name $label
        if ($box -and $box.Current.IsEnabled) { $box }
    } $label
    $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
}
Invoke-Control (Find-Element $window $id $Action)
$status = Find-Element $window $id 'Status'
$verdict = Wait-For { if ($status.Current.Name -match 'targets succeeded') { $status.Current.Name } } 'per-target outcomes' 280
$results = Find-Element $window $id 'Results'
Write-Host ($results.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value)
if ($verdict -ne "$($labels.Count) of $($labels.Count) targets succeeded.") { throw $verdict }
Invoke-Control (Find-Element $window $id 'CloseButton')

if ($Action -eq 'Remove') { return }
$winHomes = Join-Path $root 'cache\agent-setup\client-homes\windows'
$linuxRoot = (Invoke-Wsl $Distro @('wslpath', '-u', $root)).StdOut.Trim()
$linuxProbe = (Invoke-Wsl $Distro @('wslpath', '-u', (Join-Path $PSScriptRoot 'test-agent-setup-session.py'))).StdOut.Trim()
$helper = @('sh', "$linuxRoot/cache/agent-setup/dev-install-wsl.sh")
$skill = if ($ExpectedPackage) { @('--expect-skill', "Knowledge package: SW-Macro-Database $ExpectedPackage.") } else { @() }
$windows = @{ claude = @((Find-WindowsClaude)); codex = @((Find-WindowsCodex).Exe) + @((Find-WindowsCodex).Arguments) }
foreach ($client in @('claude', 'codex')) {
    $tool = Invoke-Process -FilePath 'python.exe' -Arguments (@("$PSScriptRoot\test-agent-setup-session.py") + $skill + @($client, (Join-Path $winHomes $client)) + $windows[$client])
    $located = Invoke-Wsl $Distro ($helper + "locate-$client")
    if ($located.ExitCode) { throw (Format-ProcessOutput $located) }
    $title = (Get-Culture).TextInfo.ToTitleCase($client)
    $wsl = Invoke-Wsl $Distro (@('python3', $linuxProbe) + $skill + @($client, "$linuxRoot/cache/agent-setup/client-homes/wsl/$Distro/$title", $located.StdOut.Trim()))
    foreach ($result in @($tool, $wsl)) {
        if ($result.ExitCode) { throw (Format-ProcessOutput $result) }
        $reply = $result.StdOut | ConvertFrom-Json
        if (-not $reply.ok -or ($ExpectedPackage -and $reply.versions.package -ne $ExpectedPackage)) {
            throw "Unexpected sw_status response: $($result.StdOut)"
        }
        Write-Host "$client $($reply.caller.kind) sw_status OK"
    }
}
