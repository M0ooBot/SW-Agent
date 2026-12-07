<#
.SYNOPSIS
Answers one exact SW-Agent override review (SPEC/11 §8, Ask mode) in an isolated Debug bridge through its real window.
.DESCRIPTION
Start the disposable bridge with --instance, --test-commands, --test-approve-writes, --sw-pid and the matching --test-allow
pid@ticks, in Ask mode. Submit the change or read through the usual client, then pass its pending id here with the rules the
review must list, in order. For a change (c_...) the helper reads the plan hash from the change record in confirmation; for an
observed read (r_...) pass -Code, whose SHA-256 the review binds. -Answer once or session presses Allow once (with the session
checkbox for session) after the verb arms; decline closes the window as Cancel does; inspect returns a read-only capture of the
armed window (the bridge must run with SW_AGENT_TEST_WRITE_EVIDENCE=1). Use sw_change to read the result.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^[a-z0-9][a-z0-9-]{0,31}$' })][string]$Instance,
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int]$SolidWorksProcessId,
    [Parameter(Mandatory)][long]$SolidWorksStartTicks,
    [Parameter(Mandatory)][ValidateScript({ $_ -cmatch '^(c|r)_[0-9A-Z]{26}$' })][string]$Id,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9.-]+(,[a-z0-9.-]+)*$')][string]$Rules,
    [Parameter(Mandatory)][ValidateSet('once', 'session', 'decline', 'inspect')][string]$Answer,
    [string]$Code,
    [ValidateRange(1, 120)][int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding $false
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SwAgentData-$Instance"

function Read-BridgeJson([string]$Path) {
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try { $text = [IO.StreamReader]::new($stream); try { ConvertFrom-Json -InputObject $text.ReadToEnd() } finally { $text.Dispose() } }
    finally { $stream.Dispose() }
}

function Get-Hash {
    if ($Id.StartsWith('r_')) {
        if (!$Code) { throw 'An observed read needs -Code: the review binds the SHA-256 of its code.' }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return ([BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($Code))) -replace '-', '').ToLowerInvariant() }
        finally { $sha.Dispose() }
    }
    $record = Read-BridgeJson (Join-Path $data "changes\$Id.json")
    $planHash = [string]$record.approval.planHash
    if ($record.id -cne $Id -or $record.stages[-1].stage -cne 'confirming' -or $record.instance.pid -ne $SolidWorksProcessId -or
        ([DateTimeOffset]$record.instance.started).UtcDateTime.Ticks -ne $SolidWorksStartTicks -or $planHash -cnotmatch '^[0-9a-f]{64}$') {
        throw 'The exact change is not in confirmation for the requested SolidWorks generation.'
    }
    return $planHash
}

$verb = switch ($Answer) { 'decline' { 'decline-override' } 'inspect' { 'inspect-override' } default { 'approve-override' } }
$clock = [Diagnostics.Stopwatch]::StartNew()
$sawUnarmed = $false
while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-$Instance", 'InOut', 'Asynchronous')
    $reader = $null
    try {
        $pipe.Connect(3000)
        $status = Read-BridgeJson (Join-Path $data 'status.json')
        $solidWorks = Get-Process -Id $SolidWorksProcessId
        if ($status.solidWorks.pid -ne $SolidWorksProcessId -or $solidWorks.ProcessName -ne 'SLDWORKS' -or
            $solidWorks.StartTime.ToUniversalTime().Ticks -ne $SolidWorksStartTicks) {
            throw 'The isolated bridge or SolidWorks generation did not match.'
        }
        $hash = Get-Hash
        $reader = [IO.StreamReader]::new($pipe)
        $hello = @{ role = 'test'; protocol = 2; client = 'DevOverrideReview'; sessionId = [Guid]::NewGuid().ToString() } | ConvertTo-Json -Compress
        $bytes = $utf8.GetBytes($hello + "`n"); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush()
        if (!(ConvertFrom-Json $reader.ReadLine()).ok) { throw 'The isolated bridge refused the Debug test role.' }
        $line = "$verb $Id $hash $Rules" + $(if ($Answer -in 'once', 'session') { " $Answer" } else { '' })
        $bytes = $utf8.GetBytes($line + "`n"); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush()
        $reply = $reader.ReadLineAsync()
        if (!$reply.Wait(10000) -or !$reply.Result) { throw 'The isolated bridge did not answer the test command.' }
        $result = ConvertFrom-Json $reply.Result
        if ($result.ok) {
            if ($Answer -eq 'inspect') { $result.message; return }
            @{ id = $Id; answer = $Answer; rules = $Rules; hash = $hash; waitedForArming = $sawUnarmed } | ConvertTo-Json -Compress
            return
        }
        if ($result.error -ceq 'The exact override review is not armed.') { $sawUnarmed = $true }
        elseif ($result.error -cne 'No override review is pending.') { throw $result.error }
    } finally {
        if ($null -ne $reader) { $reader.Dispose() }
        $pipe.Dispose()
    }
    Start-Sleep -Milliseconds 150
}
throw 'The exact armed SW-Agent override review did not appear in time.'
