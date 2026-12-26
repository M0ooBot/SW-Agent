#!/usr/bin/env python3
"""Live acceptance for SPEC/11 §14 (stage S1c): SolidWorks startup dialogs through a named test instance.

Runs a test instance's Debug bridge (installed with tools/dev-install.ps1 -Instance <name> -SkipTask) against one
disposable SolidWorks, drives it through the instance's shim and records the evidence in a new folder:

  ok-cancel-then-toolbar  A disposable SolidWorks that shows its toolbar message while it starts (--pid, --start-ticks).
                          The runner shows its own OK/Cancel test box owned by that message box, so the startup watch
                          reports the test box: sw_status must say waiting_on_dialog with its text, a call must get
                          sw_modal_dialog, and the box must stay unanswered. The runner then cancels its own box; the
                          bridge must press OK on the toolbar message, attach, and show the acknowledgement in
                          sw_status.health and the bridge log.
  attach                  A disposable SolidWorks already started (--pid, --start-ticks): attach, then the fixtures.
  start                   The runner starts a disposable SolidWorks (--sw-year) through WMI with the bridge already
                          running; the bridge must answer any known startup message itself and attach.

Never point it at a SolidWorks you did not start for the test. The runner leaves the SolidWorks running; end it
yourself when idle (do not ExitApp a SolidWorks whose toolbar layout was reset; see DESIGN.md §7.3).
"""

import argparse
import importlib.util
import json
import subprocess
import sys
import time
from contextlib import ExitStack
from datetime import datetime, timezone
from pathlib import Path, PureWindowsPath
from queue import Empty, Queue
from threading import Thread

# Loaded by path: the start of a disposable SolidWorks is the live scripts' own.
_spec = importlib.util.spec_from_file_location("s2", Path(__file__).with_name("s11-s2-acceptance.py"))
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)

TEST_TEXT = "SW-Agent S1c test: an OK/Cancel box over a starting SolidWorks. SW-Agent must not answer it."


def win_to_wsl(path):
    p = PureWindowsPath(path)
    return Path("/mnt") / p.drive[0].lower() / Path(*p.parts[1:])


def powershell(command, timeout=60):
    out = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
                         capture_output=True, text=True, timeout=timeout, check=True)
    return out.stdout.strip()


def local_appdata():
    return powershell("[Environment]::GetFolderPath('LocalApplicationData')")


class Shim:
    def __init__(self, stack, exe, instance, environment=None):
        self.process = subprocess.Popen([str(exe), "--instance", instance, "--caller", "windows"],
                                        stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, encoding="utf-8", env=environment)
        stack.callback(self.close)
        self.queue = Queue()
        self.sequence = 0
        Thread(target=self._drain, daemon=True).start()
        self.rpc("initialize", {"protocolVersion": "2025-11-25", "capabilities": {},
                                "clientInfo": {"name": "e3-startup-dialogs", "version": "1"}})
        self._write({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _drain(self):
        for line in self.process.stdout:
            self.queue.put(json.loads(line))
        self.queue.put(None)

    def _write(self, message):
        self.process.stdin.write(json.dumps(message) + "\n")
        self.process.stdin.flush()

    def rpc(self, method, params, seconds=60):
        self.sequence += 1
        self._write({"jsonrpc": "2.0", "id": self.sequence, "method": method, "params": params})
        deadline = time.monotonic() + seconds
        while True:
            message = self.queue.get(timeout=max(.1, deadline - time.monotonic()))
            if message is None:
                raise RuntimeError("the shim exited")
            if message.get("id") == self.sequence:
                if "error" in message:
                    raise RuntimeError(message["error"])
                return message["result"]

    def call(self, tool, **arguments):
        result = self.rpc("tools/call", {"name": tool, "arguments": arguments})
        payload = result.get("structuredContent")
        if payload is None:
            payload = json.loads(result["content"][0]["text"])
        return payload, bool(result.get("isError"))

    def close(self):
        try:
            self.process.stdin.close()
            self.process.wait(timeout=10)
        except (OSError, subprocess.TimeoutExpired):
            self.process.kill()


def startup_box(pid):
    """The shown top-level #32770 windows of the process (handle, owner, caption), as Win32 reads them."""
    script = r"""
Add-Type -Name N -Namespace S -MemberDefinition @'
public delegate bool P(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(P p, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetWindow(System.IntPtr h, uint c);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int InternalGetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
$out = @()
[S.N]::EnumWindows({ param($h, $l) $p = 0; [void][S.N]::GetWindowThreadProcessId($h, [ref]$p)
  $c = New-Object Text.StringBuilder 64; [void][S.N]::GetClassName($h, $c, 64)
  if ($p -eq PID -and [S.N]::IsWindowVisible($h) -and $c.ToString() -eq '#32770') {
    $t = New-Object Text.StringBuilder 256; [void][S.N]::InternalGetWindowText($h, $t, 256)
    $script:out += [pscustomobject]@{ hwnd = [int64]$h; owner = [int64][S.N]::GetWindow($h, 4); caption = $t.ToString() } }
  $true }, [IntPtr]::Zero) | Out-Null
ConvertTo-Json -Compress -InputObject @($out)
""".replace("PID", str(pid))
    text = powershell(script)
    return json.loads(text) if text else []


SAVE_QUESTION = ("This document was saved in an older version of SOLIDWORKS. "
                 "Do you want to save it in the current version? (SW-Agent S1c fixture)")


def fixtures(args, shim, status, step, require, evidence):
    """After attach: the known text with OK alone is pressed; a Yes/No question is left to the user (here, the runner)."""
    def raise_box(buttons, text):
        return subprocess.Popen([str(args.fixtures), "raise", str(args.pid), str(buttons), text],
                                stdout=subprocess.PIPE, text=True)

    known = raise_box(2, "Toolbar information is inconsistent, default toolbar setting will be used.")  # swMbOk
    try:
        out = known.communicate(timeout=60)[0].strip()
    except subprocess.TimeoutExpired:
        known.kill()
        require(False, "the attached SolidWorks' OK-only toolbar message was not answered within 60 s")
    step("OK-only toolbar message raised after attach was answered", fixture=out)
    after = status()
    acknowledged = [w for w in after["health"]["warnings"] if w["kind"] == "acknowledged" and "while SolidWorks started" not in w["message"]]
    require(acknowledged, "the acknowledgement after attach is in sw_status.health")
    evidence["acknowledgedAfterAttach"] = acknowledged

    question = raise_box(5, SAVE_QUESTION)  # swMbYesNo
    time.sleep(15)
    require(question.poll() is None, "the Yes/No question was answered by someone")
    seen = status()
    step("Yes/No save question after attach left unanswered for 15 s", userDialog=seen.get("userDialog"), connection=seen.get("connection"))
    require((seen.get("userDialog") or {}).get("text") == SAVE_QUESTION, "sw_status names the question as the user's dialog")
    # The runner answers its own fixture, and only it: the task dialog of that process whose UI Automation text holds the
    # fixture's marker gets No (IDNO, 7) through TDM_CLICK_BUTTON.
    posted = powershell(
        "Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes; "
        "Add-Type -Name W -Namespace Q -MemberDefinition '"
        "public delegate bool P(System.IntPtr h, System.IntPtr l);"
        "[DllImport(\"user32.dll\")] public static extern bool EnumWindows(P p, System.IntPtr l);"
        "[DllImport(\"user32.dll\")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);"
        "[DllImport(\"user32.dll\")] public static extern bool IsWindowVisible(System.IntPtr h);"
        "[DllImport(\"user32.dll\", CharSet=CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);"
        "[DllImport(\"user32.dll\")] public static extern bool PostMessageW(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);'; "
        "$boxes = New-Object System.Collections.Generic.List[IntPtr]; "
        "[Q.W]::EnumWindows({ param($h, $l) $p = 0; [void][Q.W]::GetWindowThreadProcessId($h, [ref]$p); "
        "$c = New-Object Text.StringBuilder 64; [void][Q.W]::GetClassName($h, $c, 64); "
        f"if ($p -eq {args.pid} -and [Q.W]::IsWindowVisible($h) -and $c.ToString() -eq '#32770') {{ $boxes.Add($h) }}; $true }}, [IntPtr]::Zero) | Out-Null; "
        "$n = 0; foreach ($h in $boxes) { $e = [System.Windows.Automation.AutomationElement]::FromHandle($h); "
        "$text = ($e.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join ' '; "
        "if ($text -like '*(SW-Agent S1c fixture)*') { [void][Q.W]::PostMessageW($h, 0x466, [IntPtr]7, [IntPtr]::Zero); $n++ } }; $n")
    require(posted == "1", f"the runner found exactly its own question to answer ({posted})")
    out = question.communicate(timeout=30)[0].strip()
    step("the runner answered its own question with No", posted=posted, fixture=out)
    require("answer=" in out, "the fixture's call returned")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("case", choices=["ok-cancel-then-toolbar", "start", "attach"])
    parser.add_argument("--instance", default="s11c")
    parser.add_argument("--pid", type=int)
    parser.add_argument("--start-ticks", type=int)
    parser.add_argument("--sw-year", choices=["2024", "2026"], default="2026")
    parser.add_argument("--evidence", type=Path, default=Path("/mnt/c/SwAgentSpikes/s11c/runs"))
    parser.add_argument("--tray", action="store_true", help="run the bridge with its tray icon (no --test-headless), so its notifications show")
    parser.add_argument("--fixtures", type=Path, help="a COM client exe ('raise <pid> <buttons> <text>' shows SendMsgToUser2 in "
                        "the attached SolidWorks): after attach, the toolbar text with OK alone must be acknowledged, and a "
                        "save-in-new-version question with Yes/No must not be")
    args = parser.parse_args()

    local = win_to_wsl(local_appdata())
    app = local / f"SwAgent-{args.instance}" / "app"
    shim_exe = local / f"SwAgentData-{args.instance}" / "bin" / "SwAgent.Shim.exe"
    data = local / f"SwAgentData-{args.instance}"
    run_id = f"{args.case}-{datetime.now(timezone.utc):%Y%m%dT%H%M%SZ}"
    folder = args.evidence / run_id
    folder.mkdir(parents=True)
    evidence = {"case": args.case, "run": run_id, "steps": []}
    statuses = (folder / "sw_status.jsonl").open("w", encoding="utf-8")

    def step(what, **facts):
        entry = {"at": datetime.now(timezone.utc).isoformat(), "what": what, **facts}
        evidence["steps"].append(entry)
        print(json.dumps(entry), flush=True)

    def require(condition, message):
        if not condition:
            step("FAILED", reason=message)
            raise SystemExit(1)

    environment = None
    if args.case != "start" and args.pid and args.start_ticks:
        # The bridge must have the temporary folder of its SolidWorks: a run's record says which.
        temp = s2.temp_of(args.pid, args.start_ticks)
        environment = s2.temp_environment(temp) if temp else None
    if args.case == "start":
        exe = s2.SOLIDWORKS[args.sw_year]
        # Refused beside any running SolidWorks, and recorded as one a run started (s11-s2-acceptance.py).
        # Left running for the person to end, so its temporary folder stays too.
        temp = s2.new_temp_folder()
        args.pid, args.start_ticks = s2.start_disposable(exe, s2.major_of(args.sw_year), temp)
        environment = s2.temp_environment(temp)
        step("started SolidWorks", pid=args.pid, startTicks=args.start_ticks, exe=exe, temp=temp)
    require(args.pid and args.start_ticks, "--pid and --start-ticks name the disposable SolidWorks")
    evidence["solidWorks"] = {"pid": args.pid, "startTicks": args.start_ticks}

    with ExitStack() as stack:
        test_box = None
        if args.case == "ok-cancel-then-toolbar":
            boxes = startup_box(args.pid)
            toolbar = [b for b in boxes if b["caption"].startswith("SOLIDWORKS")]
            require(len(toolbar) == 1, f"the SolidWorks shows a startup message box (the toolbar message or the journal box): {boxes}")
            step("SolidWorks shows its startup box", box=toolbar[0])
            test_box = subprocess.Popen(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                                         r"C:\SwAgentSpikes\s11c\testbox.ps1", "-Owner", str(toolbar[0]["hwnd"]), "-Text", TEST_TEXT],
                                        stdout=subprocess.PIPE, text=True)
            stack.callback(lambda: test_box.poll() is None and test_box.kill())
            time.sleep(3)
            step("showed the test OK/Cancel box, owned by the SolidWorks box", owner=toolbar[0]["hwnd"])

        bridge = subprocess.Popen([str(app / "SwAgent.Bridge.exe"), "--instance", args.instance,
                                   *([] if args.tray else ["--test-headless"]), "--sw-pid", str(args.pid), "--test-allow", f"{args.pid}@{args.start_ticks}"],
                                  stdin=subprocess.PIPE, env=environment)
        def stop_bridge():
            try:
                powershell("$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; "
                           f"$q = [Threading.EventWaitHandle]::OpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{args.instance}'); "
                           "try { [void]$q.Set() } finally { $q.Dispose() }", timeout=10)
            except (subprocess.SubprocessError, OSError) as error:
                print(f"quit event: {error}", flush=True)
            try:
                bridge.wait(timeout=30)
            except subprocess.TimeoutExpired:
                bridge.kill()
        stack.callback(stop_bridge)
        step("started the test bridge", pid=bridge.pid)
        time.sleep(3)
        shim = Shim(stack, shim_exe, args.instance, environment)

        def status():
            payload, _ = shim.call("sw_status")
            statuses.write(json.dumps(payload) + "\n")
            statuses.flush()
            return payload

        def until(predicate, seconds, what):
            deadline = time.monotonic() + seconds
            last = None
            while time.monotonic() < deadline:
                last = status()
                if predicate(last):
                    return last
                time.sleep(1)
            require(False, f"{what} (last sw_status: {json.dumps(last)[:2000]})")

        if test_box is not None:
            waiting = until(lambda s: s.get("connection") == "waiting_on_dialog" and (s.get("dialog") or {}).get("text"),
                            90, "sw_status says waiting_on_dialog with the test box's text")
            step("sw_status: waiting_on_dialog", connection=waiting["connection"], dialog=waiting.get("dialog"), summary=waiting.get("summary"))
            require(waiting["dialog"]["text"] == TEST_TEXT, "the reported dialog is the test box")
            call, is_error = shim.call("sw_query", code="1")
            step("sw_query while it waits", isError=is_error, error=call.get("error"))
            require(is_error and call["error"]["code"] == "sw_modal_dialog", "a call gets sw_modal_dialog at once")
            time.sleep(15)
            require(test_box.poll() is None, "the test box is still unanswered after 15 s")
            step("the test box is still unanswered after 15 s")
            # The runner answers its own box with Cancel (its own message box: IDCANCEL to it), so the box re-enables its
            # owner as a person's answer would; ending the helper process instead would leave the owner disabled.
            hwnd = waiting["dialog"].get("hwnd")
            cancelled = powershell(
                "Add-Type -Name W -Namespace C -MemberDefinition '"
                "[DllImport(\"user32.dll\", CharSet=CharSet.Unicode)] public static extern System.IntPtr FindWindowW(string c, string t);"
                "[DllImport(\"user32.dll\")] public static extern bool PostMessageW(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);'; "
                "$h = [C.W]::FindWindowW('#32770', 'SW-Agent S1c test box'); "
                "if ($h -ne [IntPtr]::Zero) { [C.W]::PostMessageW($h, 0x111, [IntPtr]2, [IntPtr]::Zero) } else { 'none' }")
            answer = test_box.communicate(timeout=30)[0].strip()
            step("the runner cancelled its own test box", posted=cancelled, helper=answer)

        attached = until(lambda s: s.get("connection") == "attached" and s.get("state") == "ready", 240, "the bridge attaches")
        warnings = attached.get("health", {}).get("warnings", [])
        acknowledged = [w for w in warnings if w.get("kind") == "acknowledged"]
        step("attached", solidWorks=attached.get("solidWorks"), health=attached.get("health"))
        evidence["acknowledged"] = acknowledged
        if args.case == "ok-cancel-then-toolbar":
            require(acknowledged and {w["pattern"] for w in acknowledged} <= {"toolbar-inconsistent", "second-session-journal"},
                    "the known startup message was acknowledged")

        if args.fixtures:
            fixtures(args, shim, status, step, require, evidence)

    logs = sorted((data / "logs").glob("bridge-*.log"))
    lines = [line for log in logs for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
             if any(k in line for k in ("dialog.", "watchdog.startupDialog", "health.warning", "notice", "watchdog.dialog"))]
    (folder / "bridge-log-excerpt.txt").write_text("\n".join(lines[-200:]) + "\n", encoding="utf-8")
    evidence["bridgeLog"] = lines[-40:]
    (folder / "evidence.json").write_text(json.dumps(evidence, indent=2), encoding="utf-8")
    step("PASSED", evidence=str(folder))


if __name__ == "__main__":
    sys.exit(main())
