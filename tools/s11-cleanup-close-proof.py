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
  foreach (var o in (object[])ctx.Sw.GetDocuments() ?? new object[0])
    if (o is ModelDoc2 m) rows.Add($"{m.GetTitle()} stamp={m.GetUpdateStamp()} dirty={m.GetSaveFlag()} pending={m.Extension.NeedsRebuild2 != 0}{(m.GetTitle() == active ? " active" : "")}");
  return string.Join("; ", rows);
}
"""

# The probe matrix behind #66, each case on four new box parts (the last one active), one of them with a dimension set and not
# rebuilt: which window a close activates, and whether the pending part is rebuilt (its stamp moves 106 -> 108).
PROBE = STATES + r"""
ModelDoc2 Doc(string t) => ((object[])ctx.Sw.GetDocuments() ?? new object[0]).OfType<ModelDoc2>().First(m => m.GetTitle() == t);
string[] Make() {
  var template = ctx.Sw.GetUserPreferenceStringValue(8);
  var titles = new string[4];
  for (var i = 0; i < 4; i++) {
    var doc = (ModelDoc2)ctx.Sw.NewDocument(template, 0, 0, 0);
    doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    doc.SketchManager.InsertSketch(true);
    doc.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
    doc.SketchManager.InsertSketch(true);
    doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);
    doc.ClearSelection2(true);
    titles[i] = doc.GetTitle();
  }
  return titles;
}
void Unbuild(string t) { var d = (Dimension)Doc(t).Parameter("D1@Boss-Extrude1"); d.SetSystemValue3(d.SystemValue * 1.1, 1, null); }
void Quit(string[] ts) { foreach (var t in ts) if (((object[])ctx.Sw.GetDocuments() ?? new object[0]).OfType<ModelDoc2>().Any(m => m.GetTitle() == t)) ctx.Sw.QuitDoc(t); }
int err = 0;
void Activate(string t) => ctx.Sw.ActivateDoc3(t, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);
var log = new System.Collections.Generic.List<string>();
var pref = (int)swUserPreferenceIntegerValue_e.swRebuildOnActivation;
var old = ctx.Sw.GetUserPreferenceIntegerValue(pref);
void Case(string name, int pending, bool preference, System.Action<string[]> close) {
  if (preference) ctx.Sw.SetUserPreferenceIntegerValue(pref, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc);
  try {
    var t = Make(); Unbuild(t[pending]);
    var before = States();
    close(t);
    log.Add($"{name} | pending {t[pending]} | before: {before} | after: {States()}");
    Quit(t);
  } finally { ctx.Sw.SetUserPreferenceIntegerValue(pref, old); }
}
foreach (var preference in new[] { false, true }) {
  var tag = preference ? " (swRebuildOnActivation = swDontRebuildActiveDoc)" : "";
  Case("QuitDoc of an inactive part" + tag, 1, preference, t => ctx.Sw.QuitDoc(t[2]));
  Case("CloseDoc of the active part" + tag, 2, preference, t => ctx.Sw.CloseDoc(t[3]));
  Case("ActivateDoc3 of the pending part" + tag, 1, preference, t => Activate(t[1]));
}
Case("ActivateDoc3(target), CloseDoc(target)", 1, false, t => { Activate(t[2]); ctx.Sw.CloseDoc(t[2]); });
Case("ActivateDoc3(target), CloseDoc(target), the previously active part pending", 3, false, t => { Activate(t[1]); ctx.Sw.CloseDoc(t[1]); });
Case("the active part closing: ActivateDoc3(landing), ActivateDoc3(target), CloseDoc(target)", 2, false,
  t => { Activate(t[0]); Activate(t[3]); ctx.Sw.CloseDoc(t[3]); });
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

# An assembly holding a saved part that waits for a rebuild: does the assembly report pending, and does activating it rebuild the
# part? The reason assemblies and drawings are not landings until this is known.
PROBE_ASSEMBLY = STATES + r"""
var folder = ctx.Params.GetString("folder");
var template = ctx.Sw.GetUserPreferenceStringValue(8);
var part = (ModelDoc2)ctx.Sw.NewDocument(template, 0, 0, 0);
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
part.SketchManager.InsertSketch(true);
part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);
int e = 0, w = 0;
var path = System.IO.Path.Combine(folder, "close-proof-probe-part.SLDPRT");
part.Extension.SaveAs3(path, 0, 1, null, null, ref e, ref w);
var asm = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0);
((AssemblyDoc)asm).AddComponent5(path, 0, "", false, "", 0, 0, 0);
asm.EditRebuild3();
var other = (ModelDoc2)ctx.Sw.NewDocument(template, 0, 0, 0);
var log = new System.Collections.Generic.List<string> { "made: " + States() };
var d = (Dimension)part.Parameter("D1@Boss-Extrude1");
d.SetSystemValue3(d.SystemValue * 1.1, 1, null);
log.Add("part unrebuilt: " + States() + $" | assembly NeedsRebuild2={asm.Extension.NeedsRebuild2}");
int err = 0;
ctx.Sw.ActivateDoc3(asm.GetTitle(), false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref err);
log.Add("assembly activated: " + States() + $" | assembly NeedsRebuild2={asm.Extension.NeedsRebuild2}");
foreach (var t in new[] { asm.GetTitle(), other.GetTitle(), part.GetTitle() }) ctx.Sw.QuitDoc(t);
ctx.SetResult(log);
"""

# A live edit of the active part that sets a dimension without a rebuild and then fails: the part stays open, active and pending.
LIVE_TAMPER = r"""
var dimension = (Dimension)ctx.Document!.Parameter("D1@Boss-Extrude1");
dimension.SetSystemValue3(dimension.SystemValue * 1.1, 1, null);
throw new InvalidOperationException("The fixture's live edit fails after changing the part.");
"""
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
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), build=self.args.build, **fields), ensure_ascii=False, default=str)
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
    """Every open document's stamp, save flag, pending rebuild and the active one, through an observed read, which saves nothing
    (an unrestricted snippet saves copies first, which rebuilds a pending part)."""
    answer = r.wait(r.client.call("sw_run_snippet", purpose="Cleanup close proof: read the open documents.", effects="read-only",
                                  verification="observed", code=READ_STATES, targets=[f"doc:{title}" for title in titles]))
    if not answer.get("ok"):
        return answer.get("error")
    return answer.get("value")


def create(r, index):
    made = r.agent(f"create part {index}", code=s4b.BOX, effects="edits-open-document", newDocument="part", params=dict(width=0.03 + 0.002 * index))
    require(made.get("ok"), "Part creation failed", made)
    return dict(title=made.get("result"), artifactRef=made["artifacts"][0]["artifactRef"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["probe", "repro", "control", "active-pending"])
    parser.add_argument("--build", default="", help="the installed build's commit, recorded on every row")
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
            r.unrestricted("probe matrix", PROBE)
            r.unrestricted("assembly probe", PROBE_ASSEMBLY, folder=r.ready["fixture"]["output"])
            return
        if args.mode == "active-pending":
            # The user's active part waits for a rebuild (a live edit that set a dimension and failed), so a close must land on another
            # open window: part 4, which the cleanup keeps. Parts 2 and 3 close.
            parts = [create(r, index + 1) for index in range(5)]
            edit = r.agent("leave the active part with an unrebuilt dimension", code=LIVE_TAMPER, effects="edits-open-document",
                           targets=[f"doc:{parts[4]['title']}"])
            r.record("liveTamper", ok=edit.get("ok"), error=edit.get("error"))
            titles = [p["title"] for p in parts]
            r.record("states", label="before the cleanup", states=states(r, titles))
            batch = parts[1:3]
            cleanup = r.wait(r.client.call("sw_cleanup_change", artifactRefs=[p["artifactRef"] for p in batch]),
                             approve=s4b.batch_approval(batch))
            r.record("cleanup", ok=cleanup.get("ok"), outcome=cleanup.get("outcome"), error=cleanup.get("error"),
                     closed=[a.get("document", {}).get("title") for a in cleanup.get("artifacts") or [] if a.get("disposition") == "closed"],
                     changeId=cleanup.get("changeId"), findings=[f for f in cleanup.get("findings") or [] if f.get("kind") != "cleanupTiming"][:40])
            closed = {a.get("document", {}).get("title") for a in cleanup.get("artifacts") or [] if a.get("disposition") == "closed"}
            r.record("states", label="after the cleanup", states=states(r, [title for title in titles if title not in closed]))
            r.unrestricted("close what is left", QUIT_ALL)
            r.record("summary", mode=args.mode, cleanupOk=cleanup.get("ok"))
            return
        # A failed creation leaves part 1 changed by its snippet: with a dimension set and not rebuilt (repro) or a custom property
        # (control, nothing to rebuild). Its retained part opens on top of part 1, and the batch closes it first, so a plain close of
        # it activates part 1.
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
        closed = {a.get("document", {}).get("title") for a in cleanup.get("artifacts") or [] if a.get("disposition") == "closed"}
        r.record("states", label="after the cleanup", states=states(r, [title for title in titles if title not in closed]))
        r.unrestricted("close what is left", QUIT_ALL)
        r.record("summary", mode=args.mode, cleanupOk=cleanup.get("ok"))
    except Failed as error:
        r.record("summary", passed=False, error=str(error))
        raise SystemExit(f"FAILED: {error}") from error
    finally:
        r.close()


if __name__ == "__main__":
    main()
