[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('2024','2026')][string]$Year,
    [string]$Cases,
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Revision,
    [string]$FixturePath,
    [string]$CheckpointReceipt,
    [switch]$PreloadCheckpointParts,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CheckpointReceiptSha256,
    [ValidatePattern('^[1-9][0-9]*@[1-9][0-9]*$')][string]$RunBeside,
    [switch]$GenerateFixture,
    [switch]$DiagnoseMates,
    [ValidateSet('clean','busy','unprotected','suppressed','lightweight','virtual','virtual-saved')][string]$FixtureState = 'clean',
    [ValidateSet('default','active')][string]$CamMode = 'default',
    [string]$SpikeExe = 'C:\SwAgentBuild\x3-assembly-spike-next\Spike09.Assembly\bin\Release\net10.0-windows\Spike09.Assembly.exe'
)
$ErrorActionPreference = 'Stop'
if ($CheckpointReceipt) {
    if ($FixturePath -or $Cases -or !$CheckpointReceiptSha256 -or
        $CheckpointReceipt -notmatch '^C:\\SwAgentBuild\\x3-assembly-prod\\matrix-(2024|2026)-[a-f0-9]{12}\\(clean|dirty)[.]json$') {
        throw 'Use one exact installed clean or dirty matrix receipt and its pinned SHA-256.'
    }
} elseif ($CheckpointReceiptSha256 -or $PreloadCheckpointParts) {
    throw '-CheckpointReceiptSha256 and -PreloadCheckpointParts require -CheckpointReceipt.'
}
if ($CamMode -ne 'default' -and ($FixtureState -ne 'lightweight' -or -not $FixturePath)) {
    throw '-CamMode requires the lightweight disposable fixture.'
}
if ($FixtureState -ne 'clean' -and -not $FixturePath) { throw '-FixtureState requires -FixturePath.' }
if ($FixtureState -eq 'virtual-saved' -and -not $GenerateFixture) {
    throw 'The saved embedded mode requires a previously absent generated native family.'
}
if ($GenerateFixture -and -not $FixturePath) { throw '-GenerateFixture requires a new -FixturePath.' }
if ($DiagnoseMates -and -not $FixturePath) { throw '-DiagnoseMates requires -FixturePath.' }
if (-not $Cases) { $Cases = if ($Year -eq '2024') { '6' } else { '1,2,3,4,5,6,7' } }
if ($Cases -notmatch '^[1-8](,[1-8])*$') { throw "Invalid case list: $Cases" }
if (-not (Test-Path -LiteralPath $SpikeExe -PathType Leaf)) { throw "Build the spike first: $SpikeExe" }

$historicalRevision = @{ '2024' = '32.5.0'; '2026' = '34.1.1' }[$Year]
$expected = if ($Revision) { $Revision } else { $historicalRevision }
if ($expected.Split('.')[0] -ne $historicalRevision.Split('.')[0]) {
    throw "Revision $expected does not identify SolidWorks $Year."
}
$registered = Get-ItemPropertyValue -LiteralPath "HKLM:\SOFTWARE\SolidWorks\SOLIDWORKS $Year\Setup" -Name 'SolidWorks Folder'
$image = Join-Path $registered 'SLDWORKS.exe'
$version = (Get-Item -LiteralPath $image).VersionInfo
if ("$($version.FileMajorPart).$($version.FileMinorPart).$($version.FileBuildPart)" -ne $expected) {
    throw "Registered binary $image reports $($version.FileVersion), expected $expected."
}
$existing = @(Get-Process SLDWORKS -ErrorAction SilentlyContinue)
$existingIds = @($existing | ForEach-Object Id)
if ($RunBeside) {
    $existingGeneration = $RunBeside.Split('@')
    if ($existing.Count -ne 1 -or $existing[0].Id -ne [int]$existingGeneration[0] -or
        $existing[0].StartTime.ToUniversalTime().Ticks -ne [long]$existingGeneration[1]) {
        throw "The existing SolidWorks process does not match the authorized generation: $($existingIds -join ', ')."
    }
} elseif ($existingIds.Count -ne 0) {
    throw "Disposable CAD slot occupied; provide an exact authorized -RunBeside PID@ticks: $($existingIds -join ', ')."
}

Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class X3Dialogs {
    const string Journal = "A journal file could not be created. Auto recover will not work. Another session of SOLIDWORKS may already be running on this machine.";
    delegate bool Visitor(IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(Visitor f, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, Visitor f, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint relation);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int capacity);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder text, int capacity);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr wp, StringBuilder text, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern bool PostMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    static int Pid(IntPtr h) { int pid; GetWindowThreadProcessId(h,out pid); return pid; }
    static string Text(IntPtr h) { var text=new StringBuilder(1024); IntPtr ignored; SendMessageTimeout(h,13,new IntPtr(1024),text,2,100,out ignored); return text.ToString(); }
    static string Class(IntPtr h) { var text=new StringBuilder(128); GetClassName(h,text,text.Capacity); return text.ToString(); }
    public static string Act(int pid, bool startup, string filename, HashSet<long> handled) {
        string receipt=null;
        EnumWindows((h,l) => {
            if(Pid(h)!=pid || !IsWindowVisible(h) || handled.Contains(h.ToInt64()) || Class(h)!="#32770" || Pid(GetWindow(h,4))!=pid) return true;
            var title=new StringBuilder(256); GetWindowText(h,title,title.Capacity);
            var labels=new List<string>(); var buttons=new List<IntPtr>(); bool fixture=false;
            EnumChildWindows(h,(c,unused) => {
                if(Pid(c)!=pid || !IsWindowVisible(c)) return true;
                string kind=Class(c);
                if(kind=="Button") buttons.Add(c);
                if(kind=="Static") labels.Add(Text(c));
                if(kind=="Edit" && filename!=null && Text(c)==filename) fixture=true;
                return true;
            },IntPtr.Zero);
            IntPtr button=IntPtr.Zero;
            string action=null;
            if(startup && (title.ToString()=="SOLIDWORKS" || title.ToString()=="SOLIDWORKS Design") && buttons.Count==1 && Text(buttons[0])=="OK") {
                string message=String.Join(" ",String.Join(" ",labels).Split((char[])null,StringSplitOptions.RemoveEmptyEntries));
                if(message==Journal) { button=buttons[0]; action="acknowledged owned second-session journal warning"; }
            }
            if(!startup && title.ToString()=="Save As" && fixture) {
                var cancel=buttons.FindAll(c=>GetDlgCtrlID(c)==2 && Text(c)=="Cancel");
                if(cancel.Count==1) { button=cancel[0]; action="cancelled owned untitled fixture Save As"; }
            }
            if(button==IntPtr.Zero || Pid(h)!=pid || Pid(button)!=pid) return true;
            int id=GetDlgCtrlID(button);
            if(id<=0 || !PostMessage(h,0x0111,new IntPtr(id),button)) return true;
            handled.Add(h.ToInt64());
            receipt=action+" HWND "+h;
            return false;
        },IntPtr.Zero);
        return receipt;
    }
}
'@

$receiptRoot = Join-Path 'C:\SwAgentBuild\x3-assembly-runs' "$Year-$([Guid]::NewGuid().ToString('N'))"
$data = Join-Path $receiptRoot 'data'
New-Item -ItemType Directory -Path $receiptRoot | Out-Null
function Read-CamStartup {
    $cam = [ordered]@{
        sw2024 = '{CCAC6208-0E19-6455-2019-2024CEB541FA}'
        sw2026 = '{CCAC6208-0E19-6455-2022-2026CEB541FA}'
    }
    $values = [ordered]@{}
    $root = Get-Item -LiteralPath 'HKCU:\Software\SolidWorks\AddInsStartup'
    try {
        [string[]]$names = $root.GetSubKeyNames()
        [Array]::Sort($names, [StringComparer]::OrdinalIgnoreCase)
        $rows = foreach ($name in $names) {
            $key = $root.OpenSubKey($name)
            if (-not $key) { throw 'A startup entry vanished.' }
            try {
                $kind = $key.GetValueKind('')
                $raw = $key.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                if (($kind -eq 'DWord' -and $raw -is [int])) { $text = $raw.ToString([Globalization.CultureInfo]::InvariantCulture) }
                elseif ($kind -eq 'String' -and $raw -is [string]) { $text = $raw }
                else { throw 'An add-in startup value has an unexpected type.' }
                foreach ($pair in $cam.GetEnumerator()) {
                    if ($name -eq $pair.Value) {
                        if ($kind -ne 'DWord' -or $raw -notin 0,1) { throw 'A CAM startup value is invalid.' }
                        $values[$pair.Key] = $raw
                    }
                }
                $name.ToUpperInvariant() + ':' + $kind + ':' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($text))
            } finally { $key.Close() }
        }
    } finally { $root.Close() }
    if ($values.Count -ne 2) { throw 'A CAM startup value is missing.' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $values['fingerprint'] = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($rows -join "`n"))).Replace('-','').ToLowerInvariant()
    } finally { $sha.Dispose() }
    return $values
}
$camStartup = if ($CamMode -ne 'default') { Read-CamStartup }
$oldRoot = $env:SWAGENT_SPIKES_ROOT
$env:SWAGENT_SPIKES_ROOT = $data
try {
    $options = @($Year,$Cases)
    if ($Revision) { $options = @('--revision',$expected) + $options }
    if ($RunBeside) { $options = @('--run-beside',$RunBeside) + $options }
    if ($CheckpointReceipt) {
        if ($PreloadCheckpointParts) { $options = @('--preload-checkpoint-parts') + $options }
        $options = @('--reopen-qualified-checkpoint',$CheckpointReceipt,$CheckpointReceiptSha256) + $options
    }
    if ($FixturePath) {
        if ($FixturePath -notmatch '^C:\\SwAgentSpikes\\x3-live-assembly-(2024|2026)-[a-f0-9]{12}\\Drive\.SLDASM$') {
            throw "A dedicated disposable qualification fixture is required: $FixturePath"
        }
        if ($DiagnoseMates) { $options = @('--diagnose-mates') + $options }
        if ($CamMode -ne 'default') { $options = @('--cam-mode',$CamMode) + $options }
        if ($FixtureState -ne 'clean') { $options = @('--fixture-state',$FixtureState) + $options }
        $fixtureMode = if ($GenerateFixture) { '--generate-qualification-fixture' } else { '--open-qualification-fixture' }
        $options = @($fixtureMode,$FixturePath) + $options
    }
    $driver = Start-Process -FilePath $SpikeExe -ArgumentList $options -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $receiptRoot 'stdout.jsonl') -RedirectStandardError (Join-Path $receiptRoot 'stderr.txt')
    [void]$driver.Handle
} finally { $env:SWAGENT_SPIKES_ROOT = $oldRoot }
Write-Host "Driver PID $($driver.Id). Receipts: $receiptRoot"
$driverStart = $driver.StartTime.ToUniversalTime().Ticks
$ownedDirectory = Join-Path $data 'state\owned'
$handled = [Collections.Generic.HashSet[long]]::new()
$owned = $null
try {
    while (-not $driver.WaitForExit(350)) {
        if (-not $owned) {
            $owned = Get-ChildItem -LiteralPath $ownedDirectory -Filter '*.json' -ErrorAction SilentlyContinue |
                ForEach-Object { try { Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json -ErrorAction Stop } catch {} } |
                Where-Object { $_.HarnessPid -eq $driver.Id } | Select-Object -First 1
        }
        if (-not $owned) { continue }
        $candidate = [int]$owned.Pid
        if ($existingIds -contains $candidate -or
            $owned.VersionYear -ne [int]$Year -or $owned.StartTimeUtcTicks -lt $driverStart) {
            throw "Refusing pre-existing or otherwise unverified PID $candidate."
        }
        $process = Get-Process -Id $candidate -ErrorAction SilentlyContinue
        if (-not $process) { continue }
        try {
            if ($process.HasExited) { continue }
            if ($process.StartTime.ToUniversalTime().Ticks -ne $owned.StartTimeUtcTicks -or
                $process.Path -ne $owned.ImagePath -or $process.Path -ne $image) { throw "Unexpected generation or image for PID $candidate." }
            $log = Join-Path $data "runs\$($owned.RunId)\spike09.jsonl"
            $events = @(Get-Content -LiteralPath $log -ErrorAction SilentlyContinue | ForEach-Object {
                try { $_ | ConvertFrom-Json -ErrorAction Stop } catch {}
            })
            $ready = $events | Where-Object ev -eq 'start.ready' | Select-Object -Last 1
            if ($ready -and ($ready.pid -ne $candidate -or $ready.revision -ne $expected)) { throw 'COM revision or PID mismatch.' }
            $current = $events | Where-Object { $_.ev -in 'case.begin','case.done','case.failed','run.failed','run.cancelled' } | Select-Object -Last 1
            $file = $null
            if ($ready -and $current.ev -eq 'case.begin' -and $current.number -eq 1) {
                $attempt = $events | Where-Object ev -eq 'untitled.try' | Select-Object -Last 1
                if ($attempt.title -match '^Part[0-9]+$' -and $attempt.path -eq '') { $file = "$($attempt.title).SLDPRT" }
            }
            if (-not $ready -or $file) {
                $action = [X3Dialogs]::Act($candidate, -not $ready, $file, $handled)
                if ($action) {
                    @{ utc = [DateTime]::UtcNow.ToString('o'); pid = $candidate; startTicks = $owned.StartTimeUtcTicks; action = $action } |
                        ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $receiptRoot 'dialogs.jsonl')
                    Write-Host $action
                }
            }
        } finally { $process.Dispose() }
    }
    $driver.WaitForExit()
    $driverExit = $driver.ExitCode
    if ($null -eq $driverExit) { throw "The exact assembly spike exit code is unavailable. Receipts: $receiptRoot." }
    if ($CamMode -ne 'default') {
        $camStartupAfter = Read-CamStartup
        if ($camStartup.sw2024 -ne $camStartupAfter.sw2024 -or $camStartup.sw2026 -ne $camStartupAfter.sw2026 -or
            $camStartup.fingerprint -ne $camStartupAfter.fingerprint) {
            throw "Persistent CAM startup values changed. Receipts: $receiptRoot."
        }
        @{ before = $camStartup; after = $camStartupAfter } | ConvertTo-Json -Compress |
            Set-Content -LiteralPath (Join-Path $receiptRoot 'cam-startup.json')
    }
    if ($driverExit -eq 0) {
        $events = @(Get-Content -LiteralPath (Join-Path $receiptRoot 'stdout.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
        $started = @($events | Where-Object ev -eq 'start.launched')
        $stopped = @($events | Where-Object ev -eq 'stop.done')
        $emptyExit = @($events | Where-Object {
            $_.ev -eq 'stop.exitApp' -and $_.pid -eq $started[0].pid -and $_.outcome -eq 'ExitApp sent after closing 0 own documents'
        })
        if ($started.Count -ne 1 -or $stopped.Count -ne 1 -or $emptyExit.Count -ne 1 -or
            $started[0].gracefulOnly -ne $true -or $started[0].startTimeUtcTicks -lt $driverStart -or
            $stopped[0].pid -ne $started[0].pid -or $stopped[0].gracefulOnly -ne $true -or
            $stopped[0].exited -ne $true -or $stopped[0].exitCode -ne 0 -or
            @($events | Where-Object { $_.ev -in 'start.abandoned','stop.forcedKill' }).Count -ne 0) {
            throw "The exact assembly spike lacks a clean graceful-only exit. Receipts: $receiptRoot."
        }
    }
    Write-Host "Assembly spike exited $driverExit. Receipts: $receiptRoot."
    exit $driverExit
} finally { $driver.Dispose() }
