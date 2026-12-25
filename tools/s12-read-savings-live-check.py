#!/usr/bin/env python3
r"""Live check of the dropped repeated reads (SPEC/12), through a Debug test-instance bridge.

It shows what the fakes cannot: that real SolidWorks reads pass the comparisons unchanged, that a change to a bystander made
during a write is still refused, and whether the feature-list reading gives the same content as the tree walk. It starts its
own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\read-savings; it never touches the installed
SW-Agent, its data, or another SolidWorks.

Install the test instance once, from the Windows mirror of the branch (Debug):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\write-speed-reads\tools\dev-install.ps1 -Instance s12reads -SkipTask

Then, from WSL:

  python3 tools/s12-read-savings-live-check.py 2026

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held.

Cases (each runs even when an earlier one fails):
  clean          a checkpointed live edit of a standalone part beside a bystander with a selection: it passes.
  selection      the same edit, where the snippet selects something in the bystander: refused.
  export         a checkpointed STEP export of the standalone part: it passes; with the snippet adding a property to a bystander,
                 then to the target itself: each refused as "changed during export", with no file.
  firstsave      a checked first save of a new part with a solid body: the checkpoint's geometry matches.
  create         a checked assembly creation that opens a declared part and inserts it.
  inputunused    a checked assembly edit that opens a declared part and does not insert it.
  input          a checked assembly edit that opens a declared part and inserts it.
  loose          a checked edit of an assembly with a floating component, with a declared transform tolerance.
  dirtycomponent a checked edit of the assembly while a component's part has unsaved changes.
  tree           the treeRead test job over every open document, with a folder and a suppressed feature among them.
"""

import argparse
import importlib.util
import json
import os
from pathlib import Path
import signal
import sys
from subprocess import PIPE, Popen
from time import sleep, strftime

_spec = importlib.util.spec_from_file_location("drawing", Path(__file__).with_name("s12-drawing-live-check.py"))
drawing_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(drawing_check)
s2, require, ps, wsl, Failed = drawing_check.s2, drawing_check.require, drawing_check.ps, drawing_check.wsl, drawing_check.Failed

# Standalone parts nothing else refers to (solo, other), the parts of an assembly (a, b) and a drawing of one of them, the loose
# assembly (its second component is neither fixed nor mated), and a saved part that stays closed until an edit declares it (extra).
BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string Path(string leaf) => System.IO.Path.Combine(folder, leaf);
ModelDoc2 Part(string leaf)
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.04, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    if (!part.Extension.SaveAs3(Path(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    return part;
}
_ = Part("solo.SLDPRT");
_ = Part("other.SLDPRT");
_ = Part("a.SLDPRT");
_ = Part("b.SLDPRT");
ctx.Sw.CloseDoc(Part("extra.SLDPRT").GetTitle());
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var index = 0;
foreach (var leaf in new[] { "a.SLDPRT", "b.SLDPRT" })
    _ = ((AssemblyDoc)assembly).AddComponent5(Path(leaf), 0, "", false, "", 0.1 * index++, 0, 0) ?? throw new InvalidOperationException("No component.");
assembly.ForceRebuild3(false);
if (!assembly.Extension.SaveAs3(Path("pair.SLDASM"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The assembly was not saved ({errors}).");
var drawing = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 0, 0, 0) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(Path("a.SLDPRT"), "*Front", 0.12, 0.12, 0) ?? throw new InvalidOperationException("No model view.");
if (!drawing.Extension.SaveAs3(Path("a.SLDDRW"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The drawing was not saved ({errors}).");
// A selection left in a drawing refuses every checked write.
drawing.ClearSelection2(true);
_ = ctx.Sw.ActivateDoc3("solo.SLDPRT", false, 0, ref errors);
ctx.SetResult(new[] { Path("solo.SLDPRT"), Path("other.SLDPRT"), Path("a.SLDPRT"), Path("extra.SLDPRT"), Path("pair.SLDASM") });
'''

# For the tree comparison only: a folder, a consumed sketch and a suppressed feature, which the checked routes refuse in a target.
ODD_PART = r'''
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCircleByRadius(0, 0, 0, 0.01);
var boss = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
    false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
boss.Select2(false, 0);
_ = part.FeatureManager.InsertFeatureTreeFolder2((int)swFeatureTreeFolderType_e.swFeatureTreeFolder_Containing);
part.ClearSelection2(true);
part.Extension.SelectByID2("Top Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
_ = part.FeatureManager.InsertRefPlane(8, 0.02, 0, 0, 0, 0);
((Feature)part.FeatureByPositionReverse(0)).Select2(false, 0);
ctx.SetResult(part.EditSuppress2());
'''

# For the timing of the sketch reuse: eight extrusions, each of a consumed sketch with a dimensioned circle.
MEASURED_PART = r'''
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
var toggle = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
var asked = ctx.Sw.GetUserPreferenceToggle(toggle);
ctx.Sw.SetUserPreferenceToggle(toggle, false);
try
{
    for (var index = 0; index < 8; index++)
    {
        part.ClearSelection2(true);
        part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
        part.SketchManager.InsertSketch(true);
        var circle = part.SketchManager.CreateCircleByRadius(0.03 * index, 0, 0, 0.01);
        circle.Select4(false, null);
        _ = part.AddDimension2(0.03 * index + 0.012, 0.012, 0) ?? throw new InvalidOperationException("No dimension.");
        _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false, false,
            false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    }
}
finally { ctx.Sw.SetUserPreferenceToggle(toggle, asked); }
ctx.SetResult(part.GetTitle());
'''

NEW_PART = r'''
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCircleByRadius(0, 0, 0, 0.01);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
ctx.SetResult(part.GetTitle());
'''

# The edit of every live case: a custom property on the target.
EDIT = 'ctx.Document!.Extension.get_CustomPropertyManager("").Add3("checked", 30, ctx.Params.GetString("value"), 1);'
SELECT = r'''
var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("other"));
if (!other.Extension.SelectByID2("Top Plane", "PLANE", 0, 0, 0, false, 0, null, 0)) throw new InvalidOperationException("Nothing was selected.");
'''
# A custom property on the named open document: a bystander, or the export's own target.
TAMPER = r'''
var changed = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("changed"));
changed.Extension.get_CustomPropertyManager("").Add3("tampered", 30, "yes", 1);
'''
# The export's own target. A custom property moves neither the save flag nor the update stamp of a freshly saved part, so the
# repeated preflight would not notice it: change a dimension and rebuild instead.
TAMPER_TARGET = r'''
var target = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("changed"));
var stamp = target.GetUpdateStamp();
var dimension = (Dimension)target.Parameter("D1@Boss-Extrude1") ?? throw new InvalidOperationException("No extrusion depth.");
dimension.SystemValue += 0.001;
target.EditRebuild3();
if (target.GetUpdateStamp() == stamp) throw new InvalidOperationException("The update stamp did not move.");
'''
# A custom property alone does not mark a saved part unsaved.
DIRTY_COMPONENT = r'''
ctx.Document!.Extension.get_CustomPropertyManager("").Add3("unsaved", 30, "yes", 1);
ctx.Document!.SetSaveFlag();
if (!ctx.Document!.GetSaveFlag()) throw new InvalidOperationException("The component is not marked unsaved.");
'''
SAVE = 'int e = 0, w = 0; if (!ctx.Document!.Save3(1, ref e, ref w)) throw new InvalidOperationException($"Not saved ({e}).");'
ACTIVATE = 'int e = 0; _ = ctx.Sw.ActivateDoc3(ctx.Params.GetString("title"), false, 0, ref e); ctx.SetResult(e);'
INSERT = r'''
_ = ((AssemblyDoc)ctx.Document!).AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.1, 0) ?? throw new InvalidOperationException("No component.");
'''
EXPORT = 'Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
FIRST_SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("title"), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
LOCK = Path("/mnt/c/SwAgentBuild/write-speed-measuring.lock")

# firstsave runs last, in a SolidWorks of its own.
CASES = ["clean", "selection", "export", "create", "inputunused", "input", "loose", "dirtycomponent", "tree", "firstsave"]


class Run(drawing_check.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("drawing-live", "read-savings")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def start_bridge(self, mode):
        pid, ticks = self.sw
        self.bridge = Popen([self.app + "/SwAgent.Bridge.exe", "--instance", self.instance, "--test-headless", "--test-commands",
                             "--test-jobs", "--sw-pid", str(pid), "--test-allow", f"{pid}@{ticks}"], stdin=PIPE, cwd=self.app)
        sleep(1.5)
        self.open_shim()
        for _ in range(300):
            status = self.call("sw_status")
            if status.get("state") == "ready" and (status.get("solidWorks") or {}).get("pid") == pid:
                return self.set_mode(mode)
            sleep(2)
        raise Failed("The bridge did not attach to the disposable SolidWorks.")

    def describe(self, path):
        answer = self.call("sw_describe_document", target=path)
        self.record("described", path=path, answer=answer)
        return answer["documentRef"]

    def checked(self, label, code, effects="edits-open-document", targets=(), params=None, output=None, new_document=None):
        arguments = dict(code=code, purpose=f"SPEC/12 read savings: {label}.", effects=effects, targets=list(targets),
                         params=params or {}, writeContract="agent-v1", recoveryPolicy="agent-managed")
        if output:
            arguments["outputFolder"] = output
        if new_document:
            arguments["newDocument"] = new_document
        result = self.call("sw_run_snippet", timeout=600, **arguments)
        while result.get("pending"):
            sleep(2)
            result = self.call("sw_change", timeout=600, id=result["id"])
        self.record("checked", label=label, result=result)
        return result


def take_lock():
    """Takes the measuring lock or refuses to start; returns what releases it, and only if it is still this run's."""
    mine = f"read-savings-live-check pid {os.getpid()} since {strftime('%Y-%m-%dT%H:%M:%S')}\n"
    try:
        with open(LOCK, "x", encoding="utf-8") as handle:
            handle.write(mine)
    except FileExistsError:
        raise SystemExit(f"The measuring lock is held: {LOCK.read_text(encoding='utf-8').strip()}")

    def release():
        if LOCK.exists() and LOCK.read_text(encoding="utf-8") == mine:
            LOCK.unlink()
    return release


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12reads")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--command-in-progress", choices=("off", "reads"), default="off",
                        help="The test instance's CommandInProgress setting for this run")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = take_lock()
    try:
        # firstsave gets a SolidWorks of its own: its ownership check cannot see into the fixtures' assembly and drawing.
        failed = []
        for cases in ([case for case in args.cases if case != "firstsave"], [case for case in args.cases if case == "firstsave"]):
            if cases:
                failed += check(args, cases)
        if failed:
            raise SystemExit("FAILED: " + ", ".join(failed))
    finally:
        release()


def check(args, chosen):
    r = Run(args)
    Path(wsl(r.data) + "/command-in-progress.txt").write_text(args.command_in_progress, encoding="ascii")
    failed = []

    def expect(name, ok, result):
        r.record("case", name=name, passed=bool(ok))
        print(f"{'ok  ' if ok else 'FAIL'} {name}")
        if not ok:
            failed.append(name)
            print(json.dumps(result, indent=1)[:4000])

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        solo = other = component = extra = assembly = None
        if chosen != ["firstsave"]:
            solo, other, component, extra, assembly = r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]),
                                                           output=fixtures)["result"]

        # An output folder must not hold an open part (the output inventory and its backup refuse it), so each write gets an empty one.
        def empty_folder(name):
            path = r.folder + "\\out-" + name
            ps(f"New-Item -ItemType Directory '{path}' | Out-Null")
            return path

        def activate(title):
            r.ok(f"activate {title}", ACTIVATE, params=dict(title=title))

        def refused_for(result, title):
            text = json.dumps(result)
            return not result.get("ok") and f"The open SolidWorks model '{title}" in text and "changed during export" in text

        def assembly_edit(name, code, targets=(), params=None):
            activate("pair.SLDASM")
            result = r.checked(name, code, targets=[r.describe(assembly), *targets], params=params)
            expect(name, result.get("ok") and result.get("checkpointId"), result)

        def clean():
            activate("solo.SLDPRT")
            r.ok("select in a bystander", SELECT, targets=[other], params=dict(other=other))
            result = r.checked("edit beside a selection", EDIT, targets=[r.describe(solo)], params=dict(value="one"))
            expect("clean: a checkpointed edit beside a bystander with a selection", result.get("ok") and result.get("checkpointId"), result)

        def selection():
            activate("solo.SLDPRT")
            r.ok("clear", 'ctx.Document!.ClearSelection2(true);', targets=[other])
            result = r.checked("select in a bystander during the edit", EDIT + SELECT, targets=[r.describe(solo)],
                               params=dict(value="two", other=other))
            expect("selection", not result.get("ok") and "changed during the negotiated write" in json.dumps(result), result)

        def export():
            for name, code, changed in (("export", EXPORT, None), ("export-bystander", EXPORT + TAMPER, other),
                                        ("export-target", EXPORT + TAMPER_TARGET, solo)):
                activate("solo.SLDPRT")
                r.ok("save the target", SAVE, targets=[solo])
                leaf = name + ".step"
                output = empty_folder(name)
                result = r.checked(name, code, effects="writes-new-files", targets=[r.describe(solo)],
                                   params=dict(fileName=leaf, changed=changed or ""), output=output)
                written = Path(wsl(output + "\\" + leaf)).exists()
                if changed is None:
                    expect(name, result.get("ok") and result.get("checkpointId") and written, result)
                else:
                    # The headline is the cause; nothing was published, and the changed document is to be inspected.
                    headline = (result.get("error") or {}).get("message", "")
                    led = ("changed during export" in headline and "Nothing was published." in headline
                           and headline.endswith("inspect the changed document first."))
                    expect(name, refused_for(result, Path(changed.replace("\\", "/")).stem) and led and not written, result)

        def firstsave():
            title = r.ok("a new part", NEW_PART)["result"]
            result = r.checked("first save", FIRST_SAVE, effects="writes-new-files", targets=[r.describe("doc:" + title)],
                               params=dict(title=title, fileName="first.SLDPRT"), output=empty_folder("firstsave"))
            expect("firstsave", result.get("ok") and result.get("checkpointId"), result)

        def inputunused():
            assembly_edit("inputunused", "ctx.SetResult(1);", targets=[extra])

        def create():
            result = r.checked("create an assembly from a closed part", INSERT, targets=[extra], params=dict(input=extra),
                               new_document="assembly")
            expect("create", result.get("ok"), result)

        def with_input():
            assembly_edit("input", INSERT, targets=[extra], params=dict(input=extra))

        def loose():
            assembly_edit("loose", "ctx.SetResult(1);", params=dict(transformTolerance=0.001))

        def dirtycomponent():
            r.ok("change a component's part", DIRTY_COMPONENT, targets=[component])
            assembly_edit("dirtycomponent", "ctx.SetResult(1);")

        def tree():
            r.ok("the odd part", ODD_PART)
            r.ok("the measured part", MEASURED_PART)
            compared = r.call("test_job", timeout=600, what="treeRead", timeoutSeconds=600)
            r.record("tree", result=compared)
            print(json.dumps(compared, indent=1))
            expect("tree", '"identical": false' not in json.dumps(compared) and '"error"' not in json.dumps(compared), compared)

        cases = dict(clean=clean, selection=selection, export=export, firstsave=firstsave, inputunused=inputunused, input=with_input, create=create, loose=loose,
                     dirtycomponent=dirtycomponent, tree=tree)
        for case in chosen:
            # One case's failure, or crash, must not stop the others.
            try:
                cases[case]()
            except Exception as error:
                expect(case, False, dict(error=repr(error)))

        logs = Path(wsl(r.data)) / "logs"
        captures = [line for log in logs.rglob("*.log") for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
                    if "job.capture" in line]
        r.record("captures", lines=captures)
        print(f"{len(captures)} capture lines in the worker log")
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    return failed


if __name__ == "__main__":
    main()
