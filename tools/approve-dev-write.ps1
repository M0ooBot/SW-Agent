<#
.SYNOPSIS
Invokes the real confirmation button for one exact write in an isolated Debug bridge.
.DESCRIPTION
Start the disposable bridge with --instance, --test-commands, --test-approve-writes,
--sw-pid and the matching --test-allow pid@ticks. Submit a write through the usual
client, then pass its pending change ID and expected action and destination here.
Use sw_change to check the final result. -AllowUnavailableInputDesktop retains the exact review
guards and records unavailable pointer or foreground diagnostics as null.
-InspectWrite returns a read-only capture of the matching review in an explicitly enabled bridge.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^[a-z0-9][a-z0-9-]{0,31}$' })][string]$Instance,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$SolidWorksProcessId,
    [Parameter(Mandatory)][long]$SolidWorksStartTicks,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^c_[A-Z0-9]{26}$' })][string]$ChangeId,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z][A-Za-z ]{0,39}$')][string]$Action,
    [Parameter(Mandatory)][string]$Destination,
    [ValidateSet('assembly', 'drawing', 'part')][string]$DocumentKind,
    [string]$PriorChangeId,
    [string]$PriorProof,
    [string]$AdditionalArtifactRefs,
    [switch]$CleanupBatch,
    [ValidateRange(1, 60)][int]$TimeoutSeconds = 15,
    [switch]$AsJson,
    [switch]$AllowUnavailableInputDesktop,
    [switch]$InspectWrite,
    [int]$ExpectedBridgeProcessId,
    [string]$ExpectedBridgeExecutable
)

$ErrorActionPreference = 'Stop'
$createdDocument = $PSBoundParameters.ContainsKey('DocumentKind')
if ($InspectWrite -and (!$AsJson -or $createdDocument -or $ExpectedBridgeProcessId -le 0 -or !$ExpectedBridgeExecutable)) {
    throw 'Inspection requires JSON, a file destination and the expected bridge process and executable.'
}
$group = @()
if ($CleanupBatch) {
    # SPEC/11 §6.6: a waived cleanup of owned untitled parts from several changes, named by every artifact in close order.
    $group = @($PriorProof) + @(if ($AdditionalArtifactRefs) { $AdditionalArtifactRefs -csplit ',' })
    if ($DocumentKind -cne 'part' -or $Action -cne 'Close' -or $PriorChangeId -or $group.Count -gt 32 -or
        $Destination -match '[\x00-\x1f/\\:]' -or $Destination.Length -gt 512 -or
        @($group | Select-Object -Unique).Count -ne $group.Count -or
        @($group | Where-Object { $_ -cnotmatch '^artifact:[0-9a-f]{32}
    if ($DocumentKind -cne 'part' -or $Action -cne 'Close') {
        throw 'Additional artifact references require an exact owned part close.'
    }
    $group = @($PriorProof) + @($AdditionalArtifactRefs -csplit ',')
    if ($group.Count -ne 4 -or @($group | Select-Object -Unique).Count -ne 4 -or
        @($group | Where-Object { $_ -cnotmatch '^artifact:[0-9a-f]{32}$' }).Count -ne 0) {
        throw 'Supply exactly four distinct artifact references in disposable cleanup order.'
    }
}
$ownedArtifact = !$CleanupBatch -and ($DocumentKind -ceq 'part' -or
    ($DocumentKind -ceq 'assembly' -and $PriorProof -clike 'artifact:*'))
if ($CleanupBatch) {
} elseif ($ownedArtifact) {
    if ($Destination -match '[\x00-\x1f/\\:]' -or $Destination.Length -gt 512 -or
        $PriorChangeId -cnotmatch '^c_[A-Z0-9]{26}$' -or
        $PriorProof -cnotmatch '^artifact:[0-9a-f]{32}$' -or $Action -cne 'Close') {
        throw 'Supply the exact disposable document title, prior change and owned artifact reference.'
    }
} elseif ($createdDocument) {
    if ($Destination -match '[\x00-\x1f/\\:]' -or $Destination.Length -gt 512 -or
        $PriorChangeId -cnotmatch '^c_[A-Z0-9]{26}$' -or
        ($Action -ceq 'Close' -and $PriorProof -cnotmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$') -or
        ($Action -ceq 'Recover' -and $PriorProof -cnotmatch '^[0-9A-F]{64}$') -or
        ($Action -cne 'Close' -and $Action -cne 'Recover')) {
        throw 'Supply the exact disposable document title, prior change and corresponding lease or seal.'
    }
} else {
    if ($Destination -notmatch '^[A-Za-z]:\\' -or $Destination -match '[\r\n]' -or $PriorChangeId -or $PriorProof) {
        throw 'Supply the explicit Windows destination shown in the review.'
    }
    $Destination = [IO.Path]::GetFullPath($Destination)
    if (!$Destination.StartsWith('C:\SwAgentSpikes\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'This helper only approves disposable destinations under C:\SwAgentSpikes.'
    }
}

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

}
'@
}

function Read-Foreground {
    $handle = [DevWritePipe]::GetForegroundWindow()
    [uint32]$processId = 0
    [void][DevWritePipe]::GetWindowThreadProcessId($handle, [ref]$processId)
    if ($AllowUnavailableInputDesktop -and $handle -eq [IntPtr]::Zero) { return $null }
    @{ hwnd = $handle.ToInt64(); processId = $processId; windowClass = [DevWritePipe]::WindowClass($handle) }
}

function Read-CursorEvidence {
    try { [DevWritePipe]::ReadCursor() }
    catch {
        $cause = $_.Exception.InnerException
        if (!$AllowUnavailableInputDesktop -or $cause -isnot [ComponentModel.Win32Exception] -or $cause.NativeErrorCode -ne 5) {
            throw
        }
        $null
    }
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$Instance"
$recordPath = Join-Path $data "changes\$ChangeId.json"
$clock = [Diagnostics.Stopwatch]::StartNew()
$utf8 = [Text.Encoding]::UTF8
$action64 = [Convert]::ToBase64String($utf8.GetBytes($Action))
$destination64 = [Convert]::ToBase64String($utf8.GetBytes($Destination))
$expectedBridge = $null
$sawUnarmed = $false

function Read-BridgeJson([string]$Path) {
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        $text = [IO.StreamReader]::new($stream)
        try { ConvertFrom-Json -InputObject $text.ReadToEnd() }
        finally { $text.Dispose() }
    } finally { $stream.Dispose() }
}

function Send-Line($Pipe, [string]$Line) {
    $bytes = $utf8.GetBytes($Line + "`n")
    $Pipe.Write($bytes, 0, $bytes.Length)
    $Pipe.Flush()
}

function Receive-Reply($Reader) {
    $reply = $Reader.ReadLineAsync()
    if (!$reply.Wait([Math]::Min(3000, $TimeoutSeconds * 1000)) -or !$reply.Result) {
        throw 'The isolated bridge did not answer the test command.'
    }
    ConvertFrom-Json -InputObject $reply.Result
}

while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-$Instance", 'InOut', 'Asynchronous')
    $reader = $null
    try {
        $pipe.Connect([Math]::Min(3000, $TimeoutSeconds * 1000))
        $bridgePid = [DevWritePipe]::ServerProcessId($pipe.SafePipeHandle)
        $bridge = Get-Process -Id $bridgePid
        $bridgeStart = $bridge.StartTime.ToUniversalTime().Ticks
        if ($bridge.ProcessName -cne 'SwAgent.Bridge' -or
            ($null -ne $expectedBridge -and $expectedBridge -cne "$bridgePid@$bridgeStart")) {
            throw 'The isolated pipe did not retain the same SW-Agent Bridge process.'
        }
        if ($InspectWrite -and ($bridgePid -ne $ExpectedBridgeProcessId -or
                ![string]::Equals($bridge.Path, [IO.Path]::GetFullPath($ExpectedBridgeExecutable), [StringComparison]::OrdinalIgnoreCase))) {
            throw 'The isolated pipe did not belong to the requested bridge executable and process.'
        }
        $expectedBridge = "$bridgePid@$bridgeStart"

        $hello = @{ role = 'test'; protocol = 2; client = 'DevWriteApproval'; sessionId = [Guid]::NewGuid().ToString() }
        Send-Line $pipe ($hello | ConvertTo-Json -Compress)
        $reader = [IO.StreamReader]::new($pipe)
        if (!(Receive-Reply $reader).ok) { throw 'The isolated bridge refused the Debug test role.' }

        $status = Read-BridgeJson (Join-Path $data 'status.json')
        $solidWorks = Get-Process -Id $SolidWorksProcessId
        if ($status.bridge.pid -ne $bridgePid -or ([DateTimeOffset]$status.bridge.start).UtcDateTime.Ticks -ne $bridgeStart -or
            $status.solidWorks.pid -ne $SolidWorksProcessId -or $solidWorks.ProcessName -ne 'SLDWORKS' -or
            $solidWorks.StartTime.ToUniversalTime().Ticks -ne $SolidWorksStartTicks) {
            throw 'The isolated bridge or SolidWorks generation did not match.'
        }

        $record = Read-BridgeJson $recordPath
        $planHash = [string]$record.approval.planHash
        $nonce = [string]$record.approval.nonce
        if ($record.id -cne $ChangeId -or $record.stages[-1].stage -cne 'confirming' -or
            $record.instance.pid -ne $SolidWorksProcessId -or
            ([DateTimeOffset]$record.instance.started).UtcDateTime.Ticks -ne $SolidWorksStartTicks -or
            $record.approval.changeId -cne $ChangeId -or $nonce -cnotmatch '^[0-9a-f]{32}$' -or
            $planHash -cnotmatch '^[0-9a-f]{64}$') {
            throw 'The exact change is not in confirmation for the requested SolidWorks generation.'
        }

        $documentProof = ''
        if ($CleanupBatch) {
            $plan = $record.approval.plan
            $items = @($plan.artifact) + @($plan.additionalArtifacts | Where-Object { $_ })
            if ($record.tool -cne 'sw_cleanup_change' -or $plan.request.priorChangeId -or $plan.retainedArtifacts -or !$plan.dispositions -or
                $plan.artifact.document.title -cne $Destination -or
                (@($items | ForEach-Object { $_.artifactRef }) -join ',') -cne ($group -join ',') -or
                (@($plan.request.artifactRefs) -join ',') -cne ($group -join ',') -or
                @($items | Where-Object { $_.document.type -ne 1 -or $_.document.path }).Count -ne 0) {
                throw 'The waived cleanup plan does not match the requested disposable parts.'
            }
            foreach ($item in $items) {
                $origin = Read-BridgeJson (Join-Path $data "changes\$($item.changeId).json")
                $made = @($origin.report.artifacts | Where-Object { $_.artifactRef -ceq $item.artifactRef }) +
                    @($origin.report.findings | Where-Object { $_.kind -ceq 'artifactRetained' -and $_.path -ceq $item.artifactRef })
                if ($origin.id -cne $item.changeId -or $origin.stages[-1].stage -cne 'done' -or !$made.Count) {
                    throw "Artifact $($item.artifactRef) is not one its change made."
                }
            }
            $documentProof = " part batch $($group -join ',')"
        } elseif ($ownedArtifact) {
            $expectedType = if ($DocumentKind -ceq 'assembly') { 2 } else { 1 }
            $plan = $record.approval.plan
            $prior = Read-BridgeJson (Join-Path $data "changes\$PriorChangeId.json")
            $owned = @($prior.report.artifacts | Where-Object { $_.artifactRef -ceq $PriorProof }) +
                @($prior.report.findings | Where-Object { $_.kind -ceq 'artifactRetained' -and $_.path -ceq $PriorProof })
            if ($record.tool -cne 'sw_cleanup_change' -or $plan.artifact.document.title -cne $Destination -or
                $plan.artifact.document.type -ne $expectedType -or (!$group.Count -and $plan.additionalArtifacts) -or
                $plan.artifact.document.path -or $plan.request.priorChangeId -cne $PriorChangeId -or
                $plan.artifact.changeId -cne $PriorChangeId -or $plan.artifact.artifactRef -cne $PriorProof -or
                $prior.id -cne $PriorChangeId -or $prior.stages[-1].stage -cne 'done' -or !$owned.Count) {
                throw 'The owned disposable document does not match the pending cleanup review.'
            }
            if ($group.Count) {
                $items = @($plan.artifact) + @($plan.additionalArtifacts)
                $members = @($items | ForEach-Object { $_.artifactRef })
                $requested = @($plan.request.artifactRefs)
                if ($plan.route -cne 'owned-untitled-document-close' -or $plan.retainedArtifacts -or
                    ($members -join ',') -cne ($group -join ',') -or
                    ($requested -join ',') -cne ($group -join ',') -or
                    @($prior.report.artifacts).Count -ne 4 -or
                    @($items | Where-Object { $_.changeId -cne $PriorChangeId -or $_.document.type -ne 1 -or
                        $_.document.path -or $_.document.visible -ne $true }).Count -ne 0) {
                    throw 'The exact four-member close plan did not match the disposable originating artifact group.'
                }
                foreach ($item in $items) {
                    $source = @($prior.report.artifacts | Where-Object { $_.artifactRef -ceq $item.artifactRef })
                    if ($source.Count -ne 1 -or ($source[0] | ConvertTo-Json -Compress -Depth 8) -cne
                        ($item | ConvertTo-Json -Compress -Depth 8)) {
                        throw 'A multi-part close member no longer matches its exact originating document proof.'
                    }
                }
                $documentProof = " $DocumentKind $PriorChangeId $($group -join ',')"
            } else {
                $documentProof = " $DocumentKind $PriorChangeId $PriorProof"
            }
        } elseif ($createdDocument) {
            $plan = $record.approval.createdPartPlan
            $prior = Read-BridgeJson (Join-Path $data "changes\$PriorChangeId.json")
            $proof = if ($Action -ceq 'Close') { $plan.scope.priorLease } else { $plan.scope.priorManifestHash }
            $priorProofField = if ($Action -ceq 'Close') { $prior.report.lease } else { $prior.report.manifestSha256 }
            if (!$plan -or $plan.scope.kind -cne $DocumentKind -or $plan.title -cne $Destination -or
                $plan.scope.priorChangeId -cne $PriorChangeId -or $proof -cne $PriorProof -or
                $prior.id -cne $PriorChangeId -or $prior.report.documentKind -cne $DocumentKind -or
                $priorProofField -cne $PriorProof -or $prior.stages[-1].stage -cne 'done') {
                throw 'The exact disposable document receipt does not match the pending review.'
            }
            $documentProof = " $DocumentKind $PriorChangeId $PriorProof"
        }

        if ($InspectWrite) {
            Send-Line $pipe "inspect-write $ChangeId $nonce $planHash $action64 $destination64"
        } else {
            $foreground = Read-Foreground
            $cursor = Read-CursorEvidence
            Send-Line $pipe "approve-write $ChangeId $nonce $planHash $action64 $destination64$documentProof"
        }
        $result = Receive-Reply $reader
        if ($result.ok -and $InspectWrite) {
            $capture = ConvertFrom-Json -InputObject $result.message
            if ($capture.changeId -cne $ChangeId -or $capture.planHash -cne $planHash -or
                $capture.action -cne $Action -or $capture.destination -ne $Destination) {
                throw 'The capture did not identify the exact pending review.'
            }
            @{
                bridgePid = $bridgePid; bridgeStartTicks = $bridgeStart; bridgeExecutable = $bridge.Path
                solidWorksPid = $SolidWorksProcessId; solidWorksStartTicks = $SolidWorksStartTicks
                capture = $capture
            } | ConvertTo-Json -Compress -Depth 4
            return
        }
        if (!$InspectWrite) { $after = Read-Foreground }
        if ($result.ok) {
            $cursorAfter = Read-CursorEvidence
            $answer = [pscustomobject]@{
                changeId = $ChangeId; action = $Action; destination = $Destination; bridgePid = $bridgePid; planHash = $planHash
                waitedForArming = $sawUnarmed; foregroundBefore = $foreground; foregroundAfter = $after
                foregroundPreservedAtInvoke = if ($null -ne $foreground -and $null -ne $after) { $foreground.hwnd -eq $after.hwnd } else { $null }
                pointerPreservedAtInvoke = if ($null -ne $cursor -and $null -ne $cursorAfter) { $cursor.Equals($cursorAfter) } else { $null }
            }
            if ($AsJson) { $answer | ConvertTo-Json -Compress } else { $answer }
            return
        }
        if ($result.error -ceq 'The exact write confirmation is not armed.') { $sawUnarmed = $true }
        elseif ($result.error -cne 'No write confirmation is pending.') { throw $result.error }
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $pipe.Dispose()
    }
    Start-Sleep -Milliseconds 100
}
throw 'The exact armed SW-Agent write approval did not appear in time.'
 }).Count -ne 0) {
        throw 'Supply the first part title and 1 to 32 distinct artifact references in close order, without a prior change.'
    }
} elseif ($AdditionalArtifactRefs) {
    if ($DocumentKind -cne 'part' -or $Action -cne 'Close') {
        throw 'Additional artifact references require an exact owned part close.'
    }
    $group = @($PriorProof) + @($AdditionalArtifactRefs -csplit ',')
    if ($group.Count -ne 4 -or @($group | Select-Object -Unique).Count -ne 4 -or
        @($group | Where-Object { $_ -cnotmatch '^artifact:[0-9a-f]{32}$' }).Count -ne 0) {
        throw 'Supply exactly four distinct artifact references in disposable cleanup order.'
    }
}
$ownedArtifact = $DocumentKind -ceq 'part' -or
    ($DocumentKind -ceq 'assembly' -and $PriorProof -clike 'artifact:*')
if ($ownedArtifact) {
    if ($Destination -match '[\x00-\x1f/\\:]' -or $Destination.Length -gt 512 -or
        $PriorChangeId -cnotmatch '^c_[A-Z0-9]{26}$' -or
        $PriorProof -cnotmatch '^artifact:[0-9a-f]{32}$' -or $Action -cne 'Close') {
        throw 'Supply the exact disposable document title, prior change and owned artifact reference.'
    }
} elseif ($createdDocument) {
    if ($Destination -match '[\x00-\x1f/\\:]' -or $Destination.Length -gt 512 -or
        $PriorChangeId -cnotmatch '^c_[A-Z0-9]{26}$' -or
        ($Action -ceq 'Close' -and $PriorProof -cnotmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$') -or
        ($Action -ceq 'Recover' -and $PriorProof -cnotmatch '^[0-9A-F]{64}$') -or
        ($Action -cne 'Close' -and $Action -cne 'Recover')) {
        throw 'Supply the exact disposable document title, prior change and corresponding lease or seal.'
    }
} else {
    if ($Destination -notmatch '^[A-Za-z]:\\' -or $Destination -match '[\r\n]' -or $PriorChangeId -or $PriorProof) {
        throw 'Supply the explicit Windows destination shown in the review.'
    }
    $Destination = [IO.Path]::GetFullPath($Destination)
    if (!$Destination.StartsWith('C:\SwAgentSpikes\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'This helper only approves disposable destinations under C:\SwAgentSpikes.'
    }
}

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

}
'@
}

function Read-Foreground {
    $handle = [DevWritePipe]::GetForegroundWindow()
    [uint32]$processId = 0
    [void][DevWritePipe]::GetWindowThreadProcessId($handle, [ref]$processId)
    if ($AllowUnavailableInputDesktop -and $handle -eq [IntPtr]::Zero) { return $null }
    @{ hwnd = $handle.ToInt64(); processId = $processId; windowClass = [DevWritePipe]::WindowClass($handle) }
}

function Read-CursorEvidence {
    try { [DevWritePipe]::ReadCursor() }
    catch {
        $cause = $_.Exception.InnerException
        if (!$AllowUnavailableInputDesktop -or $cause -isnot [ComponentModel.Win32Exception] -or $cause.NativeErrorCode -ne 5) {
            throw
        }
        $null
    }
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$Instance"
$recordPath = Join-Path $data "changes\$ChangeId.json"
$clock = [Diagnostics.Stopwatch]::StartNew()
$utf8 = [Text.Encoding]::UTF8
$action64 = [Convert]::ToBase64String($utf8.GetBytes($Action))
$destination64 = [Convert]::ToBase64String($utf8.GetBytes($Destination))
$expectedBridge = $null
$sawUnarmed = $false

function Read-BridgeJson([string]$Path) {
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        $text = [IO.StreamReader]::new($stream)
        try { ConvertFrom-Json -InputObject $text.ReadToEnd() }
        finally { $text.Dispose() }
    } finally { $stream.Dispose() }
}

function Send-Line($Pipe, [string]$Line) {
    $bytes = $utf8.GetBytes($Line + "`n")
    $Pipe.Write($bytes, 0, $bytes.Length)
    $Pipe.Flush()
}

function Receive-Reply($Reader) {
    $reply = $Reader.ReadLineAsync()
    if (!$reply.Wait([Math]::Min(3000, $TimeoutSeconds * 1000)) -or !$reply.Result) {
        throw 'The isolated bridge did not answer the test command.'
    }
    ConvertFrom-Json -InputObject $reply.Result
}

while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-$Instance", 'InOut', 'Asynchronous')
    $reader = $null
    try {
        $pipe.Connect([Math]::Min(3000, $TimeoutSeconds * 1000))
        $bridgePid = [DevWritePipe]::ServerProcessId($pipe.SafePipeHandle)
        $bridge = Get-Process -Id $bridgePid
        $bridgeStart = $bridge.StartTime.ToUniversalTime().Ticks
        if ($bridge.ProcessName -cne 'SwAgent.Bridge' -or
            ($null -ne $expectedBridge -and $expectedBridge -cne "$bridgePid@$bridgeStart")) {
            throw 'The isolated pipe did not retain the same SW-Agent Bridge process.'
        }
        if ($InspectWrite -and ($bridgePid -ne $ExpectedBridgeProcessId -or
                ![string]::Equals($bridge.Path, [IO.Path]::GetFullPath($ExpectedBridgeExecutable), [StringComparison]::OrdinalIgnoreCase))) {
            throw 'The isolated pipe did not belong to the requested bridge executable and process.'
        }
        $expectedBridge = "$bridgePid@$bridgeStart"

        $hello = @{ role = 'test'; protocol = 2; client = 'DevWriteApproval'; sessionId = [Guid]::NewGuid().ToString() }
        Send-Line $pipe ($hello | ConvertTo-Json -Compress)
        $reader = [IO.StreamReader]::new($pipe)
        if (!(Receive-Reply $reader).ok) { throw 'The isolated bridge refused the Debug test role.' }

        $status = Read-BridgeJson (Join-Path $data 'status.json')
        $solidWorks = Get-Process -Id $SolidWorksProcessId
        if ($status.bridge.pid -ne $bridgePid -or ([DateTimeOffset]$status.bridge.start).UtcDateTime.Ticks -ne $bridgeStart -or
            $status.solidWorks.pid -ne $SolidWorksProcessId -or $solidWorks.ProcessName -ne 'SLDWORKS' -or
            $solidWorks.StartTime.ToUniversalTime().Ticks -ne $SolidWorksStartTicks) {
            throw 'The isolated bridge or SolidWorks generation did not match.'
        }

        $record = Read-BridgeJson $recordPath
        $planHash = [string]$record.approval.planHash
        $nonce = [string]$record.approval.nonce
        if ($record.id -cne $ChangeId -or $record.stages[-1].stage -cne 'confirming' -or
            $record.instance.pid -ne $SolidWorksProcessId -or
            ([DateTimeOffset]$record.instance.started).UtcDateTime.Ticks -ne $SolidWorksStartTicks -or
            $record.approval.changeId -cne $ChangeId -or $nonce -cnotmatch '^[0-9a-f]{32}$' -or
            $planHash -cnotmatch '^[0-9a-f]{64}$') {
            throw 'The exact change is not in confirmation for the requested SolidWorks generation.'
        }

        $documentProof = ''
        if ($ownedArtifact) {
            $expectedType = if ($DocumentKind -ceq 'assembly') { 2 } else { 1 }
            $plan = $record.approval.plan
            $prior = Read-BridgeJson (Join-Path $data "changes\$PriorChangeId.json")
            $owned = @($prior.report.artifacts | Where-Object { $_.artifactRef -ceq $PriorProof }) +
                @($prior.report.findings | Where-Object { $_.kind -ceq 'artifactRetained' -and $_.path -ceq $PriorProof })
            if ($record.tool -cne 'sw_cleanup_change' -or $plan.artifact.document.title -cne $Destination -or
                $plan.artifact.document.type -ne $expectedType -or (!$group.Count -and $plan.additionalArtifacts) -or
                $plan.artifact.document.path -or $plan.request.priorChangeId -cne $PriorChangeId -or
                $plan.artifact.changeId -cne $PriorChangeId -or $plan.artifact.artifactRef -cne $PriorProof -or
                $prior.id -cne $PriorChangeId -or $prior.stages[-1].stage -cne 'done' -or !$owned.Count) {
                throw 'The owned disposable document does not match the pending cleanup review.'
            }
            if ($group.Count) {
                $items = @($plan.artifact) + @($plan.additionalArtifacts)
                $members = @($items | ForEach-Object { $_.artifactRef })
                $requested = @($plan.request.artifactRefs)
                if ($plan.route -cne 'owned-untitled-document-close' -or $plan.retainedArtifacts -or
                    ($members -join ',') -cne ($group -join ',') -or
                    ($requested -join ',') -cne ($group -join ',') -or
                    @($prior.report.artifacts).Count -ne 4 -or
                    @($items | Where-Object { $_.changeId -cne $PriorChangeId -or $_.document.type -ne 1 -or
                        $_.document.path -or $_.document.visible -ne $true }).Count -ne 0) {
                    throw 'The exact four-member close plan did not match the disposable originating artifact group.'
                }
                foreach ($item in $items) {
                    $source = @($prior.report.artifacts | Where-Object { $_.artifactRef -ceq $item.artifactRef })
                    if ($source.Count -ne 1 -or ($source[0] | ConvertTo-Json -Compress -Depth 8) -cne
                        ($item | ConvertTo-Json -Compress -Depth 8)) {
                        throw 'A multi-part close member no longer matches its exact originating document proof.'
                    }
                }
                $documentProof = " $DocumentKind $PriorChangeId $($group -join ',')"
            } else {
                $documentProof = " $DocumentKind $PriorChangeId $PriorProof"
            }
        } elseif ($createdDocument) {
            $plan = $record.approval.createdPartPlan
            $prior = Read-BridgeJson (Join-Path $data "changes\$PriorChangeId.json")
            $proof = if ($Action -ceq 'Close') { $plan.scope.priorLease } else { $plan.scope.priorManifestHash }
            $priorProofField = if ($Action -ceq 'Close') { $prior.report.lease } else { $prior.report.manifestSha256 }
            if (!$plan -or $plan.scope.kind -cne $DocumentKind -or $plan.title -cne $Destination -or
                $plan.scope.priorChangeId -cne $PriorChangeId -or $proof -cne $PriorProof -or
                $prior.id -cne $PriorChangeId -or $prior.report.documentKind -cne $DocumentKind -or
                $priorProofField -cne $PriorProof -or $prior.stages[-1].stage -cne 'done') {
                throw 'The exact disposable document receipt does not match the pending review.'
            }
            $documentProof = " $DocumentKind $PriorChangeId $PriorProof"
        }

        if ($InspectWrite) {
            Send-Line $pipe "inspect-write $ChangeId $nonce $planHash $action64 $destination64"
        } else {
            $foreground = Read-Foreground
            $cursor = Read-CursorEvidence
            Send-Line $pipe "approve-write $ChangeId $nonce $planHash $action64 $destination64$documentProof"
        }
        $result = Receive-Reply $reader
        if ($result.ok -and $InspectWrite) {
            $capture = ConvertFrom-Json -InputObject $result.message
            if ($capture.changeId -cne $ChangeId -or $capture.planHash -cne $planHash -or
                $capture.action -cne $Action -or $capture.destination -ne $Destination) {
                throw 'The capture did not identify the exact pending review.'
            }
            @{
                bridgePid = $bridgePid; bridgeStartTicks = $bridgeStart; bridgeExecutable = $bridge.Path
                solidWorksPid = $SolidWorksProcessId; solidWorksStartTicks = $SolidWorksStartTicks
                capture = $capture
            } | ConvertTo-Json -Compress -Depth 4
            return
        }
        if (!$InspectWrite) { $after = Read-Foreground }
        if ($result.ok) {
            $cursorAfter = Read-CursorEvidence
            $answer = [pscustomobject]@{
                changeId = $ChangeId; action = $Action; destination = $Destination; bridgePid = $bridgePid; planHash = $planHash
                waitedForArming = $sawUnarmed; foregroundBefore = $foreground; foregroundAfter = $after
                foregroundPreservedAtInvoke = if ($null -ne $foreground -and $null -ne $after) { $foreground.hwnd -eq $after.hwnd } else { $null }
                pointerPreservedAtInvoke = if ($null -ne $cursor -and $null -ne $cursorAfter) { $cursor.Equals($cursorAfter) } else { $null }
            }
            if ($AsJson) { $answer | ConvertTo-Json -Compress } else { $answer }
            return
        }
        if ($result.error -ceq 'The exact write confirmation is not armed.') { $sawUnarmed = $true }
        elseif ($result.error -cne 'No write confirmation is pending.') { throw $result.error }
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $pipe.Dispose()
    }
    Start-Sleep -Milliseconds 100
}
throw 'The exact armed SW-Agent write approval did not appear in time.'
