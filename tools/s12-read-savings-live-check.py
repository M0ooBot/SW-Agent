#!/usr/bin/env python3
r"""Live check of the dropped repeated reads (SPEC/12), through a Debug test-instance bridge.

It shows what the fakes cannot: that real SolidWorks reads pass the comparisons unchanged, that a change to a bystander made
during a write is still refused, and whether the feature-list reading gives the same content as the tree walk. It starts its
own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\read-savings; it never touches the installed
SW-Agent, its data, or another SolidWorks. Hold C:\SwAgentBuild\write-speed-measuring.lock around a run.

Install the test instance once, from the Windows mirror of the branch (Debug):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\write-speed-reads\tools\dev-install.ps1 -Instance s12reads -SkipTask

Then, from WSL:

  python3 tools/s12-read-savings-live-check.py 2026

Cases:
  clean     a checked live edit beside an open assembly, its parts and a drawing with a selection in one of them: it passes.
  selection the same edit, where the snippet selects something in a bystander: refused.
  export    a checked STEP export: it passes; the same, where the snippet then adds a property to a bystander: refused, no file.
  firstsave a checked first save of a new part with a sketched feature: it passes, so the checkpoint's geometry matches.
  assembly  a checked edit of the assembly that changes nothing: it passes.
  tree      the treeRead test job over every open document: any difference between the two readings, and the time of each.
"""

import argparse
import importlib.util
import json
from pathlib import Path
from subprocess import PIPE, Popen
from time import sleep, strftime

_spec = importlib.util.spec_from_file_location("drawing", Path(__file__).with_name("s12-drawing-live-check.py"))
drawing_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(drawing_check)
s2, require, ps, wsl, Failed = drawing_check.s2, drawing_check.require, drawing_check.ps, drawing_check.wsl, drawing_check.Failed

# A part with a folder, a consumed sketch and a suppressed feature, a plain second part, an assembly of both and a drawing.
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
    var feature = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    if (leaf == "bracket.SLDPRT")
    {
        feature.Select2(false, 0);
        _ = part.FeatureManager.InsertFeatureTreeFolder2((int)swFeatureTreeFolderType_e.swFeatureTreeFolder_Containing);
        part.ClearSelection2(true);
        part.Extension.SelectByID2("Top Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
        _ = part.FeatureManager.InsertRefPlane(8, 0.02, 0, 0, 0, 0) as Feature;
        part.ClearSelection2(true);
        ((Feature)part.FeatureByPositionReverse(0)).Select2(false, 0);
        part.EditSuppress2();
    }
    if (!part.Extension.SaveAs3(Path(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    return part;
}
_ = Part("bracket.SLDPRT");
_ = Part("plate.SLDPRT");
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var index = 0;
foreach (var leaf in new[] { "bracket.SLDPRT", "plate.SLDPRT" })
    _ = ((AssemblyDoc)assembly).AddComponent5(Path(leaf), 0, "", false, "", 0.1 * index++, 0, 0) ?? throw new InvalidOperationException("No component.");
assembly.ForceRebuild3(false);
if (!assembly.Extension.SaveAs3(Path("pair.SLDASM"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The assembly was not saved ({errors}).");
var drawing = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 0, 0, 0) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(Path("bracket.SLDPRT"), "*Front", 0.12, 0.12, 0) ?? throw new InvalidOperationException("No model view.");
if (!drawing.Extension.SaveAs3(Path("bracket.SLDDRW"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The drawing was not saved ({errors}).");
((ModelDoc2)ctx.Sw.GetOpenDocumentByName(Path("plate.SLDPRT"))).Visible = true;
var bracket = (ModelDoc2)ctx.Sw.ActivateDoc3("bracket.SLDPRT", false, 0, ref errors);
ctx.SetResult(new[] { Path("bracket.SLDPRT"), Path("plate.SLDPRT"), Path("pair.SLDASM") });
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
TAMPER = r'''
var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("other"));
other.Extension.get_CustomPropertyManager("").Add3("tampered", 30, "yes", 1);
'''
EXPORT = 'Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
FIRST_SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("title"), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'

CASES = ["clean", "selection", "export", "firstsave", "assembly", "tree"]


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

    def checked(self, label, code, effects="edits-open-document", targets=(), params=None, output=None):
        arguments = dict(code=code, purpose=f"SPEC/12 read savings: {label}.", effects=effects, targets=list(targets),
                         params=params or {}, writeContract="agent-v1", recoveryPolicy="agent-managed")
        if output:
            arguments["outputFolder"] = output
        result = self.call("sw_run_snippet", timeout=600, **arguments)
        while result.get("pending"):
            sleep(2)
            result = self.call("sw_change", timeout=600, id=result["id"])
        self.record("checked", label=label, result=result)
        return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12reads")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    r = Run(args)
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
        part, plate, assembly = r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)["result"]
        target = r.describe(part)
        refused = "changed during the negotiated write"
        if "clean" in args.cases:
            r.ok("select in a bystander", SELECT, targets=[plate], params=dict(other=plate))
            result = r.checked("edit beside a selection", EDIT, targets=[target], params=dict(value="one"))
            expect("clean", result.get("ok"), result)
        if "selection" in args.cases:
            r.ok("clear", 'ctx.Document!.ClearSelection2(true);', targets=[plate])
            result = r.checked("select in a bystander during the edit", EDIT + SELECT, targets=[r.describe(part)],
                               params=dict(value="two", other=plate))
            expect("selection", not result.get("ok") and refused in json.dumps(result), result)
        if "export" in args.cases:
            r.ok("save the edited part", 'int e = 0, w = 0; if (!ctx.Document!.Save3(1, ref e, ref w)) throw new InvalidOperationException();',
                 targets=[part])
            for name, code in (("export", EXPORT), ("export tampered", EXPORT + TAMPER)):
                leaf = name.replace(" ", "-") + ".step"
                result = r.checked(name, code, effects="writes-new-files", targets=[r.describe(part)],
                                   params=dict(fileName=leaf, other=plate), output=fixtures)
                written = Path(wsl(fixtures + "\\" + leaf)).exists()
                expect(name, bool(result.get("ok")) == written == (name == "export"), result)
        if "firstsave" in args.cases:
            title = r.ok("a new part", NEW_PART)["result"]
            result = r.checked("first save", FIRST_SAVE, effects="writes-new-files", targets=[r.describe(title)],
                               params=dict(title=title, fileName="first.SLDPRT"), output=fixtures)
            expect("firstsave", result.get("ok"), result)
        if "assembly" in args.cases:
            r.ok("activate the assembly", 'int e = 0; ctx.Sw.ActivateDoc3("pair.SLDASM", false, 0, ref e); ctx.SetResult(e);')
            result = r.checked("assembly edit that changes nothing", "ctx.SetResult(1);", targets=[r.describe(assembly)])
            expect("assembly", result.get("ok"), result)
        if "tree" in args.cases:
            compared = r.call("test_job", timeout=600, what="treeRead", timeoutSeconds=600)
            r.record("tree", result=compared)
            print(json.dumps(compared, indent=1))
            expect("tree", '"identical": false' not in json.dumps(compared) and '"error"' not in json.dumps(compared), compared)
        logs = Path(wsl(r.data)) / "logs"
        captures = [line for log in logs.rglob("*.log") for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
                    if "job.capture" in line]
        r.record("captures", lines=captures)
        print(f"{len(captures)} capture lines in the worker log")
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    if failed:
        raise SystemExit("FAILED: " + ", ".join(failed))


if __name__ == "__main__":
    main()
