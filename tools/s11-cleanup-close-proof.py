#!/usr/bin/env python3
r"""Cleanup close proof: what an agent part's close does to the other open documents (issue: 'SolidWorks could not prove it closed
exactly ...').

Drives an installed Debug test-instance bridge (tools/dev-install.ps1 -Instance <name> -SkipTask) through its shim against the
disposable SolidWorks spikes/Spike11.Safety holds (s4b-session). Never touches the production install or another SolidWorks.

  probe:   an unrestricted snippet makes parts, leaves one with a dimension set and not rebuilt, and reads every open document's
           title, stamp, save flag and visibility before and after closing another part.
  repro:   agent parts created through sw_run_snippet (agent-v1), part 1 left with a dimension set and not rebuilt by a failed
           creation, then one sw_cleanup_change batch: the failed creation's retained part first (it sits right above part 1), then
           the other parts but the last --keep ones.
  control: the same, with part 1 given a custom property instead (nothing to rebuild).

  python3 tools/s11-cleanup-close-proof.py repro --ready 'C:\SwAgentSpikes\<root>\runs\<run>\ready.json' --instance closeproof
"""

import argparse
import importlib.util
import json
from pathlib import Path
from subprocess import PIPE, Popen
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("s4b", Path(__file__).with_name("s11-s4b-acceptance.py"))
s4b = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s4b)
ps, wsl, require, Shim, Failed = s4b.ps, s4b.wsl, s4b.require, s4b.Shim, s4b.Failed

STATES = r"""
string States() {
  var rows = new System.Collections.Generic.List<string>();
  var active = (ctx.Sw.ActiveDoc as ModelDoc2)?.GetTitle();
  foreach (var o in (object[])ctx.Sw.GetDocuments())
    if (o is ModelDoc2 m) rows.Add($"{m.GetTitle()} stamp={m.GetUpdateStamp()} dirty={m.GetSaveFlag()} visible={m.Visible}{(m.GetTitle() == active ? " active" : "")}");
  return string.Join("; ", rows);
}
"""

PROBE = STATES + r"""
var template = ctx.Sw.GetUserPreferenceStringValue(8);
var titles = new System.Collections.Generic.List<string>();
for (var i = 0; i < 4; i++) {
  var doc = (ModelDoc2)ctx.Sw.NewDocument(template, 0, 0, 0);
  doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
  doc.SketchManager.InsertSketch(true);
  doc.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
  doc.SketchManager.InsertSketch(true);
  doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);
  doc.ClearSelection2(true);
  titles.Add(doc.GetTitle());
}
var log = new System.Collections.Generic.List<string> { "made: " + States() };
if (ctx.Params.GetString("unrebuilt") == "yes") {
  var victim = (ModelDoc2)((object[])ctx.Sw.GetDocuments()).OfType<ModelDoc2>().First(m => m.GetTitle() == titles[1]);
  var d = (Dimension)victim.Parameter("D1@Boss-Extrude1");
  d.SetSystemValue3(d.SystemValue * 1.1, 1, null);
  log.Add("unrebuilt " + titles[1] + ": " + States());
}
ctx.Sw.CloseDoc(titles[2]);
log.Add("closed " + titles[2] + " (inactive): " + States());
ctx.Sw.CloseDoc(titles[3]);
log.Add("closed " + titles[3] + " (active): " + States());
foreach (var t in new[] { titles[0], titles[1] }) ctx.Sw.QuitDoc(t);
ctx.SetResult(log);
"""

TAMPER = r"""
var victim = ((object[])ctx.Sw.GetDocuments()).OfType<ModelDoc2>().First(m => m.GetTitle() == ctx.Params.GetString("victim"));
if (ctx.Params.GetString("kind") == "dimension") {
    var dimension = (Dimension)victim.Parameter("D1@Boss-Extrude1");
    dimension.SetSystemValue3(dimension.SystemValue * 1.1, 1, null);
} else
    victim.Extension.get_CustomPropertyManager("").Add3("Tamper", 30, "x", 2);
throw new InvalidOperationException("The fixture's creation fails after changing part 1.");
"""


READ_STATES = STATES + "ctx.SetResult(States());"
QUIT_ALL = r"""
var closed = new System.Collections.Generic.List<string>();
foreach (var o in (object[])ctx.Sw.GetDocuments()) if (o is ModelDoc2 m) { var t = m.GetTitle(); ctx.Sw.QuitDoc(t); closed.Add(t); }
ctx.SetResult(closed);
"""


class Run:
    def __init__(self, args):
        self.args = args
        self.ready = json.loads(Path(wsl(args.ready)).read_text(encoding="utf-8-sig"))
        self.pid, self.ticks = self.ready["pid"], self.ready["startTicks"]
        self.instance = args.instance
        local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.app = wsl(local + rf"\SwAgent-{self.instance}\app")
        self.data = local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        self.folder = rf"{args.out}\{strftime('%Y%m%d-%H%M%S')}-{args.mode}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.bridge = self.client = None

    def record(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False, default=str)
        self.evidence.write(line + "\n")
        self.evidence.flush()
        print(line[:1500], flush=True)

    def quit_bridge(self):
        ps("$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; $quit = $null; "
           f"if ([Threading.EventWaitHandle]::TryOpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{self.instance}', [ref]$quit)) "
           "{ try { [void]$quit.Set() } finally { $quit.Dispose() }; Start-Sleep -Seconds 5 }")

    def start(self):
        self.quit_bridge()
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-commands", "--test-approve-writes",
                             "--sw-pid", str(self.pid), "--test-allow", f"{self.pid}@{self.ticks}"], stdin=PIPE, cwd=self.app)
        sleep(2)
        self.client = Shim(self.shim, self.instance)
        deadline = monotonic() + 600
        while monotonic() < deadline:
            status = self.client.call("sw_status")
            if status.get("state") == "ready" and (status.get("solidWorks") or {}).get("pid") == self.pid:
                answer = json.loads(ps(s4b.SET_MODE.replace("INSTANCE", self.instance).replace("MODE", "auto")))
                require(answer.get("ok"), "The safety-mode test command failed", answer)
                self.record("bridge.attached", revision=status["solidWorks"].get("revision"))
                return
            sleep(2)
        raise Failed("The bridge did not attach.")

    def close(self):
        if self.client:
            self.client.close()
        if self.bridge:
            self.quit_bridge()
            self.bridge.wait(timeout=60)
        self.evidence.close()

    def wait(self, payload, approve=None, timeout=1800):
        deadline = monotonic() + timeout
        approved = False
        while payload.get("pending"):
            require(monotonic() < deadline, "The change did not finish", payload)
            change = payload.get("changeId") or payload.get("id")
            if approve and not approved and payload.get("stage") == "confirming":
                action, destination, *extra = approve
                answer = ps(f"& '{self.args.approval_helper}' -Instance {self.instance} -SolidWorksProcessId {self.pid} "
                            f"-SolidWorksStartTicks {self.ticks} -ChangeId {change} -Action '{action}' -Destination '{destination}' "
                            f"{' '.join(extra)} -AllowUnavailableInputDesktop -AsJson", timeout=120)
                self.record("approval", changeId=change, answer=answer)
                approved = True
            payload = self.client.call("sw_change", id=change, waitSeconds=5)
        return payload

    def unrestricted(self, label, code, **params):
        result = self.wait(self.client.call("sw_run_snippet", purpose=f"Cleanup close proof: {label}.", effects="unrestricted",
                                            code=code, params=params))
        self.record("unrestricted", label=label, result=result.get("result"), error=result.get("error"))
        return result

    def agent(self, label, approve=None, **arguments):
        result = self.wait(self.client.call("sw_run_snippet", purpose=f"Cleanup close proof: {label}.", writeContract="agent-v1",
                                            recoveryPolicy="agent-managed", **arguments), approve=approve)
        self.record("snippet", label=label, ok=result.get("ok"), result=result.get("result"), error=result.get("error"),
                    changeId=result.get("changeId"))
        return result


def states(r, titles):
    """Each part's stamp and save flag through sw_describe_document, which saves nothing."""
    out = {}
    for title in titles:
        answer = r.client.call("sw_describe_document", target=f"doc:{title}")
        document = answer.get("document") or answer
        out[title] = dict(stamp=document.get("stamp"), dirty=document.get("dirty")) if document.get("documentRef") else answer.get("error")
    return out


def create(r, index):
    made = r.agent(f"create part {index}", code=s4b.BOX, effects="edits-open-document", newDocument="part", params=dict(width=0.03 + 0.002 * index))
    require(made.get("ok"), "Part creation failed", made)
    return dict(title=made.get("result"), artifactRef=made["artifacts"][0]["artifactRef"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["probe", "repro", "control"])
    parser.add_argument("--ready", required=True)
    parser.add_argument("--instance", default="closeproof")
    parser.add_argument("--parts", type=int, default=5)
    parser.add_argument("--keep", type=int, default=1, help="created parts left open after the batch (0: the batch closes every window but part 1)")
    parser.add_argument("--out", default=r"C:\SwAgentBuild\closeproof-runs")
    parser.add_argument("--approval-helper", default=r"C:\SwAgentBuild\closeproof\tools\approve-dev-write.ps1")
    args = parser.parse_args()
    r = Run(args)
    try:
        r.start()
        if args.mode == "probe":
            r.unrestricted("probe without an unrebuilt part", PROBE, unrebuilt="no")
            r.unrestricted("probe with an unrebuilt part", PROBE, unrebuilt="yes")
            return
        # A failed creation leaves part 1 changed by its snippet: with a dimension set and not rebuilt (repro) or a custom property
        # (control, nothing to rebuild). Its retained part opens on top of part 1, and the batch closes it first, so a plain close of
        # it activates part 1. States are read through sw_query: an unrestricted snippet saves copies first, which rebuilds part 1.
        first = create(r, 1)
        tampered = r.agent("change part 1 from a failing creation", code=TAMPER, effects="edits-open-document", newDocument="part",
                           params=dict(victim=first["title"], kind="dimension" if args.mode == "repro" else "property"))
        retained = list(dict.fromkeys(f["path"] for f in tampered.get("findings") or [] if f.get("kind") == "artifactRetained"
                                      and str(f.get("path", "")).startswith("artifact:")))
        require(len(retained) == 1, "The failed creation did not retain exactly one part", tampered)
        made = [create(r, index + 2) for index in range(args.parts - 1)]
        # --keep leaves the last parts open (the last one is active), as a user's other windows would be.
        kept = made[len(made) - args.keep:] if args.keep else []
        batch = [dict(title="(retained)", artifactRef=retained[0])] + made[:len(made) - args.keep]
        titles = [first["title"]] + [p["title"] for p in made]
        r.record("states", label="before the cleanup", states=states(r, titles))
        cleanup = r.wait(r.client.call("sw_cleanup_change", artifactRefs=[p["artifactRef"] for p in batch]),
                         approve=s4b.batch_approval(batch))
        r.record("cleanup", ok=cleanup.get("ok"), outcome=cleanup.get("outcome"), error=cleanup.get("error"),
                 closed=[a.get("document", {}).get("title") for a in cleanup.get("artifacts") or [] if a.get("disposition") == "closed"],
                 changeId=cleanup.get("changeId"),
                 findings=[f for f in cleanup.get("findings") or [] if f.get("kind") not in ("cleanupTiming",)][:40])
        r.record("states", label="after the cleanup", states=states(r, titles))
        r.unrestricted("close what is left", QUIT_ALL)
        r.record("summary", mode=args.mode, cleanupOk=cleanup.get("ok"))
    except Failed as error:
        r.record("summary", passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
