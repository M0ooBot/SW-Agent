#!/usr/bin/env python3
r"""SPEC/11 S4a acceptance: waivers, STEP export outside the tested scope, disk observation and reparse paths.

Drives the installed test-instance bridge (tools/dev-install.ps1 -Instance s11s4a) through its shim against a disposable
SolidWorks that spikes/Spike11.Safety started and holds with the fixture open (s4a-export or s4a-reparse; their ready.json
names the process). Approves the real review with tools/approve-dev-write.ps1. Writes every answer to evidence.jsonl in the run
folder. Never touches the production install or another SolidWorks.

  python3 tools/s11-s4a-acceptance.py export  --ready 'C:\SwAgentSpikes\s11s4a\runs\<run>\ready.json'
  python3 tools/s11-s4a-acceptance.py reparse --ready 'C:\SwAgentSpikes\s11s4a\runs\<run>\ready.json'
"""

import argparse
import json
import re
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, run
from threading import Thread
from time import monotonic, sleep, strftime

POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]
EXPORT = 'var targets = ctx.Params.GetFiles("targets"); var names = ctx.Params.GetFiles("fileNames"); ' \
         'for (var i = 0; i < targets.Count; i++) Kit.Docs.Export(targets[i], Path.Combine(ctx.Params.GetFolder("output"), names[i]));'
EXPORT_ONE = 'Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
SAVE = 'Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);'
SOLID = re.compile(r"=\s*(MANIFOLD_SOLID_BREP|BREP_WITH_VOIDS)\s*\(")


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
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={}, clientInfo=dict(name="S11S4aAcceptance", version="1")))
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
        self.folder = rf"C:\SwAgentSpikes\s11s4a-acceptance\{strftime('%Y%m%d-%H%M%S')}-{args.fixture}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.helper = self.folder + r"\approve-dev-write.ps1"
        ps(f"Copy-Item -LiteralPath '{args.approval_helper}' -Destination '{self.helper}'")
        self.bridge = None
        self.client = None
        self.results = {}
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
                action, destination = approve
                answer = ps(f"& '{self.helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} -SolidWorksStartTicks {self.ticks} "
                            f"-ChangeId {change} -Action '{action}' -Destination '{destination}' -AllowUnavailableInputDesktop -AsJson", timeout=120)
                self.record("approval", changeId=change, action=action, destination=destination, answer=answer)
                approved = True
            payload = self.client.call("sw_change", id=change, waitSeconds=5)
        return payload

    def snippet(self, label, approve=None, **arguments):
        arguments.setdefault("writeContract", "agent-v1")
        arguments.setdefault("recoveryPolicy", "agent-managed")
        result = self.client.call("sw_run_snippet", purpose=f"SPEC/11 S4a acceptance: {label}.", **arguments)
        result = self.wait_change(result, approve=approve)
        self.record("snippet", label=label, result=result)
        return result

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
Send ((@{ role = 'test'; protocol = 2; client = 'S11S4aAcceptance'; sessionId = [Guid]::NewGuid().ToString() }) | ConvertTo-Json -Compress)
[void]$reader.ReadLine()
Send 'safety-mode MODE'
$reader.ReadLine()
$pipe.Dispose()
"""


def stages(r, change_id):
    return [step["stage"] for step in r.change_record(change_id)["stages"]]


def solids(path):
    return len(SOLID.findall(Path(wsl(path)).read_text(encoding="utf-8", errors="replace")))


def waiver_rules(result):
    return sorted({waiver["ruleId"] for waiver in (result.get("policy") or {}).get("waivers") or []})


def run_export(r):
    fixture = r.fixture
    out = rf"{r.folder}\out"
    ps(f"New-Item -ItemType Directory -Force '{out}','{out}-single','{out}-guarded' | Out-Null")
    holder_disk = ps(f"(Get-FileHash -Algorithm SHA256 -LiteralPath '{fixture['holder']}').Hash")
    status = r.start_bridge("guarded")
    r.results["revision"] = r.revision

    # Guarded, with the assembly open: a closed export refuses on the uninspected assembly, as before, now classified
    # proof.export-ownership and overridable (step_scope_preflight runs in the reparse session, which has no assembly open).
    closed = fixture["closedEquations"]
    refused = r.snippet("Guarded export of a closed part while an assembly is open", code=EXPORT_ONE, effects="writes-new-files",
                        targets=[closed], outputFolder=out + "-guarded", params=dict(fileName="closed-gear.step"))
    error = refused.get("error") or {}
    r.results["guarded_closed_with_assembly_open"] = case = dict(
        code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"), message=error.get("message"),
        stages=stages(r, refused["changeId"]), changeId=refused.get("changeId"))
    r.record("case", name="guarded_closed_with_assembly_open", **case)
    require(case["ruleId"] == "proof.export-ownership" and case["overridable"] is True and "confirming" not in case["stages"],
            "Guarded did not refuse the closed export as before", case)

    # Guarded is unchanged apart from rule fields: a part the assembly loads hidden refuses as before.
    hidden = r.snippet("Guarded export of a part the assembly loads", code=EXPORT_ONE, effects="writes-new-files",
                       targets=[fixture["block"]], outputFolder=out + "-guarded", params=dict(fileName="block.step"))
    error = hidden.get("error") or {}
    r.results["guarded_loaded_part"] = case = dict(code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"),
                                                   message=error.get("message"), changeId=hidden.get("changeId"))
    r.record("case", name="guarded_loaded_part", **case)
    require(case["ruleId"] == "scope.live-target-hidden" and case["overridable"] is True and "visible, writable part" in (case["message"] or ""),
            "Guarded did not refuse the hidden part as before", case)

    status = r.set_mode("ask")
    asked = r.snippet("Ask: the batch needs waivers", code=EXPORT, effects="writes-new-files", targets=fixture["parts"], outputFolder=out,
                      params=dict(fileNames=[Path(p.replace("\\", "/")).stem + ".step" for p in fixture["parts"]]))
    error = asked.get("error") or {}
    r.results["ask_waivers"] = case = dict(code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"),
                                           nextStep=error.get("nextStep"), waivers=[w["ruleId"] for w in asked.get("waivers") or []],
                                           changeId=asked.get("changeId"))
    r.record("case", name="ask_waivers", **case)
    require(case["overridable"] is True and case["waivers"] and "later update" in (case["nextStep"] or ""), "Ask did not refuse with the waivers listed", case)

    status = r.set_mode("auto")
    r.record("status.auto", safetyMode=status["safetyMode"])
    # auto_step_assembly_open (#43): every part of the open assembly in one change.
    names = [Path(p.replace("\\", "/")).stem + ".step" for p in fixture["parts"]]
    batch = r.snippet("Auto: export every part of the open assembly", approve=("Export", out), code=EXPORT, effects="writes-new-files",
                      targets=fixture["parts"], outputFolder=out, params=dict(fileNames=names), timeoutMinutes=20)
    targets = batch.get("targets") or []
    files = {Path(t["destination"].replace("\\", "/")).name: dict(outcome=t["outcome"], solidBodies=t.get("solidBodies"),
                                                                     onDisk=solids(t["destination"]) if t["outcome"] == "exported" else None)
             for t in targets}
    holder_after = ps(f"(Get-FileHash -Algorithm SHA256 -LiteralPath '{fixture['holder']}').Hash")
    r.results["auto_step_assembly_open"] = case = dict(
        ok=batch.get("ok"), outcome=batch.get("outcome"), exported=batch.get("exported"), files=files, waivers=waiver_rules(batch),
        warnings=batch.get("warnings"), recoveryLevel=(batch.get("policy") or {}).get("recoveryLevel"), assemblyFileUnchanged=holder_disk == holder_after,
        changeId=batch.get("changeId"), backupDir=batch.get("backupDir"))
    r.record("case", name="auto_step_assembly_open", **case)
    expected = {"twin.step": 2}
    require(case["ok"] and case["exported"] == len(fixture["parts"]) and all(
        f["outcome"] == "exported" and f["onDisk"] == expected.get(name, 1) == f["solidBodies"] for name, f in files.items()),
        "The batch did not export every part with its body count", case)
    for rule in ("scope.export-batch", "scope.live-target-hidden", "proof.live-target-referenced", "scope.step-equations",
                 "scope.step-external-references", "proof.export-ownership"):
        require(rule in case["waivers"], f"The batch did not record {rule}", case)
    require(case["assemblyFileUnchanged"] and any("unsaved" in w for w in case["warnings"] or []), "The assembly changed or the dirty part was not warned", case)

    # A single part the assembly loads: the loaded-model export with its verified backup restore, then undo.
    single = r.snippet("Auto: export one loaded part", approve=("Export", out + r"-single\derived.step"), code=EXPORT_ONE,
                       effects="writes-new-files", targets=[fixture["derived"]], outputFolder=out + "-single", params=dict(fileName="derived.step"))
    undo = r.client.call("sw_undo_change", changeId=single.get("changeId")) if single.get("ok") else {}
    undo = r.wait_change(undo, approve=("Remove", out + r"-single\derived.step")) if undo else {}
    r.record("snippet", label="undo the single export", result=undo)
    r.results["auto_loaded_single"] = case = dict(
        ok=single.get("ok"), waivers=waiver_rules(single), loadedExport=single.get("loadedExport"), undo=undo.get("outcome"),
        removed=ps(f"Test-Path -LiteralPath '{out}-single\\derived.step'") == "False", changeId=single.get("changeId"), undoChangeId=undo.get("changeId"))
    r.record("case", name="auto_loaded_single", **case)
    require(case["ok"] and "backup.checkpoint-external-references" not in case["waivers"] and "scope.step-external-references" in case["waivers"],
            "The single loaded export did not record its waivers", case)


POINT = re.compile(r"#(\d+)\s*=\s*CARTESIAN_POINT\s*\(\s*'[^']*'\s*,\s*\(([^)]*)\)\s*\)")
VERTEX = re.compile(r"=\s*VERTEX_POINT\s*\(\s*'[^']*'\s*,\s*#(\d+)\s*\)")


def vertex_extents(path):
    """The sorted extents (mm) of the vertices of the solids in a STEP file: which base-part state an in-context export used."""
    text = Path(wsl(path)).read_text(encoding="utf-8", errors="replace")
    points = {match.group(1): [float(value) for value in match.group(2).split(",")] for match in POINT.finditer(text)}
    vertices = [points[match.group(1)] for match in VERTEX.finditer(text) if match.group(1) in points]
    if not vertices:
        return None
    return sorted(round(max(v[axis] for v in vertices) - min(v[axis] for v in vertices), 3) for axis in range(3))


def run_context(r):
    fixture = r.fixture
    out = rf"{r.folder}\out"
    ps(f"New-Item -ItemType Directory -Force '{out}','{out}-guarded' | Out-Null")
    r.start_bridge("guarded")
    r.results["revision"] = r.revision
    refused = r.snippet("Guarded export of a closed in-context part", code=EXPORT_ONE, effects="writes-new-files",
                        targets=[fixture["closedDerived"]], outputFolder=out + "-guarded", params=dict(fileName="cderived.step"))
    error = refused.get("error") or {}
    r.results["guarded_in_context"] = case = dict(code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"),
                                                  stages=stages(r, refused["changeId"]), changeId=refused.get("changeId"))
    r.record("case", name="guarded_in_context", **case)
    require(case["ruleId"] == "scope.step-external-references" and case["overridable"] is True and "confirming" not in case["stages"],
            "Guarded did not refuse the in-context part in preflight", case)

    r.set_mode("auto")
    for name, part, base in (("closed_in_context", fixture["closedDerived"], "closed"), ("closed_dirty_dependency", fixture["dirtyDerived"], "dirty")):
        leaf = Path(part.replace("\\", "/")).stem + ".step"
        result = r.snippet(f"Auto export of {name}", code=EXPORT_ONE, effects="writes-new-files", targets=[part], outputFolder=out,
                           params=dict(fileName=leaf))
        policy = result.get("policy") or {}
        waivers = {w["ruleId"]: w["message"] for w in policy.get("waivers") or []}
        destination = rf"{out}\{leaf}"
        exported = result.get("ok") and ps(f"Test-Path -LiteralPath '{destination}'") == "True"
        extents = vertex_extents(destination) if exported else None
        findings = [f for f in result.get("findings") or [] if f.get("kind") == "snapshotReferencesLoaded"]
        r.results[name] = case = dict(ok=result.get("ok"), error=result.get("error"), waivers=waivers, extents=extents,
                                      referencesLoaded=[f.get("detail") for f in findings], changeId=result.get("changeId"),
                                      usedState=None if extents is None else "unsaved (45 mm)" if 45.0 in extents else "saved (30 mm)" if 30.0 in extents else "other")
        r.record("case", name=name, **case)
        require(case["ok"] and extents is not None, f"The {name} export did not succeed", case)
        require("scope.step-external-references" in waivers, f"The {name} export did not record its external references", case)
        if base == "closed":
            # 2026 loads the closed base as a document of its own (reported and closed again); 2024 rebuilds without one.
            require(extents == [10.0, 20.0, 30.0], "The closed in-context export did not use the saved base", case)
        else:
            message = waivers.get("scope.export-dirty-dependency", "")
            require(message, "The dirty dependency was not recorded", case)
            unsaved = 45.0 in extents
            require(("includes those unsaved changes" in message) == unsaved,
                    "The dirty-dependency waiver message does not say what the export did", case)
    # The session is as it was: the base the closed export loaded is not left open.
    docs = r.client.call("sw_query", code="Kit.Read.OpenDocuments()")
    r.results["context_session"] = dict(documents=docs.get("value"))
    r.record("case", name="context_session", documents=docs.get("value"))


def run_reparse(r):
    fixture = r.fixture
    r.start_bridge("guarded")
    r.results["revision"] = r.revision
    out = rf"{r.folder}\out"
    ps(f"New-Item -ItemType Directory -Force '{out}' | Out-Null")

    # step_scope_preflight (Guarded): the closed part's equations refuse in preflight, before any review.
    refused = r.snippet("Guarded export of a closed part with equations", code=EXPORT_ONE, effects="writes-new-files",
                        targets=[fixture["closedEquations"]], outputFolder=out, params=dict(fileName="closed-gear.step"))
    error = refused.get("error") or {}
    r.results["step_scope_preflight"] = case = dict(
        code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"), message=error.get("message"),
        stages=stages(r, refused["changeId"]), changeId=refused.get("changeId"), actDispatched=refused.get("actDispatched"))
    r.record("case", name="step_scope_preflight", **case)
    require(case["ruleId"] == "scope.step-equations" and case["overridable"] is True and case["code"] == "preflight_failed"
            and "confirming" not in case["stages"] and case["actDispatched"] is False, "The equation refusal did not come before the review", case)
    refused = r.snippet("Guarded live save through a junction", code=SAVE, effects="modifies-models", targets=[fixture["part"]])
    error = refused.get("error") or {}
    r.results["guarded_reparse"] = case = dict(code=error.get("code"), ruleId=error.get("ruleId"), overridable=error.get("overridable"),
                                               message=error.get("message"), changeId=refused.get("changeId"))
    r.record("case", name="guarded_reparse", **case)
    require(case["ruleId"] == "proof.path-reparse" and case["overridable"] is True, "Guarded did not refuse the reparse path overridably", case)

    # legacy_revision_next_step (#5): the legacy closed STEP request (no writeContract). Where the route is qualified it runs
    # through its review; where it is not, the refusal names the revision and the route.
    legacy_out = rf"{r.folder}\legacy"
    ps(f"New-Item -ItemType Directory -Force '{legacy_out}' | Out-Null")
    legacy = r.client.call("sw_run_snippet", code=EXPORT_ONE, purpose="SPEC/11 S4a acceptance: legacy closed STEP.", effects="writes-new-files",
                           targets=[fixture["closedPlain"]], outputFolder=legacy_out, params=dict(fileName="plain.step"))
    legacy = r.wait_change(legacy, approve=("Create", legacy_out + r"\plain.step"))
    r.record("snippet", label="legacy closed STEP", result=legacy)
    error = legacy.get("error") or {}
    written = ps(f"Test-Path -LiteralPath '{legacy_out}\\plain.step'") == "True"
    r.results["legacy_revision_next_step"] = case = dict(
        ok=legacy.get("ok"), code=error.get("code"), ruleId=error.get("ruleId"), message=error.get("message"), nextStep=error.get("nextStep"),
        written=written, solids=solids(legacy_out + r"\plain.step") if written else None, changeId=legacy.get("changeId"), revision=r.revision)
    r.record("case", name="legacy_revision_next_step", **case)
    require((case["ok"] and case["solids"] == 1) or (r.revision in (case["message"] or "") and case["nextStep"]),
            "The legacy closed STEP neither exported nor named the revision with a next step", case)

    r.set_mode("auto")
    saved = r.snippet("Auto live save through a junction", approve=("Save", fixture["part"]), code=SAVE, effects="modifies-models",
                      targets=[fixture["part"]])
    r.results["auto_onedrive_part"] = case = dict(
        ok=saved.get("ok"), waivers=waiver_rules(saved), reparse=saved.get("reparse"), verified=saved.get("reparseIdentityVerified"),
        hashOnly=saved.get("observedByHashOnly"), changeId=saved.get("changeId"), backupDir=saved.get("backupDir"))
    r.record("case", name="auto_onedrive_part", **case)
    require(case["ok"] and {"proof.path-reparse", "proof.write-disk-observation"} <= set(case["waivers"]) and case["verified"] is True
            and case["hashOnly"], "The live save through the junction did not verify", case)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", choices=["export", "reparse", "context"])
    parser.add_argument("--ready", required=True, help="the spike's ready.json (Windows path)")
    parser.add_argument("--instance", default="s11s4a")
    parser.add_argument("--approval-helper", default=r"C:\SwAgentBuild\spec11-s4a\tools\approve-dev-write.ps1")
    parser.add_argument("--keep-fixture", action="store_true")
    args = parser.parse_args()
    r = Run(args)
    try:
        {"export": run_export, "reparse": run_reparse, "context": run_context}[args.fixture](r)
        r.record("summary", results=r.results, passed=True)
    except Failed as error:
        r.record("summary", results=r.results, passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
