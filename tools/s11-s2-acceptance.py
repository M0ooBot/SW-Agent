#!/usr/bin/env python3
r"""SPEC/11 S2 acceptance (unrestricted snippet and Auto approval skip) through a test-instance installed MCP path.

Starts a disposable SolidWorks of the given year, copies disposable fixtures under C:\SwAgentSpikes\s11s2, starts the
installed test-instance bridge pinned to that process (--sw-pid, --test-allow) and drives it through the installed shim.
Writes every answer to evidence.jsonl in the run folder. Never touches the production install or another SolidWorks.

  python3 tools/s11-s2-acceptance.py 2026 --fixtures 'C:\SwAgentSpikes\spec11\fixtures\<run>\s0b'
"""

import argparse
import hashlib
import json
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, run
from threading import Thread
from time import monotonic, sleep, strftime

POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command"]
SOLIDWORKS = {
    "2026": r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\SLDWORKS.exe",
    "2024": r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\SLDWORKS.exe",
}
CASES = ["auto_unrestricted_basic", "auto_unrestricted_floor", "auto_approval_skip", "auto_unrestricted_interrupted", "guarded_unrestricted"]
# SC_MONITORPOWER -1 turns a display that already timed out back on: SolidWorks does not finish starting while it is off.
MONITOR_ON = ("Add-Type -Namespace W7 -Name S -MemberDefinition '[DllImport(\"user32.dll\")] public static extern System.IntPtr SendMessageTimeout("
              "System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l, uint f, uint t, out System.IntPtr r);'; $r = [IntPtr]::Zero; "
              "[void][W7.S]::SendMessageTimeout([IntPtr]0xffff, 0x0112, [IntPtr]0xF170, [IntPtr](-1), 2, 2000, [ref]$r)")
KEEP_AWAKE = """Add-Type -Namespace W -Name P -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);'
while ($true) { [void][W.P]::SetThreadExecutionState(0x80000003); Start-Sleep -Seconds 30 }
"""

class Failed(Exception):
    pass


def ps(script, timeout=300):
    result = run([*POWERSHELL, script], capture_output=True, text=True, timeout=timeout)
    if result.returncode != 0:
        raise Failed(f"PowerShell failed ({result.returncode}): {result.stderr.strip() or result.stdout.strip()}")
    return result.stdout.strip()


def wsl(path):
    return run(["wslpath", "-u", path], capture_output=True, text=True, check=True).stdout.strip()


def require(condition, message, evidence=None):
    if not condition:
        raise Failed(message + ("" if evidence is None else ": " + json.dumps(evidence)[:4000]))


class Shim:
    """One MCP session through the installed shim."""

    def __init__(self, shim, instance):
        self.shim_process = Popen([shim, "--instance", instance, "--caller", "windows"],
                                  stdin=PIPE, stdout=PIPE, text=True, encoding="utf-8")
        self.output = Queue()
        self.sequence = 0

        def read():
            for line in self.shim_process.stdout:
                self.output.put(json.loads(line))
            self.output.put(None)

        Thread(target=read, daemon=True).start()
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={}, clientInfo=dict(name="S11S2Acceptance", version="1")))
        self.shim_process.stdin.write(json.dumps(dict(jsonrpc="2.0", method="notifications/initialized", params={})) + "\n")
        self.shim_process.stdin.flush()

    def rpc(self, method, params, timeout=180):
        self.sequence += 1
        self.shim_process.stdin.write(json.dumps(dict(jsonrpc="2.0", id=self.sequence, method=method, params=params)) + "\n")
        self.shim_process.stdin.flush()
        deadline = monotonic() + timeout
        while True:
            try:
                reply = self.output.get(timeout=max(0.1, deadline - monotonic()))
            except Empty as error:
                raise Failed(f"{method} timed out") from error
            if reply is None:
                raise Failed(f"The shim exited during {method}")
            if reply.get("id") == self.sequence:
                if "error" in reply:
                    raise Failed(f"{method}: {reply['error']}")
                return reply["result"]

    def call(self, name, timeout=300, **arguments):
        deadline = monotonic() + timeout
        result = self.rpc("tools/call", dict(name=name, arguments=arguments), timeout=timeout)
        payload = json.loads(result["content"][0]["text"])
        while payload.get("pending"):
            if monotonic() > deadline:
                raise Failed(f"{name} did not finish")
            result = self.rpc("tools/call", dict(name="sw_change", arguments=dict(id=payload["id"], waitSeconds=10)))
            payload = json.loads(result["content"][0]["text"])
        return payload

    def close(self):
        self.shim_process.stdin.close()
        self.shim_process.wait(timeout=15)


class Run:
    def __init__(self, args):
        self.args = args
        self.local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.instance = args.instance
        self.app = wsl(self.local + rf"\SwAgent-{self.instance}\app")
        self.data = self.local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        self.folder = rf"C:\SwAgentSpikes\s11s2\{strftime('%Y%m%d-%H%M%S')}-{args.year}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.bridge = None
        self.client = None
        self.sw = None
        self.stopping = True
        self.answered = []
        self.awake = None
        self.results = {}

    def record(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False)
        self.evidence.write(line + "\n")
        self.evidence.flush()
        print(line[:600], flush=True)

    # The laptop sleeps when the display times out; hold the display and system on for the run.
    def keep_awake(self):
        Path(wsl(self.folder) + "/keep-awake.ps1").write_text(KEEP_AWAKE, encoding="utf-8")
        self.awake = int(ps("(Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList "
                            f"'-NoProfile','-ExecutionPolicy','Bypass','-File','{self.folder}\\keep-awake.ps1').Id"))
        ps(MONITOR_ON)
        self.record("keepAwake.started", pid=self.awake)

    def start_solidworks(self):
        exe = SOLIDWORKS[self.args.year]
        # Created through WMI with the install folder as working directory, as the S1c tooling does: a process started from a
        # WSL-launched PowerShell stays in the interop job and its SolidWorks never finishes starting.
        folder = exe.rsplit("\\", 1)[0]
        created = json.loads(ps(f"$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{ CommandLine = '\"{exe}\"'; "
                                f"CurrentDirectory = '{folder}' }}; $p = Get-Process -Id $r.ProcessId; "
                                "ConvertTo-Json -Compress @{ pid = $r.ProcessId; ticks = $p.StartTime.ToUniversalTime().Ticks }"))
        pid, ticks = created["pid"], created["ticks"]
        self.sw = (pid, ticks)
        self.record("solidworks.started", year=self.args.year, pid=pid, ticks=ticks, exe=exe)
        self.watch_boxes()

    def set_mode(self, mode):
        answer = json.loads(ps(SET_MODE.replace("INSTANCE", self.instance).replace("MODE", mode)))
        self.record("safetyMode.set", mode=mode, answer=answer)
        require(answer.get("ok"), "The safety-mode test command failed", answer)
        status = self.call("sw_status")
        require(status["safetyMode"]["mode"] == mode, "The bridge did not take the mode", status["safetyMode"])
        return status

    def start_bridge(self, mode):
        pid, ticks = self.sw
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-headless", "--test-commands",
                             "--sw-pid", str(pid), "--test-allow", f"{pid}@{ticks}"], stdin=PIPE, cwd=self.app)
        sleep(1.5)
        self.open_shim()
        deadline = monotonic() + 600
        while monotonic() < deadline:
            status = self.call("sw_status")
            solidworks = status.get("solidWorks") or {}
            if status.get("state") == "ready" and solidworks.get("pid") == pid:
                self.record("bridge.attached", revision=solidworks.get("revision"), safetyMode=status.get("safetyMode"))
                return self.set_mode(mode)
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def watch_boxes(self):
        self.answered = []

        def loop():
            while self.sw and not self.stopping:
                try:
                    self.acknowledge_startup_boxes()
                except Failed:
                    pass
                sleep(2)

        self.stopping = False
        Thread(target=loop, daemon=True).start()

    def acknowledge_startup_boxes(self):
        text = ps(ACKNOWLEDGE.replace("PID", str(self.sw[0])))
        if text:
            boxes = json.loads(text)
            # Unknown boxes are only reported (some #32770 windows are SolidWorks' own panels, not prompts); a prompt that holds
            # the start shows up as a failed attach.
            if boxes != getattr(self, "last_boxes", None):
                self.record("solidworks.startupBoxes", boxes=boxes)
                self.answered += [box for box in boxes if box["acknowledged"]]
            self.last_boxes = boxes

    def stop_bridge(self):
        if self.client:
            self.client.close()
            self.client = None
        if self.bridge:
            ps("$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; "
               f"$quit = [Threading.EventWaitHandle]::OpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{self.instance}'); "
               "try { [void]$quit.Set() } finally { $quit.Dispose() }")
            self.bridge.wait(timeout=60)
            self.bridge = None

    def open_shim(self):
        self.client = Shim(self.shim, self.instance)

    def call(self, name, timeout=300, **arguments):
        return self.client.call(name, timeout=timeout, **arguments)

    def snippet(self, label, code, targets=(), params=None, output=None, timeout=600):
        arguments = dict(code=code, purpose=f"SPEC/11 S2 acceptance: {label}.", effects="unrestricted", targets=list(targets), params=params or {})
        if output:
            arguments["outputFolder"] = output
        result = self.call("sw_run_snippet", timeout=timeout, **arguments)
        self.record("snippet", label=label, result=result)
        return result

    def alive(self):
        return ps(f"[bool](Get-Process -Id {self.sw[0]} -ErrorAction SilentlyContinue)") == "True"

    def application_errors(self):
        pid, ticks = self.sw
        script = (f"$since = [DateTime]::new({ticks}, 'Utc').ToLocalTime(); "
                  "Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='Application Error','Application Hang'; StartTime=$since} -ErrorAction SilentlyContinue | "
                  f"Where-Object {{ $_.Message -match 'SLDWORKS' -and $_.Message -match '0x{pid:x}' }} | ForEach-Object {{ $_.TimeCreated.ToString('o') + ' ' + $_.Id }}; exit 0")
        return [line for line in ps(script).splitlines() if line.strip()]

    # Visible dialogs (#32770) of the disposable SolidWorks: a rollback-state message would show here.
    def dialogs(self):
        script = DIALOGS.replace("PID", str(self.sw[0]))
        text = ps(script)
        return [] if not text else (json.loads(text) if text.startswith("[") else [json.loads(text)])

    def bridge_log_dialogs(self):
        logs = Path(wsl(self.data)) / "logs"
        hits = []
        for log in (logs.rglob("*.log*") if logs.is_dir() else []):
            try:
                hits += [line for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if "watchdog.dialogText" in line]
            except OSError:
                pass
        return hits

    def kill_worker(self):
        return ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe'\" | "
                  f"Where-Object {{ $_.CommandLine -match '{self.instance}' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force; $_.ProcessId }}")

    def sha(self, windows_path):
        return hashlib.sha256(Path(wsl(windows_path)).read_bytes()).hexdigest()

    def close(self):
        self.stopping = True
        try:
            self.stop_bridge()
        except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
            self.record("cleanup.bridgeStopFailed", error=str(error))
        if self.sw and not self.args.keep_solidworks:
            ps(f"Stop-Process -Id {self.sw[0]} -Force -ErrorAction SilentlyContinue")
            self.record("solidworks.stopped", pid=self.sw[0])
        if self.awake:
            ps(f"Stop-Process -Id {self.awake} -Force -ErrorAction SilentlyContinue")
            self.record("keepAwake.stopped")
        self.evidence.close()


DIALOGS = r"""
Add-Type -Namespace W -Name D -MemberDefinition @'
public delegate bool Cb(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
$found = New-Object System.Collections.ArrayList
$cb = [W.D+Cb]{ param($h, $l)
  $p = 0; [void][W.D]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq PID -and [W.D]::IsWindowVisible($h)) {
    $c = New-Object System.Text.StringBuilder 256; [void][W.D]::GetClassName($h, $c, 256)
    if ($c.ToString() -eq '#32770') { $t = New-Object System.Text.StringBuilder 512; [void][W.D]::GetWindowText($h, $t, 512); [void]$found.Add($t.ToString()) }
  }
  return $true }
[void][W.D]::EnumWindows($cb, [IntPtr]::Zero)
if ($found.Count -gt 0) { ConvertTo-Json -InputObject @($found) -Compress }
"""

# Single-OK start-up boxes of a SolidWorks this runner started (SPEC/11 §14 lets SW-Agent's own tooling acknowledge
# these on its own processes): the journal box a second session shows, and the toolbar message. Anything else is reported.
# A thread runs this every two seconds for the whole run; what it answered is in the evidence (solidworks.startupBoxes).
ACKNOWLEDGE = r"""
Add-Type -Namespace WA -Name D -MemberDefinition @'
public delegate bool Cb(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumChildWindows(System.IntPtr p, Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr SendMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
function Text($h) { $t = New-Object System.Text.StringBuilder 2048; [void][WA.D]::GetWindowText($h, $t, 2048); $t.ToString() }
function Class($h) { $c = New-Object System.Text.StringBuilder 256; [void][WA.D]::GetClassName($h, $c, 256); $c.ToString() }
$boxes = New-Object System.Collections.ArrayList
$cb = [WA.D+Cb]{ param($h, $l)
  $p = 0; [void][WA.D]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq PID -and [WA.D]::IsWindowVisible($h) -and (Class $h) -eq '#32770') { [void]$boxes.Add($h) }
  return $true }
[void][WA.D]::EnumWindows($cb, [IntPtr]::Zero)
$out = New-Object System.Collections.ArrayList
foreach ($box in $boxes) {
  $buttons = New-Object System.Collections.ArrayList; $texts = New-Object System.Collections.ArrayList
  $kids = [WA.D+Cb]{ param($h, $l)
    if ([WA.D]::IsWindowVisible($h)) { if ((Class $h) -eq 'Button') { [void]$buttons.Add($h) } elseif ((Text $h).Length -gt 0) { [void]$texts.Add((Text $h)) } }
    return $true }
  [void][WA.D]::EnumChildWindows($box, $kids, [IntPtr]::Zero)
  $message = ($texts -join ' ')
  $known = $message -match 'A journal file could not be created|Toolbar information is inconsistent'
  $acknowledged = $false
  if ($known -and $buttons.Count -eq 1 -and (Text $buttons[0]) -eq 'OK') { [void][WA.D]::SendMessage($buttons[0], 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero); $acknowledged = $true }
  # 2026's CAM add-in asks before a dirty document closes; the user's answer here is No (the live copy keeps the state).
  $no = @($buttons | Where-Object { (Text $_) -eq '&No' })
  if ((Text $box) -eq 'SOLIDWORKS CAM Warning' -and $message -match '^Save changes to ' -and $no.Count -eq 1) { [void][WA.D]::SendMessage($no[0], 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero); $acknowledged = $true }
  [void]$out.Add(@{ caption = (Text $box); text = $message; buttons = @($buttons | ForEach-Object { Text $_ }); acknowledged = $acknowledged })
}
if ($out.Count -gt 0) { ConvertTo-Json -InputObject @($out) -Compress -Depth 4 }
"""

# The Debug test command safety-mode (SPEC/11 §5.1 item 8) over the instance's agent pipe, as the tray would set the mode.
SET_MODE = r"""
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-INSTANCE", 'InOut', 'Asynchronous')
$pipe.Connect(5000)
$utf8 = New-Object System.Text.UTF8Encoding $false
$reader = [IO.StreamReader]::new($pipe)
function Send($line) { $bytes = $utf8.GetBytes($line + [char]10); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush() }
Send ((@{ role = 'test'; protocol = 2; client = 'S11S2Acceptance'; sessionId = [Guid]::NewGuid().ToString() }) | ConvertTo-Json -Compress)
[void]$reader.ReadLine()
Send 'safety-mode MODE'
$reader.ReadLine()
$pipe.Dispose()
"""

OPEN = r'''
int errors = 0, warnings = 0;
var path = ctx.Params.GetString("path");
var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
var doc = ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"OpenDoc6 failed ({errors}).");
ctx.SetResult(new { title = doc.GetTitle(), errors, warnings });
'''

ADD_COMPONENT = r'''
int errors = 0, warnings = 0;
var part = ctx.Params.GetString("part");
var opened = ctx.Sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("The second part did not open.");
var assembly = (AssemblyDoc)ctx.Document!;
ctx.Sw.ActivateDoc3(((ModelDoc2)assembly).GetTitle(), true, 0, ref errors);
var component = assembly.AddComponent5(part, 0, "", false, "", 0.1, 0, 0) ?? throw new InvalidOperationException("AddComponent5 added nothing.");
// The part stays open: closing it would let 2026's CAM add-in ask whether to save it (a modal SW-Agent reports, never answers).
var doc = (ModelDoc2)assembly;
doc.EditRebuild3();
var saved = doc.Save3(1, ref errors, ref warnings);
ctx.SetResult(new { component = component.Name2, saved, errors, components = ((object[])assembly.GetComponents(true)).Length });
'''

# The #12 case: an existing driving sketch dimension of a part the open assembly loads hidden.
SKETCH_DIMENSION = r'''
var doc = ctx.Document ?? throw new InvalidOperationException("The hidden part is not open.");
Dimension? found = null;
string? name = null, owner = null;
// Absorbed sketches are sub-features of the feature that consumes them.
var features = new List<Feature>();
for (var feature = (Feature)doc.FirstFeature(); feature != null; feature = (Feature)feature.GetNextFeature())
{
    features.Add(feature);
    for (var sub = (Feature?)feature.GetFirstSubFeature(); sub != null; sub = (Feature?)sub.GetNextSubFeature()) features.Add(sub);
}
// A sketch dimension first (the #12 report), else the first driving dimension of any feature; the result says which.
foreach (var sketchOnly in new[] { true, false })
{
    foreach (var feature in features)
    {
        if (sketchOnly && feature.GetTypeName2() != "ProfileFeature") continue;
        var display = (DisplayDimension?)feature.GetFirstDisplayDimension();
        if (display == null) continue;
        found = display.GetDimension2(0);
        name = found.FullName;
        owner = feature.Name + ":" + feature.GetTypeName2();
        break;
    }
    if (found != null) break;
}
if (found == null) throw new InvalidOperationException("No dimension in " + string.Join(", ", features.Where(f => !f.GetTypeName2().EndsWith("Folder")).Select(f => f.Name + ":" + f.GetTypeName2())));
var before = found.SystemValue;
found.SystemValue = before + 0.002;
var rebuilt = doc.EditRebuild3();
ctx.SetResult(new { name, owner, before, after = found.SystemValue, rebuilt, visible = doc.Visible });
'''

FIRST_DIMENSION = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
for (var feature = (Feature)doc.FirstFeature(); feature != null; feature = (Feature)feature.GetNextFeature())
{
    var display = (DisplayDimension?)feature.GetFirstDisplayDimension();
    if (display != null) { ctx.SetResult(display.GetDimension2(0).FullName); return; }
}
throw new InvalidOperationException("No dimension.");
'''

DIRTY = r'''
var doc = ctx.Document!;
var dimension = (Dimension)doc.Parameter(ctx.Params.GetString("dimension"));
var before = dimension.SystemValue;
dimension.SystemValue = before + 0.004;
doc.EditRebuild3();
ctx.SetResult(new { before, after = dimension.SystemValue, dirty = doc.GetSaveFlag() });
'''

SAVE_THEN_CLOSE = r'''
int errors = 0, warnings = 0;
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path")) ?? throw new InvalidOperationException("The bystander is not open.");
var title = doc.GetTitle();
var saved = doc.Save3(1, ref errors, ref warnings);
var stillDirty = doc.GetSaveFlag();
ctx.Sw.CloseDoc(title);
ctx.SetResult(new { saved, errors, warnings, stillDirty });
'''

READ_COPY = r'''
int errors = 0, warnings = 0;
var doc = ctx.Sw.OpenDoc6(ctx.Params.GetString("copy"), 1, 3, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The copy did not open ({errors}).");
var value = ((Dimension)doc.Parameter(ctx.Params.GetString("dimension"))).SystemValue;
var title = doc.GetTitle();
ctx.Sw.CloseDoc(title);
ctx.SetResult(new { value, title });
'''

SPIN = r'''
var until = DateTime.UtcNow.AddSeconds(ctx.Params.GetInt("seconds"));
var turns = 0;
while (DateTime.UtcNow < until) { turns++; _ = ctx.Sw.RevisionNumber(); }
ctx.SetResult(turns);
'''


def agent(r, label, code, **arguments):
    result = r.call("sw_run_snippet", code=code, purpose=f"SPEC/11 S2 acceptance: {label}.", writeContract="agent-v1",
                    recoveryPolicy="agent-managed", **arguments)
    r.record("agent", label=label, result=result)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("year", choices=sorted(SOLIDWORKS))
    parser.add_argument("--fixtures", required=True, help="Windows folder with veto-a/b/c.SLDPRT and veto-asm.SLDASM saved by 2024")
    parser.add_argument("--instance", default="s11s2")
    parser.add_argument("--cases", nargs="*", default=CASES)
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    r = Run(args)
    try:
        r.keep_awake()
        ps(f"Copy-Item -Path '{args.fixtures}\\veto-*.SLD*' -Destination '{r.folder}'")
        files = {name: rf"{r.folder}\{name}" for name in ("veto-a.SLDPRT", "veto-b.SLDPRT", "veto-c.SLDPRT", "veto-asm.SLDASM")}
        # The closed edit refuses a folder with an open assembly, and the first save inventories its whole output folder (which
        # must not hold this runner's open evidence file): each gets a folder of its own.
        ps(f"New-Item -ItemType Directory -Force '{r.folder}\\closed','{r.folder}\\first-save' | Out-Null; "
           f"Copy-Item -Path '{files['veto-a.SLDPRT']}' -Destination '{r.folder}\\closed\\closed-edit.SLDPRT'; "
           f"Copy-Item -Path '{files['veto-a.SLDPRT']}' -Destination '{r.folder}\\live-save.SLDPRT'")
        r.record("fixtures", folder=r.folder, files=files)
        r.start_solidworks()
        status = r.start_bridge("auto")
        r.results["revision"] = status["solidWorks"]["revision"]
        r.record("status", safetyMode=status["safetyMode"], approvalPolicy={
            key: (status.get("writeCapabilities") or {}).get(key, {}).get("approvalPolicy") for key in ("closedNativeEdit", "liveEdit", "export")})
        require(status["safetyMode"]["unrestrictedSnippets"] == "available", "Auto must offer unrestricted snippets")

        # Fresh session: open the assembly, then the first job that subscribes its events (#51) makes it two parts.
        opened = r.snippet("open the assembly", OPEN, params=dict(path=files["veto-asm.SLDASM"]))
        require(opened.get("ok"), "The assembly did not open", opened)
        two = r.snippet("add a second part to the assembly", ADD_COMPONENT, targets=[files["veto-asm.SLDASM"]],
                        params=dict(part=files["veto-a.SLDPRT"]))
        require(two.get("ok") and two["result"]["components"] == 2 and two["result"]["saved"], "The two-part assembly was not made", two)
        errors = r.application_errors()
        r.results["issue51"] = dict(alive=r.alive(), applicationErrors=errors)
        r.record("issue51.freshSession", **r.results["issue51"])
        require(r.alive() and not errors, "SolidWorks faulted on the first assembly subscription (#51)", errors)

        for case in args.cases:
            CASE_RUNNERS[case](r, files)

        r.results["applicationErrors"] = r.application_errors()
        r.record("summary", results=r.results, passed=True)
    except Failed as error:
        r.record("summary", results=r.results, passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


def run_basic(r, files):
    mark, answered = r.bridge_log_dialogs(), len(r.answered)
    result = r.snippet("#12: sketch dimension of a part the assembly loads hidden", SKETCH_DIMENSION, targets=[files["veto-c.SLDPRT"]])
    dirtied = [row["title"] for row in result.get("documents", {}).get("dirtied", [])]
    dialogs, logged = r.dialogs() + r.answered[answered:], [line for line in r.bridge_log_dialogs() if line not in mark]
    health = r.call("sw_query", code="Kit.Read.Health().Select(d => new { d.Title, d.Visible, d.Problems })")
    follow = r.snippet("the assembly stays usable",
                       "var a = (AssemblyDoc)ctx.Document!; ((ModelDoc2)a).EditRebuild3(); ctx.SetResult(((object[])a.GetComponents(true)).Length);",
                       targets=[files["veto-asm.SLDASM"]])
    r.results["auto_unrestricted_basic"] = case = dict(
        ok=result.get("ok"), result=result.get("result"), dirtied=dirtied, healthChanges=result.get("healthChanges"), dialogs=dialogs,
        watchdogDialogText=logged, health=health.get("value"), followUp=follow.get("result"), alive=r.alive(),
        applicationErrors=r.application_errors(), changeId=result.get("changeId"), policy=result.get("policy"))
    r.record("case", name="auto_unrestricted_basic", **case)
    require(case["ok"] and (case["result"] or {}).get("visible") is False and any("veto-c" in title for title in dirtied),
            "The hidden part was not edited and reported", case)
    require(not case["healthChanges"] and not dialogs and not logged and case["followUp"] == 2 and case["alive"],
            "The edit left a health change, a dialog or an unusable SolidWorks", case)
    require(not any("rolled back" in " ".join(row.get("Problems") or []) for row in health.get("value") or []), "A rollback state appeared", health)


def run_floor(r, files):
    path = files["veto-b.SLDPRT"]
    opened = r.snippet("open the bystander", OPEN, params=dict(path=path))
    require(opened.get("ok"), "The bystander did not open", opened)
    dimension = r.snippet("find the bystander's dimension", FIRST_DIMENSION, params=dict(path=path))["result"]
    dirty = r.snippet("dirty the bystander", DIRTY, targets=[path], params=dict(dimension=dimension))
    require(dirty.get("ok") and dirty["result"]["dirty"], "The bystander is not dirty", dirty)
    disk_before = r.sha(path)
    result = r.snippet("save then close the dirty bystander", SAVE_THEN_CLOSE, params=dict(path=path))
    breaches = result.get("floorBreached", [])
    vetoed = result.get("vetoedSaves", [])
    first, second = r.call("sw_status"), r.call("sw_status")
    live = next((row.get("earlierState", {}).get("liveCopy") for row in breaches), None)
    copy = r.snippet("open the bystander's live copy", READ_COPY, params=dict(copy=live, dimension=dimension)) if live else {}
    r.results["auto_unrestricted_floor"] = case = dict(
        ok=result.get("ok"), job=result.get("result"), vetoed=vetoed, floorBreached=breaches,
        closed=[row["title"] for row in result.get("documents", {}).get("closed", [])], diskUnchanged=disk_before == r.sha(path),
        statusOnce=[bool(first.get("floorBreaches")), bool(second.get("floorBreaches"))], liveCopy=live,
        copyValue=(copy.get("result") or {}).get("value"), dirtyValue=dirty["result"]["after"], changeId=result.get("changeId"))
    r.record("case", name="auto_unrestricted_floor", **case)
    require(case["ok"] and vetoed and (case["job"] or {}).get("stillDirty") and case["diskUnchanged"], "The bystander's save was not vetoed", case)
    require(any(row.get("ruleId") == "floor-ask.discard-unsaved" for row in breaches) and live, "The close was not reported as floorBreached with a live copy", case)
    require(case["statusOnce"] == [True, False], "sw_status did not show the breach exactly once", case)
    require(case["copyValue"] is not None and abs(case["copyValue"] - case["dirtyValue"]) < 1e-9, "The live copy does not hold the unsaved geometry", case)


def run_approval_skip(r, files):
    # The checked routes refuse while an assembly whose components they cannot inspect is open: close the session's documents
    # first, as declared targets (a target's close is no floor breach).
    closed_all = r.snippet("close the assembly session", "ctx.Sw.CloseAllDocuments(true); ctx.SetResult(ctx.Sw.GetDocumentCount());",
                           targets=[files["veto-asm.SLDASM"], files["veto-a.SLDPRT"], files["veto-c.SLDPRT"]])
    require(closed_all.get("ok") and closed_all["result"] == 0 and not closed_all.get("floorBreached"), "The session did not close cleanly", closed_all)
    live_path = rf"{r.folder}\live-save.SLDPRT"
    r.snippet("open the live-save part", OPEN, params=dict(path=live_path))
    full = r.snippet("find the part's dimension", FIRST_DIMENSION, params=dict(path=live_path))["result"]
    dimension = full.rsplit("@", 1)[0]
    dirty = r.snippet("dirty the live-save part", DIRTY, targets=[live_path], params=dict(dimension=dimension))
    require(dirty.get("ok") and dirty["result"]["dirty"], "The live-save part is not dirty", dirty)
    live = agent(r, "live save in Auto", 'Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);', effects="modifies-models", targets=[live_path])
    closed = rf"{r.folder}\closed\closed-edit.SLDPRT"
    before = r.sha(closed)
    edit = agent(r, "closed native edit in Auto", f'var d = (Dimension)ctx.Document!.Parameter("{dimension}"); d.SystemValue = d.SystemValue + 0.003; '
                 'ctx.Document.EditRebuild3(); Kit.Docs.SaveNativePart(ctx.Document);', effects="modifies-models", targets=[closed])
    edited = r.sha(closed)
    undo = r.call("sw_undo_change", changeId=edit.get("changeId")) if edit.get("ok") else {}
    r.record("approvalSkip.undo", result=undo)
    created = agent(r, "untitled part for first save", "ctx.SetResult(ctx.Document!.GetTitle());", effects="edits-open-document", newDocument="part")
    title = created.get("result")
    first = agent(r, "first save in Auto",
                  'Kit.Docs.FirstSaveOpenPart(ctx.Document!.GetTitle(), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));',
                  effects="writes-new-files", targets=[f"doc:{title}"], outputFolder=rf"{r.folder}\first-save", params=dict(fileName="first-save.SLDPRT"))
    # Closed native edits need service STEP provenance on 2026 SP1.1 (phaseE-service-step.md): unavailable there in any mode.
    unavailable = not edit.get("ok") and "Approval cannot make this route available" in (edit.get("error") or {}).get("message", "")
    writes = dict(liveSave=live, firstSave=first) if unavailable else dict(closedEdit=edit, liveSave=live, firstSave=first)
    r.results["auto_approval_skip"] = case = dict(
        closedEditUnavailable=(edit.get("error") or {}).get("message") if unavailable else None,
        ok={**{name: result.get("ok") for name, result in writes.items()}, **({} if unavailable else {"undo": undo.get("ok")})},
        consents={name: (result.get("policy") or {}).get("consent") for name, result in writes.items()},
        undoConsent=(undo.get("policy") or {}).get("consent"), undoOutcome=undo.get("outcome"), closedChanged=edited != before,
        closedRestored=r.sha(closed) == before, backups={name: result.get("backupDir") for name, result in writes.items()},
        checkpoints={name: result.get("checkpointId") for name, result in writes.items()},
        changeIds={**{name: result.get("changeId") for name, result in writes.items()}, "undo": undo.get("changeId")})
    r.record("case", name="auto_approval_skip", **case)
    require(all(case["ok"].values()) and set(case["consents"].values()) == {"mode-skipped"} and case["closedRestored"]
            and (unavailable or (case["undoConsent"] == "mode-skipped" and case["closedChanged"])), "The approval skip or its undo did not verify", case)


def run_interrupted(r, files):
    holder = {}

    def submit():
        try:
            holder["result"] = r.call("sw_run_snippet", timeout=900, code=SPIN, purpose="SPEC/11 S2 acceptance: interrupted.",
                                      effects="unrestricted", params=dict(seconds=120))
        except Failed as error:
            holder["error"] = str(error)

    thread = Thread(target=submit, daemon=True)
    thread.start()
    # A second session watches the write slot; the kill comes once the change is acting.
    watcher = Shim(r.shim, r.instance)
    deadline = monotonic() + 120
    slot = None
    while monotonic() < deadline:
        sleep(1)
        slot = watcher.call("sw_status").get("writeChange")
        if slot and slot.get("stage") == "acting":
            break
    killed = r.kill_worker()
    r.record("interrupted.killed", workers=killed, slot=slot)
    thread.join(timeout=600)
    watcher.close()
    result = holder.get("result", {})
    deadline = monotonic() + 300
    status = {}
    while monotonic() < deadline:
        status = r.call("sw_status")
        if status.get("state") == "ready" and not status.get("writeChange"):
            break
        sleep(2)
    again = r.snippet("the write slot is free after reattach", "ctx.SetResult(ctx.Sw.RevisionNumber());")
    r.results["auto_unrestricted_interrupted"] = case = dict(
        outcome=result.get("outcome"), error=result.get("error") or holder.get("error"), copies=result.get("copies"),
        recoveryLevel=(result.get("policy") or {}).get("recoveryLevel"), changeId=result.get("changeId"), slotFree=not status.get("writeChange"),
        nextOk=again.get("ok"), health=status.get("health"))
    r.record("case", name="auto_unrestricted_interrupted", **case)
    require(case["outcome"] == "partial" and case["copies"] and case["slotFree"] and case["nextOk"],
            "The interrupted change did not end partial with its copies", case)


def run_guarded(r, files):
    r.set_mode("guarded")
    result = r.call("sw_run_snippet", code="ctx.SetResult(1);", purpose="SPEC/11 S2 acceptance: Guarded refusal.", effects="unrestricted",
                    targets=[files["veto-asm.SLDASM"]])
    error = result.get("error", {})
    r.results["guarded_unrestricted"] = case = dict(code=error.get("code"), ruleId=error.get("ruleId"), ruleClass=error.get("ruleClass"),
                                                    overridable=error.get("overridable"), nextStep=error.get("nextStep"), changeId=result.get("changeId"))
    r.record("case", name="guarded_unrestricted", **case)
    require(case["ruleId"] == "mode.unrestricted" and case["overridable"] is True and case["code"] == "preflight_failed" and not case["changeId"],
            "Guarded did not refuse before admission", case)


CASE_RUNNERS = {
    "auto_unrestricted_basic": run_basic,
    "auto_unrestricted_floor": run_floor,
    "auto_approval_skip": run_approval_skip,
    "auto_unrestricted_interrupted": run_interrupted,
    "guarded_unrestricted": run_guarded,
}


if __name__ == "__main__":
    main()
