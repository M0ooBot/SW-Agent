<#
.SYNOPSIS
Runs one input control for the exact live edit in the installed Debug trial.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Release','Stop')][string]$Action,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^[a-z0-9][a-z0-9-]{0,31}$' })][string]$Instance,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$BridgePid,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$SolidWorksProcessId,
    [Parameter(Mandatory)][long]$SolidWorksStartTicks,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^j_[A-Z0-9]{26}$' })][string]$JobId,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^c_[A-Z0-9]{26}$' })][string]$ChangeId
)
$ErrorActionPreference='Stop'
$folder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$Instance"
function Assert-ExactRun {
    $status = Get-Content -Raw -LiteralPath (Join-Path $folder 'status.json') | ConvertFrom-Json
    $solidWorks = Get-Process -Id $SolidWorksProcessId
    if ($status.bridge.pid -ne $BridgePid -or $status.solidWorks.pid -ne $SolidWorksProcessId -or
        $solidWorks.ProcessName -ne 'SLDWORKS' -or $solidWorks.StartTime.ToUniversalTime().Ticks -ne $SolidWorksStartTicks -or
        $status.running.id -cne $JobId -or $status.writeChange.changeId -cne $ChangeId -or
        $status.writeChange.stage -cne 'acting') {
        throw 'The exact installed live edit is not at its guarded acting boundary.'
    }
}
Assert-ExactRun
if ($Action -eq 'Release') {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $a=[System.Windows.Automation.AutomationElement]
    $root=$a::RootElement
    $title=[System.Windows.Automation.PropertyCondition]::new($a::NameProperty,"SW-Agent ($Instance)")
    $pidOwner=[System.Windows.Automation.PropertyCondition]::new($a::ProcessIdProperty,$BridgePid)
    $windows=$root.FindAll([System.Windows.Automation.TreeScope]::Children,[System.Windows.Automation.AndCondition]::new($title,$pidOwner))
    $buttons=@(foreach ($window in $windows) {
        $name=[System.Windows.Automation.PropertyCondition]::new($a::NameProperty,'Release input')
        $type=[System.Windows.Automation.PropertyCondition]::new($a::ControlTypeProperty,[System.Windows.Automation.ControlType]::Button)
        $button=$window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.AndCondition]::new($name,$type))
        if ($null -ne $button -and $button.Current.IsEnabled) { $button }
    })
    if ($buttons.Count -ne 1) { throw 'The exact active bridge did not expose one armed Release input button.' }
    Assert-ExactRun
    $buttons[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    @{action='release'; jobId=$JobId; changeId=$ChangeId; source='actual installed notification'} | ConvertTo-Json -Compress
    return
}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
if (!('DevInputPipe' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class DevInputPipe
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
'@
}
$pipe=[IO.Pipes.NamedPipeClientStream]::new('.',"SwAgent-$sid-$Instance",'InOut','Asynchronous')
$reader=$null
try {
    $pipe.Connect(2500)
    [uint32]$serverPid = 0
    if (![DevInputPipe]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$serverPid) -or $serverPid -ne $BridgePid) {
        throw 'The Debug pipe is not owned by the exact installed bridge.'
    }
    $utf=[Text.Encoding]::UTF8
    function Send-Line([string]$Line) {
        $bytes=$utf.GetBytes($Line+"`n")
        $pipe.Write($bytes,0,$bytes.Length)
        $pipe.Flush()
    }
    function Receive-Line([int]$Milliseconds) {
        $line=$reader.ReadLineAsync()
        if (!$line.Wait($Milliseconds) -or !$line.Result) { throw 'The isolated Debug pipe did not answer.' }
        $line.Result | ConvertFrom-Json
    }
    Send-Line (@{role='test';protocol=2;client='InstalledInputTrial';sessionId=[Guid]::NewGuid().ToString()} | ConvertTo-Json -Compress)
    $reader=[IO.StreamReader]::new($pipe)
    if (!(Receive-Line 2500).ok) { throw 'The installed bridge did not accept the Debug test role.' }
    Assert-ExactRun
    Send-Line 'stop-now'
    $reply=Receive-Line 30000
    if (!$reply.ok) { throw $reply.error }
    @{action='stop'; jobId=$JobId; changeId=$ChangeId; source='same tray Stop now handler via Debug test pipe'} | ConvertTo-Json -Compress
} finally {
    if ($null -ne $reader) { $reader.Dispose() }
    $pipe.Dispose()
}
