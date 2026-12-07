#!/usr/bin/env python3
r"""#60 measurement: guarded write act time and session-capture time as agent-created parts accumulate.

Drives an installed Debug test-instance bridge (tools/dev-install.ps1 -Instance <name> -SkipTask) through its shim against the
disposable SolidWorks that spikes/Spike11.Safety holds (s4b-session; its ready.json names the process). The worker writes one line
per session capture and act stage to the file in SWAGENT_SESSION_TRACE (Debug builds), which this runner sets on the bridge. Writes
every answer and timing to evidence.jsonl in the run folder. Never touches the production install or another SolidWorks.

  python3 tools/e60-session-capture-timing.py --ready 'C:\SwAgentSpikes\<root>\runs\<run>\ready.json' --instance perf60 --tag before
"""

import argparse
import importlib.util
import json
from pathlib import Path
from subprocess import PIPE, Popen
from threading import Thread
from time import monotonic, sleep, strftime
import os

_spec = importlib.util.spec_from_file_location("s4b", Path(__file__).with_name("s11-s4b-acceptance.py"))
s4b = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s4b)
ps, wsl, require, Shim, Failed = s4b.ps, s4b.wsl, s4b.require, s4b.Shim, s4b.Failed

# A bystander changed from inside a guarded act, by the act's own snippet, in ways the update stamp may not show (DESIGN, spike 2).
TAMPER = r"""
var doc = ctx.Document!;
ModelDoc2? victim = null;
foreach (var item in (object[])ctx.Sw.GetDocuments())
    if (item is ModelDoc2 open && (open.GetTitle() == ctx.Params.GetString("victim") ||
        System.IO.Path.GetFileNameWithoutExtension(open.GetTitle()) == ctx.Params.GetString("victim")))
        victim = open;
if (victim is null) throw new InvalidOperationException("no victim");
var before = new { stamp = victim.GetUpdateStamp(), dirty = victim.GetSaveFlag() };
switch (ctx.Params.GetString("kind"))
{
    case "property":
        victim.Extension.get_CustomPropertyManager("").Add3("Tamper", 30, "x" + DateTime.UtcNow.Ticks, 2);
        break;
    case "rename":
        var feature = (Feature)victim.FeatureByPositionReverse(0);
        feature.Name = feature.Name + "X";
        break;
    case "dimension":
        var dimension = (Dimension)victim.Parameter("D1@Boss-Extrude1");
        dimension.SetSystemValue3(dimension.SystemValue * 1.1, 1, null);
        break;
    case "property-then-fail":
        victim.Extension.get_CustomPropertyManager("").Add3("TamperThenFail", 30, "x" + DateTime.UtcNow.Ticks, 2);
        throw new InvalidOperationException("The snippet failed after changing another open part.");
}
ctx.SetResult(new { victim = victim.GetTitle(), before, after = new { stamp = victim.GetUpdateStamp(), dirty = victim.GetSaveFlag() } });
"""


class Run:
    def __init__(self, args):
        self.args = args
        self.ready = json.loads(Path(wsl(args.ready)).read_text(encoding="utf-8-sig"))
        self.pid, self.ticks = self.ready["pid"], self.ready["startTicks"]
        self.fixture = self.ready["fixture"]
        self.instance = args.instance
        local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.app = wsl(local + rf"\SwAgent-{self.instance}\app")
        self.data = local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        self.folder = rf"{args.out}\{strftime('%Y%m%d-%H%M%S')}-{args.tag}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.trace = self.folder + r"\session-trace.jsonl"
        self.trace_offset = 0
        self.helper = args.approval_helper
        self.bridge = None
        self.client = None
        self.watching = True
        Thread(target=self.watch_memory_box, daemon=True).start()

    def watch_memory_box(self):
        while self.watching:
            try:
                answer = ps(s4b.MEMORY_BOX.replace("PID", str(self.pid)), timeout=60)
                if answer:
                    self.record("solidworks.lowMemoryBox", answer=answer)
            except Exception:  # noqa: BLE001 - the watch reports and goes on
                pass
            sleep(3)

    def record(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False, default=str)
        self.evidence.write(line + "\n")
        self.evidence.flush()
        print(line[:600], flush=True)

    def start_bridge(self, mode):
        self.quit_bridge()
        env = dict(os.environ, SWAGENT_SESSION_TRACE=self.trace,
                   WSLENV=":".join(filter(None, [os.environ.get("WSLENV"), "SWAGENT_SESSION_TRACE"])))
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-commands",
                             "--test-approve-writes", "--sw-pid", str(self.pid), "--test-allow", f"{self.pid}@{self.ticks}"],
                            stdin=PIPE, cwd=self.app, env=env)
        sleep(2)
        self.client = Shim(self.shim, self.instance)
        deadline = monotonic() + 600
        while monotonic() < deadline:
            status = self.client.call("sw_status")
            if status.get("state") == "ready" and (status.get("solidWorks") or {}).get("pid") == self.pid:
                self.revision = status["solidWorks"].get("revision")
                self.record("bridge.attached", revision=self.revision)
                answer = json.loads(ps(s4b.SET_MODE.replace("INSTANCE", self.instance).replace("MODE", mode)))
                require(answer.get("ok"), "The safety-mode test command failed", answer)
                return
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def quit_bridge(self):
        ps("$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; $quit = $null; "
           f"if ([Threading.EventWaitHandle]::TryOpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{self.instance}', [ref]$quit)) "
           "{ try { [void]$quit.Set() } finally { $quit.Dispose() }; Start-Sleep -Seconds 5 }")

    def close(self):
        self.watching = False
        if self.client:
            self.client.close()
        if self.bridge:
            self.quit_bridge()
            self.bridge.wait(timeout=60)
        self.evidence.close()

    def wait_change(self, payload, timeout=1800, approve=None):
        deadline = monotonic() + timeout
        approved = False
        while payload.get("pending"):
            require(monotonic() < deadline, "The change did not finish", payload)
            change = payload.get("changeId") or payload.get("id")
            if approve and not approved and payload.get("stage") == "confirming":
                action, destination, *extra = approve
                answer = ps(f"& '{self.helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} -SolidWorksStartTicks {self.ticks} "
                            f"-ChangeId {change} -Action '{action}' -Destination '{destination}' {' '.join(extra)} -AllowUnavailableInputDesktop -AsJson",
                            timeout=120)
                self.record("approval", changeId=change, action=action, answer=answer)
                approved = True
            payload = self.client.call("sw_change", id=change, waitSeconds=5)
        return payload

    def new_trace(self):
        path = Path(wsl(self.trace))
        if not path.exists():
            return []
        data = path.read_bytes()
        chunk, self.trace_offset = data[self.trace_offset:], len(data)
        return [json.loads(line) for line in chunk.decode("utf-8-sig").splitlines() if line.strip()]

    def timed(self, step, call, approve=None, **arguments):
        self.new_trace()
        started = monotonic()
        result = self.client.call(call, **arguments)
        result = self.wait_change(result, approve=approve)
        wall = round((monotonic() - started) * 1000)
        jobs = ((result.get("queueReceipt") or {}).get("jobs")) or []
        trace = self.new_trace()
        captures = [line for line in trace if line["stage"] == "captureSession"]
        stages = {}
        for line in trace:
            if line["stage"] != "captureSession":
                stages[line["stage"]] = round(stages.get(line["stage"], 0) + line["ms"], 1)
        documents = max((c["detail"]["documents"] for c in captures), default=None)
        self.record("timing", step=step, ok=result.get("ok"), wallMs=wall, workerRunMs=[job.get("workerRunMs") for job in jobs],
                    documents=documents, captureCount=len(captures), captureMs=round(sum(c["ms"] for c in captures), 1),
                    captures=[dict(caller=c["detail"]["caller"], ms=c["ms"], documents=c["detail"]["documents"],
                                   outcome=c["detail"]["outcome"], readModelMs=c["detail"]["readModelMs"]) for c in captures],
                    stages=stages, error=result.get("error"), changeId=result.get("changeId"))
        return result

    def snippet(self, step, approve=None, **arguments):
        arguments.setdefault("writeContract", "agent-v1")
        arguments.setdefault("recoveryPolicy", "agent-managed")
        return self.timed(step, "sw_run_snippet", approve=approve, purpose=f"#60 measurement: {step}.", **arguments)

    def describe(self, title):
        answer = self.client.call("sw_describe_document", target=f"doc:{title}")
        if not (answer.get("documentRef") or (answer.get("document") or {}).get("documentRef")):
            # A saved part's title carries its extension.
            answer = self.client.call("sw_describe_document", target=f"doc:{title}.SLDPRT")
        document = answer.get("document") or answer
        return dict(documentRef=answer.get("documentRef") or document.get("documentRef"), stamp=document.get("stamp"),
                    dirty=document.get("dirty"), raw=answer if not answer.get("documentRef") else None)


def create(r, step, code, **params):
    made = r.snippet(step, code=code, effects="edits-open-document", newDocument="part", params=params)
    require(made.get("ok"), f"Part creation failed: {step}", made)
    artifact = next(iter(made.get("artifacts") or []))
    return dict(title=made.get("result"), changeId=made.get("changeId"), artifactRef=artifact.get("artifactRef"))


def tamper(r, victim, kind):
    before = r.describe(victim)
    result = r.snippet(f"tamper {kind} on {victim}", code=TAMPER, effects="edits-open-document", newDocument="part",
                       params=dict(victim=victim, kind=kind))
    after = r.describe(victim)
    error = result.get("error") or {}
    r.record("tamper", kind=kind, victim=victim, ok=result.get("ok"), message=error.get("message"), stampBefore=before["stamp"],
             stampAfter=after["stamp"], dirtyBefore=before["dirty"], dirtyAfter=after["dirty"], result=result.get("result"),
             findings=result.get("findings"), artifacts=result.get("artifacts"))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ready", required=True)
    parser.add_argument("--instance", default="perf60")
    parser.add_argument("--tag", default="run")
    parser.add_argument("--parts", type=int, default=16)
    parser.add_argument("--out", default=r"C:\SwAgentBuild\perf60-runs")
    parser.add_argument("--approval-helper", default=r"C:\SwAgentBuild\perf60\tools\approve-dev-write.ps1")
    parser.add_argument("--skip-tamper", action="store_true")
    parser.add_argument("--tamper-only", action="store_true", help="create three parts, then only the tamper cases")
    args = parser.parse_args()
    r = Run(args)
    try:
        r.start_bridge("auto")
        out = r.fixture["output"]
        count = 4 if args.tamper_only else args.parts
        parts = [create(r, f"create part {index + 1}", s4b.GEAR if index % 4 == 0 else s4b.BOX, radius=0.012,
                        width=0.03 + 0.002 * index) for index in range(count)]
        if not args.tamper_only:
            edit = r.snippet("live edit", code=s4b.DIMENSION_EDIT, effects="edits-open-document", targets=[f"doc:{parts[1]['title']}"],
                             params=dict(metres=0.015))
            r.record("liveEdit", ok=edit.get("ok"), result=edit.get("result"), error=edit.get("error"))
        # The first save takes the active part: the one created last.
        saved = parts[-1]
        save = r.snippet("first save", code=s4b.FIRST_SAVE, effects="writes-new-files", targets=[f"doc:{saved['title']}"],
                         outputFolder=out, params=dict(fileName=f"e60-{args.tag}.SLDPRT", overwrite=False), approve=("Save", out),
                         activeConfiguration="Default")
        r.record("firstSave", ok=save.get("ok"), error=save.get("error"))
        retained = []
        if not args.skip_tamper:
            # Each change on its own bystander: a rename would hide the dimension the next case looks up.
            dirty = [p["title"] for p in parts[:3]]
            cases = [(dirty[0], "property"), (dirty[1], "rename"), (dirty[2], "dimension"), (dirty[0], "property-then-fail")]
            # Each clean case on its own saved part as well: a rename or a dimension change leaves its victim dirty.
            for kind in ("property", "rename", "dimension"):
                victim = create(r, f"part to save for the clean {kind} case", s4b.BOX, width=0.05)
                clean = f"e60-{args.tag}-clean-{kind}"
                # Its own folder: SolidWorks holds the open saved parts' files, which a first save's output inventory reads.
                folder = out + "\\" + clean
                ps(f"New-Item -ItemType Directory -Force -Path '{folder}' | Out-Null")
                saved_clean = r.snippet(f"first save for the clean {kind} case", code=s4b.FIRST_SAVE, effects="writes-new-files",
                                        targets=[f"doc:{victim['title']}"], outputFolder=folder,
                                        params=dict(fileName=clean + ".SLDPRT", overwrite=False), approve=("Save", out),
                                        activeConfiguration="Default")
                require(saved_clean.get("ok"), f"The clean {kind} victim was not saved", saved_clean)
                cases.append((clean, kind))
            for victim, kind in cases:
                result = tamper(r, victim, kind)
                retained += [f.get("path") for f in result.get("findings") or []
                             if f.get("kind") == "artifactRetained" and str(f.get("path", "")).startswith("artifact:")]
        # The timed batch closes the parts nothing but their own creation touched; the changed bystanders and the parts the
        # failed acts retained close afterwards (a part left with an unrebuilt dimension cannot keep a copy and asks again).
        touched = set() if args.skip_tamper else {p["title"] for p in parts[:3]}
        timed = [p for p in parts if p is not saved and p["title"] not in touched]
        if timed:
            cleanup = r.timed(f"cleanup batch of {len(timed)}", "sw_cleanup_change", approve=s4b.batch_approval(timed),
                              artifactRefs=[p["artifactRef"] for p in timed])
            r.record("cleanup", ok=cleanup.get("ok"), outcome=cleanup.get("outcome"), error=cleanup.get("error"),
                     closed=sum(1 for a in cleanup.get("artifacts") or [] if a.get("disposition") == "closed"))
        rest = [p for p in parts if p["title"] in touched] + [dict(title=f"(retained {ref})", artifactRef=ref) for ref in dict.fromkeys(retained)]
        for _ in range(2):
            if not rest:
                break
            answer = r.timed("cleanup of the rest", "sw_cleanup_change", approve=s4b.batch_approval(rest),
                             artifactRefs=[p["artifactRef"] for p in rest])
            closed = {a.get("artifactRef") for a in answer.get("artifacts") or [] if a.get("disposition") == "closed"}
            r.record("cleanupRest", ok=answer.get("ok"), error=answer.get("error"), closed=len(closed))
            rest = [p for p in rest if p["artifactRef"] not in closed] if answer.get("ok") else rest
        r.record("summary", passed=True)
    except Failed as error:
        r.record("summary", passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
