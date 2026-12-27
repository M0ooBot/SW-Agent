#!/usr/bin/env python3
r"""Checked writes of an open assembly holding a part whose sketch is Convert Entities of a whole face.

Two such assemblies: "same", whose part converted its own face, and "reuse", which holds a part made in the context of another
assembly. The assembly the part was made in context of is written to as well, to record what stops that: the live assembly
route does not support its InContextFeature (no part is read).

It starts its own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\incontext. It never touches the
installed SW-Agent, its data or another SolidWorks. Install the test instance once, from the branch's Windows mirror:

  powershell.exe -ExecutionPolicy Bypass -File <mirror>\tools\dev-install.ps1 -Instance <name> -SkipTask -SkipWsl -SkipWindowsClaude -SkipWindowsCodex

Then, from WSL, with --expect refused for a build without the fix:

  python3 tools/s12-incontext-write-live-check.py 2026 --instance <name>

The caller holds C:\SwAgentBuild\write-speed-measuring.lock.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import sys

_spec = importlib.util.spec_from_file_location("flagcheck", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, s2, require, ps = flag_check.drawing_check, flag_check.s2, flag_check.require, flag_check.ps

BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string At(string leaf) => System.IO.Path.Combine(folder, leaf);
ModelDoc2 New(int template) => (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(template), 0, 0, 0) ?? throw new InvalidOperationException("No template.");
void SaveAs(ModelDoc2 doc, string leaf)
{
    if (!doc.Extension.SaveAs3(At(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
}
var source = New(8);
source.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
source.SketchManager.InsertSketch(true);
source.SketchManager.CreateCenterRectangle(0, 0, 0, 0.02, 0.015, 0);
_ = source.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
source.ClearSelection2(true);
SaveAs(source, "src.SLDPRT");
SaveAs(New(8), "fol.SLDPRT");
var assembly = New(9);
var parts = (AssemblyDoc)assembly;
var from = parts.AddComponent5(At("src.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
var into = parts.AddComponent5(At("fol.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
SaveAs(assembly, "top.SLDASM");
var face = ((object[])from.GetBodies3(0, out _)).Cast<Body2>().SelectMany(body => ((object[])body.GetFaces()).Cast<Face2>())
    .First(f => ((double[])f.Normal)[2] > 0.9);
assembly.ClearSelection2(true);
_ = into.Select4(false, null, false);
var information = 0;
if (parts.EditPart2(true, false, ref information) != 0) throw new InvalidOperationException($"The follower is not edited ({information}).");
assembly.ClearSelection2(true);
_ = ((Feature)into.FeatureByName("Front Plane")).Select2(false, 0);
assembly.SketchManager.InsertSketch(true);
assembly.ClearSelection2(true);
_ = ((Entity)face).Select4(false, null);
if (!assembly.SketchManager.SketchUseEdge3(false, false)) throw new InvalidOperationException("The face was not converted.");
assembly.SketchManager.InsertSketch(true);
assembly.ClearSelection2(true);
parts.EditAssembly();
assembly.ForceRebuild3(false);
var follower = (ModelDoc2)into.GetModelDoc2();
if (!follower.Save3(1, ref errors, ref warnings) || !assembly.Save3(1, ref errors, ref warnings)) throw new InvalidOperationException($"Not saved ({errors}).");
ModelDoc2 Box(string leaf)
{
    var box = New(8);
    box.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    box.SketchManager.InsertSketch(true);
    box.SketchManager.CreateCenterRectangle(0, 0, 0, 0.02, 0.015, 0);
    _ = box.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false,
        true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    box.ClearSelection2(true);
    SaveAs(box, leaf);
    return box;
}
var own = Box("own.SLDPRT");
var top = ((object[])((PartDoc)own).GetBodies2(0, false)).Cast<Body2>().SelectMany(body => ((object[])body.GetFaces()).Cast<Face2>())
    .First(f => ((double[])f.Normal)[2] > 0.9);
_ = own.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
var offset = (Feature)own.FeatureManager.InsertRefPlane(8, 0.005, 0, 0, 0, 0) ?? throw new InvalidOperationException("No plane.");
own.ClearSelection2(true);
_ = offset.Select2(false, 0);
own.SketchManager.InsertSketch(true);
own.ClearSelection2(true);
_ = ((Entity)top).Select4(false, null);
if (!own.SketchManager.SketchUseEdge3(false, false)) throw new InvalidOperationException("The own face was not converted.");
own.SketchManager.InsertSketch(true);
if (!own.Save3(1, ref errors, ref warnings)) throw new InvalidOperationException($"Not saved ({errors}).");
_ = Box("plain.SLDPRT");
var cases = new List<string>();
void Assembly(string leaf, string holder, string other)
{
    var made = New(9);
    var components = (AssemblyDoc)made;
    _ = components.AddComponent5(At(holder), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
    var second = components.AddComponent5(At(other), 0, "", false, "", 0.1, 0, 0) ?? throw new InvalidOperationException("No component.");
    made.ForceRebuild3(false);
    SaveAs(made, leaf);
    cases.Add(At(leaf));
    cases.Add(second.Name2);
}
Assembly("same.SLDASM", "own.SLDPRT", "plain.SLDPRT");
Assembly("reuse.SLDASM", "fol.SLDPRT", "src.SLDPRT");
cases.Add(At("top.SLDASM"));
cases.Add(from.Name2);
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(cases);
'''

PROPERTY = r'''
_ = ctx.Document!.Extension.get_CustomPropertyManager("").Add3("Checked", 30, "yes", 1);
ctx.SetResult(1);
'''
SUPPRESS = r'''
var component = ((object[])((AssemblyDoc)ctx.Document!).GetComponents(true)).Cast<Component2>()
    .Single(c => c.Name2 == ctx.Params.GetString("component"));
ctx.SetResult(component.SetSuppression2(0));
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s14ctx")
    parser.add_argument("--expect", choices=["written", "refused"], default="written")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    r = flag_check.Run(args)
    r.folder = r.folder.replace("command-flag", "incontext")
    ps(f"New-Item -ItemType Directory -Force '{r.folder}' | Out-Null")
    passed = True
    try:
        r.start_solidworks()
        r.start_bridge("auto")
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        built = r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)["result"]
        for name, assembly, other in zip(["same", "reuse", "top"], built[0::2], built[1::2]):
            r.ok("close everything", drawing_check.RESET, params=dict(pid=r.sw[0]))
            r.ok("open the assembly", flag_check.OPEN, params=dict(paths=assembly))
            for label, code, params in [("property", PROPERTY, None), ("suppress a component", SUPPRESS, dict(component=other))]:
                result = r.checked(f"{name}: {label}", code, targets=[r.describe(assembly)], params=params)
                text = json.dumps(result)
                written = bool(result.get("ok"))
                noted = "sketchRelationNotRead" in text
                refused = "offsetedge relation" in text and "could not be verified" in text
                if name == "top":
                    message = (result.get("error") or {}).get("message")
                    print(f"note {name}: {label}: written={written} {message}")
                    break
                ok = (written and noted) if args.expect == "written" else (not written and refused)
                passed &= ok
                print(f"{'ok' if ok else 'FAIL':4} {name}: {label}: written={written} sketchRelationNotRead={noted} "
                      f"refusedForTheRelation={refused}")
                if not ok:
                    print(text[:3000])
                if args.expect == "refused":
                    break
    finally:
        try:
            r.close()
        finally:
            print("evidence", r.folder)
    print("PASSED" if passed else "FAILED")
    sys.exit(0 if passed else 1)


if __name__ == "__main__":
    main()
