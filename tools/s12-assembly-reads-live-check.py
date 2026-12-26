#!/usr/bin/env python3
r"""Live comparison of the cheaper readers of checked writes (SPEC/12), through a Debug test-instance bridge.

It starts its own disposable SolidWorks, generates disposable files under C:\SwAgentSpikes\assembly-reads, and reads each with the
reader in use and with the cheaper one that may replace it (test job cheapReads). It never touches the installed SW-Agent, its
data, or another SolidWorks, and it takes the measuring lock and releases only its own.

Install the test instance once, from the Windows mirror of the branch (Debug):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\write-speed-assembly-reads\tools\dev-install.ps1 -Instance s12asm -SkipTask

Then, from WSL, once per revision:

  python3 tools/s12-assembly-reads-live-check.py 2026
  python3 tools/s12-assembly-reads-live-check.py 2024

Steps (each row is ok, FAIL, or unknown when its setup did not happen; unknown is not a pass):
  compare   every generated document, both readers: same result, and each stable over two reads.
  reopen    the same documents closed and opened again: what the cheaper reader reads does not move.
  rebuild   the same after a forced rebuild.
  elsewhere the same after an edit of an unrelated part.
  change    one coordinate, one construction flag, one relation and one mate value changed: the cheaper readers see each.
  timing    the suppression of a component (18 occurrences of 9 parts of 300 circles, 16 mates), with the readers off and with
            those that passed switched on, twice each, alternating.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import sys
from time import monotonic, strftime

_spec = importlib.util.spec_from_file_location("savings", Path(__file__).with_name("s12-read-savings-live-check.py"))
savings = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(savings)
ps, wsl, Failed, require = savings.ps, savings.wsl, savings.Failed, savings.require

# The first statement of every snippet: only the disposable SolidWorks. Then what the fixtures are built with.
GUARD = savings.drawing_check.GUARD
COMMON = GUARD + r'''
var sw = ctx.Sw;
var folder = ctx.Params.GetString("folder");
ModelDoc2 New(int preference) => (ModelDoc2)(sw.NewDocument(sw.GetUserPreferenceStringValue(preference), 0, 0, 0)
    ?? throw new InvalidOperationException("No template."));
ModelDoc2 Part() => New(8);
void Plane(ModelDoc2 d, string name = "Front Plane")
{
    d.ClearSelection2(true);
    if (!d.Extension.SelectByID2(name, "PLANE", 0, 0, 0, false, 0, null, 0)) throw new InvalidOperationException("No plane " + name);
}
void Sketch(ModelDoc2 d, Action draw, string plane = "Front Plane")
{
    Plane(d, plane);
    d.SketchManager.InsertSketch(true);
    d.SketchManager.AddToDB = true;
    try { draw(); }
    finally { d.SketchManager.AddToDB = false; }
    d.SketchManager.InsertSketch(true);
    d.ClearSelection2(true);
}
Feature Boss(ModelDoc2 d, double depth) => d.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, depth, 0, false, false, false,
    false, 0, 0, false, false, false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
Feature Cut(ModelDoc2 d) => d.FeatureManager.FeatureCut4(false, false, false, 1, 1, 0.05, 0.05, false, false, false, false, 0, 0, false,
    false, false, false, false, true, true, true, true, false, 0, 0, false, false) ?? throw new InvalidOperationException("The cut failed.");
void Plate(ModelDoc2 d) { Sketch(d, () => _ = d.SketchManager.CreateCornerRectangle(0, 0, 0, 0.08, 0.05, 0)); _ = Boss(d, 0.01); }
void Hole(ModelDoc2 d, double x) { Sketch(d, () => _ = d.SketchManager.CreateCircleByRadius(x, 0.025, 0, 0.004)); _ = Cut(d); }
string Save(ModelDoc2 d, string leaf)
{
    var path = System.IO.Path.Combine(folder, leaf);
    d.ClearSelection2(true);
    d.ForceRebuild3(false);
    if (d.SaveAs3(path, 0, 1) != 0 || !System.IO.File.Exists(path)) throw new InvalidOperationException(leaf + " was not saved.");
    return path;
}
string Done(ModelDoc2 d, string leaf) { var path = Save(d, leaf); sw.CloseDoc(d.GetTitle()); return path; }
'''

# Each part fixture is a snippet of its own, so one that cannot be built leaves the others. `arrays` says whether the array
# reader is expected to cover at least one of its sketches.
PARTS = {
    "geometry": r'''
var d = Part();
var toggle = (int)swUserPreferenceToggle_e.swInputDimValOnCreate;
var asked = sw.GetUserPreferenceToggle(toggle);
sw.SetUserPreferenceToggle(toggle, false);
try
{
    Plane(d);
    d.SketchManager.InsertSketch(true);
    d.SketchManager.AddToDB = true;
    var line = d.SketchManager.CreateLine(0, 0, 0, 0.05, 0.001, 0);
    _ = d.SketchManager.CreateLine(0.05, 0.001, 0, 0.05, 0.03, 0);
    _ = d.SketchManager.CreateCenterLine(0, 0.04, 0, 0.05, 0.04, 0);
    _ = d.SketchManager.CreateCircleByRadius(0.02, 0.02, 0, 0.005);
    var guide = d.SketchManager.CreateCircleByRadius(0.035, 0.02, 0, 0.003);
    guide.ConstructionGeometry = true;
    _ = d.SketchManager.CreateArc(0.07, 0.02, 0, 0.08, 0.02, 0, 0.07, 0.03, 0, 1);
    _ = d.SketchManager.CreatePoint(0.09, 0.045, 0);
    d.SketchManager.AddToDB = false;
    d.ClearSelection2(true);
    line.Select4(false, null);
    _ = d.AddDimension2(0.02, -0.01, 0) ?? throw new InvalidOperationException("No dimension.");
    d.ClearSelection2(true);
    d.SketchManager.InsertSketch(true);
}
finally { sw.SetUserPreferenceToggle(toggle, asked); }
Plate(d);
Hole(d, 0.02);
d.Extension.get_CustomPropertyManager("").Add3("Description", 30, "geometry", 1);
ctx.SetResult(Done(d, "geometry.SLDPRT"));
''',
    "slot": r'''
var d = Part();
Sketch(d, () => _ = d.SketchManager.CreateSketchSlot(0, 0, 0.008, 0, 0, 0, 0.03, 0, 0, 0, 0, 0, 1, false)
    ?? throw new InvalidOperationException("No slot."));
ctx.SetResult(Done(d, "slot.SLDPRT"));
''',
    "spline": r'''
var d = Part();
Sketch(d, () => _ = d.SketchManager.CreateSpline(new double[] { 0, 0, 0, 0.01, 0.008, 0, 0.02, -0.004, 0, 0.03, 0, 0 })
    ?? throw new InvalidOperationException("No spline."));
ctx.SetResult(Done(d, "spline.SLDPRT"));
''',
    "text": r'''
var d = Part();
Sketch(d, () => _ = d.InsertSketchText(0, 0, 0, "read", 0, 0, 0, 100, 100) ?? throw new InvalidOperationException("No text."));
ctx.SetResult(Done(d, "text.SLDPRT"));
''',
    "block": r'''
var d = Part();
Plane(d);
d.SketchManager.InsertSketch(true);
var first = d.SketchManager.CreateLine(0, 0, 0, 0.02, 0, 0);
var second = d.SketchManager.CreateLine(0.02, 0, 0, 0.02, 0.02, 0);
d.ClearSelection2(true);
first.Select4(false, null);
second.Select4(true, null);
_ = d.SketchManager.MakeSketchBlockFromSelected(null) ?? throw new InvalidOperationException("No block.");
d.ClearSelection2(true);
d.SketchManager.InsertSketch(true);
ctx.SetResult(Done(d, "block.SLDPRT"));
''',
    "sketch3d": r'''
var d = Part();
d.SketchManager.Insert3DSketch(true);
d.SketchManager.AddToDB = true;
_ = d.SketchManager.CreateLine(0, 0, 0, 0.03, 0.01, 0.02) ?? throw new InvalidOperationException("No 3D line.");
_ = d.SketchManager.CreatePoint(0.01, 0.02, 0.03);
d.SketchManager.AddToDB = false;
d.SketchManager.Insert3DSketch(true);
ctx.SetResult(Done(d, "sketch3d.SLDPRT"));
''',
    "states": r'''
var d = Part();
Plate(d);
Hole(d, 0.015);
Hole(d, 0.04);
var suppressed = (Feature)d.FeatureByPositionReverse(0);
suppressed.Select2(false, 0);
if (!d.EditSuppress2()) throw new InvalidOperationException("Not suppressed.");
Hole(d, 0.065);
var last = (Feature)d.FeatureByPositionReverse(0);
if (!d.FeatureManager.EditRollback((int)swMoveRollbackBarTo_e.swMoveRollbackBarToBeforeFeature, last.Name))
    throw new InvalidOperationException("Not rolled back.");
var path = System.IO.Path.Combine(folder, "states.SLDPRT");
if (d.SaveAs3(path, 0, 1) != 0) throw new InvalidOperationException("states was not saved.");
sw.CloseDoc(d.GetTitle());
ctx.SetResult(path);
''',
    "mirror": r'''
var d = Part();
Plate(d);
Hole(d, 0.015);
var hole = (Feature)d.FeatureByPositionReverse(0);
d.ClearSelection2(true);
d.Extension.SelectByID2("Right Plane", "PLANE", 0, 0, 0, false, 2, null, 0);
hole.Select2(true, 1);
_ = d.FeatureManager.InsertMirrorFeature2(false, false, false, false, 0) ?? throw new InvalidOperationException("No mirror.");
ctx.SetResult(Done(d, "mirror.SLDPRT"));
''',
    "pattern": r'''
var d = Part();
Plate(d);
var bodies = (object[])((PartDoc)d).GetBodies2((int)swBodyType_e.swSolidBody, false);
var edge = ((object[])((Body2)bodies[0]).GetEdges()).Cast<Edge>().First(e =>
{
    if (!((Curve)e.GetCurve()).IsLine()) return false;
    var from = (double[])((Vertex)e.GetStartVertex()).GetPoint();
    var to = (double[])((Vertex)e.GetEndVertex()).GetPoint();
    return Math.Abs(from[0] - to[0]) > 0.07;
});
Hole(d, 0.01);
var hole = (Feature)d.FeatureByPositionReverse(0);
d.ClearSelection2(true);
var data = ((SelectionMgr)d.SelectionManager).CreateSelectData();
data.Mark = 1;
if (!((Entity)edge).Select4(false, data)) throw new InvalidOperationException("No direction.");
hole.Select2(true, 4);
_ = d.FeatureManager.FeatureLinearPattern2(3, 0.015, 1, 0.01, false, false, "", "", false)
    ?? throw new InvalidOperationException("No pattern.");
ctx.SetResult(Done(d, "pattern.SLDPRT"));
''',
    "derived": r'''
var source = Part();
Plate(source);
Hole(source, 0.03);
var from = Done(source, "derived-source.SLDPRT");
var d = Part();
_ = ((PartDoc)d).InsertPart2(from, 1) ?? throw new InvalidOperationException("No derived part.");
ctx.SetResult(Done(d, "derived.SLDPRT"));
''',
    "configurations": r'''
var d = Part();
Plate(d);
Hole(d, 0.02);
foreach (var name in new[] { "Second", "Third" })
    _ = d.ConfigurationManager.AddConfiguration2(name, "", "", 0, "", "", true) ?? throw new InvalidOperationException("No configuration.");
d.Extension.get_CustomPropertyManager("Third").Add3("Note", 30, "third", 1);
d.ShowConfiguration2("Default");
ctx.SetResult(Done(d, "configurations.SLDPRT"));
''',
    "folders": r'''
var d = Part();
Plate(d);
Hole(d, 0.02);
Hole(d, 0.05);
d.ClearSelection2(true);
((Feature)d.FeatureByPositionReverse(0)).Select2(false, 0);
_ = d.FeatureManager.InsertFeatureTreeFolder2((int)swFeatureTreeFolderType_e.swFeatureTreeFolder_Containing)
    ?? throw new InvalidOperationException("No folder.");
ctx.SetResult(Done(d, "folders.SLDPRT"));
''',
}
NOT_BY_ARRAYS = {"spline", "text", "block", "sketch3d"}

# A flat assembly with plane, coincident origin, concentric, distance and angle mates, several occurrences of one part and a virtual
# component; and an assembly holding it as a sub-assembly. Mates are made one by one, and each that fails is named.
MATES = r'''
var block = Part();
Plate(block);
var blockPath = Done(block, "block-part.SLDPRT");
var pin = Part();
Sketch(pin, () => _ = pin.SketchManager.CreateCircleByRadius(0, 0, 0, 0.005));
_ = Boss(pin, 0.04);
var pinPath = Done(pin, "pin.SLDPRT");
int errors = 0, warnings = 0;
var asm = New(9);
var path = Save(asm, "mates.SLDASM");
foreach (var part in new[] { blockPath, pinPath }) _ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings);
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
var name = System.IO.Path.GetFileNameWithoutExtension(asm.GetTitle());
Component2 Add(string part, double x) => (Component2)(assembly.AddComponent5(part, 0, "", false, "", x, 0.02, 0.02)
    ?? throw new InvalidOperationException("No component."));
var blocks = new[] { Add(blockPath, 0), Add(blockPath, 0.12), Add(blockPath, 0.24) };
var pins = new[] { Add(pinPath, 0.36), Add(pinPath, 0.42) };
var failed = new List<string>();
void Mate(string label, int type, double distance, double angle, Func<bool> first, Func<bool> second)
{
    asm.ClearSelection2(true);
    var status = 0;
    Mate2? mate = null;
    if (first() && second())
        mate = assembly.AddMate5(type, 2, false, distance, distance, distance, 0, 0, angle, angle, angle, false, false, 0, out status);
    if (mate is null) failed.Add(label + " (" + status + ")");
    asm.ClearSelection2(true);
    asm.EditRebuild3();
}
bool Named(string id, string type, bool append) => asm.Extension.SelectByID2(id, type, 0, 0, 0, append, 1, null, 0);
bool Face(Component2 c, string plane, bool append) => Named(plane + "@" + c.Name2 + "@" + name, "PLANE", append);
bool Cylinder(Component2 c, bool append)
{
    var bodies = (object[])c.GetBodies3((int)swBodyType_e.swSolidBody, out _);
    var face = ((object[])((Body2)bodies[0]).GetFaces()).Cast<Face2>().First(f => ((Surface)f.GetSurface()).IsCylinder());
    var data = ((SelectionMgr)asm.SelectionManager).CreateSelectData();
    data.Mark = 1;
    return ((Entity)face).Select4(append, data);
}
Mate("plane coincident", 0, 0, 0, () => Face(blocks[1], "Front Plane", false), () => Named("Front Plane", "PLANE", true));
Mate("plane to plane", 0, 0, 0, () => Face(blocks[2], "Front Plane", false), () => Face(blocks[1], "Front Plane", true));
Mate("distance", 5, 0.03, 0, () => Face(blocks[1], "Top Plane", false), () => Named("Top Plane", "PLANE", true));
Mate("angle", 6, 0, 0.5, () => Face(blocks[2], "Right Plane", false), () => Named("Right Plane", "PLANE", true));
Mate("concentric", 1, 0, 0, () => Cylinder(pins[0], false), () => Cylinder(pins[1], true));
Mate("origin point", 0, 0, 0, () => Named("Point1@Origin@" + pins[0].Name2 + "@" + name, "EXTSKETCHPOINT", false),
    () => Named("Right Plane", "PLANE", true));
if (!blocks[0].MakeVirtual2(false)) failed.Add("virtual component");
var saved = 0; var warned = 0;
asm.ForceRebuild3(false);
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
var sub = New(9);
var subPath = Save(sub, "nested.SLDASM");
sw.ActivateDoc3(sub.GetTitle(), false, 0, ref errors);
_ = ((AssemblyDoc)sub).AddComponent5(path, 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No sub-assembly.");
if (!sub.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The top assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(new { mates = path, nested = subPath, failed });
'''

# The assembly the writes were measured on: 9 parts of 300 circles, 18 occurrences, 16 plane mates; the last occurrence is free.
BENCH_PART = r'''
var d = Part();
Sketch(d, () => _ = d.SketchManager.CreateCornerRectangle(0, 0, 0, 0.3, 0.3, 0));
_ = Boss(d, 0.02);
for (var cut = 0; cut < 5; cut++)
{
    Sketch(d, () =>
    {
        for (var i = 0; i < 60; i++)
        {
            var at = cut * 60 + i;
            _ = d.SketchManager.CreateCircleByRadius(0.015 * (at % 18 + 1), 0.015 * (at / 18 + 1), 0, 0.004);
        }
    });
    _ = Cut(d);
}
ctx.SetResult(Done(d, "bench-" + ctx.Params.GetInt("index") + ".SLDPRT"));
'''
BENCH_ASSEMBLY = r'''
int errors = 0, warnings = 0;
var parts = Enumerable.Range(0, 9).Select(i => System.IO.Path.Combine(folder, "bench-" + i + ".SLDPRT")).ToArray();
var asm = New(9);
var path = Save(asm, "bench.SLDASM");
sw.DocumentVisible(false, 1);
try { foreach (var part in parts) _ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings); }
finally { sw.DocumentVisible(true, 1); }
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
var name = System.IO.Path.GetFileNameWithoutExtension(asm.GetTitle());
var mates = 0; var free = "";
for (var i = 0; i < 18; i++)
{
    var component = (Component2)(assembly.AddComponent5(parts[i % 9], 0, "", false, "", 0.4 * (i % 6), 0.4 * (i / 6), 0)
        ?? throw new InvalidOperationException("No component."));
    if (i == 17) free = component.Name2;
    if (i == 0 || i == 17) continue;
    asm.ClearSelection2(true);
    var one = asm.Extension.SelectByID2("Front Plane@" + component.Name2 + "@" + name, "PLANE", 0, 0, 0, false, 1, null, 0);
    var two = asm.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0);
    if (one && two && assembly.AddMate5(0, 0, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out _) is not null) mates++;
}
asm.ClearSelection2(true);
asm.ForceRebuild3(false);
var saved = 0; var warned = 0;
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(new { path, free, mates });
'''

# Opens the named saved files, alone, in the given order.
OPEN = GUARD + r'''
ctx.Sw.CloseAllDocuments(true);
int errors = 0, warnings = 0;
foreach (var path in ctx.Params.GetString("paths").Split('|'))
{
    var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    var doc = ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException(path + " did not open " + errors);
    ctx.Sw.ActivateDoc3(doc.GetTitle(), false, 0, ref errors);
}
ctx.SetResult(ctx.Sw.GetDocumentCount());
'''
REBUILD = GUARD + r'''
var rebuilt = 0;
foreach (var doc in ((object[])ctx.Sw.GetDocuments()).Cast<ModelDoc2>())
    if (doc.ForceRebuild3(false)) rebuilt++;
ctx.SetResult(rebuilt);
'''
ELSEWHERE = GUARD + r'''
var d = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No template.");
d.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
d.SketchManager.InsertSketch(true);
d.SketchManager.CreateCircleByRadius(0, 0, 0, 0.01);
_ = d.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
d.Extension.get_CustomPropertyManager("").Add3("elsewhere", 30, "yes", 1);
ctx.SetResult(d.GetTitle());
'''
# One change inside the first sketch of geometry.SLDPRT, which no feature consumes.
SKETCH_CHANGE = r'''
var d = ctx.Document!;
if (!d.Extension.SelectByID2("Sketch1", "SKETCH", 0, 0, 0, false, 0, null, 0)) throw new InvalidOperationException("No Sketch1.");
d.EditSketch();
var sketch = (Sketch)d.SketchManager.ActiveSketch ?? throw new InvalidOperationException("The sketch did not open.");
d.ClearSelection2(true);
var segments = ((object[])sketch.GetSketchSegments()).Cast<SketchSegment>().ToArray();
var what = ctx.Params.GetString("what");
if (what == "coordinate")
{
    var point = ((object[])sketch.GetSketchPoints2()).Cast<SketchPoint>().First(p => Math.Abs(p.X - 0.09) < 1e-6 && Math.Abs(p.Y - 0.045) < 1e-6);
    if (!point.SetCoords(0.0901, 0.045, 0)) throw new InvalidOperationException("The point did not move.");
}
else if (what == "construction")
{
    var line = segments.First(s => s is SketchLine && !s.ConstructionGeometry);
    line.ConstructionGeometry = true;
    if (!line.ConstructionGeometry) throw new InvalidOperationException("The flag did not change.");
}
else
{
    var circle = segments.First(s => s is SketchArc && !s.ConstructionGeometry);
    if (!circle.Select4(false, null)) throw new InvalidOperationException("Nothing to relate.");
    d.SketchAddConstraints("sgFIXED");
}
d.ClearSelection2(true);
d.SketchManager.InsertSketch(true);
ctx.SetResult(true);
'''
MATE_CHANGE = r'''
var d = ctx.Document!;
for (var feature = (Feature)d.FirstFeature(); feature is not null; feature = (Feature)feature.GetNextFeature())
{
    if (feature.GetTypeName2() != "MateGroup") continue;
    for (var mate = (Feature)feature.GetFirstSubFeature(); mate is not null; mate = (Feature)mate.GetNextSubFeature())
    {
        if (mate.GetTypeName2() != "MateDistanceDim") continue;
        var dimension = (Dimension)((DisplayDimension)mate.GetFirstDisplayDimension()).GetDimension2(0);
        dimension.SystemValue += 0.001;
        d.EditRebuild3();
        ctx.SetResult(dimension.SystemValue);
        return;
    }
}
throw new InvalidOperationException("No distance mate.");
'''

READERS = dict(featureList="feature-list", oneWalk="one-walk", sketchArrays="sketch-arrays", mateTable="mate-table")


class Run(savings.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("read-savings", "assembly-reads")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.verdicts = {}

    def judge(self, step, name, verdict, detail=None):
        self.verdicts[f"{step} {name}"] = verdict
        self.record("verdict", step=step, name=name, verdict=verdict, detail=detail)
        print(f"{verdict:7} {step:9} {name}" + ("" if verdict == "ok" or detail is None else "  " + json.dumps(detail)[:600]), flush=True)

    def compare(self):
        answer = self.call("test_job", timeout=900, what="cheapReads", timeoutSeconds=900)
        self.record("cheapReads", answer=answer)
        found = []

        def seek(node):
            if isinstance(node, dict):
                if isinstance(node.get("documents"), list):
                    found.extend(node["documents"])
                    return
                node = list(node.values())
            if isinstance(node, list):
                for item in node:
                    seek(item)

        seek(answer)
        require(found, "The comparison job returned no documents", answer)
        # An unsaved document has no path; its title names it.
        return {(row.get("path") or row.get("title")).lower(): row for row in found}

    def open(self, paths):
        self.ok("open the fixtures", OPEN, params=dict(paths="|".join(paths), pid=self.sw[0]))


def readers(row):
    return [(key, row[key]) for key in READERS if isinstance(row.get(key), dict)]


def leaf(path):
    return path.replace("\\", "/").rsplit("/", 1)[-1]


def judge_both(r, rows, broken):
    """Same result from both readers, each stable."""
    for path, row in sorted(rows.items()):
        for key, result in readers(row):
            name = f"{key} {leaf(path)}"
            if "error" in result or not result.get("oldStable"):
                r.judge("compare", name, "unknown", result)
            elif result.get("same") and result.get("newStable"):
                r.judge("compare", name, "ok")
                print(f"        {result.get('oldMs')} ms -> {result.get('newMs')} ms"
                      + (f", {result.get('sketchesByArray')} by array, by object {result.get('sketchesByObject')}"
                         if key == "sketchArrays" else "")
                      + (f" (both refuse: {result['refused'][:160]})" if result.get("refused") else ""))
            else:
                r.judge("compare", name, "FAIL", result)
                broken.add(key)
            stem = leaf(path).rsplit(".", 1)[0].lower()
            if key == "sketchArrays" and stem == "geometry" and not result.get("sketchesByArray"):
                r.judge("coverage", name, "FAIL", result.get("sketchesByObject"))
            if key == "sketchArrays" and stem in NOT_BY_ARRAYS and result.get("sketchesByArray"):
                r.judge("coverage", name, "FAIL", "covered by arrays, which it should not be")


def judge_same(r, step, before, after, broken):
    """Across a reopen, rebuild or edit elsewhere: what the cheaper reader reads does not move while the other's does not."""
    for path, row in sorted(before.items()):
        for key, result in readers(row):
            name = f"{key} {leaf(path)}"
            later = (after.get(path) or {}).get(key)
            if "error" in result or not later or "error" in later or later.get("oldHash") != result.get("oldHash"):
                r.judge(step, name, "unknown", dict(before=result.get("oldHash"), after=later))
            elif later.get("newHash") == result.get("newHash"):
                r.judge(step, name, "ok")
            else:
                r.judge(step, name, "FAIL", "the cheaper reader read something else, the reader in use did not")
                broken.add(key)


def judge_changed(r, what, before, after, path, keys, broken):
    for key in keys:
        name = f"{key} {what}"
        first, second = (before.get(path) or {}).get(key), (after.get(path) or {}).get(key)
        if not first or not second or "error" in first or "error" in second or first.get("oldHash") == second.get("oldHash"):
            r.judge("change", name, "unknown", "the change did not reach the reader in use")
        elif first.get("newHash") != second.get("newHash"):
            r.judge("change", name, "ok")
        else:
            r.judge("change", name, "FAIL", "the cheaper reader did not see it")
            broken.add(key)


def setting(r, names):
    path = Path(wsl(r.data)) / "cheaper-reads.txt"
    if names:
        path.write_text(" ".join(sorted(names)), encoding="ascii")
    else:
        path.unlink(missing_ok=True)


def fixtures_and_comparisons(r, folder, broken):
    def build(label, code, params=None):
        try:
            return r.ok(label, code, params=dict(folder=folder, pid=r.sw[0], **(params or {})), output=folder)["result"]
        except Exception as error:  # noqa: BLE001 - one fixture's failure must not stop the others
            r.judge("build", label, "unknown", repr(error)[:2000])
            try:
                r.ok("close after a failed fixture", GUARD + "ctx.Sw.CloseAllDocuments(true);", params=dict(pid=r.sw[0]))
            except Exception as closing:  # noqa: BLE001
                r.record("close.failed", error=repr(closing))
            return None

    paths = [path for name, code in PARTS.items() if (path := build(name, COMMON + code))]
    mates = build("mates", COMMON + MATES)
    if mates:
        if mates["failed"]:
            r.judge("build", "mates", "unknown", mates["failed"])
        paths += [mates["mates"], mates["nested"]]
    if not paths:
        return

    r.open(paths)
    first = r.compare()
    judge_both(r, first, broken)
    r.open(paths)
    reopened = r.compare()
    judge_same(r, "reopen", first, reopened, broken)
    for step, code in (("rebuild", REBUILD), ("elsewhere", ELSEWHERE)):
        try:
            r.ok(step, code, targets=paths if step == "rebuild" else (), params=dict(pid=r.sw[0]))
            judge_same(r, step, reopened, r.compare(), broken)
        except Exception as error:  # noqa: BLE001
            r.judge(step, "setup", "unknown", repr(error)[:2000])

    geometry = next((path for path in paths if leaf(path) == "geometry.SLDPRT"), None)
    changes = [(what, geometry, SKETCH_CHANGE, ("sketchArrays", "oneWalk")) for what in ("coordinate", "construction", "relation")]
    changes.append(("mate value", mates and mates["mates"], MATE_CHANGE, ("mateTable", "featureList")))
    for what, path, code, keys in changes:
        if not path:
            r.judge("change", what, "unknown", "its fixture was not built")
            continue
        try:
            r.open([path])
            before = r.compare()
            r.ok(f"change the {what}", code, targets=[path], params=dict(what=what))
            judge_changed(r, what, before, r.compare(), path.lower(), keys, broken)
        except Exception as error:  # noqa: BLE001
            r.judge("change", what, "unknown", repr(error)[:2000])


def phase_lines(r):
    """The lines of the test instance's timing log that carry phases."""
    logs = Path(wsl(r.data)) / "logs"
    return [json.loads(line) for log in sorted(logs.glob("timing-*.jsonl"))
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if '"phases"' in line]


def timing(r, folder, broken, rounds):
    """The suppression write on the measured assembly, with the readers off and with those that passed on."""
    try:
        for index in range(9):
            r.ok(f"bench part {index}", COMMON + BENCH_PART, params=dict(folder=folder, pid=r.sw[0], index=index), output=folder)
        bench = r.ok("bench assembly", COMMON + BENCH_ASSEMBLY, params=dict(folder=folder, pid=r.sw[0]), output=folder)["result"]
        require(bench["mates"] == 16, "The bench assembly has not its 16 mates", bench)
        r.open([bench["path"]])
        judge_both(r, r.compare(), broken)
    except Exception as error:  # noqa: BLE001
        r.judge("timing", "setup", "unknown", repr(error)[:2000])
        return
    # Only readers that passed everything above are switched on. A reader with no passing row at all has not passed.
    passed = {key for key in READERS if key not in broken
              and any(name.split(" ")[1] == key and verdict == "ok" for name, verdict in r.verdicts.items() if name.startswith("compare "))}
    on = [READERS[key] for key in passed]
    print(f"timing with these readers on: {sorted(on)}", flush=True)
    suppress = suppress_code()
    times = dict(off=[], on=[])
    for round_number in range(rounds):
        for arm, names in (("off", []), ("on", on)):
            try:
                setting(r, names)
                r.open([bench["path"]])
                # Without fix-checkpoint-retry a freshly opened assembly's first try is often refused for a moved update stamp.
                for attempt in range(3):
                    target = r.describe(bench["path"])
                    seen = len(phase_lines(r))
                    started = monotonic()
                    result = r.checked(f"suppress {arm} {round_number}", suppress, targets=[target], params=dict(component=bench["free"]))
                    seconds = round(monotonic() - started, 1)
                    r.record("suppress", arm=arm, round=round_number, attempt=attempt, seconds=seconds, phases=phase_lines(r)[seen:])
                    if result.get("ok") or "update stamp changed during checkpoint capture" not in json.dumps(result):
                        break
                    print(f"        {arm} {round_number}: refused after {seconds} s for a moved update stamp; again")
                require(result.get("ok") and result.get("checkpointId"), "The suppression was not a checked success", result)
                times[arm].append(seconds)
                r.judge("timing", f"suppress-{arm} round {round_number}: {seconds} s", "ok")
            except Exception as error:  # noqa: BLE001
                r.judge("timing", f"suppress-{arm} round {round_number}", "unknown", repr(error)[:2000])
    setting(r, [])
    r.record("timing", readers=sorted(on), seconds=times)
    print(f"suppress write, seconds: off {times['off']}, on {times['on']} ({', '.join(sorted(on)) or 'none'})")


def suppress_code():
    return r'''
var doc = ctx.Document!;
var component = ((object[])((AssemblyDoc)doc).GetComponents(true)).Cast<Component2>().First(c => c.Name2 == ctx.Params.GetString("component"));
using (Kit.Batch(doc))
    component.SetSuppression2(0);
ctx.SetResult(component.GetSuppression2());
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(savings.s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12asm")
    parser.add_argument("--rounds", type=int, default=2)
    parser.add_argument("--no-timing", action="store_true")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = savings.take_lock()
    try:
        r = Run(args)
        broken = set()
        started = monotonic()
        try:
            setting(r, [])
            r.start_solidworks()
            r.start_bridge("auto")
            folder = r.folder + r"\fixtures"
            ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
            fixtures_and_comparisons(r, folder, broken)
            if not args.no_timing:
                timing(r, folder, broken, args.rounds)
        finally:
            r.close()
        counts = {verdict: sum(1 for item in r.verdicts.values() if item == verdict) for verdict in ("ok", "FAIL", "unknown")}
        print(f"{strftime('%H:%M:%S')} {counts} in {round((monotonic() - started) / 60)} min. Evidence: {r.folder}\\evidence.jsonl")
        if counts["FAIL"] or counts["unknown"] or not counts["ok"]:
            raise SystemExit("NOT PASSED: " + "; ".join(name for name, verdict in r.verdicts.items() if verdict != "ok"))
    finally:
        release()


if __name__ == "__main__":
    main()
