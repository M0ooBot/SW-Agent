# Opt-in SP0 qualification with one previously running SP5 session.
# Supply -Foreign32Generation '<PID>@<UTC start ticks>' to launch-save-set.ps1.
# Process inventory is an OS snapshot checked before launch and handoff, every four
# seconds while driving, during guarded private startup, and at teardown. The bridge's singleton PID/birth allowlist
# is independent of those checks. No CAD document, COM object, or foreign window
# content is read here. Job membership uses a query-only process handle.

function Initialize-R3IsolationProbe {
    Add-Type @"
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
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

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr size, StringBuilder output,
        uint flags, uint timeout, out UIntPtr copied);

    public sealed class ModalControl {
        public readonly string ClassName;
        public readonly string Text;
        public ModalControl(string className, string text) { ClassName=className; Text=text; }
    }

    private static bool OwnedBy(IntPtr window, uint pid) {
        uint owner;
        return GetWindowThreadProcessId(window,out owner)!=0 && owner==pid;
    }

    public static ModalControl[] ImmediateModalControls(IntPtr modal, IntPtr owner, uint pid) {
        var controls = new List<ModalControl>();
        var name = new StringBuilder(64);
        if (!OwnedBy(modal,pid) || !OwnedBy(owner,pid) || GetWindow(modal,4)!=owner ||
            !IsWindowVisible(modal) || GetClassName(modal,name,name.Capacity)==0 || name.ToString()!="#32770")
            return null;

        var clock = Stopwatch.StartNew();
        var child = GetWindow(modal,5); // GW_CHILD
        var text = new StringBuilder(1024);
        for (int scanned=0; child!=IntPtr.Zero && scanned<64 && clock.ElapsedMilliseconds<250;
            ++scanned, child=GetWindow(child,2)) { // GW_HWNDNEXT
            if (!OwnedBy(child,pid) || GetAncestor(child,1)!=modal || !IsWindowVisible(child))
                continue;
            name.Clear();
            if (GetClassName(child,name,name.Capacity)==0) continue;
            var className = name.ToString();
            if (className!="Static" && className!="Button") continue;
            if (!OwnedBy(modal,pid) || GetWindow(modal,4)!=owner ||
                !OwnedBy(child,pid) || GetAncestor(child,1)!=modal) break;
            var remaining = 250-clock.ElapsedMilliseconds;
            if (remaining<=0) break;
            text.Clear();
            UIntPtr copied;
            var result = SendMessageTimeout(child,0x000D,new UIntPtr((uint)text.Capacity),text,0x22,
                (uint)Math.Min(remaining,40),out copied); // WM_GETTEXT, ABORTIFHUNG | ERRORONEXIT
            if (OwnedBy(child,pid) && GetAncestor(child,1)==modal)
                controls.Add(new ModalControl(className,result==IntPtr.Zero ? null : text.ToString()));
        }
        return OwnedBy(modal,pid) && GetWindow(modal,4)==owner && OwnedBy(owner,pid) &&
            IsWindowVisible(modal) ? controls.ToArray() : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info,
        uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    private static bool ExactModal(IntPtr modal, IntPtr owner, uint pid, IntPtr desktop) {
        uint modalPid, ownerPid;
        uint modalThread=GetWindowThreadProcessId(modal,out modalPid);
        uint ownerThread=GetWindowThreadProcessId(owner,out ownerPid);
        var name=new StringBuilder(64);
        return modalThread!=0 && ownerThread!=0 && modalPid==pid && ownerPid==pid &&
            GetAncestor(modal,2)==modal && GetWindow(modal,4)==owner && IsWindowVisible(modal) &&
            GetClassName(modal,name,name.Capacity)>0 && name.ToString()=="#32770" &&
            FoundOnDesktop(modal,owner,desktop);
    }

    private static bool FoundOnDesktop(IntPtr modal, IntPtr owner, IntPtr desktop) {
        bool foundModal=false, foundOwner=false;
        return EnumDesktopWindows(desktop,(window,state) => {
            if (window==modal) foundModal=true;
            if (window==owner) foundOwner=true;
            return true;
        },IntPtr.Zero) && foundModal && foundOwner;
    }

    private static byte[] RenderModal(IntPtr modal, IntPtr owner, uint pid, string desktop) {
        var original=GetThreadDesktop(GetCurrentThreadId());
        var target=OpenDesktop(desktop,0,false,0x0041); // Read and enumerate only.
        if (target==IntPtr.Zero) return null;
        try {
            if (!SetThreadDesktop(target) || !ExactModal(modal,owner,pid,target)) return null;
            Rect bounds;
            if (!GetWindowRect(modal,out bounds)) return null;
            int width=bounds.Right-bounds.Left, height=bounds.Bottom-bounds.Top;
            if (width<=0 || width>2048 || height<=0 || height>1600) return null;
            return RenderBitmap(modal,owner,pid,target,width,height);
        } finally {
            SetThreadDesktop(original);
            CloseDesktop(target);
        }
    }

    private static byte[] RenderBitmap(IntPtr modal, IntPtr owner, uint pid, IntPtr desktop, int width, int height) {
        var dc=CreateCompatibleDC(IntPtr.Zero);
        if (dc==IntPtr.Zero) return null;
        int rowBytes=(width*3+3)&~3;
        var info=new BitmapInfo { Size=40, Width=width, Height=height, Planes=1, BitCount=24,
            SizeImage=(uint)(rowBytes*height) };
        IntPtr pixels;
        var bitmap=CreateDIBSection(dc,ref info,0,out pixels,IntPtr.Zero,0);
        try {
            if (bitmap==IntPtr.Zero || pixels==IntPtr.Zero) return null;
            var original=SelectObject(dc,bitmap);
            if (original==IntPtr.Zero) return null;
            try {
                if (!ExactModal(modal,owner,pid,desktop) || !PrintWindow(modal,dc,0) ||
                    !ExactModal(modal,owner,pid,desktop)) return null;
                const int pixelOffset=54;
                var result=new byte[pixelOffset+(int)info.SizeImage];
                using (var writer=new BinaryWriter(new MemoryStream(result))) {
                    writer.Write((ushort)0x4d42); // BMP file signature.
                    writer.Write(result.Length);
                    writer.Write(0);
                    writer.Write(pixelOffset);
                    writer.Write(info.Size);
                    writer.Write(width);
                    writer.Write(height);
                    writer.Write(info.Planes);
                    writer.Write(info.BitCount);
                    writer.Write(info.Compression);
                    writer.Write(info.SizeImage);
                }
                Marshal.Copy(pixels,result,pixelOffset,(int)info.SizeImage);
                return result;
            } finally { SelectObject(dc,original); }
        } finally {
            if (bitmap!=IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(dc);
        }
    }

    public static byte[] CaptureModal(IntPtr modal, IntPtr owner, uint pid, string desktop) {
        byte[] image=null;
        // PrintWindow is synchronous and the recipient can stall. Only this background
        // thread owns the graphics resources. Late answers are never archived.
        var capture=new Thread(() => {
            try { image=RenderModal(modal,owner,pid,desktop); }
            catch (Exception) { } // Best effort. Keep the independently captured modal metadata.
        }) { IsBackground=true };
        capture.Start();
        return capture.Join(600) ? image : null;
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

function Read-R3ThreadDesktops([int]$ProcessId) {
    $process = Get-Process -Id $ProcessId -ErrorAction Stop
    try {
        $process.Threads | ForEach-Object {
            [R3IsolationProbe]::ThreadDesktop([uint32]$_.Id)
        } | Where-Object { $_ } | Sort-Object -CaseSensitive -Unique
    } finally { $process.Dispose() }
}

function Read-R3ProcessBirth([int]$ProcessId) {
    $process = Get-Process -Id $ProcessId -ErrorAction Stop
    try { [string]$process.StartTime.ToUniversalTime().Ticks } finally { $process.Dispose() }
}

function Read-R3PrivateThreadDesktops([int[]]$ProcessIds, [int]$TimeoutMilliseconds = 8000) {
    # A process born on the private desktop can read thread desktop names that
    # GetThreadDesktop refuses from the launcher on Default, even for the same HWND.
    $outputPath = Join-Path "$script:case\t" ("r3-desktops-" + [guid]::NewGuid().ToString('N') + '.json')
    $shell = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $outputLiteral = $outputPath.Replace("'", "''")
    $probeCode = @"
`$ErrorActionPreference='Stop'
function Initialize-R3IsolationProbe { ${function:Initialize-R3IsolationProbe}
}
function Read-R3ProcessBirth { ${function:Read-R3ProcessBirth}
}
function Read-R3ThreadDesktops { ${function:Read-R3ThreadDesktops}
}
try {
    Initialize-R3IsolationProbe
    `$rows=@(foreach(`$processId in @($($ProcessIds -join ','))) {
        `$birth=Read-R3ProcessBirth `$processId
        `$names=@(Read-R3ThreadDesktops `$processId)
        if ((Read-R3ProcessBirth `$processId) -cne `$birth) { throw 'Process generation changed in private observation.' }
        @{Pid=`$processId;Ticks=`$birth;Desktops=`$names}
    })
    `$result=@{Processes=`$rows}
} catch {
    `$result=@{Failure=`$_.Exception.Message}
}
ConvertTo-Json -InputObject `$result -Depth 5 | Set-Content -LiteralPath '$outputLiteral' -Encoding UTF8
"@
    $probePath=[IO.Path]::ChangeExtension($outputPath,'.ps1')
    $observer=$null
    try {
        Set-Content -LiteralPath $probePath -Value $probeCode -Encoding utf8BOM
        $observer=OwnedStart $shell ('"'+$shell+'" -NoProfile -NonInteractive -File "'+$probePath+'"')
        if (!$observer.process.WaitForExit($TimeoutMilliseconds)) {
            throw 'The job-owned private desktop observer timed out.'
        }
        if ($observer.process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $outputPath -PathType Leaf)) {
            throw "The job-owned private desktop observer failed (exit $($observer.process.ExitCode))."
        }
        $result = Get-Content -Raw -LiteralPath $outputPath | ConvertFrom-Json
        if ($result.Failure) { throw "Private desktop observation failed: $($result.Failure)" }
        $rows = @($result.Processes)
        if ($rows.Count -ne $ProcessIds.Count -or (Compare-Object $ProcessIds $rows.Pid)) {
            throw 'The private desktop observer returned an unexpected process inventory.'
        }
        $rows
    } finally {
        if ($observer) { $observer.process.Dispose() }
        Remove-Item -LiteralPath $probePath -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $outputPath) { Remove-Item -LiteralPath $outputPath }
    }
}

function Read-R3Process([int]$ProcessId, [switch]$Foreign, $ExpectedPrivate, [switch]$StartupPending,
    $PrivateObservation, [int]$ObserverTimeoutMilliseconds = 8000) {
    $identityBefore = [SwAgent.Win32.Processes.ProcessScan]::Read($ProcessId)
    $process = Get-Process -Id $ProcessId -ErrorAction Stop
    try {
        $session = $process.SessionId
        $names = @(Read-R3ThreadDesktops $ProcessId)
        $hasDefaultWindow = [R3IsolationProbe]::HasDefaultWindow([uint32]$ProcessId)
        if ($ExpectedPrivate -and (!$StartupPending -or $PrivateObservation)) {
            if (!$PrivateObservation) {
                $PrivateObservation = Read-R3PrivateThreadDesktops @($ProcessId) $ObserverTimeoutMilliseconds
            }
            if ($PrivateObservation.Pid -ne $ProcessId -or $PrivateObservation.Ticks -cne [string]$identityBefore.Start.UtcTicks) {
                throw "The private desktop observer attested a different process generation for PID $ProcessId."
            }
            $names = @($names + @($PrivateObservation.Desktops) | Where-Object { $_ } |
                Sort-Object -CaseSensitive -Unique)
        }
        $identityAfter = [SwAgent.Win32.Processes.ProcessScan]::Read($ProcessId)
        if (![object]::Equals($identityBefore,$identityAfter)) { throw "Process generation changed during attestation: PID $ProcessId." }

        $missing = @(
            if (!$identityBefore.Start) { 'birth time' }
            if (!$identityBefore.ExePath) { 'image path' }
            if (!$identityBefore.ExeVersion) { 'image version' }
        )
        $wrongDesktop = $names.Count -gt 1 -or ($names.Count -eq 1 -and
            (($Foreign -and $names[0] -cne 'Default') -or
            ($ExpectedPrivate -and $names[0] -cne $ExpectedPrivate.Desktop))) -or
            ($ExpectedPrivate -and $hasDefaultWindow)
        if ($missing -or $wrongDesktop) {
            $identityEvidence = if ($missing) { "missing $($missing -join ', ')" } else { 'available' }
            $desktopEvidence = if ($wrongDesktop) {
                "unexpected (named threads='$($names -join ', ')', Default window=$hasDefaultWindow)"
            } elseif (!$names) { 'missing' } else { "observed ($($names[0]))" }
            throw "Cannot attest PID ${ProcessId}: identity $identityEvidence; desktop evidence $desktopEvidence."
        }

        $identity = [pscustomobject]@{Pid=$ProcessId;Ticks=[string]$identityBefore.Start.UtcTicks;Image=$identityBefore.ExePath
            Version=$identityBefore.ExeVersion;Session=$session;Desktop=$names[0]}
        if ($ExpectedPrivate) {
            $mismatch = @(
                if ($identity.Ticks -cne $ExpectedPrivate.Ticks) { 'birth time' }
                if ($identity.Image -ine $ExpectedPrivate.Image) { 'image path' }
                if ($ExpectedPrivate.Version -and $identity.Version -cne $ExpectedPrivate.Version) { 'image version' }
                if ($identity.Session -ne $ExpectedPrivate.Session) { 'session' }
            )
            if ($mismatch) { throw "Private identity differed for PID ${ProcessId}: $($mismatch -join ', ')." }
        }
        if ($Foreign -and !$hasDefaultWindow) {
            throw "No Default desktop window for the pinned foreign PID $ProcessId."
        }
        if (!$names -and !$StartupPending) { throw "No thread desktop evidence for PID $ProcessId." }
        $identity
    } finally { $process.Dispose() }
}

function Read-R3CadSet($External, $PrivateExpected, $PrivateObservation) {
    @(Get-Process SLDWORKS -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            if ($PrivateExpected -and $_.Id -eq $PrivateExpected.Pid) {
                Read-R3Process $_.Id -ExpectedPrivate $PrivateExpected -PrivateObservation $PrivateObservation
            } else {
                Read-R3Process $_.Id -Foreign:($_.Id -eq $External.Pid)
            }
        } finally { $_.Dispose() }
    })
}

function Test-R3JobMember([int]$ProcessId){
    $probe=[Func[System.Runtime.InteropServices.SafeHandle,bool]]{
        param($handle)
        [R3IsolationProbe]::InJob($ProcessId,$handle)
    }
    $script:job.UseLaunchHandle[bool]($probe)
}

function Read-R3StartupCohort($External, $PrivateExpected, $PrivateObservation) {
    $processes = @(Get-Process SLDWORKS -ErrorAction SilentlyContinue)
    try {
        if ($processes.Count -ne 2 -or $External.Pid -notin $processes.Id -or
            $PrivateExpected.Pid -notin $processes.Id) {
            throw 'Unexpected SOLIDWORKS process inventory during private startup.'
        }
        Assert-R3IdentitySet @($External) @(Read-R3Process $External.Pid -Foreign)
        Read-R3Process $PrivateExpected.Pid -ExpectedPrivate $PrivateExpected -StartupPending -PrivateObservation $PrivateObservation
    } finally {
        foreach ($process in $processes) { $process.Dispose() }
    }
}

function Read-R3StartupModalEvidence($Cad, $PrivateExpected, $Desktop, [string]$InputBefore, [Collections.Generic.HashSet[long]]$CaptureAttempted) {
    if ($Cad.process.HasExited -or [SwAgent.Win32.Windows.PrivateDesktop]::InputName() -cne $InputBefore -or
        $Desktop.Name -ceq $InputBefore -or $Desktop.Name -cne $PrivateExpected.Desktop -or
        !(Test-R3JobMember $PrivateExpected.Pid)) { return }

    $identity = [SwAgent.Win32.Processes.ProcessScan]::Read($PrivateExpected.Pid)
    if ($identity.Pid -ne $Cad.pid -or [string]$identity.Start.UtcTicks -cne $PrivateExpected.Ticks -or
        $identity.ExePath -ine $PrivateExpected.Image -or $identity.ExeVersion -cne $PrivateExpected.Version -or
        $Cad.process.SessionId -ne $PrivateExpected.Session) { return }

    $modals = @($Desktop.Windows() | Where-Object {
        $_.Pid -eq $PrivateExpected.Pid -and $_.Visible -and $_.ClassName -ceq '#32770' -and $_.Owner -ne [IntPtr]::Zero
    } | Select-Object -First 2)
    $evidence = @(foreach ($modal in $modals) {
        $controls = [R3IsolationProbe]::ImmediateModalControls($modal.Hwnd,$modal.Owner,[uint32]$PrivateExpected.Pid)
        if ($null -ne $controls) {
            $bitmap=$null
            if ($null -ne $CaptureAttempted -and $CaptureAttempted.Count -lt 2 -and $CaptureAttempted.Add($modal.Hwnd.ToInt64())) {
                $bitmap=[R3IsolationProbe]::CaptureModal($modal.Hwnd,$modal.Owner,[uint32]$PrivateExpected.Pid,$Desktop.Name)
            }
            [ordered]@{hwnd=$modal.Hwnd.ToInt64();owner=$modal.Owner.ToInt64();controls=$controls;bitmap=$bitmap}
        }
    })
    if (!$Cad.process.HasExited -and (Test-R3JobMember $PrivateExpected.Pid) -and
        [SwAgent.Win32.Windows.PrivateDesktop]::InputName() -ceq $InputBefore -and
        [object]::Equals($identity,[SwAgent.Win32.Processes.ProcessScan]::Read($PrivateExpected.Pid))) {
        $evidence
    }
}

function Write-R3StartupModalSample($Cad, $PrivateExpected, $Desktop, [string]$InputBefore,
    [Collections.Generic.HashSet[long]]$CaptureAttempted, [string]$Archive, [ref]$LastState) {
    # The controller records its attached status before any fixture work. Check
    # again after capture in case the worker attached while PrintWindow was running.
    $statusPath=Join-Path $Archive 'status.json'
    if (Test-Path -LiteralPath $statusPath) { return }
    try {
        $modals=@(Read-R3StartupModalEvidence $Cad $PrivateExpected $Desktop $InputBefore $CaptureAttempted)
        if (!$modals.Count -or (Test-Path -LiteralPath $statusPath)) { return }
        $state=ConvertTo-Json -InputObject @($modals | ForEach-Object {
            [ordered]@{hwnd=$_.hwnd;owner=$_.owner;controls=$_.controls}
        }) -Depth 5 -Compress
        if ($state -ceq $LastState.Value) { return }

        foreach ($modal in $modals) {
            if ($modal.bitmap) {
                $name="cad-startup-modal-$($modal.hwnd).bmp"
                try {
                    [IO.File]::WriteAllBytes((Join-Path $Archive $name),$modal.bitmap)
                    $modal.bitmapFile=$name
                } catch {
                    $modal.bitmapFailure=$_.Exception.Message
                }
            }
            $modal.Remove('bitmap')
        }
        [ordered]@{observedUtc=[DateTimeOffset]::UtcNow.ToString('O');pid=$Cad.pid;startedTicks=$Cad.ticks;
            desktop=$Desktop.StartupName;modals=$modals} |
            ConvertTo-Json -Depth 6 -Compress | Add-Content -LiteralPath (Join-Path $Archive 'cad-startup-modals.jsonl')
        $LastState.Value=$state
    } catch {
        Write-Warning "Startup modal diagnostic could not be recorded: $($_.Exception.Message)"
    }
}

function Assert-R3StartupContainment($Cad, $External, $Desktop, [string]$InputBefore) {
    if ([SwAgent.Win32.Windows.PrivateDesktop]::InputName() -cne $InputBefore -or
        $Desktop.Name -ceq $InputBefore) { throw 'The input desktop changed during private startup.' }
    if ($Cad.process.HasExited) { throw "Private CAD exited during startup ($($Cad.process.ExitCode))." }
    if (!(Test-R3JobMember $Cad.pid) -or (Test-R3JobMember $External.Pid)) {
        throw 'The private or foreign job membership differed during private startup.'
    }
    if ((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory -lt 3GB/1KB) {
        throw 'Free memory became tight during private startup.'
    }
}

function Wait-R3PrivateDesktop($Cad, $External, $PrivateExpected, $Desktop, [string]$InputBefore,
    [int]$TimeoutMilliseconds = 30000) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Assert-R3StartupContainment $Cad $External $Desktop $InputBefore
        $identity = Read-R3StartupCohort $External $PrivateExpected
        $hasPrivateWindow = @($Desktop.Windows() | Where-Object Pid -eq $PrivateExpected.Pid).Count -gt 0
        $remaining = $TimeoutMilliseconds - $clock.ElapsedMilliseconds
        if ($hasPrivateWindow -and $remaining -gt 0) {
            # Allow missing thread evidence only during startup. Conflicting names
            # immediately fail in either observation context.
            $observation = Read-R3PrivateThreadDesktops @($PrivateExpected.Pid) ([int][Math]::Min(8000, $remaining))
            Assert-R3StartupContainment $Cad $External $Desktop $InputBefore
            $identity = Read-R3StartupCohort $External $PrivateExpected $observation
            $hasPrivateWindow = @($Desktop.Windows() | Where-Object Pid -eq $PrivateExpected.Pid).Count -gt 0
            if ($identity.Desktop -and $hasPrivateWindow -and $clock.ElapsedMilliseconds -le $TimeoutMilliseconds) {
                Assert-R3IdentitySet @($PrivateExpected) @($identity)
                return [ordered]@{elapsedMilliseconds=$clock.ElapsedMilliseconds;privateCad=$identity}
            }
        }
        $remaining = $TimeoutMilliseconds - $clock.ElapsedMilliseconds
        if ($remaining -gt 0) { Start-Sleep -Milliseconds ([Math]::Min(250, $remaining)) }
    } while ($clock.ElapsedMilliseconds -lt $TimeoutMilliseconds)
    $threadState = if ($identity.Desktop) { 'observed' } else { 'missing' }
    throw "Private desktop evidence timed out for PID $($PrivateExpected.Pid): named thread desktop $threadState, private top-level window observed=$hasPrivateWindow."
}

function Confirm-R3PrivateCohort($Request){
    if ([string]::IsNullOrEmpty($Request.workerGeneration) -or @($Request.processes).Count -ne 3) {
        throw 'The private worker generation could not be verified.'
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
    $members = @($cad.pid,$bridge[0].Pid,$worker[0].Pid)
    foreach ($memberId in $members) {
        if (!(Test-R3JobMember $memberId)) { throw "Process $memberId is outside the private job." }
    }
    $observed = @(Read-R3PrivateThreadDesktops $members)
    foreach ($member in @($bridge[0],$worker[0])) {
        $expected = [pscustomobject]@{Ticks=$member.Ticks;Image=$member.Image;Session=$external.Session;Desktop=$desktop.Name}
        $null = Read-R3Process $member.Pid -ExpectedPrivate $expected -PrivateObservation ($observed | Where-Object Pid -eq $member.Pid)
        if (!(Test-R3JobMember $member.Pid)) { throw "Process $($member.Pid) is outside the private job." }
    }
    $current = @(Read-R3CadSet $external $privateExpected ($observed | Where-Object Pid -eq $cad.pid))
    Assert-R3IdentitySet @($external,$privateExpected) $current
    Assert-R3StartupContainment $cad $external $desktop $before
    $current
}

function Read-R3Handoff {
    $path=Join-Path $case 'coexistence-request.json'
    if (!(Test-Path -LiteralPath $path)) { return }
    $request=Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
    $null = Confirm-R3PrivateCohort $request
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
