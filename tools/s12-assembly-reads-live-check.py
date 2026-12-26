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
  coverage  each cheaper reader ran where it was meant to: a fixture that did not reach its path fails that reader.
  reopen    the same documents closed and opened again: what the cheaper reader reads does not move.
  rebuild   the same after a forced rebuild.
  elsewhere the same after an edit of an unrelated part.
  change    one change at a time (coordinate, radius, arc direction, entity deleted and added again, relation, construction flags,
            a change without a rebuild on an unsaved part, a mate value): the cheaper readers see each, both readers still agree on
            the changed state, and the changed sketch was read the expected way before and after.
  suppress  a component suppressed and unsuppressed.
  copy      an unsaved part and a saved copy of it.
  reload    a part an assembly loads, changed and then reloaded from its file (ReloadOrReplace).
  equation  a checked assembly edit with its checkpoint over a part with an equation curve, readers off and then all on.
  timing    (left out with --no-timing; alone with --only-timing) a component suppression, a dimension of a loaded part with
            33 documents open and a first save with 8 windows, the readers off and as the worker has them by default,
            alternated. Beside other load the figures are rough.
A reader with a FAIL in any step stays off.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import re
import signal
import sys
from time import monotonic, sleep, strftime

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
    // The sketch stays selected: the extrusion or cut that follows takes it.
    d.SketchManager.InsertSketch(true);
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
    # Every array of each sketch has one construction flag, so the arrays cover both unconsumed sketches. No two entities share an
    # end: drawn straight into the database, shared ends would stay two points and the sketch would be read object by object.
    "covered": r'''
var d = Part();
Sketch(d, () =>
{
    _ = d.SketchManager.CreateLine(0, 0, 0, 0.05, 0.001, 0);
    _ = d.SketchManager.CreateLine(0.06, 0, 0, 0.06, 0.012, 0);
    _ = d.SketchManager.CreateCircleByRadius(0.02, 0.02, 0, 0.005);
    _ = d.SketchManager.CreateArc(0.07, 0.02, 0, 0.08, 0.02, 0, 0.07, 0.03, 0, 1);
    _ = d.SketchManager.CreatePoint(0.09, 0.045, 0);
});
Sketch(d, () =>
{
    d.SketchManager.CreateLine(0, 0.06, 0, 0.03, 0.06, 0).ConstructionGeometry = true;
    d.SketchManager.CreateLine(0, 0.07, 0, 0.04, 0.07, 0).ConstructionGeometry = true;
    d.SketchManager.CreateCircleByRadius(0.06, 0.065, 0, 0.004).ConstructionGeometry = true;
});
Plate(d);
d.Extension.get_CustomPropertyManager("").Add3("Description", 30, "covered", 1);
ctx.SetResult(Done(d, "covered.SLDPRT"));
''',
    # Two lines and two circles whose flags differ, the construction one first.
    "flags": r'''
var d = Part();
Sketch(d, () =>
{
    d.SketchManager.CreateLine(0, 0, 0, 0.05, 0, 0).ConstructionGeometry = true;
    _ = d.SketchManager.CreateLine(0, 0.01, 0, 0.04, 0.01, 0);
});
Sketch(d, () =>
{
    d.SketchManager.CreateCircleByRadius(0.01, 0.03, 0, 0.004).ConstructionGeometry = true;
    _ = d.SketchManager.CreateCircleByRadius(0.03, 0.03, 0, 0.005);
});
ctx.SetResult(Done(d, "flags.SLDPRT"));
''',
    # A flat pattern holds sketches of its own under its feature, the case a listed top level could count twice, as a drawing did.
    "sheetmetal": r'''
var d = Part();
Sketch(d, () => _ = d.SketchManager.CreateCornerRectangle(0, 0, 0, 0.08, 0.05, 0));
// As in the API help's example: a K-factor allowance and no default relief.
var allowance = d.FeatureManager.CreateCustomBendAllowance();
allowance.KFactor = 0.5;
_ = d.FeatureManager.InsertSheetMetalBaseFlange2(0.001, false, 0.001, 0.02, 0.01, false, 0, 0, 1, allowance, false, 0, 0.0001, 0.0001,
    0.5, true, false, true, true) ?? throw new InvalidOperationException("No base flange.");
ctx.SetResult(Done(d, "sheetmetal.SLDPRT"));
''',
    "equation": r'''
var d = Part();
Plate(d);
Sketch(d, () => _ = d.SketchManager.CreateEquationSpline2("0.05*t", "0.01*sin(3*t)", "", "0", "1", false, 0, 0, 0, true, true)
    ?? throw new InvalidOperationException("No equation curve."), "Top Plane");
ctx.SetResult(Done(d, "equation.SLDPRT"));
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
# The unconsumed sketches, by fixture, that the arrays must cover, and that must be read object by object.
BY_ARRAYS = {"covered": ("Sketch1", "Sketch2")}
BY_OBJECT = {"flags": ("Sketch1", "Sketch2"), "geometry": ("Sketch1",), "spline": ("Sketch1",), "sketch3d": ("3DSketch1",)}
# Documents the tree walk's replacement must have read, a rolled-back part, a sub-assembly and a drawing among them.
TREES = ("geometry", "states", "folders", "mirror", "pattern", "derived", "sheetmetal", "mates", "nested", "cutfaces")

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
// The part that becomes virtual has one occurrence: of a part placed several times every occurrence turns virtual.
var inner = Part();
Plate(inner);
var innerPath = Done(inner, "embedded-part.SLDPRT");
var asm = New(9);
var path = Save(asm, "mates.SLDASM");
foreach (var part in new[] { blockPath, pinPath, innerPath }) _ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings);
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
var name = System.IO.Path.GetFileNameWithoutExtension(asm.GetTitle());
Component2 Add(string part, double x) => (Component2)(assembly.AddComponent5(part, 0, "", false, "", x, 0.02, 0.02)
    ?? throw new InvalidOperationException("No component."));
var blocks = new[] { Add(blockPath, 0), Add(blockPath, 0.12), Add(blockPath, 0.24) };
var hidden = Add(innerPath, 0.48);
if (!hidden.MakeVirtual2(false)) throw new InvalidOperationException("No virtual component.");
var virtualPart = ((object[])assembly.GetComponents(true)).Cast<Component2>().Single(c => c.IsVirtual);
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
Mate("virtual component", 0, 0, 0, () => Face(virtualPart, "Front Plane", false), () => Named("Front Plane", "PLANE", true));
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

# Face mates over mirrored, patterned and derived holes and faces: some of them SolidWorks does not translate from the assembly
# to the part, which is what sends the reader to the part's face list. The job counts that.
FACES = r'''
int errors = 0, warnings = 0;
var asm = New(9);
var path = Save(asm, "faces.SLDASM");
var parts = ctx.Params.GetString("parts").Split('|');
foreach (var part in parts.Append(ctx.Params.GetString("embedded")))
    _ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException(part + " did not open.");
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
Component2 Add(string part, double x) => (Component2)(assembly.AddComponent5(part, 0, "", false, "", x, 0.02, 0.02)
    ?? throw new InvalidOperationException("No component."));
bool Pick(Face2 face, bool append)
{
    var data = ((SelectionMgr)asm.SelectionManager).CreateSelectData();
    data.Mark = 1;
    return ((Entity)face).Select4(append, data);
}
Face2[] Faces(Component2 c) => ((object[])((Body2)((object[])c.GetBodies3((int)swBodyType_e.swSolidBody, out _))[0]).GetFaces())
    .Cast<Face2>().ToArray();
var mates = 0;
var x = 0.1;
var pinPath = parts.Single(p => p.EndsWith("pin.SLDPRT", StringComparison.OrdinalIgnoreCase));
// Every face on an occurrence of its own, so that no mate over-defines another: a cylinder concentric with a pin, a plane
// coincident with whichever datum plane it can meet.
void MateFaces(Component2 first, Func<Component2> another)
{
    var count = Math.Min(Faces(first).Length, 10);
    for (var index = 0; index < count; index++)
    {
        var component = index == 0 ? first : another();
        var face = Faces(component)[index];
        var made = false;
        if (((Surface)face.GetSurface()).IsCylinder())
        {
            var pin = Add(pinPath, x += 0.02);
            var side = Faces(pin).First(f => ((Surface)f.GetSurface()).IsCylinder());
            asm.ClearSelection2(true);
            made = Pick(face, false) && Pick(side, true) &&
                assembly.AddMate5(1, 2, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out _) is not null;
        }
        else if (((Surface)face.GetSurface()).IsPlane())
        {
            foreach (var plane in new[] { "Front Plane", "Top Plane", "Right Plane" })
            {
                asm.ClearSelection2(true);
                made = Pick(face, false) && asm.Extension.SelectByID2(plane, "PLANE", 0, 0, 0, true, 1, null, 0) &&
                    assembly.AddMate5(0, 2, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out _) is not null;
                if (made) break;
            }
        }
        if (made) mates++;
        asm.EditRebuild3();
    }
}
foreach (var part in parts.Where(part => part != pinPath))
{
    MateFaces(Add(part, x += 0.12), () => Add(part, x += 0.12));
}
// And the faces of an embedded part.
var inner = Add(ctx.Params.GetString("embedded"), x += 0.12);
if (inner.MakeVirtual2(false))
{
    inner = ((object[])assembly.GetComponents(true)).Cast<Component2>().Single(c => c.IsVirtual);
    var virtualName = inner.Name2;
    var face = Faces(inner).First(f => ((Surface)f.GetSurface()).IsPlane());
    asm.ClearSelection2(true);
    if (Pick(face, false) && asm.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0) &&
        assembly.AddMate5(0, 2, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out _) is not null) mates++;
}
asm.ClearSelection2(true);
var saved = 0; var warned = 0;
asm.ForceRebuild3(false);
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(new { path, mates });
'''
# An assembly-level cut through the blocks, then mates on the faces it trimmed: in the assembly those are not the part's faces,
# which SolidWorks may not translate to the part, and then the reader searches the part's face list. The assembly's own sketch,
# absorbed by the cut, is also what a listed top level has to count as the walk does.
CUT_FACES = r'''
int errors = 0, warnings = 0;
var parts = ctx.Params.GetString("parts").Split('|');
var asm = New(9);
var path = Save(asm, "cutfaces.SLDASM");
foreach (var part in parts)
    _ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException(part + " did not open.");
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
Component2 Add(string part, double x, double y) => (Component2)(assembly.AddComponent5(part, 0, "", false, "", x, y, 0)
    ?? throw new InvalidOperationException("No component."));
// The first component is fixed; the blocks that get mates come after it.
_ = Add(parts[1], -0.1, 0);
var blocks = new[] { Add(parts[0], 0.04, 0.025), Add(parts[0], 0.16, 0.025), Add(parts[0], 0.28, 0.025) };
Sketch(asm, () =>
{
    foreach (var x in new[] { 0.04, 0.16, 0.28 }) _ = asm.SketchManager.CreateCircleByRadius(x, 0.025, 0, 0.006);
});
_ = Cut(asm);
asm.ClearSelection2(true);
var mates = 0;
foreach (var block in blocks)
{
    var bodies = (object[])block.GetBodies3((int)swBodyType_e.swSolidBody, out _);
    var trimmed = ((object[])((Body2)bodies[0]).GetFaces()).Cast<Face2>()
        .First(f => ((Surface)f.GetSurface()).IsPlane() && f.GetLoopCount() > 1);
    var data = ((SelectionMgr)asm.SelectionManager).CreateSelectData();
    data.Mark = 1;
    asm.ClearSelection2(true);
    if (((Entity)trimmed).Select4(false, data) && asm.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0) &&
        assembly.AddMate5(0, 2, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out _) is not null) mates++;
    asm.EditRebuild3();
}
asm.ClearSelection2(true);
asm.ForceRebuild3(false);
var saved = 0; var warned = 0;
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(new { path, mates });
'''
# Two occurrences of one part in two configurations, both mated: only one configuration can be the part's active one.
TWO_CONFIGURATIONS = r'''
int errors = 0, warnings = 0;
var part = ctx.Params.GetString("part");
var asm = New(9);
var path = Save(asm, "twoconfig.SLDASM");
_ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings);
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
var name = System.IO.Path.GetFileNameWithoutExtension(asm.GetTitle());
var x = 0.0;
foreach (var configuration in new[] { "Default", "Default", "Second" })
{
    var component = (Component2)(assembly.AddComponent5(part, 0, "", true, configuration, x += 0.12, 0.02, 0.02)
        ?? throw new InvalidOperationException("No component."));
    if (component.ReferencedConfiguration != configuration) throw new InvalidOperationException("Wrong configuration.");
    if (component.IsFixed()) continue;
    asm.ClearSelection2(true);
    if (!asm.Extension.SelectByID2("Front Plane@" + component.Name2 + "@" + name, "PLANE", 0, 0, 0, false, 1, null, 0) ||
        !asm.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0) ||
        assembly.AddMate5(0, 2, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out _) is null)
        throw new InvalidOperationException("No mate.");
}
asm.ClearSelection2(true);
var saved = 0; var warned = 0;
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(path);
'''
DRAWING = r'''
var drawing = New(10);
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(ctx.Params.GetString("part"), "*Front", 0.12, 0.12, 0)
    ?? throw new InvalidOperationException("No view.");
_ = drawing.InsertNote("read");
var made = Save(drawing, "drawing.SLDDRW");
sw.CloseAllDocuments(true);
ctx.SetResult(made);
'''
# An assembly of the given parts, the first fixed and none mated.
HOLDER = r'''
int errors = 0, warnings = 0;
var parts = ctx.Params.GetString("parts").Split('|');
var asm = New(9);
var path = Save(asm, ctx.Params.GetString("name"));
foreach (var part in parts) _ = sw.OpenDoc6(part, 1, 1, "", ref errors, ref warnings);
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var names = new List<string>();
var x = 0.0;
foreach (var part in parts)
    names.Add(((Component2)(((AssemblyDoc)asm).AddComponent5(part, 0, "", false, "", x += 0.12, 0, 0)
        ?? throw new InvalidOperationException("No component."))).Name2);
// One component may be made virtual: an assembly checkpoint traces equation curves only in an embedded part.
var embedded = ctx.Params.GetInt("virtual");
if (embedded >= 0)
{
    var component = ((object[])((AssemblyDoc)asm).GetComponents(true)).Cast<Component2>().Single(c => c.Name2 == names[embedded]);
    if (!component.MakeVirtual2(false)) throw new InvalidOperationException("No virtual component.");
    component = ((object[])((AssemblyDoc)asm).GetComponents(true)).Cast<Component2>().Single(c => c.IsVirtual);
    names[embedded] = component.Name2;
}
asm.ForceRebuild3(false);
var saved = 0; var warned = 0;
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(new { path, names });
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
    var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2
        : path.EndsWith(".SLDDRW", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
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
# One change inside an unconsumed sketch of a part opened on its own; never of a part an assembly holds. The sketch is left
# without a rebuild when `rebuild` is "no".
SKETCH_CHANGE = r'''
var d = ctx.Document!;
var errors = 0;
ctx.Sw.ActivateDoc3(d.GetTitle(), false, 0, ref errors);
var what = ctx.Params.GetString("what");
var rebuild = ctx.Params.GetString("rebuild") != "no";
if (!rebuild)
{
    d.Extension.get_CustomPropertyManager("").Add3("unsaved", 30, "yes", 1);
    d.SetSaveFlag();
    if (!d.GetSaveFlag()) throw new InvalidOperationException("The part is not marked unsaved.");
}
if (!d.Extension.SelectByID2(ctx.Params.GetString("sketch"), "SKETCH", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("No such sketch.");
d.EditSketch();
var sketch = (Sketch)d.SketchManager.ActiveSketch ?? throw new InvalidOperationException("The sketch did not open.");
d.ClearSelection2(true);
var segments = ((object[])sketch.GetSketchSegments()).Cast<SketchSegment>().ToArray();
var lines = segments.Where(s => s is SketchLine).ToArray();
var circles = segments.Where(s => s is SketchArc a && a.IsCircle() != 0).ToArray();
void Flag(SketchSegment segment, bool value)
{
    segment.ConstructionGeometry = value;
    if (segment.ConstructionGeometry != value) throw new InvalidOperationException("The flag did not change.");
}
void Delete(SketchSegment segment)
{
    d.ClearSelection2(true);
    if (!segment.Select4(false, null)) throw new InvalidOperationException("Nothing to delete.");
    d.EditDelete();
}
d.SketchManager.AddToDB = true;
try
{
    if (what == "coordinate" || what == "unrebuilt")
    {
        var point = ((object[])sketch.GetSketchPoints2()).Cast<SketchPoint>()
            .First(p => Math.Abs(p.X - 0.09) < 1e-6 && Math.Abs(p.Y - 0.045) < 1e-6);
        if (!point.SetCoords(0.0901, 0.045, 0)) throw new InvalidOperationException("The point did not move.");
    }
    else if (what == "radius")
    {
        if (!((SketchArc)circles[0]).SetRadius(0.0055)) throw new InvalidOperationException("The radius did not change.");
    }
    else if (what == "direction")
    {
        Delete(segments.First(s => s is SketchArc a && a.IsCircle() == 0));
        _ = d.SketchManager.CreateArc(0.07, 0.02, 0, 0.08, 0.02, 0, 0.07, 0.03, 0, -1) ?? throw new InvalidOperationException("No arc.");
    }
    else if (what == "added again")
    {
        Delete(lines.Single(s => Math.Abs(((SketchPoint)((SketchLine)s).GetStartPoint2()).X) < 1e-6));
        _ = d.SketchManager.CreateLine(0, 0, 0, 0.05, 0.001, 0) ?? throw new InvalidOperationException("No line.");
    }
    else if (what == "relation")
    {
        if (!circles[0].Select4(false, null)) throw new InvalidOperationException("Nothing to relate.");
        d.SketchAddConstraints("sgFIXED");
    }
    else if (what == "one flag")
        Flag(lines[0], true);
    else if (what == "all flags")
        foreach (var line in lines) Flag(line, false);
    else
    {
        var pair = what == "swapped lines" ? lines : circles;
        var first = pair.Single(s => s.ConstructionGeometry);
        var second = pair.Single(s => !s.ConstructionGeometry);
        Flag(first, false);
        Flag(second, true);
    }
}
finally { d.SketchManager.AddToDB = false; }
d.ClearSelection2(true);
d.SketchManager.InsertSketch(rebuild);
ctx.SetResult(true);
'''
SUPPRESS_AND_BACK = r'''
var d = ctx.Document!;
var component = ((object[])((AssemblyDoc)d).GetComponents(true)).Cast<Component2>().First(c => c.Name2 == ctx.Params.GetString("component"));
component.SetSuppression2(0);
if (component.GetSuppression2() != 0) throw new InvalidOperationException("Not suppressed.");
d.EditRebuild3();
component.SetSuppression2(2);
if (component.GetSuppression2() != 2) throw new InvalidOperationException("Not resolved again.");
d.EditRebuild3();
ctx.SetResult(true);
'''
SAVE_COPY = r'''
var copy = ctx.Params.GetString("copy");
if (ctx.Document!.SaveAs3(copy, 0, 3) != 0 || !System.IO.File.Exists(copy)) throw new InvalidOperationException("No copy.");
ctx.SetResult(copy);
'''
# A part the open assembly loads: marked unsaved by a property, then reloaded from its file.
RELOAD = r'''
var path = ctx.Params.GetString("part");
var part = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(path) ?? throw new InvalidOperationException("The part is not loaded.");
part.Extension.get_CustomPropertyManager("").Add3("unsaved", 30, "yes", 1);
part.SetSaveFlag();
var code = part.Extension.ReloadOrReplace(false, path, true, true);
if (code != (int)swComponentReloadError_e.swReloadOkay) throw new InvalidOperationException("Not reloaded " + code);
var again = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(path) ?? throw new InvalidOperationException("The part is gone.");
ctx.SetResult(again.GetSaveFlag());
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


READER_KEYS = tuple(READERS)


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
        # A long answer is cut; the whole of it is in the file it names.
        if answer.get("truncated") and answer.get("fullResultPath"):
            answer = json.loads(Path(wsl(answer["fullResultPath"])).read_text(encoding="utf-8-sig"))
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

    def snippet(self, label, code, **arguments):
        # The bridge can be between workers for a moment; wait for it to show the pinned SolidWorks again. The check that it
        # does, before any snippet, stays.
        for _ in range(60):
            if (self.call("sw_status").get("solidWorks") or {}).get("pid") == self.sw[0]:
                break
            sleep(2)
        return super().snippet(label, code, **arguments)

    def open(self, paths):
        self.ok("open the fixtures", OPEN, params=dict(paths="|".join(paths), pid=self.sw[0]))


def readers(row):
    return [(key, row[key]) for key in READERS if isinstance(row.get(key), dict)]


def leaf(path):
    return path.replace("\\", "/").rsplit("/", 1)[-1]


def judge_both(r, rows, broken, step="compare"):
    """Same result from both readers, each stable."""
    for path, row in sorted(rows.items()):
        for key, result in readers(row):
            name = f"{key} {leaf(path)}"
            if "error" in result or not result.get("oldStable"):
                r.judge(step, name, "unknown", result)
            elif result.get("same") and result.get("newStable"):
                r.judge(step, name, "ok")
                print(f"        {result.get('oldMs')} ms -> {result.get('newMs')} ms"
                      + (f", by array {result.get('sketchesByArray')}, by object {result.get('sketchesByObject')}"
                         if key == "sketchArrays" else "")
                      + (f" (both refuse: {result['refused'][:160]})" if result.get("refused") else ""))
            else:
                r.judge(step, name, "FAIL", result)
                broken.add(key)


def judge_forced(r, rows, broken, step):
    """The mate table with every face end sent to the face list. It shows the list search on real faces; it is not the natural
    path, so it does not by itself cover the face list."""
    for path, row in sorted(rows.items()):
        result = row.get("mateTableFaces")
        if not result or not result.get("faceListSearches"):
            continue
        name = f"face search forced {leaf(path)}: {result['faceListSearches']} searches"
        if "error" in result or not result.get("oldStable"):
            r.judge(step, name, "unknown", result)
        elif result.get("same") and result.get("newStable"):
            r.judge(step, name, "ok")
            if result.get("refused"):
                print(f"        (both refuse: {result['refused'][:200]})")
        else:
            r.judge(step, name, "FAIL", result)
            broken.add("mateTable")


def judge_same(r, step, before, after, broken, unmoved_only=False):
    """Across a reopen, rebuild or edit elsewhere: what the cheaper reader reads does not move while the other's does not.
    With `unmoved_only`, a document the reader in use itself reads differently afterwards is left to the next step."""
    for path, row in sorted(before.items()):
        judge_row(r, step, path, row, after.get(path) or {}, broken, unmoved_only=unmoved_only)


def report_moved(r, step, rows):
    """Names the value that moved, for a part the reader in use reads differently than at the last comparison."""
    for path, row in sorted(rows.items()):
        if moved := (row.get("oneWalk") or {}).get("movedSinceLast"):
            r.record("moved", step=step, name=leaf(path), what=moved)
            print(f"moved   {step:9} {leaf(path)}: {moved}", flush=True)


def judge_row(r, step, path, row, later_row, broken, keys=READER_KEYS, unmoved_only=False):
    for key, result in readers(row):
        if key not in keys:
            continue
        name = f"{key} {leaf(path)}"
        later = later_row.get(key)
        if unmoved_only and later and later.get("oldHash") != result.get("oldHash"):
            continue
        if "error" in result or not later or "error" in later or later.get("oldHash") != result.get("oldHash"):
            r.judge(step, name, "unknown", dict(before=result.get("oldHash"), after=later))
        elif later.get("newHash") == result.get("newHash"):
            r.judge(step, name, "ok")
        else:
            r.judge(step, name, "FAIL", "the cheaper reader read something else, the reader in use did not")
            broken.add(key)


def covered(r, name, holds, reader, broken, detail=None):
    """A fixture that did not reach the cheaper reader's path says nothing for it, so it fails that reader."""
    r.judge("coverage", f"{reader} {name}", "ok" if holds else "FAIL", None if holds else detail)
    if not holds:
        broken.add(reader)


def judge_coverage(r, rows, broken):
    by_stem = {leaf(path).rsplit(".", 1)[0].lower(): row for path, row in rows.items()}

    def result(stem, reader):
        return (by_stem.get(stem) or {}).get(reader) or {}

    def ran(stem, reader):
        found = result(stem, reader)
        return bool(found) and "error" not in found and not found.get("refused")

    for stem in TREES:
        covered(r, stem, ran(stem, "featureList") and result(stem, "featureList").get("listed") is True, "featureList", broken,
                result(stem, "featureList"))
    # A drawing keeps the tree walk, with the reader on as with it off.
    covered(r, "drawing keeps the walk", result("drawing", "featureList").get("listed") is False, "featureList", broken,
            result("drawing", "featureList"))
    covered(r, "covered", ran("covered", "oneWalk") and not result("covered", "oneWalk").get("fellBack"), "oneWalk", broken,
            result("covered", "oneWalk"))
    for stem, sketches in BY_ARRAYS.items():
        taken = result(stem, "sketchArrays").get("sketchesByArray") or []
        covered(r, f"{stem} by array", all(name in taken for name in sketches), "sketchArrays", broken, result(stem, "sketchArrays"))
    for stem, sketches in BY_OBJECT.items():
        taken = result(stem, "sketchArrays").get("sketchesByArray") or []
        covered(r, f"{stem} by object", bool(result(stem, "sketchArrays")) and not any(name in taken for name in sketches),
                "sketchArrays", broken, result(stem, "sketchArrays"))
    covered(r, "mates", ran("mates", "mateTable"), "mateTable", broken, result("mates", "mateTable"))
    refusal = result("twoconfig", "mateTable")
    covered(r, "two configurations", bool(refusal.get("refused")) and bool(refusal.get("same")), "mateTable", broken, refusal)
    # The table's own reads must have searched a face list, on a document it read and did not refuse.
    searches = {stem: (row.get("mateTable") or {}).get("faceListSearches") for stem, row in by_stem.items() if "mateTable" in row}
    covered(r, "face list", any(found and ran(stem, "mateTable") and result(stem, "mateTable").get("same")
                                for stem, found in searches.items()), "mateTable", broken, searches)
    r.record("topLevel", differences={stem: row.get("topLevel") for stem, row in by_stem.items()})


def read_as(row, sketch, way):
    taken = row.get("sketchesByArray") or []
    return sketch in taken if way == "array" else sketch not in taken and sketch in (row.get("sketchesByObject") or {})


def judge_changed(r, what, before, after, path, keys, broken, sketch=None, ways=None, may_stay=False):
    for key in keys:
        name = f"{key} {what}"
        first, second = (before.get(path) or {}).get(key), (after.get(path) or {}).get(key)
        if not first or not second or "error" in first or "error" in second:
            r.judge("change", name, "unknown", dict(before=first, after=second))
            continue
        if key == "sketchArrays":
            covered(r, f"{what}, {sketch} {ways[0]} then {ways[1]}", read_as(first, sketch, ways[0]) and
                    read_as(second, sketch, ways[1]), key, broken, dict(before=first, after=second))
        old_moved = first.get("oldHash") != second.get("oldHash")
        new_moved = first.get("newHash") != second.get("newHash")
        if old_moved == new_moved and (old_moved or may_stay):
            r.judge("change", name, "ok")
        elif old_moved:
            r.judge("change", name, "FAIL", "the cheaper reader did not see it")
            broken.add(key)
        elif new_moved:
            r.judge("change", name, "FAIL", "only the cheaper reader reports a difference")
            broken.add(key)
        else:
            r.judge("change", name, "unknown", "the change did not reach the reader in use")


def setting(r, names):
    """Exactly these readers for the test instance's writes: none of them for [], the worker's default for None."""
    path = Path(wsl(r.data)) / "cheaper-reads.txt"
    if names is None:
        path.unlink(missing_ok=True)
    else:
        path.write_text(" ".join(sorted(names)) or "none", encoding="ascii")


# What each change does: the fixture, the sketch, how the arrays must take it before and after, and what else must see it.
CHANGES = (
    ("coordinate", "covered", "Sketch1", ("array", "array")),
    ("radius", "covered", "Sketch1", ("array", "array")),
    ("direction", "covered", "Sketch1", ("array", "array")),
    ("added again", "covered", "Sketch1", ("array", "array")),
    ("relation", "covered", "Sketch1", ("array", "array")),
    ("one flag", "covered", "Sketch1", ("array", "object")),
    ("all flags", "covered", "Sketch2", ("array", "array")),
    ("swapped lines", "flags", "Sketch1", ("object", "object")),
    ("swapped circles", "flags", "Sketch2", ("object", "object")),
    ("unrebuilt", "covered", "Sketch1", ("array", "array")),
)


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

    built = {name: path for name, code in PARTS.items() if (path := build(name, COMMON + code))}
    paths = list(built.values())
    mates = build("mates", COMMON + MATES)
    if mates:
        if mates["failed"]:
            r.judge("build", "mates", "unknown", mates["failed"])
            broken.add("mateTable")
        paths += [mates["mates"], mates["nested"]]
    face_parts = [built[name] for name in ("mirror", "pattern", "derived") if name in built]
    if mates and face_parts:
        faces = build("faces", COMMON + FACES, params=dict(parts="|".join(face_parts + [folder + r"\pin.SLDPRT"]),
                                                  embedded=folder + r"\embedded-part.SLDPRT"))
        if faces:
            r.record("faces", mates=faces["mates"])
            paths.append(faces["path"])
    if mates and (cut := build("cutfaces", COMMON + CUT_FACES,
                               params=dict(parts=folder + r"\block-part.SLDPRT|" + folder + r"\pin.SLDPRT"))):
        r.record("cutfaces", mates=cut["mates"])
        if not cut["mates"]:
            r.judge("build", "cutfaces", "unknown", "no mate on a trimmed face")
            broken.add("mateTable")
        paths.append(cut["path"])
    if "configurations" in built and (two := build("twoconfig", COMMON + TWO_CONFIGURATIONS,
                                                   params=dict(part=built["configurations"]))):
        paths.append(two)
    if "geometry" in built and (drawing := build("drawing", COMMON + DRAWING, params=dict(part=built["geometry"]))):
        paths.append(drawing)
    if not paths:
        return

    reopened = None
    try:
        r.open(paths)
        first = r.compare()
        judge_both(r, first, broken)
        judge_forced(r, first, broken, "compare")
        judge_coverage(r, first, broken)
        r.open(paths)
        reopened = r.compare()
        judge_same(r, "reopen", first, reopened, broken)
    except Exception as error:  # noqa: BLE001 - the later steps open their own documents
        r.judge("compare", "all documents", "unknown", repr(error)[:2000])
    try:
        require(reopened is not None, "The documents were not compared")
        # A forced rebuild can change what the reader in use reads (an equation curve, say), once. So one rebuild settles the
        # documents and the next is the one the readings must stay across.
        r.ok("rebuild", REBUILD, targets=paths, params=dict(pid=r.sw[0]))
        settled = r.compare()
        judge_both(r, settled, broken, step="rebuilt")
        report_moved(r, "rebuild", settled)
        judge_same(r, "first rebuild", reopened, settled, broken, unmoved_only=True)
        r.ok("rebuild again", REBUILD, targets=paths, params=dict(pid=r.sw[0]))
        rebuilt = r.compare()
        report_moved(r, "rebuild 2", rebuilt)
        # A part with an equation curve reads differently after every forced rebuild, also with the reader in use, so no reading
        # of it can be asked to stay. Its two readers are still compared on each rebuilt state.
        judge_both(r, rebuilt, broken, step="rebuilt again")
        judge_same(r, "rebuild", {path: row for path, row in settled.items() if leaf(path) != "equation.sldprt"}, rebuilt, broken)
        r.ok("elsewhere", ELSEWHERE, params=dict(pid=r.sw[0]))
        judge_same(r, "elsewhere", rebuilt, r.compare(), broken)
    except Exception as error:  # noqa: BLE001
        r.judge("rebuild", "setup", "unknown", repr(error)[:2000])

    for what, fixture, sketch, ways in CHANGES:
        path = built.get(fixture)
        if not path:
            r.judge("change", what, "unknown", "its fixture was not built")
            continue
        try:
            r.open([path])
            if what == "unrebuilt":
                # Unsaved before the first read, so only the unrebuilt change lies between the two.
                r.ok("mark unsaved", 'ctx.Document!.Extension.get_CustomPropertyManager("").Add3("unsaved", 30, "yes", 1); '
                     'ctx.Document!.SetSaveFlag();', targets=[path])
            before = r.compare()
            r.ok(f"change: {what}", SKETCH_CHANGE, targets=[path],
                 params=dict(what=what, sketch=sketch, rebuild="no" if what == "unrebuilt" else "yes"))
            after = r.compare()
            judge_both(r, after, broken, step=f"changed: {what}")
            judge_changed(r, what, before, after, path.lower(), ("sketchArrays", "oneWalk"), broken, sketch, ways,
                          may_stay=what == "added again")
        except Exception as error:  # noqa: BLE001
            r.judge("change", what, "unknown", repr(error)[:2000])

    if mates:
        try:
            path = mates["mates"]
            r.open([path])
            before = r.compare()
            r.ok("change: mate value", MATE_CHANGE, targets=[path])
            after = r.compare()
            judge_both(r, after, broken, step="changed: mate value")
            judge_changed(r, "mate value", before, after, path.lower(), ("mateTable", "featureList"), broken)
        except Exception as error:  # noqa: BLE001
            r.judge("change", "mate value", "unknown", repr(error)[:2000])
    else:
        r.judge("change", "mate value", "unknown", "its fixture was not built")

    persistence(r, folder, built, build, broken)
    equation(r, folder, built, build, broken)


def persistence(r, folder, built, build, broken):
    """The rows stay across a suppression, a saved copy of an unsaved part and a real reload."""
    part = built.get("covered")
    holder = part and build("holder", COMMON + HOLDER, params=dict(parts=part, name="holder.SLDASM", virtual=-1))
    if not holder:
        for step in ("suppress", "copy", "reload"):
            r.judge(step, "setup", "unknown", "its fixtures were not built")
        return
    try:
        r.open([holder["path"]])
        before = r.compare()
        r.ok("suppress and unsuppress", SUPPRESS_AND_BACK, targets=[holder["path"]], params=dict(component=holder["names"][0]))
        judge_same(r, "suppress", before, r.compare(), broken)
    except Exception as error:  # noqa: BLE001
        r.judge("suppress", "setup", "unknown", repr(error)[:2000])
    try:
        r.open([part])
        r.ok("change without a rebuild", SKETCH_CHANGE, targets=[part], params=dict(what="unrebuilt", sketch="Sketch1", rebuild="no"))
        live = r.compare()
        judge_both(r, live, broken, step="unsaved")
        copy = folder + r"\covered-copy.SLDPRT"
        r.ok("save a copy", SAVE_COPY, targets=[part], params=dict(copy=copy), output=folder)
        r.open([copy])
        # A capture's feature list names its dimensions with the document, which the copy does not share.
        judge_row(r, "copy", part, live.get(part.lower()) or {}, r.compare().get(copy.lower()) or {}, broken,
                  keys=("sketchArrays", "oneWalk"))
    except Exception as error:  # noqa: BLE001
        r.judge("copy", "setup", "unknown", repr(error)[:2000])
    try:
        r.open([holder["path"]])
        before = r.compare()
        r.ok("reload the part", RELOAD, targets=[part], params=dict(part=part, pid=r.sw[0]))
        judge_same(r, "reload", before, r.compare(), broken)
    except Exception as error:  # noqa: BLE001
        r.judge("reload", "setup", "unknown", repr(error)[:2000])


def equation(r, folder, built, build, broken):
    """One real checkpoint over a part with an equation curve: with the readers off, then all on."""
    parts = [built.get(name) for name in ("covered", "equation", "slot")]
    curved = all(parts) and build("curved", COMMON + HOLDER, params=dict(parts="|".join(parts), name="curved.SLDASM", virtual=1))
    if not curved:
        r.judge("equation", "setup", "unknown", "its fixtures were not built")
        return
    for arm, names in (("off", []), ("on", sorted(READERS.values()))):
        try:
            setting(r, names)
            seen = len(walk_lines(r))
            result, seconds = suppress_write(r, curved["path"], curved["names"][-1], f"equation {arm}")
            if names:
                judge_walks(r, f"equation checkpoint, readers {arm}", walk_lines(r)[seen:], broken)
            ok = bool(result.get("ok") and result.get("checkpointId"))
            # A failure with the readers off says nothing about them.
            r.judge("equation", f"checkpoint, readers {arm}", "ok" if ok else "unknown" if arm == "off" else "FAIL",
                    None if ok else result)
            if not ok and arm == "off":
                break
            if not ok:
                broken.update(READERS)
        except Exception as error:  # noqa: BLE001
            r.judge("equation", f"checkpoint, readers {arm}", "unknown", repr(error)[:2000])
    setting(r, [])


def walk_lines(r):
    """The worker's counts, per write job with the one walk on, of the times it gave way to the two walks."""
    logs = Path(wsl(r.data)) / "logs"
    return [line for log in sorted(logs.rglob("*.log*"))
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if "job.oneWalkFallbacks" in line]


def judge_walks(r, name, lines, broken):
    """A write whose one walk gave way ran on the two walks, so it shows nothing for the one walk."""
    # The count is the last number of the line.
    counts = [int(re.findall(r"\d+", line)[-1]) for line in lines]
    holds = bool(counts) and not any(counts)
    r.judge("walks", name, "ok" if holds else "FAIL", None if holds else lines[-10:] or "no count was logged")
    if not holds:
        broken.add("oneWalk")


def suppress_write(r, path, component, label):
    """A checked suppression of one component of the saved assembly, opened afresh; the answer and its seconds."""
    r.open([path])
    # Without fix-checkpoint-retry a freshly opened assembly's first try is often refused for a moved update stamp.
    for attempt in range(3):
        target = r.describe(path)
        seen = len(phase_lines(r))
        started = monotonic()
        result = r.checked(label, suppress_code(), targets=[target], params=dict(component=component))
        seconds = round(monotonic() - started, 1)
        r.record("suppress", label=label, attempt=attempt, seconds=seconds, phases=phase_lines(r)[seen:])
        if result.get("ok") or "update stamp changed during checkpoint capture" not in json.dumps(result):
            break
        print(f"        {label}: refused after {seconds} s for a moved update stamp; again")
    return result, seconds


# SolidWorks' own sample files, copied into the run folder and never saved: real models of the kinds no fixture above has.
# Imported bodies come from the neutral files, opened by import.
SAMPLES = (
    r"tutorial\weldments\weldment_box.sldprt", r"tutorial\weldments\weldment_box2.sldprt", r"tutorial\api\weldment_box3.sldprt",
    r"Simulation Examples\vessel weldment.sldprt", r"Simulation Examples\3plates-surfaces.sldprt",
    r"tutorial\api\surfacetrimfeature.sldprt", r"tutorial\surfaces\nozzle.sldprt", r"tutorial\multibody\multi_bridge.sldprt",
    r"tutorial\multibody\multi_local.sldprt", r"tutorial\patterns\mhousing.sldprt", r"tutorial\molds\telephone.sldprt",
    r"tutorial\featureworks\housing.x_b", r"tutorial\importexport\gasket.igs",
    r"introsw\cabinet_bath.slddrw", r"introsw\door.sldasm", r"introsw\faucet.sldasm", r"introsw\can.sldasm",
    r"tutorial\advdrawings\98food processor.sldasm", r"tutorial\routing-pipes\finalskid.sldasm",
    r"tutorial\routing-pipes\ball valve with flanges.sldasm", r"tutorial\smartcomponents\pillow_block.sldasm",
    r"tutorial\tolanalyst\introduction\gear box complete.sldasm", r"Simulation Examples\pliers.sldasm",
    r"Simulation Examples\chair.sldasm", r"Simulation Examples\car_model.sldasm",
    r"Simulation Examples\pipingassembly.sldasm", r"Simulation Examples\Fatigue\landing_gear.sldasm",
)
# Opens one sample alone: a model file as it is, a neutral file as an imported body.
OPEN_SAMPLE = GUARD + r'''
ctx.Sw.CloseAllDocuments(true);
int errors = 0, warnings = 0;
var path = ctx.Params.GetString("path");
var type = System.IO.Path.GetExtension(path).ToLowerInvariant() switch { ".sldasm" => 2, ".slddrw" => 3, ".sldprt" => 1, _ => 0 };
var doc = type == 0 ? ctx.Sw.LoadFile4(path, "r", null, ref errors) as ModelDoc2 : ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings);
if (doc is null) throw new InvalidOperationException("Did not open " + errors);
ctx.Sw.ActivateDoc3(doc.GetTitle(), false, 0, ref errors);
if (doc is AssemblyDoc assembly) assembly.ResolveAllLightWeightComponents(false);
ctx.SetResult(doc.GetTitle());
'''
# A component folder and a suppressed component, which no sample is sure to have.
FOLDERED = r'''
int errors = 0, warnings = 0;
var part = Part();
Plate(part);
var partPath = Done(part, "foldered-part.SLDPRT");
var asm = New(9);
var path = Save(asm, "foldered.SLDASM");
_ = sw.OpenDoc6(partPath, 1, 1, "", ref errors, ref warnings);
sw.ActivateDoc3(asm.GetTitle(), false, 0, ref errors);
var assembly = (AssemblyDoc)asm;
var parts = Enumerable.Range(0, 4).Select(i => (Component2)(assembly.AddComponent5(partPath, 0, "", false, "", 0.12 * i, 0, 0)
    ?? throw new InvalidOperationException("No component."))).ToArray();
asm.ClearSelection2(true);
parts[1].Select4(false, null, false);
parts[2].Select4(true, null, false);
_ = asm.FeatureManager.InsertFeatureTreeFolder2((int)swFeatureTreeFolderType_e.swFeatureTreeFolder_Containing)
    ?? throw new InvalidOperationException("No folder.");
asm.ClearSelection2(true);
parts[3].Select4(false, null, false);
_ = parts[3].SetSuppression2(0);
if (parts[3].GetSuppression2() != 0) throw new InvalidOperationException("Not suppressed.");
asm.ClearSelection2(true);
asm.ForceRebuild3(false);
var saved = 0; var warned = 0;
if (!asm.Save3(1, ref saved, ref warned)) throw new InvalidOperationException("The assembly was not saved " + saved);
sw.CloseAllDocuments(true);
ctx.SetResult(path);
'''
# What the realistic files must have shown between them, each in a document both readers read.
KINDS = dict(
    weldment=lambda kinds: "WeldmentFeature" in kinds.get("featureTypes", []),
    cut_list=lambda kinds: "CutListFolder" in kinds.get("featureTypes", []),
    surface_body=lambda kinds: kinds.get("surfaceBodies", 0) > 0,
    imported_body=lambda kinds: any("import" in t.lower() for t in kinds.get("featureTypes", [])),
    component_folder=lambda kinds: "suppressedComponents" in kinds and "FtrFolder" in kinds.get("featureTypes", []),
    component_pattern=lambda kinds: "suppressedComponents" in kinds and any(
        t.startswith(("Local", "DerivedCir", "DerivedLP")) and "Pattern" in t for t in kinds.get("featureTypes", [])),
    suppressed_component=lambda kinds: kinds.get("suppressedComponents", 0) > 0,
)


def samples(r, folder, broken):
    """The readers over real files and a foldered assembly: the same from both, and every kind required was among them."""
    source = rf"C:\Users\Public\Documents\SOLIDWORKS\SOLIDWORKS {r.args.year}\samples"
    target = r.folder + r"\samples"
    ps(f"New-Item -ItemType Directory -Force '{target}' | Out-Null; foreach ($d in 'tutorial','introsw','Simulation Examples') "
       f"{{ Copy-Item -Recurse -LiteralPath (Join-Path '{source}' $d) -Destination '{target}' }}", timeout=900)
    paths = [target + "\\" + name for name in SAMPLES]
    try:
        paths.append(r.ok("foldered", COMMON + FOLDERED, params=dict(folder=folder, pid=r.sw[0]), output=folder)["result"])
    except Exception as error:  # noqa: BLE001
        r.judge("build", "foldered", "unknown", repr(error)[:2000])
    seen = {}
    for path in paths:
        name = leaf(path)
        if not Path(wsl(path)).exists():
            r.record("sample.missing", name=name)
            print(f"missing sample {name}", flush=True)
            continue
        try:
            r.ok(f"open {name}", OPEN_SAMPLE, params=dict(path=path, pid=r.sw[0]))
            rows = r.compare()
            r.ok(f"rebuild {name}", REBUILD, params=dict(pid=r.sw[0]))
            later = r.compare()
        except Exception as error:  # noqa: BLE001 - a sample that cannot be opened or read says nothing
            r.record("sample.skipped", name=name, error=repr(error)[:1000])
            print(f"skipped sample {name}: {repr(error)[:300]}", flush=True)
            continue
        judge_both(r, rows, broken, step=f"sample {name}")
        judge_same(r, f"sample rebuild {name}", rows, later, broken, unmoved_only=True)
        for document, row in rows.items():
            kinds = row.get("kinds") or {}
            listed = row.get("featureList") or {}
            if "error" in listed or not listed or listed.get("refused") or not listed.get("listed"):
                continue
            for kind, holds in KINDS.items():
                if holds(kinds):
                    seen.setdefault(kind, set()).add(leaf(document))
    r.record("kinds", seen={kind: sorted(names) for kind, names in seen.items()})
    for kind in KINDS:
        covered(r, f"real files {kind}", kind in seen, "featureList", broken, "no document of this kind was compared")


def phase_lines(r):
    """The lines of the test instance's timing log that carry phases."""
    logs = Path(wsl(r.data)) / "logs"
    return [json.loads(line) for log in sorted(logs.glob("timing-*.jsonl"))
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if '"phases"' in line]


def timing(r, folder, broken, rounds):
    """Rough times of three writes, the readers off and then as the worker has them by default, alternated."""
    try:
        for index in range(9):
            r.ok(f"bench part {index}", COMMON + BENCH_PART, params=dict(folder=folder, pid=r.sw[0], index=index), output=folder)
        bench = r.ok("bench assembly", COMMON + BENCH_ASSEMBLY, params=dict(folder=folder, pid=r.sw[0]), output=folder)["result"]
        require(bench["mates"] == 16, "The bench assembly has not its 16 mates", bench)
        others = r.ok("other parts", OTHER_PARTS, params=dict(folder=folder, pid=r.sw[0]), output=folder)["result"]
    except Exception as error:  # noqa: BLE001
        r.judge("timing", "setup", "unknown", repr(error)[:2000])
        return
    part = folder + r"\bench-3.SLDPRT"
    try:
        small = r.ok("small assembly", COMMON + HOLDER, params=dict(folder=folder, pid=r.sw[0], parts="|".join(others[:2]),
                     name="small.SLDASM", virtual=-1), output=folder)["result"]
    except Exception as error:  # noqa: BLE001
        r.judge("timing", "setup", "unknown", repr(error)[:2000])
        return

    def suppress(label):
        return suppress_write(r, bench["path"], bench["free"], label)

    def suppress_small(label):
        return suppress_write(r, small["path"], small["names"][-1], label)

    def dimension(label):
        # The assembly with its nine parts and 23 others: 33 documents, the assembly active and the part it loads the target.
        r.open(others + [bench["path"]])
        target = r.describe(part)
        started = monotonic()
        result = r.checked(label, DIMENSION, targets=[target])
        return result, round(monotonic() - started, 1)

    def first_save(label):
        r.open(others[:7])
        title = r.ok("a new part", savings.NEW_PART, params=dict(pid=r.sw[0]))["result"]
        target = r.describe("doc:" + title)
        output = r.folder + "\\out-" + label.replace(" ", "-").replace("+", "-")
        ps(f"New-Item -ItemType Directory '{output}' | Out-Null")
        started = monotonic()
        result = r.checked(label, savings.FIRST_SAVE, effects="writes-new-files", targets=[target],
                           params=dict(title=title, fileName="first.SLDPRT"), output=output)
        return result, round(monotonic() - started, 1)

    writes = (("suppress, 18 occurrences of 300-circle parts", suppress), ("suppress, 2 small parts", suppress_small),
              ("loaded-part dimension, 33 documents", dimension), ("first save, 8 windows", first_save))
    arms = (("off", []), ("default", None), ("default+list", ["one-walk", "sketch-arrays", "feature-list"]))
    times = {name: {arm: [] for arm, _ in arms} for name, _ in writes}
    for round_number in range(rounds):
        for name, write in writes:
            # Turned by one each round, so that no arm is always first.
            for arm, names in arms[round_number % 3:] + arms[:round_number % 3]:
                label = f"{name.split(',')[0]} {len(name)} {arm} {round_number}"
                try:
                    setting(r, names)
                    seen = len(phase_lines(r))
                    result, seconds = write(label)
                    require(result.get("ok"), "The write was not a success", result)
                    lines = phase_lines(r)[seen:]
                    # The script's own work is the snippet's phases; the rest of the call is SW-Agent's.
                    script = sum(phase["ms"] for line in lines
                                 if str(line.get("route", "")).startswith("agent-v1") for phase in line.get("phases", [])
                                 if phase["name"].split("/")[0] == "snippet") / 1000
                    repeated = "checkpointRepeated" in json.dumps(result)
                    times[name][arm].append(dict(total=seconds, own=round(seconds - script, 1), repeated=repeated))
                    r.judge("timing", f"{name}, {arm}, round {round_number}: total {seconds} s, SW-Agent {seconds - script:.1f} s"
                            + (", checkpoint repeated" if repeated else ""), "ok")
                except Exception as error:  # noqa: BLE001
                    r.judge("timing", f"{name}, {arm}, round {round_number}", "unknown", repr(error)[:2000])
    setting(r, [])
    r.record("timing", seconds=times)
    for name, by_arm in times.items():
        print(f"{name}, total/SW-Agent seconds beside other load: " + "; ".join(
            f"{arm} {[(t['total'], t['own']) for t in values]}" for arm, values in by_arm.items()))


OTHER_PARTS = COMMON + r'''
var made = new List<string>();
for (var i = 0; i < 23; i++)
{
    var d = Part();
    Sketch(d, () => _ = d.SketchManager.CreateCircleByRadius(0, 0, 0, 0.01));
    _ = Boss(d, 0.012);
    made.Add(Done(d, "other-" + i + ".SLDPRT"));
}
ctx.SetResult(made);
'''
DIMENSION = r'''
var doc = ctx.Document!;
var dimension = (Dimension)doc.Parameter("D1@Boss-Extrude1") ?? throw new InvalidOperationException("No depth.");
dimension.SystemValue += 0.001;
doc.EditRebuild3();
ctx.SetResult(dimension.SystemValue);
'''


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
    parser.add_argument("--only-samples", action="store_true", help="The real files alone")
    parser.add_argument("--only-timing", action="store_true", help="The timed writes alone, without the comparisons")
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--wait-lock", type=float, default=0, help="Minutes to wait for the measuring lock")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    deadline = monotonic() + 60 * args.wait_lock
    while True:
        try:
            release = savings.take_lock()
            break
        except SystemExit:
            if monotonic() > deadline:
                raise
            sleep(1)
    print(f"{strftime('%H:%M:%S')} took the measuring lock", flush=True)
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
            if args.only_samples:
                samples(r, folder, broken)
            elif not args.only_timing:
                fixtures_and_comparisons(r, folder, broken)
                samples(r, folder, broken)
            if not args.no_timing and not args.only_samples:
                timing(r, folder, broken, args.rounds)
            r.record("readers", failed=sorted(broken))
            print(f"readers that failed a step and stay off: {sorted(READERS[key] for key in broken) or 'none'}")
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
