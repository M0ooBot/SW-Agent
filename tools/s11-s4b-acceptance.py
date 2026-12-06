#!/usr/bin/env python3
r"""SPEC/11 S4b acceptance: editing a part an open assembly loads, weaker backups, and cleanup and batch close.

Drives the installed test-instance bridge (tools/dev-install.ps1 -Instance s11s4b) through its shim against a disposable
SolidWorks that spikes/Spike11.Safety started and holds (s4b-loaded or s4b-session; their ready.json names the process).
Approves the real review with tools/approve-dev-write.ps1 where one appears. Writes every answer to evidence.jsonl in the run
folder. Never touches the production install or another SolidWorks.

  python3 tools/s11-s4b-acceptance.py loaded  --ready 'C:\SwAgentSpikes\s11s4b\runs\<run>\ready.json'
  python3 tools/s11-s4b-acceptance.py session --ready 'C:\SwAgentSpikes\s11s4b\runs\<run>\ready.json'
"""

import argparse
import subprocess
import json
import re
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, run
from threading import Thread
from time import monotonic, sleep, strftime

POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]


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
        raise Failed(message + ("" if evidence is None else ": " + json.dumps(evidence, default=str)[:6000]))


class Shim:
    """One MCP session through the installed shim."""

    def __init__(self, shim, instance):
        self.process = Popen([shim, "--instance", instance, "--caller", "windows"], stdin=PIPE, stdout=PIPE, text=True, encoding="utf-8")
        self.output = Queue()
        self.sequence = 0

        def read():
            for line in self.process.stdout:
                self.output.put(json.loads(line))
            self.output.put(None)

        Thread(target=read, daemon=True).start()
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={}, clientInfo=dict(name="S11S4bAcceptance", version="1")))
        self.process.stdin.write(json.dumps(dict(jsonrpc="2.0", method="notifications/initialized", params={})) + "\n")
        self.process.stdin.flush()

    def rpc(self, method, params, timeout=180):
        self.sequence += 1
        self.process.stdin.write(json.dumps(dict(jsonrpc="2.0", id=self.sequence, method=method, params=params)) + "\n")
        self.process.stdin.flush()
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

    def call(self, name, timeout=180, **arguments):
        result = self.rpc("tools/call", dict(name=name, arguments=arguments), timeout=timeout)
        return json.loads(result["content"][0]["text"])

    def close(self):
        self.process.stdin.close()
        self.process.wait(timeout=15)


class Run:
    def __init__(self, args):
        self.args = args
        self.ready = json.loads(Path(wsl(args.ready)).read_text(encoding="utf-8-sig"))
        self.pid, self.ticks = self.ready["pid"], self.ready["startTicks"]
        self.fixture = self.ready["fixture"]
        self.local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.instance = args.instance
        self.app = wsl(self.local + rf"\SwAgent-{self.instance}\app")
        self.data = self.local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        # Beside the spikes root, which refuses folders the spikes did not make.
        self.folder = rf"C:\SwAgentSpikes\s11s4b-acceptance\{strftime('%Y%m%d-%H%M%S')}-{args.fixture}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.helper = self.folder + r"\approve-dev-write.ps1"
        ps(f"Copy-Item -LiteralPath '{args.approval_helper}' -Destination '{self.helper}'")
        self.bridge = None
        self.client = None
        self.results = {}
        self.approvals = {}
        self.watching = True
        Thread(target=self.watch_memory_box, daemon=True).start()

    # This machine runs several SolidWorks sessions and builds at once; SolidWorks then raises its "critically low on memory"
    # Yes/No box on the disposable session, which holds every call. Answering No has ended the session (exit code 1), so the
    # runner continues the command (Yes) on its own disposable SolidWorks only, and records each answer.
    def watch_memory_box(self):
        while self.watching:
            try:
                answer = ps(MEMORY_BOX.replace("PID", str(self.pid)), timeout=60)
                if answer:
                    self.record("solidworks.lowMemoryBox", answer=answer)
            except Exception:  # noqa: BLE001 - the watch reports and goes on
                pass
            sleep(3)

    def record(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False, default=str)
        self.evidence.write(line + "\n")
        self.evidence.flush()
        print(line[:700], flush=True)

    def start_bridge(self, mode):
        # A bridge of this instance left from an earlier run is pinned to another SolidWorks: quit it first.
        self.quit_bridge()
        # --test-approve-writes needs the visible bridge (its tray), whose real review the approval helper presses.
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-commands",
                             "--test-approve-writes", "--sw-pid", str(self.pid), "--test-allow", f"{self.pid}@{self.ticks}"],
                            stdin=PIPE, cwd=self.app)
        sleep(2)
        self.client = Shim(self.shim, self.instance)
        deadline = monotonic() + 600
        while monotonic() < deadline:
            status = self.client.call("sw_status")
            solidworks = status.get("solidWorks") or {}
            if status.get("state") == "ready" and solidworks.get("pid") == self.pid:
                self.record("bridge.attached", revision=solidworks.get("revision"), safetyMode=status.get("safetyMode"))
                self.revision = solidworks.get("revision")
                return self.set_mode(mode)
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def set_mode(self, mode):
        answer = json.loads(ps(SET_MODE.replace("INSTANCE", self.instance).replace("MODE", mode)))
        self.record("safetyMode.set", mode=mode, answer=answer)
        require(answer.get("ok"), "The safety-mode test command failed", answer)
        status = self.client.call("sw_status")
        require(status["safetyMode"]["mode"] == mode, "The bridge did not take the mode", status["safetyMode"])
        return status

    def quit_bridge(self):
        ps("$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; $quit = $null; "
           f"if ([Threading.EventWaitHandle]::TryOpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{self.instance}', [ref]$quit)) "
           "{ try { [void]$quit.Set() } finally { $quit.Dispose() }; Start-Sleep -Seconds 5 }")

    def stop_bridge(self):
        if self.client:
            self.client.close()
            self.client = None
        if self.bridge:
            self.quit_bridge()
            self.bridge.wait(timeout=60)
            self.bridge = None

    def wait_change(self, payload, timeout=900, approve=None):
        """Polls a pending change; approves its review once (action, destination) when it waits for confirmation."""
        deadline = monotonic() + timeout
        approved = False
        while payload.get("pending"):
            if monotonic() > deadline:
                raise Failed("The change did not finish: " + json.dumps(payload)[:2000])
            change = payload.get("changeId") or payload.get("id")
            if approve and not approved and payload.get("stage") == "confirming":
                action, destination, *extra = approve
                answer = ps(f"& '{self.helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} -SolidWorksStartTicks {self.ticks} "
                            f"-ChangeId {change} -Action '{action}' -Destination '{destination}' {' '.join(extra)} -AllowUnavailableInputDesktop -AsJson",
                            timeout=120)
                self.record("approval", changeId=change, action=action, destination=destination, answer=answer)
                self.approvals[change] = self.approvals.get(change, 0) + 1
                approved = True
            payload = self.client.call("sw_change", id=change, waitSeconds=5)
        return payload

    def snippet(self, label, approve=None, **arguments):
        arguments.setdefault("writeContract", "agent-v1")
        arguments.setdefault("recoveryPolicy", "agent-managed")
        result = self.client.call("sw_run_snippet", purpose=f"SPEC/11 S4b acceptance: {label}.", **arguments)
        result = self.wait_change(result, approve=approve)
        self.record("snippet", label=label, result=result)
        return result

    def hand_edit(self, title, kind=None):
        """The spike edits an open document by hand (a custom property, or a driving dimension with kind "geometry"), standing in
        for the user from a separate process."""
        folder = wsl(self.ready["runFolder"])
        index = len(list(Path(folder).glob("hand-edit-*.json"))) + 1
        request = title if kind is None else dict(title=title, kind=kind)
        Path(folder, f"hand-edit-{index}.json").write_text(json.dumps(request), encoding="utf-8")
        done = Path(folder, f"hand-edit-{index}.done")
        deadline = monotonic() + 120
        while not done.exists():
            if monotonic() > deadline:
                raise Failed(f"The spike did not edit {title} by hand")
            sleep(1)
        sleep(0.5)
        answer = json.loads(done.read_text(encoding="utf-8"))
        self.record("handEdit", **answer)
        require(answer.get("edited") and answer.get("dirty"), "The hand edit did not dirty the part", answer)

    def wait_ready(self):
        deadline = monotonic() + 300
        while monotonic() < deadline:
            status = self.client.call("sw_status")
            if status.get("state") == "ready" and (status.get("solidWorks") or {}).get("pid") == self.pid:
                return status
            sleep(2)
        raise Failed("The bridge did not come back ready after the worker restart.")

    def change_record(self, change_id):
        return json.loads(Path(wsl(self.data + rf"\changes\{change_id}.json")).read_text(encoding="utf-8"))

    def close(self):
        self.watching = False
        try:
            self.stop_bridge()
        except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
            self.record("cleanup.bridgeStopFailed", error=str(error))
        if not self.args.keep_fixture:
            Path(wsl(self.ready["release"])).write_text("released by the acceptance runner", encoding="utf-8")
            self.record("fixture.released", release=self.ready["release"])
        self.evidence.close()


MEMORY_BOX = r"""
Add-Type -Namespace WM -Name D -MemberDefinition @'
public delegate bool Cb(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumChildWindows(System.IntPtr p, Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr SendMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
function Text($h) { $t = New-Object System.Text.StringBuilder 4096; [void][WM.D]::GetWindowText($h, $t, 4096); $t.ToString() }
function Class($h) { $c = New-Object System.Text.StringBuilder 256; [void][WM.D]::GetClassName($h, $c, 256); $c.ToString() }
$boxes = New-Object System.Collections.ArrayList
$cb = [WM.D+Cb]{ param($h, $l)
  $p = 0; [void][WM.D]::GetWindowThreadProcessId($h, [ref]$p)
  if ($p -eq PID -and [WM.D]::IsWindowVisible($h) -and (Class $h) -eq '#32770') { [void]$boxes.Add($h) }
  return $true }
[void][WM.D]::EnumWindows($cb, [IntPtr]::Zero)
foreach ($box in $boxes) {
  $buttons = New-Object System.Collections.ArrayList; $texts = New-Object System.Collections.ArrayList
  $kids = [WM.D+Cb]{ param($h, $l) if ((Class $h) -eq 'Button') { [void]$buttons.Add($h) } elseif ((Text $h).Length -gt 0) { [void]$texts.Add((Text $h)) }; return $true }
  [void][WM.D]::EnumChildWindows($box, $kids, [IntPtr]::Zero)
  $message = $texts -join ' '
  $yes = @($buttons | Where-Object { (Text $_) -eq '&Yes' })
  if ($message -match 'critically low on memory' -and $yes.Count -eq 1 -and $buttons.Count -eq 2) {
    [void][WM.D]::SendMessage($yes[0], 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero); 'continued: ' + $message.Substring(0, [Math]::Min(120, $message.Length)) }
}
"""

SET_MODE = r"""
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-INSTANCE", 'InOut', 'Asynchronous')
$pipe.Connect(5000)
$utf8 = New-Object System.Text.UTF8Encoding $false
$reader = [IO.StreamReader]::new($pipe)
function Send($line) { $bytes = $utf8.GetBytes($line + [char]10); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush() }
Send ((@{ role = 'test'; protocol = 2; client = 'S11S4bAcceptance'; sessionId = [Guid]::NewGuid().ToString() }) | ConvertTo-Json -Compress)
[void]$reader.ReadLine()
Send 'safety-mode MODE'
$reader.ReadLine()
$pipe.Dispose()
"""



RESTART_WORKER = r"""
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-INSTANCE", 'InOut', 'Asynchronous')
$pipe.Connect(5000)
$utf8 = New-Object System.Text.UTF8Encoding $false
$reader = [IO.StreamReader]::new($pipe)
function Send($line) { $bytes = $utf8.GetBytes($line + [char]10); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush() }
Send ((@{ role = 'test'; protocol = 2; client = 'S11S4bAcceptance'; sessionId = [Guid]::NewGuid().ToString() }) | ConvertTo-Json -Compress)
[void]$reader.ReadLine()
Send 'restart-worker'
$reader.ReadLine()
$pipe.Dispose()
"""

DIMENSION_EDIT = ('var d = (Dimension)ctx.Document!.Parameter("D1@Boss-Extrude1"); '
                  'd.SetSystemValue3(ctx.Params.GetNumber("metres"), 1, null); ctx.Document.EditRebuild3(); ctx.SetResult(d.SystemValue);')
HEALTH = "Kit.Read.Health()"
BOX = r"""
var doc = ctx.Document!;
doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
doc.SketchManager.InsertSketch(true);
doc.SketchManager.CreateCornerRectangle(0, 0, 0, ctx.Params.GetNumber("width"), 0.02, 0);
doc.SketchManager.InsertSketch(true);
_ = doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
doc.ClearSelection2(true);
ctx.SetResult(doc.GetTitle());
"""
# A gear blank with an involute flank drawn as a fit spline (not an Equation Driven Curve): the checkpoint comparison cannot verify it (#22).
SKETCH_EDIT = r"""
var doc = ctx.Document!;
doc.Extension.SelectByID2("Sketch1", "SKETCH", 0, 0, 0, false, 0, null, 0);
doc.EditSketch();
doc.SketchManager.InsertSketch(true);
ctx.SetResult(doc.GetTitle());
"""

FIRST_SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Document.GetTitle(), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'

GEAR = r"""
var doc = ctx.Document!;
var radius = ctx.Params.GetNumber("radius");
doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
doc.SketchManager.InsertSketch(true);
doc.SketchManager.CreateCircleByRadius(0, 0, 0, radius);
doc.SketchManager.InsertSketch(true);
_ = doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.008, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
doc.ClearSelection2(true);
doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
doc.SketchManager.InsertSketch(true);
var points = new double[3 * 12];
for (var i = 0; i < 12; i++)
{
    var t = 0.05 * i;
    points[3 * i] = 0.8 * radius * (Math.Cos(t) + t * Math.Sin(t));
    points[3 * i + 1] = 0.8 * radius * (Math.Sin(t) - t * Math.Cos(t));
}
_ = doc.SketchManager.CreateSpline2(points, false) ?? throw new InvalidOperationException("The involute spline failed.");
doc.SketchManager.InsertSketch(true);
doc.ClearSelection2(true);
doc.EditRebuild3();
ctx.SetResult(doc.GetTitle());
"""


def stages(r, change_id):
    return [step["stage"] for step in r.change_record(change_id)["stages"]]


def waiver_rules(result):
    return sorted({waiver["ruleId"] for waiver in (result.get("policy") or {}).get("waivers") or []})


def policy(result):
    return result.get("policy") or {}


def refusal(result):
    error = result.get("error") or {}
    return dict(code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"), reason=error.get("reason"),
                message=error.get("message"), changeId=result.get("changeId"), waivers=[w["ruleId"] for w in result.get("waivers") or []])


def sha(path):
    # SolidWorks holds an open model's file without write sharing, which Get-FileHash does not ask for: read it sharing everything.
    value = ps(f"$s = [IO.File]::Open('{path}', 'Open', 'Read', 'ReadWrite,Delete'); "
               "try { [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($s)).Replace('-', '') } finally { $s.Dispose() }")
    require(len(value) == 64, f"The SHA-256 of {path} could not be read", value)
    return value


def health_of(r, title):
    result = r.client.call("sw_query", code=HEALTH)

    def rows(node):
        if isinstance(node, dict):
            if str(node.get("title") or node.get("Title") or "").casefold() == title.casefold():
                yield node
            for value in node.values():
                yield from rows(value)
        elif isinstance(node, list):
            for item in node:
                yield from rows(item)

    found = next(rows(result), None)
    if found is None:
        r.record("health.unmatched", title=title, result=result)
    return found


def run_loaded(r):
    fixture = r.fixture
    plate, holder = fixture["plate"], fixture["holder"]
    holder_title = Path(holder.replace("\\", "/")).name
    original = sha(plate)
    r.start_bridge("guarded")
    r.results["revision"] = r.revision

    # Guarded is unchanged apart from the rule fields: the hidden part an assembly loads refuses as before.
    guarded = r.snippet("Guarded: edit a part the open assembly loads", code=DIMENSION_EDIT, effects="edits-open-document",
                        targets=[plate], params=dict(metres=0.015))
    r.results["guarded_loaded_edit"] = case = refusal(guarded)
    r.record("case", name="guarded_loaded_edit", **case)
    require(case["code"] == "preflight_failed" and case["ruleId"] == "scope.live-target-hidden" and case["overridable"] is True,
            "Guarded did not refuse the loaded part as before", case)

    r.set_mode("ask")
    asked = r.snippet("Ask: the edit needs waivers", code=DIMENSION_EDIT, effects="edits-open-document", targets=[plate],
                      params=dict(metres=0.015))
    r.results["ask_loaded_edit"] = case = refusal(asked)
    r.record("case", name="ask_loaded_edit", **case)
    require(case["overridable"] is True and {"scope.live-target-hidden", "proof.live-target-referenced"} <= set(case["waivers"]),
            "Ask did not refuse with the waivers listed", case)

    r.set_mode("auto")
    # auto_hidden_sketch_edit_refused (#12 incident 2): a sketch edit of the hidden part is refused before approval, and the disposable
    # SolidWorks keeps answering.
    sketch = r.snippet("Auto: open a sketch of the hidden part", code=SKETCH_EDIT, effects="edits-open-document", targets=[plate])
    status = r.client.call("sw_status")
    r.results["auto_hidden_sketch_edit_refused"] = case = dict(refusal(sketch), stillReady=status.get("state") == "ready" and
                                                               (status.get("solidWorks") or {}).get("pid") == r.pid)
    r.record("case", name="auto_hidden_sketch_edit_refused", **case)
    require(case["code"] == "preflight_failed" and case["ruleId"] == "scope.live-target-hidden" and case["overridable"] is False and
            "EditSketch" in (case["message"] or "") and case["stillReady"], "The hidden sketch edit was not refused safely", case)

    before_edit = sha(plate)
    before = health_of(r, holder_title)
    # auto_live_edit_loaded_child (#12 ask 4): a feature of the part the assembly loads, changed in place.
    edit = r.snippet("Auto: change a feature of the part the open assembly loads", code=DIMENSION_EDIT, effects="edits-open-document",
                     targets=[plate], params=dict(metres=0.015))
    after = health_of(r, holder_title)
    r.results["auto_live_edit_loaded_child"] = case = dict(
        ok=edit.get("ok"), outcome=edit.get("outcome"), result=edit.get("result"), waivers=waiver_rules(edit),
        recoveryLevel=policy(edit).get("recoveryLevel"), verificationLevel=policy(edit).get("verificationLevel"),
        dirtiedReferencing=edit.get("dirtiedReferencing"), referencingRebuilt=edit.get("referencingRebuilt"),
        verification=edit.get("verification"), diskBackup=edit.get("diskBackup"), undo=edit.get("undo"),
        healthBefore=before, healthAfter=after, changeId=edit.get("changeId"), error=edit.get("error"))
    r.record("case", name="auto_live_edit_loaded_child", **case)
    require(case["ok"] and abs((case["result"] or 0) - 0.015) < 1e-9, "The loaded part was not edited", case)
    require({"scope.live-target-hidden", "proof.live-target-referenced", "backup.checkpoint-preconditions"} <= set(case["waivers"]),
            "The edit did not record its waivers", case)
    require(case["recoveryLevel"] == "disk-backup" and case["diskBackup"], "The edit did not keep the disk backup", case)
    require(case["referencingRebuilt"] == [holder] and holder in (case["dirtiedReferencing"] or []), "The parent was not rebuilt and listed", case)
    require((case["verification"] or {}).get("healthPreserved") is True, "The health check did not pass", case)
    rolled = lambda row: (row or {}).get("rolledBack", (row or {}).get("RolledBack"))
    require(rolled(before) is True and rolled(after) is True, "The rollback bar the fixture left up moved", case)

    # The disk backup restores with the part closed. The edit reaches the saved file first (an unrestricted save of the part),
    # then the assembly and the part close, then undo puts the backed-up file back.
    persisted = r.client.call("sw_run_snippet", effects="unrestricted", purpose="SPEC/11 S4b acceptance: save the edited part, then close the assembly.",
                              targets=[plate, holder], code=(
                                  'var part = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]); int e = 0, w = 0; '
                                  'var saved = part.Save3(1, ref e, ref w); ctx.Sw.CloseDoc(ctx.Params.GetFiles("targets")[1]); '
                                  'ctx.SetResult(new { saved, e, w });'))
    persisted = r.wait_change(persisted)
    r.record("snippet", label="save the edited part and close the assembly", result=persisted)
    edited = sha(plate)
    undo = r.client.call("sw_undo_change", changeId=edit.get("changeId"))
    undo = r.wait_change(undo, approve=("Restore", plate))
    r.record("snippet", label="undo the loaded edit from its disk backup", result=undo)
    restored = sha(plate)
    r.results["auto_live_edit_disk_restore"] = case = dict(
        persisted=persisted.get("ok"), editedOnDisk=edited != original, undo=undo.get("outcome"), route=undo.get("route"),
        restoredToOriginal=restored == original, changeId=undo.get("changeId"), error=undo.get("error"),
        sha=dict(original=original, beforeEdit=before_edit, edited=edited, restored=restored))
    r.record("case", name="auto_live_edit_disk_restore", **case)
    require(case["persisted"] and case["editedOnDisk"] and case["undo"] == "restored" and case["restoredToOriginal"],
            "The disk backup did not restore the closed part", case)


def full_result(result):
    # A result over the reply cap leaves fields out; the whole result is at fullResultPath (a Windows path).
    path = result.get("fullResultPath")
    if not path:
        return result
    local = subprocess.run(["wslpath", "-u", path], capture_output=True, text=True, check=True).stdout.strip()
    with open(local, encoding="utf-8") as handle:
        whole = json.load(handle)
    return whole.get("report", whole) if isinstance(whole, dict) else result


def batch_approval(parts):
    """The approval driver's arguments for a waived cleanup across changes: the first part's title and every artifact in order."""
    refs = [part["artifactRef"] for part in parts]
    extra = f"-DocumentKind part -CleanupBatch -PriorProof {refs[0]}" + (f" -AdditionalArtifactRefs '{','.join(refs[1:])}'" if refs[1:] else "")
    return ("Close", parts[0]["title"], extra)


def describe(r, title):
    return r.client.call("sw_describe_document", target=f"doc:{title}")


def create(r, label, code, **params):
    started = monotonic()
    made = r.snippet(label, code=code, effects="edits-open-document", newDocument="part", params=params)
    r.record("timing", step=label, milliseconds=round((monotonic() - started) * 1000))
    require(made.get("ok"), f"Part creation failed: {label}", made)
    artifact = next(item for item in made.get("artifacts") or [])
    return dict(title=made.get("result"), changeId=made.get("changeId"), artifactRef=artifact.get("artifactRef"))


def run_session(r):
    fixture = r.fixture
    r.start_bridge("auto")
    r.results["revision"] = r.revision

    # auto_save_set_spline (#22): a layout part and two gears with involute splines, created through SW-Agent and saved as one set.
    layout = create(r, "layout part", BOX, width=0.06)
    gears = [create(r, f"gear {index}", GEAR, radius=0.01 * (index + 2)) for index in range(2)]
    members = [layout, *gears]
    refs = [describe(r, member["title"]).get("documentRef") for member in members]
    out = fixture["output"]
    names = ["layout.SLDPRT", "gear-1.SLDPRT", "gear-2.SLDPRT"]
    code = "\n".join(f'Kit.Docs.FirstSaveOwned("{ref}", SwPath.FromString(@"{out}\\{name}"));' for ref, name in zip(refs, names))
    saved = r.snippet("Auto: first-save set with involute gears", code=code, effects="writes-new-files", targets=refs, outputFolder=out,
                      params=dict(fileNames=names, overwrite=False), approve=("Save", out), timeoutMinutes=20)
    files = full_result(saved).get("files") or []
    r.results["auto_save_set_spline"] = case = dict(
        ok=saved.get("ok"), waivers=waiver_rules(saved), recoveryLevel=policy(saved).get("recoveryLevel"),
        verificationLevel=policy(saved).get("verificationLevel"), files=[dict(destination=f.get("destination"), status=f.get("status"),
        verified=f.get("verified"), recoveryLevel=f.get("recoveryLevel"), verificationLevel=f.get("verificationLevel")) for f in files],
        preflightWaivers=[w for w in policy(saved).get("waivers") or [] if w.get("foundAt") == "preflight"],
        onDisk=[ps(f"Test-Path -LiteralPath '{out}\\{name}'") == "True" for name in names], changeId=saved.get("changeId"), error=saved.get("error"))
    r.record("case", name="auto_save_set_spline", **case)
    require(case["ok"] and all(case["onDisk"]) and all(f["status"] == "saved" and f["verified"] for f in case["files"]),
            "The save set did not save all three parts", case)
    require([f["recoveryLevel"] for f in case["files"]] == [None, "unverified-copy", "unverified-copy"] and
            all(f["verificationLevel"] == "reduced" for f in case["files"][1:]), "The gears did not save with an unverified copy", case)
    require(case["recoveryLevel"] == "unverified-copy" and case["verificationLevel"] == "reduced" and
            "backup.checkpoint-unverifiable-geometry" in case["waivers"] and case["preflightWaivers"], "The set's levels were not decided in preflight", case)

    # auto_first_save_reduced (§6.5): one gear saved on its own; its splines leave an unverified copy and reduced verification.
    # Its own folder: the save set's parts are open, and SolidWorks holds their files, which the first save's output inventory reads.
    single_out = out + "\\single"
    ps(f"New-Item -ItemType Directory -Force -Path '{single_out}' | Out-Null")
    single = create(r, "gear for a single first save", GEAR, radius=0.02)
    single_ref = describe(r, single["title"]).get("documentRef")
    first = r.snippet("Auto: single first save of a gear", code=FIRST_SAVE, effects="writes-new-files", targets=[single_ref], outputFolder=single_out,
                      params=dict(fileName="gear-single.SLDPRT", overwrite=False), approve=("Save", single_out), activeConfiguration="Default")
    r.results["auto_first_save_reduced"] = case = dict(
        ok=first.get("ok"), route=first.get("route"), waivers=waiver_rules(first), recoveryLevel=policy(first).get("recoveryLevel"),
        verificationLevel=policy(first).get("verificationLevel"), recoveryGuarantee=first.get("recoveryGuarantee"),
        skipped=(first.get("verification") or {}).get("skippedComparisons"), bodyCountAndSolid=(first.get("verification") or {}).get("bodyCountAndSolidMatched"),
        unverifiedCopy=(first.get("unverifiedCopy") or {}).get("copyPath"), onDisk=ps(f"Test-Path -LiteralPath '{single_out}\\gear-single.SLDPRT'") == "True",
        changeId=first.get("changeId"), error=first.get("error"))
    r.record("case", name="auto_first_save_reduced", **case)
    require(case["ok"] and case["onDisk"] and case["recoveryLevel"] == "unverified-copy" and case["verificationLevel"] == "reduced" and
            case["recoveryGuarantee"] == "unverified-copy" and "backup.checkpoint-unverifiable-geometry" in case["waivers"] and
            case["bodyCountAndSolid"] is True and case["unverifiedCopy"], "The single gear did not save at reduced verification", case)

    # auto_cleanup_geometry_hand_edit (C1): a gear with no recorded proof, its dimension changed by hand from another process. The
    # cleanup must ask, whether SolidWorks raised a notice for the edit or only the update stamp moved.
    edited = create(r, "unproven gear for a geometry hand edit", GEAR, radius=0.015)
    r.hand_edit(edited["title"], "geometry")
    asked = r.client.call("sw_cleanup_change", artifactRefs=[edited["artifactRef"]])
    asked = r.wait_change(asked, approve=batch_approval([edited]))
    record = r.change_record(asked.get("changeId")) if asked.get("changeId") else {}
    plan = ((record.get("approval") or {}).get("plan") or {})
    r.results["auto_cleanup_geometry_hand_edit"] = case = dict(
        ok=asked.get("ok"), closed=sum(1 for a in asked.get("artifacts") or [] if a.get("disposition") == "closed"), waivers=waiver_rules(asked),
        confirmations=[s["stage"] for s in record.get("stages") or []].count("confirming"), consent=policy(asked).get("consent"),
        discardReasons=[reason for row in plan.get("dispositions") or [] for reason in row.get("discardReasons") or []],
        changeId=asked.get("changeId"), error=asked.get("error"))
    r.record("case", name="auto_cleanup_geometry_hand_edit", **case)
    require(case["ok"] and case["closed"] == 1 and case["confirmations"] == 1 and case["consent"] == "user" and case["discardReasons"],
            "The hand-edited gear with no proof did not ask before closing", case)

    # auto_cleanup_batch (#20): 13 agent-made parts from several changes, some without proof, closed in one call. One part edited
    # by hand asks once (floor-ask); the others close without a question.
    parts = [create(r, f"cleanup part {index}", GEAR if index % 4 == 0 else BOX, radius=0.012, width=0.03 + 0.002 * index) for index in range(13)]
    hand = parts[5]
    r.hand_edit(hand["title"])
    started = monotonic()
    cleanup = r.client.call("sw_cleanup_change", artifactRefs=[part["artifactRef"] for part in parts])
    cleanup = r.wait_change(cleanup, approve=batch_approval(parts), timeout=1800)
    r.record("timing", step="cleanup batch of 13", milliseconds=round((monotonic() - started) * 1000))
    r.record("snippet", label="cleanup batch", result=cleanup)
    record = r.change_record(cleanup.get("changeId")) if cleanup.get("changeId") else {}
    r.results["auto_cleanup_batch"] = case = dict(
        ok=cleanup.get("ok"), outcome=cleanup.get("outcome"), closed=sum(1 for a in cleanup.get("artifacts") or [] if a.get("disposition") == "closed"),
        waivers=waiver_rules(cleanup), recoveryLevel=cleanup.get("recoveryLevel"), consent=policy(cleanup).get("consent"),
        confirmations=[s["stage"] for s in record.get("stages") or []].count("confirming"), approvals=r.approvals.get(cleanup.get("changeId"), 0),
        origins=sorted({part["changeId"] for part in parts}).__len__(), changeId=cleanup.get("changeId"), error=cleanup.get("error"))
    r.record("case", name="auto_cleanup_batch", **case)
    require(case["ok"] and case["closed"] == 13 and case["origins"] == 13, "The batch did not close all 13 parts", case)
    require("proof.cleanup-unproven" in case["waivers"] and case["confirmations"] == 1 and case["approvals"] == 1 and case["consent"] == "user",
            "The hand-edited part did not ask exactly once", case)

    # A dirty part after a worker recycle: no change notices survive, so closing it asks.
    late = create(r, "part before the worker recycle", BOX, width=0.05)
    ps(RESTART_WORKER.replace("INSTANCE", r.instance))
    r.record("worker.restarted")
    r.wait_ready()
    after = r.client.call("sw_cleanup_change", artifactRefs=[late["artifactRef"]])
    after = r.wait_change(after, approve=batch_approval([late]))
    record = r.change_record(after.get("changeId")) if after.get("changeId") else {}
    r.results["auto_cleanup_after_recycle"] = case = dict(
        ok=after.get("ok"), closed=sum(1 for a in after.get("artifacts") or [] if a.get("disposition") == "closed"), waivers=waiver_rules(after),
        confirmations=[s["stage"] for s in record.get("stages") or []].count("confirming"), consent=policy(after).get("consent"),
        changeId=after.get("changeId"), error=after.get("error"))
    r.record("case", name="auto_cleanup_after_recycle", **case)
    require(case["ok"] and case["closed"] == 1 and case["confirmations"] == 1 and case["consent"] == "user",
            "The dirty part after a worker recycle did not ask", case)

    # Guarded is unchanged: an unproven part still refuses cleanup.
    r.set_mode("guarded")
    unproven = create(r, "unproven part under Guarded", GEAR, radius=0.015)
    guarded = r.client.call("sw_cleanup_change", changeId=unproven["changeId"], artifactRefs=[unproven["artifactRef"]])
    guarded = r.wait_change(guarded)
    r.results["guarded_cleanup_unproven"] = case = refusal(guarded)
    r.record("case", name="guarded_cleanup_unproven", **case)
    require(case["ruleId"] == "proof.cleanup-unproven", "Guarded did not refuse the unproven cleanup as before", case)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", choices=["loaded", "session"])
    parser.add_argument("--ready", required=True, help="the spike's ready.json (Windows path)")
    parser.add_argument("--instance", default="s11s4b")
    parser.add_argument("--approval-helper", default=r"C:\SwAgentBuild\spec11-s4b\tools\approve-dev-write.ps1")
    parser.add_argument("--keep-fixture", action="store_true")
    args = parser.parse_args()
    r = Run(args)
    try:
        (run_loaded if args.fixture == "loaded" else run_session)(r)
        r.record("summary", results=r.results, passed=True)
    except Failed as error:
        r.record("summary", results=r.results, passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
