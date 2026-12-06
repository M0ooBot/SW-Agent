#!/usr/bin/env python3
r"""SPEC/11 S5 acceptance: Ask mode's override review and session allowances, live.

Drives the installed test-instance bridge (tools/dev-install.ps1 -Instance s11s5) through its shim against a disposable
SolidWorks that spikes/Spike11.Safety started and holds with the s4a-export fixture open (an assembly that loads eight parts
hidden; its ready.json names the process). The bridge runs in Ask with SW_AGENT_TEST_WRITE_EVIDENCE=1, and every review is
answered through its real window with tools/approve-dev-override.ps1, which also captures it (96 and 144 DPI renders of the live
window). Writes every answer to evidence.jsonl in the run folder. Never touches the production install or another SolidWorks.

  python3 tools/s11-s5-acceptance.py --ready 'C:\SwAgentSpikes\s11s5\runs\<run>\ready.json'
"""

import argparse
import base64
import json
import os
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, run
from threading import Thread
from time import monotonic, sleep, strftime

POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]
EXPORT = 'var targets = ctx.Params.GetFiles("targets"); var names = ctx.Params.GetFiles("fileNames"); ' \
         'for (var i = 0; i < targets.Count; i++) Kit.Docs.Export(targets[i], Path.Combine(ctx.Params.GetFolder("output"), names[i]));'
UNRESTRICTED = "ctx.SetResult(ctx.Document!.GetTitle());"
READ_TREE = 'ctx.SetResult(Kit.Read.FeatureTree(ctx.Params.GetFiles("targets")[0]).Count);'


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

    def __init__(self, shim, instance, name):
        self.process = Popen([shim, "--instance", instance, "--caller", "windows"], stdin=PIPE, stdout=PIPE, text=True, encoding="utf-8")
        self.output = Queue()
        self.sequence = 0

        def read():
            for line in self.process.stdout:
                self.output.put(json.loads(line))
            self.output.put(None)

        Thread(target=read, daemon=True).start()
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={}, clientInfo=dict(name=name, version="1")))
        self.process.stdin.write(json.dumps(dict(jsonrpc="2.0", method="notifications/initialized", params={})) + "\n")
        self.process.stdin.flush()

    def rpc(self, method, params, timeout=300):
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

    def call(self, name, timeout=300, **arguments):
        result = self.rpc("tools/call", dict(name=name, arguments=arguments), timeout=timeout)
        return json.loads(result["content"][0]["text"])

    def close(self):
        self.process.stdin.close()
        self.process.wait(timeout=15)


TEST_COMMAND = r"""
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-INSTANCE", 'InOut', 'Asynchronous')
$pipe.Connect(5000)
$utf8 = New-Object System.Text.UTF8Encoding $false
$reader = [IO.StreamReader]::new($pipe)
function Send($line) { $bytes = $utf8.GetBytes($line + [char]10); $pipe.Write($bytes, 0, $bytes.Length); $pipe.Flush() }
Send ((@{ role = 'test'; protocol = 2; client = 'S11S5Acceptance'; sessionId = [Guid]::NewGuid().ToString() }) | ConvertTo-Json -Compress)
[void]$reader.ReadLine()
Send 'COMMAND'
$reader.ReadLine()
$pipe.Dispose()
"""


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
        self.folder = rf"C:\SwAgentSpikes\s11s5-acceptance\{strftime('%Y%m%d-%H%M%S')}"
        ps(rf"New-Item -ItemType Directory -Force '{self.folder}','{self.folder}\captures' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.helper = self.folder + r"\approve-dev-override.ps1"
        ps(f"Copy-Item -LiteralPath '{args.override_helper}' -Destination '{self.helper}'")
        self.bridge = None
        self.client = None
        self.results = {}
        self.revision = None
        # Request keys are durable in the instance's change history: each run uses its own.
        self.key = "s5-" + strftime("%H%M%S")

    def record(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False, default=str)
        self.evidence.write(line + "\n")
        self.evidence.flush()
        print(line[:700], flush=True)

    def command(self, line):
        answer = json.loads(ps(TEST_COMMAND.replace("INSTANCE", self.instance).replace("COMMAND", line)))
        self.record("testCommand", line=line, answer=answer)
        return answer

    def start_bridge(self):
        self.quit_bridge()
        # The visible bridge (its tray) shows the real review windows the helper answers; evidence lets it capture them.
        env = dict(os.environ, SW_AGENT_TEST_WRITE_EVIDENCE="1",
                   WSLENV=":".join(filter(None, [os.environ.get("WSLENV"), "SW_AGENT_TEST_WRITE_EVIDENCE"])))
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-commands", "--test-approve-writes",
                             "--sw-pid", str(self.pid), "--test-allow", f"{self.pid}@{self.ticks}"], stdin=PIPE, cwd=self.app, env=env)
        sleep(2)
        self.client = Shim(self.shim, self.instance, "S11S5Acceptance")
        deadline = monotonic() + 600
        while monotonic() < deadline:
            status = self.client.call("sw_status")
            solidworks = status.get("solidWorks") or {}
            if status.get("state") == "ready" and solidworks.get("pid") == self.pid:
                self.revision = solidworks.get("revision")
                self.record("bridge.attached", revision=self.revision)
                return
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def set_mode(self, mode):
        answer = self.command(f"safety-mode {mode}")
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

    def change_record(self, change_id):
        return json.loads(Path(wsl(self.data + rf"\changes\{change_id}.json")).read_text(encoding="utf-8"))

    def stages(self, change_id):
        return [step["stage"] for step in self.change_record(change_id)["stages"]]

    def wait_confirming(self, payload, timeout=600):
        """Polls until the change or read waits for the user's answer; returns its id."""
        deadline = monotonic() + timeout
        while payload.get("pending") and payload.get("stage") != "confirming":
            require(monotonic() < deadline, "The request never waited for the review", payload)
            payload = self.client.call("sw_change", id=payload.get("changeId") or payload["id"], waitSeconds=5)
        require(payload.get("pending") and payload.get("stage") == "confirming", "The request did not wait for the user's answer", payload)
        return payload["id"]

    def finish(self, request_id, timeout=900):
        deadline = monotonic() + timeout
        while True:
            payload = self.client.call("sw_change", id=request_id, waitSeconds=10)
            if not payload.get("pending"):
                return payload
            require(monotonic() < deadline, "The request did not finish", payload)

    def rules(self, request_id):
        if request_id.startswith("r_"):
            return "mode.observed-read"
        record = self.change_record(request_id)
        waivers = ((record.get("approval") or {}).get("plan") or {}).get("waivers") or []
        return ",".join(w["ruleId"] for w in waivers) if waivers else "mode.unrestricted"

    def answer(self, request_id, answer, code=None, capture=None):
        rules = self.rules(request_id)
        code_arg = "" if code is None else " -Code " + ps_quote(code)
        if capture:
            shot = json.loads(ps(f"& '{self.helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} -SolidWorksStartTicks {self.ticks} "
                                 f"-Id {request_id} -Rules '{rules}' -Answer inspect{code_arg}", timeout=120))
            for dpi in ("96", "144"):
                target = Path(wsl(self.folder)) / "captures" / f"{capture}-{self.revision}-{dpi}.png"
                target.write_bytes(base64.b64decode(shot["png" + dpi]))
            self.record("capture", id=request_id, name=capture, rules=shot.get("rules"), heading=shot.get("heading"),
                        showActivated=shot.get("showActivated"), topmost=shot.get("topmost"),
                        foregroundPreservedAtShow=shot.get("foregroundPreservedAtShow"), nativeDpi=shot.get("nativeDpi"))
            require(shot.get("showActivated") is False and shot.get("topmost") is True, "The review took focus or is not topmost", shot)
        reply = ps(f"& '{self.helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} -SolidWorksStartTicks {self.ticks} "
                   f"-Id {request_id} -Rules '{rules}' -Answer {answer}{code_arg}", timeout=120)
        self.record("review.answered", id=request_id, answer=answer, rules=rules, reply=reply)
        return rules

    def close(self):
        try:
            self.stop_bridge()
        except Exception as error:  # noqa: BLE001 - cleanup reports and goes on
            self.record("cleanup.bridgeStopFailed", error=str(error))
        if not self.args.keep_fixture:
            Path(wsl(self.ready["release"])).write_text("released by the acceptance runner", encoding="utf-8")
            self.record("fixture.released", release=self.ready["release"])
        self.evidence.close()


def ps_quote(text):
    return "'" + text.replace("'", "''") + "'"


def waiver_decisions(result):
    return {w["ruleId"]: w["decision"] for w in (result.get("policy") or {}).get("waivers") or []}


def case(r, name, **fields):
    r.results[name] = fields
    r.record("case", name=name, **fields)
    return fields


def run_ask(r):
    fixture = r.fixture
    out = rf"{r.folder}\out"
    ps(f"New-Item -ItemType Directory -Force '{out}' | Out-Null")
    r.start_bridge()
    status = r.set_mode("ask")
    mode = status["safetyMode"]
    case(r, "status_ask", relaxes=mode["relaxes"], unrestrictedSnippets=mode["unrestrictedSnippets"], observedReads=mode["observedReads"],
         allowances=mode["allowances"])
    require(mode["unrestrictedSnippets"] == "ask" and mode["observedReads"] == "ask" and "proof" in mode["relaxes"], "Ask status", mode)

    # S4a in Ask (#43): the batch export with its six waivers, one window with the write review inside. Cancel declines; the same
    # requestKey asks again; Allow once runs it.
    names = [Path(p.replace("\\", "/")).stem + ".step" for p in fixture["parts"]]
    batch = dict(code=EXPORT, effects="writes-new-files", targets=fixture["parts"], outputFolder=out, params=dict(fileNames=names),
                 writeContract="agent-v1", recoveryPolicy="agent-managed", requestKey=f"{r.key}-batch", timeoutMinutes=20,
                 purpose="SPEC/11 S5 acceptance: export every part of the open assembly in Ask.")
    first = r.wait_confirming(r.client.call("sw_run_snippet", **batch))
    rules = r.answer(first, "decline", capture="s4a-batch")
    declined = r.finish(first)
    error = declined.get("error") or {}
    written = ps(f"(Get-ChildItem -LiteralPath '{out}' -Filter *.step | Measure-Object).Count")
    case(r, "ask_s4a_batch_declined", changeId=first, rules=rules, code=error.get("code"), declined=declined.get("declined"),
         reason=error.get("reason"), overridable=error.get("overridable"), stages=r.stages(first), stepFiles=written,
         actDispatched=declined.get("actDispatched"))
    require(error.get("code") == "not_confirmed" and declined.get("declined") is True and error.get("reason") == "declined"
            and "acting" not in r.stages(first) and written == "0" and len(rules.split(",")) >= 6, "The declined batch", r.results["ask_s4a_batch_declined"])
    second = r.wait_confirming(r.client.call("sw_run_snippet", **batch))
    require(second != first, "The same requestKey replayed the declined change instead of asking again", dict(first=first, second=second))
    r.answer(second, "once")
    allowed = r.finish(second)
    decisions = waiver_decisions(allowed)
    case(r, "ask_s4a_batch_allowed", changeId=second, ok=allowed.get("ok"), exported=allowed.get("exported"), decisions=decisions,
         consent=(allowed.get("policy") or {}).get("consent"))
    require(allowed.get("ok") and allowed.get("exported") == len(fixture["parts"]) and decisions and set(decisions.values()) == {"asked"}
            and (allowed.get("policy") or {}).get("consent") == "user", "The allowed batch", r.results["ask_s4a_batch_allowed"])

    # S2 in Ask: the unrestricted snippet, one window with its code, purpose and targets.
    unrestricted = dict(code=UNRESTRICTED, effects="unrestricted", targets=[fixture["holder"]], requestKey=f"{r.key}-unrestricted",
                        purpose="SPEC/11 S5 acceptance: read the assembly title with full SolidWorks access in Ask.")
    first = r.wait_confirming(r.client.call("sw_run_snippet", **unrestricted))
    r.answer(first, "decline", capture="unrestricted")
    declined = r.finish(first)
    case(r, "ask_unrestricted_declined", changeId=first, code=(declined.get("error") or {}).get("code"), declined=declined.get("declined"),
         stages=r.stages(first))
    require(declined.get("declined") is True and "acting" not in r.stages(first), "The declined unrestricted snippet", declined)
    second = r.wait_confirming(r.client.call("sw_run_snippet", **unrestricted))
    r.answer(second, "session")
    allowed = r.finish(second)
    status = r.client.call("sw_status")
    allowances = status["safetyMode"]["allowances"]
    case(r, "ask_unrestricted_allowed_for_session", changeId=second, ok=allowed.get("ok"), result=allowed.get("result"),
         consent=(allowed.get("policy") or {}).get("consent"), allowances=allowances)
    require(allowed.get("ok") and allowances and allowances[0]["ruleIds"] == ["mode.unrestricted"], "The session allowance", r.results["ask_unrestricted_allowed_for_session"])
    # The allowance lets the next unrestricted snippet of the session through without a window.
    third = r.client.call("sw_run_snippet", **{**unrestricted, "requestKey": f"{r.key}-unrestricted-2"})
    third = r.finish(third.get("changeId") or third["id"]) if third.get("pending") else third
    case(r, "ask_unrestricted_by_allowance", changeId=third.get("changeId"), ok=third.get("ok"), consent=(third.get("policy") or {}).get("consent"),
         decisions=waiver_decisions(third), stages=r.stages(third["changeId"]))
    require(third.get("ok") and (third.get("policy") or {}).get("consent") == "allowance" and "confirming" not in r.stages(third["changeId"]),
            "The allowance did not answer the second snippet", r.results["ask_unrestricted_by_allowance"])
    # Revoke (the tray's handler) ends it: the next one asks again.
    revoked = r.command(f"revoke-allowance {allowances[0]['id']}")
    fourth = r.wait_confirming(r.client.call("sw_run_snippet", **{**unrestricted, "requestKey": f"{r.key}-unrestricted-3"}))
    r.answer(fourth, "decline")
    fourth_result = r.finish(fourth)
    case(r, "ask_unrestricted_after_revoke", revoke=revoked, changeId=fourth, declined=fourth_result.get("declined"),
         allowances=r.client.call("sw_status")["safetyMode"]["allowances"])
    require(revoked.get("ok") and fourth_result.get("declined") is True, "Revoke did not end the allowance", r.results["ask_unrestricted_after_revoke"])

    # S3 in Ask: the observed read waits in its own ledger; a write submitted meanwhile is admitted and asks in a window of its own.
    read_args = dict(code=READ_TREE, effects="read-only", targets=[fixture["holder"]], verification="observed",
                     purpose="SPEC/11 S5 acceptance: count the assembly's feature tree as an observed read in Ask.")
    pending = r.client.call("sw_run_snippet", **read_args)
    read_id = pending.get("id")
    require(pending.get("pending") and str(read_id).startswith("r_") and pending.get("stage") == "confirming", "The observed read did not wait", pending)
    held = r.client.call("sw_status")
    write = r.wait_confirming(r.client.call("sw_run_snippet", **{**unrestricted, "requestKey": f"{r.key}-during-read"}))
    r.answer(write, "decline")
    r.finish(write)
    r.answer(read_id, "once", code=READ_TREE, capture="observed-read")
    read = r.finish(read_id)
    case(r, "ask_observed_read", readId=read_id, ok=read.get("ok"), verification=read.get("verification"), value=read.get("value"),
         decisions=[w.get("decision") for w in read.get("waivers") or []], writeDuringRead=write, writeSlotWhileAsked=held.get("currentWrite"))
    require(read.get("ok") and read.get("verification") == "observed" and [w.get("decision") for w in read.get("waivers") or []] == ["asked"],
            "The observed read", r.results["ask_observed_read"])
    pending = r.client.call("sw_run_snippet", **read_args)
    r.answer(pending["id"], "decline", code=READ_TREE)
    declined = r.finish(pending["id"])
    case(r, "ask_observed_read_declined", readId=pending["id"], code=(declined.get("error") or {}).get("code"), declined=declined.get("declined"),
         reason=(declined.get("error") or {}).get("reason"))
    require(declined.get("declined") is True and (declined.get("error") or {}).get("reason") == "declined", "The declined read", declined)

    # Switching to Guarded while a window is open withdraws it.
    open_id = r.wait_confirming(r.client.call("sw_run_snippet", **{**unrestricted, "requestKey": f"{r.key}-tighten"}))
    r.set_mode("guarded")
    withdrawn = r.finish(open_id)
    case(r, "guarded_withdraws_open_review", changeId=open_id, code=(withdrawn.get("error") or {}).get("code"), withdrawn=withdrawn.get("withdrawn"),
         stages=r.stages(open_id))
    require(withdrawn.get("withdrawn") is True and "acting" not in r.stages(open_id), "Guarded did not withdraw the open review", withdrawn)
    r.results["revision"] = r.revision


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ready", required=True, help="the s4a-export spike's ready.json (Windows path)")
    parser.add_argument("--instance", default="s11s5")
    parser.add_argument("--override-helper", default=r"C:\SwAgentBuild\spec11-s5\tools\approve-dev-override.ps1")
    parser.add_argument("--keep-fixture", action="store_true")
    args = parser.parse_args()
    r = Run(args)
    try:
        run_ask(r)
        r.record("summary", results=r.results, passed=True)
    except Failed as error:
        r.record("summary", results=r.results, passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
