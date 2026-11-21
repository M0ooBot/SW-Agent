<#
.SYNOPSIS
Invokes the real confirmation button for one exact write in an isolated Debug bridge.
.DESCRIPTION
Start the disposable bridge with --instance, --test-commands, --sw-pid and the matching
--test-allow pid@ticks. Submit a write through the usual client, then pass its pending
change ID and expected action and destination here. Use sw_change to check the final result.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^[a-z0-9][a-z0-9-]{0,31}$' })][string]$Instance,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$SolidWorksProcessId,
    [Parameter(Mandatory)][long]$SolidWorksStartTicks,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^c_[A-Z0-9]{26}$' })][string]$ChangeId,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z][A-Za-z ]{0,39}$')][string]$Action,
    [Parameter(Mandatory)][string]$Destination,
    [ValidateRange(1, 60)][int]$TimeoutSeconds = 15,
    [switch]$AsJson
)

$ErrorActionPreference = 'Stop'
if ($Destination -notmatch '^[A-Za-z]:\\' -or $Destination -match '[\r\n]') {
    throw 'Supply the explicit Windows destination shown in the review.'
}
$Destination = [IO.Path]::GetFullPath($Destination)
if (!$Destination.StartsWith('C:\SwAgentSpikes\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'This helper only approves disposable destinations under C:\SwAgentSpikes.'
}

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (!('DevWritePipe' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class DevWritePipe
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int X; public int Y; }

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr window, StringBuilder name, int count);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argc);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static int ServerProcessId(SafePipeHandle pipe)
    {
        uint pid;
        if (!GetNamedPipeServerProcessId(pipe, out pid))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return checked((int)pid);
    }

    public static Point ReadCursor()
    {
        Point point;
        if (!GetCursorPos(out point))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return point;
    }

    public static string WindowClass(IntPtr window)
    {
        var name = new StringBuilder(256);
        return GetClassNameW(window, name, name.Capacity) == 0 ? null : name.ToString();
    }

    public static string[] Arguments(string commandLine)
    {
        int count;
        IntPtr argv = CommandLineToArgvW(commandLine, out count);
        if (argv == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var arguments = new string[count];
            for (int index = 0; index < count; index++)
                arguments[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size));
            return arguments;
        }
        finally { LocalFree(argv); }
    }
}
'@
}

function Assert-Option([string[]]$Arguments, [string]$Option, [string]$Expected) {
    $index = [Array]::IndexOf($Arguments, $Option)
    if ($index -lt 1 -or $Arguments[$index + 1] -cne $Expected -or
        [Array]::LastIndexOf($Arguments, $Option) -ne $index) {
        throw "The Debug bridge did not start with the exact $Option binding."
    }
}

function Read-Foreground {
    $handle = [DevWritePipe]::GetForegroundWindow()
    [uint32]$processId = 0
    [void][DevWritePipe]::GetWindowThreadProcessId($handle, [ref]$processId)
    @{ hwnd = $handle.ToInt64(); processId = $processId; windowClass = [DevWritePipe]::WindowClass($handle) }
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$Instance"
$recordPath = Join-Path $data "changes\$ChangeId.json"
$clock = [Diagnostics.Stopwatch]::StartNew()
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-$Instance", 'InOut', 'Asynchronous')
$reader = $null
try {
    $pipe.Connect([Math]::Min(3000, $TimeoutSeconds * 1000))
    $bridgePid = [DevWritePipe]::ServerProcessId($pipe.SafePipeHandle)
    $bridge = Get-Process -Id $bridgePid
    $bridgeStart = $bridge.StartTime.ToUniversalTime().Ticks
    if ($bridge.ProcessName -cne 'SwAgent.Bridge') { throw 'The isolated pipe is not owned by SW-Agent Bridge.' }

    $hello = @{ role = 'test'; protocol = 2; client = 'DevWriteApproval'; sessionId = [Guid]::NewGuid().ToString() }
    $helloBytes = [Text.Encoding]::UTF8.GetBytes(($hello | ConvertTo-Json -Compress) + "`n")
    $pipe.Write($helloBytes, 0, $helloBytes.Length)
    $pipe.Flush()
    $reader = [IO.StreamReader]::new($pipe)
    $reply = $reader.ReadLineAsync()
    if (!$reply.Wait([Math]::Min(3000, $TimeoutSeconds * 1000)) -or !$reply.Result -or
        !(ConvertFrom-Json -InputObject $reply.Result).ok) {
        throw 'The isolated bridge refused the Debug test role.'
    }

    $commandLine = (Get-CimInstance Win32_Process -Filter "ProcessId=$bridgePid").CommandLine
    if (!$commandLine) { throw 'The Debug bridge command line cannot be verified.' }
    $arguments = [DevWritePipe]::Arguments($commandLine)
    Assert-Option $arguments '--instance' $Instance
    Assert-Option $arguments '--sw-pid' ([string]$SolidWorksProcessId)
    Assert-Option $arguments '--test-allow' "$SolidWorksProcessId@$SolidWorksStartTicks"
    if ($arguments -cnotcontains '--test-commands') { throw 'The bridge did not explicitly enable Debug test commands.' }

    $status = Get-Content -LiteralPath (Join-Path $data 'status.json') -Raw | ConvertFrom-Json
    $solidWorks = Get-Process -Id $SolidWorksProcessId
    if ($status.bridge.pid -ne $bridgePid -or ([DateTimeOffset]$status.bridge.start).UtcDateTime.Ticks -ne $bridgeStart -or
        $status.solidWorks.pid -ne $SolidWorksProcessId -or $solidWorks.ProcessName -ne 'SLDWORKS' -or
        $solidWorks.StartTime.ToUniversalTime().Ticks -ne $SolidWorksStartTicks) {
        throw 'The isolated bridge or SolidWorks generation did not match.'
    }

    $recordText = Get-Content -LiteralPath $recordPath -Raw
    $record = ConvertFrom-Json -InputObject $recordText
    $planHash = [string]$record.approval.planHash
    if ($record.id -cne $ChangeId -or $record.stages[-1].stage -cne 'confirming' -or
        $record.instance.pid -ne $SolidWorksProcessId -or
        ([DateTimeOffset]$record.instance.started).UtcDateTime.Ticks -ne $SolidWorksStartTicks -or
        $record.approval.changeId -cne $ChangeId -or $record.approval.nonce -cnotmatch '^[0-9a-f]{32}$' -or
        $planHash -cnotmatch '^[0-9a-f]{64}$') {
        throw 'The exact change is not in confirmation for the requested SolidWorks generation.'
    }

    $windowCondition = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $bridgePid),
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,
            ('SW-Agent ' + [char]0x00b7 + ' Confirm file change')))
    $heading = "$Action $([IO.Path]::GetFileName($Destination))? $Destination"
    $scopeLabel = 'Resolved scope and backup'
    $buttonLabel = 'WriteApprove'
    $nameProperty = [System.Windows.Automation.AutomationElement]::NameProperty
    $idProperty = [System.Windows.Automation.AutomationElement]::AutomationIdProperty
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $children = [System.Windows.Automation.TreeScope]::Children
    $descendants = [System.Windows.Automation.TreeScope]::Descendants

    while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        $windows = $root.FindAll($children, $windowCondition)
        if ($windows.Count -gt 1) { throw 'More than one SW-Agent write review was present.' }
        if ($windows.Count -eq 1) {
            $window = $windows[0]
            $title = $window.FindFirst($descendants, [System.Windows.Automation.PropertyCondition]::new($nameProperty, $heading))
            $scope = $window.FindFirst($descendants, [System.Windows.Automation.PropertyCondition]::new($nameProperty, $scopeLabel))
            $button = $window.FindFirst($descendants, [System.Windows.Automation.PropertyCondition]::new($idProperty, $buttonLabel))
            if ($null -ne $title -and $null -ne $scope -and $null -ne $button -and $button.Current.IsEnabled) {
                $scopeText = $scope.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
                $scopeLines = $scopeText -split '\r?\n'
                if ($scopeLines -cnotcontains "Change $ChangeId" -or $scopeLines -cnotcontains "Plan SHA-256 $([char]0x00b7) $planHash") {
                    throw 'The review does not show the exact pending change and approved plan.'
                }
                if ($bridge.HasExited -or $solidWorks.HasExited -or (Get-Content -LiteralPath $recordPath -Raw) -cne $recordText) {
                    throw 'The bridge, SolidWorks generation or pending change ended before approval.'
                }
                $pattern = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
                $foreground = Read-Foreground
                $reviewHandle = $window.Current.NativeWindowHandle
                $cursor = [DevWritePipe]::ReadCursor()
                $pattern.Invoke()
                $after = Read-Foreground
                $answer = [pscustomobject]@{
                    changeId = $ChangeId; action = $Action; destination = $Destination; bridgePid = $bridgePid; planHash = $planHash
                    reviewHwnd = $reviewHandle; foregroundBefore = $foreground; foregroundAfter = $after
                    foregroundPreservedAtInvoke = $foreground.hwnd -eq $after.hwnd
                    pointerPreservedAtInvoke = $cursor.Equals([DevWritePipe]::ReadCursor())
                }
                if ($AsJson) { $answer | ConvertTo-Json -Compress } else { $answer }
                return
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'The exact armed SW-Agent write approval did not appear in time.'
} finally {
    if ($null -ne $reader) { $reader.Dispose() }
    $pipe.Dispose()
}
