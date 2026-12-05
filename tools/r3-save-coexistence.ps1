# Opt-in SP0 qualification with one previously running SP5 session.
# Supply -Foreign32Generation '<PID>@<UTC start ticks>' to launch-save-set.ps1.
# Process inventory is an OS snapshot checked before launch and handoff, every four
# seconds while driving, and at teardown. The bridge's singleton PID/birth allowlist
# is independent of those checks. No CAD document, COM object, or foreign window
# content is read here. Job membership uses a query-only process handle.

function Initialize-R3IsolationProbe {
    Add-Type @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class R3IsolationProbe {
    private delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll", SetLastError=true)] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int required);
    [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool EnumDesktopWindows(IntPtr desktop, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool IsProcessInJob(SafeProcessHandle process, SafeHandle job, out bool result);

    public static string ThreadDesktop(uint thread) {
        var desktop=GetThreadDesktop(thread);
        var value=new StringBuilder(256);
        int required;
        return desktop!=IntPtr.Zero && GetUserObjectInformation(desktop,2,value,value.Capacity*2,out required)
            ? value.ToString() : null;
    }

    public static bool HasDefaultWindow(uint pid) {
        var desktop=OpenDesktop("Default",0,false,0x0041); // ENUMERATE and READOBJECTS, no switching.
        if(desktop==IntPtr.Zero) throw new Win32Exception();
        try {
            bool found=false;
            if(!EnumDesktopWindows(desktop,(window,state) => {
                uint owner;
                if(GetWindowThreadProcessId(window,out owner)!=0 && owner==pid) found=true;
                return true;
            },IntPtr.Zero)) throw new Win32Exception();
            return found;
        } finally { CloseDesktop(desktop); }
    }

    public static bool InJob(int pid, SafeHandle job) {
        // PROCESS_QUERY_LIMITED_INFORMATION only, including for the foreign process.
        using(var process=OpenProcess(0x1000,false,pid)) {
            bool result;
            if(process.IsInvalid || !IsProcessInJob(process,job,out result)) throw new Win32Exception();
            return result;
        }
    }
}
"@
}

function Assert-R3IdentitySet($Expected, $Observed) {
    if (@($Observed).Count -ne @($Expected).Count) { throw 'Unexpected SOLIDWORKS process inventory.' }
    foreach ($item in $Expected) {
        $matches = @($Observed | Where-Object Pid -eq $item.Pid)
        if ($matches.Count -ne 1) { throw "Expected process $($item.Pid) is absent or ambiguous." }
        $actual = $matches[0]
        if ($actual.Ticks -cne $item.Ticks -or $actual.Image -ine $item.Image -or
            $actual.Version -cne $item.Version -or $actual.Session -ne $item.Session -or
            $actual.Desktop -cne $item.Desktop) {
            throw "Process identity or desktop changed for PID $($item.Pid)."
        }
    }
}

function New-R3ExternalPin([string]$Revision, [string]$Generation, [int]$Session) {
    if ($Revision -cne '34.0.0' -or $Generation -cnotmatch '^([1-9][0-9]{0,9})@([1-9][0-9]{17})$') {
        throw 'Coexistence requires 34.0.0 and an explicit existing 32.5 PID@UTC-ticks generation.'
    }
    $identity = [ordered]@{Pid=[int]$Matches[1];Ticks=$Matches[2];Session=$Session;Desktop='Default'
        Image='C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\SLDWORKS.exe';Version='32.5.0.48'}
    [pscustomobject]$identity
}

function Read-R3Process([int]$ProcessId, [switch]$Foreign) {
    $before = [SwAgent.Win32.Processes.ProcessScan]::Read($ProcessId)
    $process = Get-Process -Id $ProcessId -ErrorAction Stop
    try {
        $session = $process.SessionId
        $names = @($process.Threads | ForEach-Object {
            [R3IsolationProbe]::ThreadDesktop([uint32]$_.Id)
        } | Where-Object { $_ } | Sort-Object -Unique)
        if (!$before.Start -or !$before.ExePath -or !$before.ExeVersion -or $names.Count -ne 1 -or
            ($Foreign -and ($names[0] -cne 'Default' -or ![R3IsolationProbe]::HasDefaultWindow([uint32]$ProcessId)))) {
            throw "Cannot attest the exact process desktop and image for PID $ProcessId."
        }
        $after = [SwAgent.Win32.Processes.ProcessScan]::Read($ProcessId)
        if (![object]::Equals($before,$after)) { throw "Process generation changed during attestation: PID $ProcessId." }
        [pscustomobject]@{Pid=$ProcessId;Ticks=[string]$before.Start.UtcTicks;Image=$before.ExePath
            Version=$before.ExeVersion;Session=$session;Desktop=$names[0]}
    } finally { $process.Dispose() }
}

function Read-R3CadSet($External) {
    @(Get-Process SLDWORKS -ErrorAction SilentlyContinue | ForEach-Object {
        try { Read-R3Process $_.Id -Foreign:($_.Id -eq $External.Pid) }
        finally { $_.Dispose() }
    })
}

function Test-R3JobMember([int]$ProcessId){
    $probe=[Func[System.Runtime.InteropServices.SafeHandle,bool]]{
        param($handle)
        [R3IsolationProbe]::InJob($ProcessId,$handle)
    }
    $job.UseLaunchHandle[bool]($probe)
}

function Confirm-R3PrivateCohort($Request){
    Assert-R3IdentitySet @($external,$privateExpected) @(Read-R3CadSet $external)
    if (!(Test-R3JobMember $cad.pid) -or (Test-R3JobMember $external.Pid) -or
        [string]::IsNullOrEmpty($Request.workerGeneration) -or @($Request.processes).Count -ne 3) {
        throw 'The private job or worker generation could not be verified.'
    }
    $bridge=@($Request.processes | Where-Object Image -ceq "$case\bin\SwAgent.Bridge.exe")
    $worker=@($Request.processes | Where-Object Image -ceq "$case\bin\worker\SwAgent.Host.exe")
    $reportedCad=@($Request.processes | Where-Object Pid -eq $cad.pid)
    if($bridge.Count -ne 1 -or $worker.Count -ne 1 -or $reportedCad.Count -ne 1 -or
       $reportedCad[0].Ticks -cne $cad.ticks -or $reportedCad[0].Image -ine $target -or
       @($Request.processes.Pid | Sort-Object -Unique).Count -ne 3){
        throw 'The bridge, worker and private CAD evidence differed from the guarded cohort.'
    }
    $parent=(Get-CimInstance Win32_Process -Filter "ProcessId=$($worker[0].Pid)").ParentProcessId
    if($parent -ne $bridge[0].Pid){throw 'The attested worker does not belong to the exact private bridge.'}
    foreach($member in @($bridge[0],$worker[0])){
        $actual=Read-R3Process $member.Pid
        if($actual.Ticks -cne $member.Ticks -or $actual.Image -ine $member.Image -or
           $actual.Session -ne $external.Session -or $actual.Desktop -cne $desktop.Name -or
           !(Test-R3JobMember $member.Pid)){
            throw 'A bridge or worker escaped the verified private generation, desktop or job.'
        }
    }
}

function Read-R3Handoff {
    $path=Join-Path $case 'coexistence-request.json'
    if (!(Test-Path -LiteralPath $path)) { return }
    $request=Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    Confirm-R3PrivateCohort $request
    $approvedPath=Join-Path $case 'coexistence-verified.json'
    [ordered]@{workerGeneration=$request.workerGeneration;processes=$request.processes;external=$external
        privateCad=$privateExpected;privateJobVerified=$true} |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$approvedPath.tmp"
    Move-Item -LiteralPath "$approvedPath.tmp" -Destination $approvedPath
    Copy-Item -LiteralPath $approvedPath -Destination $archive
    $request
}

function Complete-R3Coexistence {
    try {
        $lastCad=@(Read-R3CadSet $external)
        Assert-R3IdentitySet @($external) $lastCad
        if ($proof.inputAfter -cne $before -or $procs) { throw 'Private teardown containment did not verify.' }
        if ($privateValidation) {
            foreach ($member in $privateValidation.processes) {
                if (Get-CimInstance Win32_Process -Filter "ProcessId=$($member.Pid)") {
                    $remaining=[SwAgent.Win32.Processes.ProcessScan]::Read($member.Pid)
                    if (!$remaining.Start -or [string]$remaining.Start.UtcTicks -ceq $member.Ticks) {
                        throw "The attested private PID $($member.Pid) did not prove retirement."
                    }
                }
            }
        }
        $proof.externalAfter=$lastCad[0]
        $proof.ownedProcessesGone=$true
    } catch {
        $proof.coexistenceTeardownFailure=$_.Exception.Message
        $proof.ownedProcessesGone=$false
        $proof.exit=1
    }
}
