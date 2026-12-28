#!/usr/bin/env python3
r"""Live check of the clean-documents shadow (SPEC/12 "Clean documents"), through a Debug test-instance bridge.

It starts its own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\clean-documents. It never touches
the installed SW-Agent, its data, or another SolidWorks.

The fixtures are built once for each SolidWorks version and build snippet, in work\<year>, and kept in cache\; each group gets
them copied back to work\<year>, the folder their references name. Every group ends with the test instance's settings removed.

Install the test instance once, from a Windows mirror of the branch:

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\clean-documents\tools\dev-install.ps1 -Instance s12clean -SkipTask

Then, from WSL:

  python3 tools/s12-clean-documents-live-check.py 2026
  python3 tools/s12-clean-documents-live-check.py 2024      (if that SolidWorks is installed)

The script shares C:\SwAgentBuild\write-speed-measuring.lock: it waits for it, holds it for one group (one case, or one
size) with a SolidWorks of its own, and leaves it free for a while before asking again.

Cases (each runs even when an earlier one fails):
  off       with no setting file a write logs no shadow line.
  sizes     checked edits with 1, 15 and 50 open documents, the rule off, in shadow and on, timed: each passes, and with the
            rule every clean bystander is (or would be) skipped at every later read.
  closes    in shadow, the mated assembly and its drawing, both saved first and so subscribed, are closed after a write,
            when its subscriptions have ended.
  closes_live  the same two are closed by another process while the write that subscribed them is running.
  assembly  a checked assembly edit among clean bystanders: the same.
  creation     an assembly created from a declared closed part, which the worker opens itself, and a created part.
  referencing  a checked edit of a part an open assembly loads: the assembly is rebuilt and keeps today's comparison.
  on           the rule on: an untouched session is left unread, and every tamper is refused as with the rule off.
  edits        off against on: an assembly edit with its drawing open (one that opens unsaved, and one that opens saved and so
               is read only for what it shows), with a closed declared part kept, not kept and mated, an edit beside a derived
               part whose base is closed, an edit of a part another is derived from, and changes of units and of a derived part.
  parts        the protected parts' setting, off against on: an untouched assembly, a units change and a deleted sketch relation.
  tamper    the snippet also changes a clean bystander (a part, an assembly or a drawing), one way at a time: the rule must
            send that document to the full read, never disagree with it, and today's full read must refuse
            the write.

A case whose write fails for another reason, or that writes no line, ends FAIL.

"replaced-file" is the reload case: the document's file is replaced by a changed copy and reloaded. SolidWorks cancels a reload
of an unchanged document, and on 2026 refused one that only discards an unsaved change (status 14), so neither is a case.
"""

import argparse
from datetime import datetime
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import signal
from statistics import median
from threading import Thread
import sys
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("flag", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, s2, ps, wsl = flag_check.drawing_check, flag_check.s2, flag_check.ps, flag_check.wsl
require = flag_check.require

CASES = ["off", "sizes", "assembly", "creation", "referencing", "tamper", "on", "edits", "parts", "closes", "closes_live"]
# Timed writes of each size and mode, and closes of the "closes" case.
REPEATS, CLOSES, LIVE_CLOSES = 3, 20, 10
SIZES = [1, 15, 50]
ROOT = r"C:\SwAgentSpikes\clean-documents"
SETTINGS = ["clean-documents.txt", "clean-protected-parts.txt"]

# Each saved document is closed, so that the fixtures do not run SolidWorks out of GDI objects. The mated assembly is left
# open: SolidWorks 2024 has crashed after closing it, and this SolidWorks is ended as soon as the build is done.
BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string Path(string leaf) => System.IO.Path.Combine(folder, leaf);
void Save(ModelDoc2 model, string leaf)
{
    if (!model.Extension.SaveAs3(Path(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    ctx.Sw.CloseDoc(model.GetTitle());
}
for (var index = 0; index < ctx.Params.GetInt("parts"); index++)
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.02 + 0.0005 * index, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    _ = part.Extension.get_CustomPropertyManager("").Add3("seed", 30, "1", 1);
    if (index == 1)
    {
        // The same part with one more property, saved under another name: what "replaced-file" puts in place of p1.
        _ = part.Extension.get_CustomPropertyManager("").Add3("changed", 30, "1", 1);
        if (!part.Extension.SaveAs3(Path("p1-changed.SLDPRT"), 0, 3, null, null, ref errors, ref warnings)) throw new InvalidOperationException("No changed copy.");
        _ = part.Extension.get_CustomPropertyManager("").Delete2("changed");
    }
    Save(part, $"p{index}.SLDPRT");
}
ctx.Sw.DocumentVisible(false, 1);
try { _ = ctx.Sw.OpenDoc6(Path("p0.SLDPRT"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("p0 did not open."); }
finally { ctx.Sw.DocumentVisible(true, 1); }
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
_ = ((AssemblyDoc)assembly).AddComponent5(Path("p0.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
assembly.ForceRebuild3(false);
Save(assembly, "one.SLDASM");
var spare = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
ctx.Sw.DocumentVisible(false, 1);
try { _ = ctx.Sw.OpenDoc6(Path("p1.SLDPRT"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("p1 did not open."); }
finally { ctx.Sw.DocumentVisible(true, 1); }
_ = ((AssemblyDoc)spare).AddComponent5(Path("p1.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
spare.ForceRebuild3(false);
Save(spare, "two.SLDASM");
var drawing = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 12, 0.297, 0.21) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(Path("p1.SLDPRT"), "*Front", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
Save(drawing, "one.SLDDRW");
// A drawing of an assembly that itself opens saved, which one of the mated assembly does not.
var overview = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 12, 0.297, 0.21) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)overview).CreateDrawViewFromModelView3(Path("one.SLDASM"), "*Front", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
Save(overview, "shown.SLDDRW");
// An assembly that holds one.SLDASM, so that an edit of one.SLDASM has a saved document that depends on it.
var top = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var topTitle = top.GetTitle();
ctx.Sw.DocumentVisible(false, 2);
try { _ = ctx.Sw.OpenDoc6(Path("one.SLDASM"), 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("one.SLDASM did not open."); }
finally { ctx.Sw.DocumentVisible(true, 2); }
ctx.Sw.ActivateDoc3(topTitle, false, 0, ref errors);
_ = ((AssemblyDoc)top).AddComponent5(Path("one.SLDASM"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
top.ForceRebuild3(false);
Save(top, "top.SLDASM");
// And one that holds that one: the holder of an edited assembly is listed as expected to change, the assembly above it is not.
var above = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var aboveTitle = above.GetTitle();
ctx.Sw.DocumentVisible(false, 2);
try { _ = ctx.Sw.OpenDoc6(Path("top.SLDASM"), 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("top.SLDASM did not open."); }
finally { ctx.Sw.DocumentVisible(true, 2); }
ctx.Sw.ActivateDoc3(aboveTitle, false, 0, ref errors);
_ = ((AssemblyDoc)above).AddComponent5(Path("top.SLDASM"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
above.ForceRebuild3(false);
Save(above, "above.SLDASM");
// Two parts held together by a distance mate, and a drawing of that assembly with its model's dimensions.
var p2 = Path("p2.SLDPRT");
var p3 = Path("p3.SLDPRT");
var mated = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var matedTitle = mated.GetTitle();
ctx.Sw.DocumentVisible(false, 1);
try { foreach (var path in new[] { p2, p3 }) _ = ctx.Sw.OpenDoc6(path, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open."); }
finally { ctx.Sw.DocumentVisible(true, 1); }
ctx.Sw.ActivateDoc3(matedTitle, false, 0, ref errors);
var holder = (AssemblyDoc)mated;
_ = holder.AddComponent5(p2, 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
var second = (Component2)(holder.AddComponent5(p3, 0, "", false, "", 0, 0, 0.1) ?? throw new InvalidOperationException("No component."));
mated.ClearSelection2(true);
var picked = mated.Extension.SelectByID2("Front Plane@" + second.Name2 + "@" + System.IO.Path.GetFileNameWithoutExtension(matedTitle), "PLANE", 0, 0, 0, false, 1, null, 0)
    && mated.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0);
if (!picked || holder.AddMate5(5, 0, false, 0.05, 0.05, 0.05, 0, 0, 0, 0, 0, false, false, 0, out _) is null) throw new InvalidOperationException("No distance mate.");
mated.ClearSelection2(true);
mated.ForceRebuild3(false);
if (!mated.Extension.SaveAs3(Path("mated.SLDASM"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"mated.SLDASM was not saved ({errors}).");
var sheet = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 12, 0.297, 0.21) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)sheet).CreateDrawViewFromModelView3(Path("mated.SLDASM"), "*Right", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
_ = ((DrawingDoc)sheet).InsertModelAnnotations3(0, 32776, true, false, true, true);
Save(sheet, "mated.SLDDRW");
// A part derived from p5, with a property linked to its mass.
ctx.Sw.DocumentVisible(false, 1);
try { _ = ctx.Sw.OpenDoc6(Path("p5.SLDPRT"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("p5 did not open."); }
finally { ctx.Sw.DocumentVisible(true, 1); }
var derived = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
_ = ((PartDoc)derived).InsertPart3(Path("p5.SLDPRT"), 1, "Default") ?? throw new InvalidOperationException("The base part was not inserted.");
_ = derived.Extension.get_CustomPropertyManager("").Add3("mass", 30, "\"SW-Mass\"", 1);
derived.ForceRebuild3(false);
Save(derived, "derived.SLDPRT");
ctx.SetResult(1);
'''

# The documents named in "hidden" are loaded without a window; those in "shown" get one, the last of them active.
OPEN = r'''
int errors = 0, warnings = 0;
void Open(string path)
{
    var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : path.EndsWith(".SLDDRW", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
    _ = ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open ({errors}).");
}
ctx.Sw.DocumentVisible(false, 1);
try { foreach (var path in ctx.Params.GetString("hidden").Split('|', StringSplitOptions.RemoveEmptyEntries)) Open(path); }
finally { ctx.Sw.DocumentVisible(true, 1); }
foreach (var path in ctx.Params.GetString("shown").Split('|', StringSplitOptions.RemoveEmptyEntries))
{
    Open(path);
    _ = ctx.Sw.ActivateDoc3(System.IO.Path.GetFileName(path), false, 0, ref errors);
}
'''

EDIT = r'''
var depth = (Dimension)ctx.Document!.Parameter("D1@Boss-Extrude1");
depth.SetSystemValue3(depth.SystemValue + 0.001, 1, null);
'''
PROPERTY = '_ = ctx.Document!.Extension.get_CustomPropertyManager("").Add3("edited", 30, "x", 1);'
INSERT = r'''
_ = ((AssemblyDoc)ctx.Document!).AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.1, 0) ?? throw new InvalidOperationException("No component.");
'''
# The declared part inserted and held to the assembly by a distance mate.
INSERT_MATED = r'''
var assembly = ctx.Document!;
var holder = (AssemblyDoc)assembly;
var added = (Component2)(holder.AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.1, 0) ?? throw new InvalidOperationException("No component."));
assembly.ClearSelection2(true);
var picked = assembly.Extension.SelectByID2("Front Plane@" + added.Name2 + "@" + System.IO.Path.GetFileNameWithoutExtension(assembly.GetTitle()), "PLANE", 0, 0, 0, false, 1, null, 0)
    && assembly.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0);
if (!picked || holder.AddMate5(5, 0, false, 0.05, 0.05, 0.05, 0, 0, 0, 0, 0, false, false, 0, out _) is null) throw new InvalidOperationException("No distance mate.");
assembly.ClearSelection2(true);
'''
IS_OPEN = 'ctx.SetResult(ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path")) is null ? 0 : 1);'
SAVE_SHOWN = r'''
int errors = 0, warnings = 0;
var shown = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
if (!shown.Save3(1, ref errors, ref warnings)) throw new InvalidOperationException($"Not saved ({errors}).");
ctx.SetResult(shown.GetSaveFlag());
'''
FLAGS = r'''
var flags = new System.Collections.Generic.List<bool>();
foreach (var path in ctx.Params.GetString("paths").Split('|'))
    flags.Add(((ModelDoc2)ctx.Sw.GetOpenDocumentByName(path)).GetSaveFlag());
ctx.SetResult(flags);
'''
# From another process: the drawing and then the assembly are closed. Says the UTC time and whether each is still open.
CLOSE_OUTSIDE = r"""
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
public static class CloseRot {
  [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
  [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx context);
  public static object Find(string name) {
    IRunningObjectTable table; GetRunningObjectTable(0, out table); IEnumMoniker all; table.EnumRunning(out all);
    IBindCtx context; CreateBindCtx(0, out context); var one = new IMoniker[1];
    while (all.Next(1, one, IntPtr.Zero) == 0) {
      string shown; one[0].GetDisplayName(context, null, out shown);
      if (shown == name) { object found; table.GetObject(one[0], out found); return found; }
    }
    return null;
  }
}
'@
$sw = [CloseRot]::Find("SolidWorks_PID___PID__")
if ($null -eq $sw) { throw 'not in the running object table' }
function Call($name, $argument) { [System.__ComObject].InvokeMember($name, [System.Reflection.BindingFlags]'InvokeMethod', $null, $sw, @([string]$argument)) }
$at = (Get-Date).ToUniversalTime().ToString('o')
$leaves = 'mated.SLDDRW', 'mated.SLDASM'
foreach ($leaf in $leaves) { $null = Call 'CloseDoc' $leaf }
$open = @($leaves | ForEach-Object { $null -ne (Call 'GetOpenDocumentByName' (Join-Path '__FOLDER__' $_)) })
ConvertTo-Json -Compress @{ at = $at; open = $open }
"""
# SolidWorks keeps a document another one holds; the answer says whether it went.
CLOSE = 'ctx.Sw.CloseDoc(System.IO.Path.GetFileName(ctx.Params.GetString("path")));\n' + IS_OPEN
# A box in the created part.
BOX = r'''
var part = ctx.Document!;
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false,
    false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
'''
# The distance of mated.SLDASM's mate: a dimension its drawing shows.
MATE = r'''
for (var feature = (Feature)ctx.Document!.FirstFeature(); feature is not null; feature = (Feature)feature.GetNextFeature())
    for (var mate = (Feature)feature.GetFirstSubFeature(); mate is not null; mate = (Feature)mate.GetNextSubFeature())
    {
        if (mate.GetTypeName2() != "MateDistanceDim") continue;
        var distance = (Dimension)((DisplayDimension)mate.GetFirstDisplayDimension()).GetDimension2(0);
        distance.SystemValue += 0.001;
        ctx.Document!.EditRebuild3();
        return;
    }
throw new InvalidOperationException("No distance mate.");
'''
# Keeps the write running after its change, with SolidWorks idle, long enough for another process to close documents under it.
MATE_THEN_WAIT = MATE.replace("return;", "System.Threading.Thread.Sleep(20000);\n        return;")
# The loaded part of the assembly's first component, which an assembly edit protects.
LOADED = r'''
// p2 by name: the order of an assembly's components is not fixed.
var named = Array.Find((object[])((AssemblyDoc)ctx.Document!).GetComponents(true), item => ((Component2)item).GetPathName().EndsWith("p2.SLDPRT", StringComparison.OrdinalIgnoreCase));
var loaded = (ModelDoc2)((Component2)named!).GetModelDoc2();
'''
UNITS = r'''
_ = {0}.Extension.SetUserPreferenceInteger((int)SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e.swUnitSystem, 0, 4);
if (!{0}.Extension.SetUserPreferenceInteger((int)SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e.swUnitsLinear, 0, 3))
    throw new InvalidOperationException("The unit was not set.");
'''
# Without opening the sketch: the save flag and the stamp stay, and only the sketch solve is raised.
RELATION = r'''
var sketch = (Sketch)((Feature)((PartDoc)loaded).FeatureByName("Sketch1")).GetSpecificFeature2();
var relations = (object[])sketch.RelationManager.GetRelations(0);
if (!sketch.RelationManager.DeleteRelation((SketchRelation)relations[0])) throw new InvalidOperationException("No relation was deleted.");
'''
OTHER = 'var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("other"));\n'
SAVE_OTHER = 'if (!other.Save3(1, ref e, ref w)) throw new InvalidOperationException($"Not saved ({e}).");'
# name: (which bystander, what the snippet does to it)
TAMPERS = {
    "property-add": ("part", '_ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1);'),
    "property-delete": ("part", '_ = other.Extension.get_CustomPropertyManager("").Delete2("seed");'),
    "configuration-property": ("part", '_ = other.Extension.get_CustomPropertyManager("Default").Add3("tamper", 30, "x", 1);'),
    "feature-rename": ("part", '((Feature)((PartDoc)other).FeatureByName("Boss-Extrude1")).Name = "Renamed";'),
    "dimension": ("part", '((Dimension)other.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;'),
    "select": ("part", '_ = other.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);'),
    "save-after-change": ("part", 'int e = 0, w = 0; _ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1); ' + SAVE_OTHER),
    # A recorded change, saved, then undone: the save flag alone does not tell it.
    "undo-past-save": ("part", '''int e = 0, w = 0;
other.Extension.StartRecordingUndoObject();
((Dimension)other.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;
other.EditRebuild3();
if (!other.Extension.FinishRecordingUndoObject2("tamper", false)) throw new InvalidOperationException("Not recorded.");
''' + SAVE_OTHER + '''
other.EditUndo2(1);'''),
    "replaced-file": ("part", '''other.ForceReleaseLocks();
System.IO.File.Copy(ctx.Params.GetString("changed"), ctx.Params.GetString("other"), true);
// A copy keeps its source's write time, which is older than what was loaded: 2024 then answers "not changed" (status 14).
System.IO.File.SetLastWriteTimeUtc(ctx.Params.GetString("other"), DateTime.UtcNow);
var status = other.ReloadOrReplace(false, null, true);
if (status != 0) throw new InvalidOperationException($"Not reloaded ({status}).");'''),
    "assembly-property": ("assembly", '_ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1);'),
    "assembly-select": ("assembly", '_ = other.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);'),
    "drawing-property": ("drawing", '_ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1);'),
    "drawing-note": ("drawing", '_ = other.InsertNote("tamper") ?? throw new InvalidOperationException("No note.");'),
}
# Changes of a bystander that today's full read may or may not refuse: the rule on must answer as with it off.
MORE = {
    "units": ("part", UNITS.replace("{0}", "other")),
    "derived-property": ("derived", '_ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1);'),
}
BYSTANDERS = {"part": "p1.SLDPRT", "assembly": "two.SLDASM", "drawing": "one.SLDDRW", "derived": "derived.SLDPRT"}
# What today's read lets through, with the rule off too: reported as a miss until it is refused (branch fix-bystander-units).
KNOWN_MISSES = {"units": "an existing miss: accepted off and on as bystandersPreserved, the other part's changed units unsaid"}
# The reasons that show the changed document itself was noticed. "open-set" and "active-document" send every document to the full
# read, so they show nothing about the change.
CAUGHT = ["notice", "stamp", "save-flag", "selection", "configuration", "visibility", "path"]


class Run(flag_check.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("command-flag", "clean-documents")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def setting(self, value, file="clean-documents.txt"):
        """Read once per worker, so the bridge is restarted."""
        self.stop_bridge()
        path = Path(wsl(self.data + "\\" + file))
        if value is None:
            path.unlink(missing_ok=True)
        else:
            path.write_text(value, encoding="ascii")
        self.start_bridge("auto")

    def checked(self, label, code, effects="edits-open-document", targets=(), params=None, new_document=None):
        arguments = dict(code=code, purpose=f"SPEC/12 clean documents: {label}.", effects=effects, targets=list(targets),
                         params=params or {}, writeContract="agent-v1", recoveryPolicy="agent-managed")
        if new_document:
            arguments["newDocument"] = new_document
        result = self.call("sw_run_snippet", timeout=600, **arguments)
        self.record("checked", label=label, result=result)
        return result

    def write(self, label, code, **arguments):
        """A checked write to its final report, its seconds and its shadow lines."""
        started = monotonic()
        result = self.checked(label, code, **arguments)
        while result.get("pending"):
            sleep(2)
            result = self.call("sw_change", timeout=600, id=result["id"])
        seconds = monotonic() - started
        sleep(1)
        change = str(result.get("changeId"))
        lines = [line for log in (Path(wsl(self.data)) / "logs").rglob("worker-*.log")
                 for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
                 if "job.cleanShadow" in line and change in line]
        self.record("written", label=label, seconds=round(seconds, 1), shadow=lines, result=result)
        return result, seconds, lines


def counted(line, name):
    found = re.search(rf"\b{name}=(\d+)", line)
    return int(found.group(1)) if found else None


def reasons(line):
    """The reason and count of every fallback the line names."""
    fell = re.search(r"fell_back=\d+\(([^)]*)\)", line)
    return {item.split("=")[0]: int(item.split("=")[1]) for item in fell.group(1).split(",")} if fell else {}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12clean")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--sizes", nargs="*", type=int, default=SIZES)
    parser.add_argument("--gap", type=int, default=200, help="seconds the lock is left free between groups; others need 3 minutes")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    # One hold per group, so that others get their turns: the small cases together, each size and "tamper" by itself.
    short = [case for case in ("off", "assembly", "creation", "referencing") if case in args.cases]
    groups = [(short, [])] if short else []
    if "sizes" in args.cases:
        groups += [(["sizes"], [size]) for size in args.sizes]
    groups += [([case], []) for case in ("tamper", "on", "edits", "parts", "closes", "closes_live") if case in args.cases]
    failed = []
    UNSHOWN.clear()
    for index, (cases, sizes) in enumerate(groups):
        if index:
            sleep(args.gap)
        release = waited_lock()
        try:
            failed += check(args, cases, sizes)
        except Exception as error:  # noqa: BLE001
            print(f"FAIL    {' '.join(cases)}: {error!r}")
            failed.append(" ".join(cases))
        finally:
            release()
    unshown = "nothing shown: " + ", ".join(UNSHOWN) if UNSHOWN else ""
    if failed:
        raise SystemExit("; ".join(filter(None, ["FAILED: " + ", ".join(failed), unshown])))
    if unshown:
        raise SystemExit("INCOMPLETE: " + unshown)
    print("PASSED")


# Without the watch over the inputs SolidWorks opens, today's read refuses a declared closed part whatever the setting.
INPUT_FIX = Path(__file__).resolve().parents[1] / "src" / "SwAgent.Host" / "Jobs" / "OpenedInputWatch.cs"
# The cases of the last run that were refused both times and so showed nothing: neither passed nor failed.
UNSHOWN = []


def waited_lock():
    announced = False
    while True:
        try:
            return flag_check.take_lock()
        except FileNotFoundError:
            continue  # released between the refusal and the read of who held it
        except SystemExit as held:
            if not announced:
                print(f"waiting since {strftime('%H:%M:%S')}: {held}")
                announced = True
            sleep(5)


def fresh(folder):
    ps(f"if (Test-Path '{folder}') {{ Remove-Item -Recurse -Force '{folder}' }}; New-Item -ItemType Directory -Force '{folder}' | Out-Null")


def fixtures_for(args):
    """The folder with a fresh copy of the fixtures; builds them first, in a SolidWorks of its own, where no copy is kept."""
    parts = max([50, *args.sizes])
    work = rf"{ROOT}\work\{args.year}"
    cache = rf"{ROOT}\cache\{args.year}-{hashlib.sha256(BUILD.encode()).hexdigest()[:12]}-{parts}"
    complete = cache + r"\complete.txt"
    # The harness ends its SolidWorks only when every document it holds is under a folder of the run's.
    args.fixtures = work
    if not Path(wsl(complete)).exists():
        fresh(work)
        r = Run(argparse.Namespace(**{**vars(args), "keep_solidworks": False}))
        try:
            r.start_solidworks()
            r.start_bridge("auto")
            r.ok("build the fixtures", BUILD, params=dict(folder=work, pid=r.sw[0], parts=parts), output=work)
        finally:
            r.close()
        fresh(cache)
        ps(f"Copy-Item -Recurse -Exclude '~$*' '{work}\\*' '{cache}'; New-Item -ItemType File '{complete}' | Out-Null")
    fresh(work)
    ps(f"Copy-Item -Recurse -Exclude 'complete.txt' '{cache}\\*' '{work}'")
    return work


def check(args, chosen, chosen_sizes):
    fixtures = fixtures_for(args)
    r = Run(args)
    failed = []

    def expect(name, ok, evidence=None):
        r.record("case", name=name, verdict="ok" if ok else "FAIL", evidence=None if ok else evidence)
        print(f"{'ok' if ok else 'FAIL':7} {name}")
        if not ok:
            failed.append(name)
            print(json.dumps(evidence, indent=1, default=str)[:4000])

    try:
        r.start_solidworks()
        r.start_bridge("auto")

        def path(leaf):
            return fixtures + "\\" + leaf

        def part(index):
            return path(f"p{index}.SLDPRT")

        def open_only(shown, hidden=()):
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            r.ok("open", OPEN, params=dict(shown="|".join(shown), hidden="|".join(hidden)))

        def edit(label, code=EDIT, **params):
            return r.write(label, code, targets=[r.describe(part(0))], params=params)

        def passed(name, result, lines, documents, seconds, excluded=1):
            """Every clean bystander would be skipped at every later read, and only the write's own documents are not."""
            line = lines[0] if len(lines) == 1 else ""
            # A live edit reads the session twice after the first time; a repeated assembly capture once more.
            later = 3 if result.get("checkpointRepeated") else 2
            good = (bool(result.get("ok")) and counted(line, "documents") == documents and counted(line, "disagreements") == 0
                    and counted(line, "later_reads") == later * documents
                    and counted(line, "would_skip") == later * (documents - excluded)
                    and reasons(line) == {"expected-to-change": later * excluded})
            expect(name, good, dict(result=result, shadow=lines, later_reads=later * documents,
                                    would_skip=later * (documents - excluded)))
            print(f"        {seconds:.1f} s; fallbacks {reasons(line)}; {line.split(' route=')[-1]}")

        def off():
            r.setting(None)
            open_only([part(0)])
            result, seconds, lines = edit("off")
            expect("off: no shadow line", bool(result.get("ok")) and not lines, dict(result=result, shadow=lines))
            print(f"        {seconds:.1f} s")

        def change_seconds(result):
            """The write's own time, from its change record: queued to its last stage."""
            record = json.loads((Path(wsl(r.data)) / "changes" / f"{result['changeId']}.json").read_text(encoding="utf-8-sig"))
            stages = [datetime.fromisoformat(stage["at"]) for stage in record["stages"]]
            return (stages[-1] - stages[0]).total_seconds()

        def sizes():
            for size in chosen_sizes:
                for value in (None, "shadow", "on"):
                    r.setting(value)
                    bystanders = [part(index) for index in range(1, size)]
                    # The first write of a new worker is not counted: it compiles and warms the caches.
                    open_only([part(0)], bystanders)
                    edit(f"{size} documents {value or 'off'}, warm")
                    times = []
                    for repeat in range(REPEATS):
                        open_only([part(0)], bystanders)
                        label = f"{size} documents {value or 'off'} {repeat}"
                        result, seconds, lines = edit(label)
                        if value:
                            passed(f"{label}: {value}", result, lines, size, seconds)
                        else:
                            expect(label, bool(result.get("ok")) and not lines, dict(result=result, shadow=lines))
                        times.append(change_seconds(result))
                    r.record("timing", documents=size, mode=value or "off", seconds=times)
                    print(f"TIME    {size} documents {value or 'off'}: median {median(times):.1f} s of "
                          + ", ".join(f"{item:.1f}" for item in times))

        def assembly():
            r.setting("shadow")
            assembly_path = path("one.SLDASM")
            open_only([part(1), assembly_path], [part(index) for index in range(2, 8)])
            result, seconds, lines = r.write("assembly", INSERT, targets=[r.describe(assembly_path), part(1)],
                                             params=dict(input=part(1)))
            # The assembly, its component, the declared part and six more. Only the assembly is the write's to change.
            passed("assembly edit", result, lines, 9, seconds)

        def creation():
            for value in ("shadow", "on"):
                created(value)

        def created(value):
            r.setting(value)
            # The created document takes the active window, so bystanders are read in full after it: what is checked is that the
            # write's own documents are told apart, with nothing unexplained and no disagreement.
            for name, code, arguments in (
                    ("created assembly", INSERT, dict(new_document="assembly", targets=[part(3)], params=dict(input=part(3)))),
                    ("created part", BOX, dict(new_document="part"))):
                open_only([part(1)], [part(2)])
                result, seconds, lines = r.write(name, code, **arguments)
                line = lines[0] if len(lines) == 1 else ""
                why = reasons(line)
                good = (bool(result.get("ok")) and counted(line, "disagreements") == 0 and "open-set" not in why
                        and why.get("expected-to-change", 0) > 0)
                expect(f"{name} {value}", good, dict(result=result, shadow=lines))
                print(f"        {seconds:.1f} s; fallbacks {why}; {line.split(' route=')[-1]}")

        def referencing():
            for value in ("shadow", "on"):
                r.setting(value)
                open_only([path("two.SLDASM"), part(1)], [part(index) for index in range(2, 5)])
                result, seconds, lines = r.write("referencing", EDIT, targets=[r.describe(part(1))])
                # The edited part and the assembly that loads it are the write's to change; three more are bystanders.
                passed(f"referencing assembly {value}", result, lines, 5, seconds, excluded=2)

        def tampered(name):
            """One tamper, made by the snippet of a checked edit beside the bystander it changes; its result and lines."""
            kind, code = {**TAMPERS, **MORE}[name]
            bystander = path(BYSTANDERS[kind])
            # Shown: a reload, a drawing and a selection need a window. The target is opened last, so it is active.
            ps(f"Copy-Item -Force '{path('p1.SLDPRT')}' '{path('p1-before.SLDPRT')}'")
            try:
                open_only([bystander, part(0)])
                result, _, lines = edit(f"tamper {name}", OTHER + code + EDIT, other=bystander, changed=path("p1-changed.SLDPRT"))
                return result, lines
            finally:
                # A tamper that saved or replaced p1 must not carry into the next one.
                r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
                ps(f"Copy-Item -Force '{path('p1-before.SLDPRT')}' '{path('p1.SLDPRT')}'")

        def tamper():
            r.setting("shadow")
            for name in TAMPERS:
                try:
                    result, lines = tampered(name)
                    line = lines[0] if len(lines) == 1 else ""
                    why = reasons(line)
                    # A tamper the write was never checked against (refused before any later read) shows nothing.
                    # A snippet that failed by itself did not make the change it stands for.
                    error = str((result.get("error") or {}).get("message"))
                    good = (not result.get("ok") and not error.startswith("InvalidOperationException")
                            and counted(line, "disagreements") == 0 and any(reason in CAUGHT for reason in why))
                    expect(f"tamper {name}", good, dict(result=result, shadow=lines))
                    print(f"        refused by the full read: {not result.get('ok')}; fallbacks {why}")
                except Exception as error:  # noqa: BLE001
                    expect(f"tamper {name}", False, dict(error=repr(error)))

        def on():
            # An untouched session first: the reads are left out, and the receipt says of which documents.
            seconds_by = {}
            for value in (None, "on"):
                r.setting(value)
                open_only([part(0)], [part(index) for index in range(1, 15)])
                result, seconds, lines = edit(f"15 documents {value or 'off'}")
                seconds_by[value] = seconds
            line = lines[0] if len(lines) == 1 else ""
            later = 3 if result.get("checkpointRepeated") else 2
            named = result.get("unchangedByNotices") or []
            expect("on: untouched documents", bool(result.get("ok")) and line.endswith(" mode=on") and len(named) == 14
                   and counted(line, "would_skip") == later * 14, dict(result=result, shadow=lines))
            print(f"        15 documents: off {seconds_by[None]:.1f} s, on {seconds_by['on']:.1f} s; {line.split(' route=')[-1]}")
            # Then every tamper, with the rule off and on: refused, and in the same words.
            refusals = {}
            for value in (None, "on"):
                r.setting(value)
                for name in TAMPERS:
                    try:
                        result, _ = tampered(name)
                        refusals[name, value] = (bool(result.get("ok")), str((result.get("error") or {}).get("message")))
                    except Exception as error:  # noqa: BLE001
                        refusals[name, value] = (None, repr(error))
            for name in TAMPERS:
                off_said, on_said = refusals[name, None], refusals[name, "on"]
                expect(f"on: tamper {name}", off_said == on_said and off_said[0] is False
                       and not off_said[1].startswith("InvalidOperationException"), dict(off=off_said, on=on_said))

        def both(name, attempt, refused=None, file="clean-documents.txt", must_succeed_once=None, miss=None):
            """The same write with the rule off and on: the same outcome in the same words. Returns the one with it on.
            A write that must succeed once the file must_succeed_once names exists is, until then, not a pass when refused.
            The run with the rule on must log that it was on, or the two runs compare nothing: that fails the case.
            miss says what is wrong with a write accepted both times: it is then reported as an existing miss, not as a pass."""
            said = {}
            try:
                for value in (None, "on"):
                    r.setting(value, file)
                    result, lines = attempt()
                    said[value] = (bool(result.get("ok")), str((result.get("error") or {}).get("message")))
            finally:
                r.setting(None, file)
            good = said[None] == said["on"] and not said["on"][1].startswith("InvalidOperationException")
            # `lines` are the shadow lines of the last run, the one with the rule on.
            if not lines or not all(line.endswith(" mode=on") for line in lines):
                expect(name, False, dict(off=said[None], on=said["on"], lines=lines, problem="no log of the rule on (mode=on)"))
            elif good and said["on"][0] and miss is not None:
                r.record("case", name=name, verdict="existing miss", evidence=dict(miss=miss, off=said[None], on=said["on"], lines=lines))
                print(f"MISS    {name}: {miss}")
            elif good and not said["on"][0] and must_succeed_once is not None and not must_succeed_once.exists():
                r.record("case", name=name, verdict="nothing shown", evidence=dict(off=said[None], on=said["on"], lines=lines))
                print(f"NOTHING {name}: refused in both, nothing shown")
                UNSHOWN.append(name)
            else:
                if must_succeed_once is not None:
                    good = good and said["on"][0]
                expect(name, good and (refused is None or said["on"][0] is not refused),
                       dict(off=said[None], on=said["on"], lines=lines))
            line = lines[-1] if lines else ""
            refusal = "" if said["on"][0] else f" (refused, off and on alike: {said['on'][1]})" if good else ""
            print(f"        ok {said['on'][0]}{refusal}; {line.split(' route=')[-1]}")
            return result, lines

        def matedit(label, code, inputs=(), drawing=True, save_first=False, beside=None):
            def attempt():
                ps(f"Copy-Item -Force '{path('mated.SLDASM')}' '{path('mated-before.SLDASM')}'")
                try:
                    shown = [path("mated.SLDDRW")] if drawing else []
                    open_only([*shown, path("mated.SLDASM")], [part(2), part(3)])
                    # The assembly and its drawing open unsaved, and an unsaved document is not subscribed: saved first, they are.
                    if save_first:
                        for leaf in ("mated.SLDASM", "mated.SLDDRW"):
                            r.ok(f"save {leaf}", SAVE_SHOWN, params=dict(path=path(leaf)), targets=[path(leaf)])
                        # The log cannot say this of the target, which is never counted as clean: read it here, after both saves.
                        flags = r.ok("save flags", FLAGS, params=dict(paths=path("mated.SLDASM") + "|" + path("mated.SLDDRW")))
                        require(flags["result"] == [False, False], "Still unsaved after the saves", flags["result"])
                    targets = [r.describe(path("mated.SLDASM")), *inputs]
                    thread = Thread(target=beside) if beside else None
                    if thread:
                        thread.start()
                    try:
                        result, _, lines = r.write(label, code, targets=targets, params=dict(input=inputs[0]) if inputs else {})
                    finally:
                        if thread:
                            thread.join()
                    return result, lines
                finally:
                    if beside:
                        # A document closed under a write can end the bridge's hold on SolidWorks: a new bridge, if it is alive.
                        require(ps(f"@(Get-Process -Id {r.sw[0]} -ErrorAction SilentlyContinue).Count") == "1",
                                f"SolidWorks is gone after the close ({label})")
                        r.setting("shadow")
                    r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
                    ps(f"Copy-Item -Force '{path('mated-before.SLDASM')}' '{path('mated.SLDASM')}'")
            return attempt

        def edits():
            # A drawing of the edited assembly is open and shows the mate dimension the snippet changes: it is read in full.
            # Today's full read may itself refuse this: then the same refusal off and on is the right answer.
            result, lines = both("on: assembly edit with its drawing open", matedit("drawing", MATE))
            named = result.get("unchangedByNotices") or []
            # This drawing opens unsaved, which alone has it read.
            expect("on: the drawing is not judged unchanged", not any("mated.SLDDRW" in name for name in named),
                   dict(named=named, lines=lines))
            # One that opens saved is read only because it shows the assembly.
            def shown_assembly():
                ps(f"Copy-Item -Force '{path('one.SLDASM')}' '{path('one-before.SLDASM')}'")
                try:
                    open_only([path("shown.SLDDRW"), path("one.SLDASM")], [part(0)])
                    result, _, lines = r.write("saved drawing", PROPERTY, targets=[r.describe(path("one.SLDASM"))])
                    return result, lines
                finally:
                    r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
                    ps(f"Copy-Item -Force '{path('one-before.SLDASM')}' '{path('one.SLDASM')}'")

            result, lines = both("on: assembly edit with a drawing that opens saved", shown_assembly, refused=False)
            named = result.get("unchangedByNotices") or []
            expect("on: that drawing is read for what it shows", not any("shown.SLDDRW" in name for name in named)
                   and "shows-written=" in (lines[-1] if lines else ""), dict(named=named, lines=lines))

            # An assembly above the holder of the edited one depends on it and is not listed as expected to change (the direct
            # holder is, with the parts that have in-context references: AgentWriteAct.EditAssembly, inContextPaths), so the rule
            # has to find the dependency. A part edit cannot show this for a derived part, since every open document derived from
            # the target is listed (AgentWriteAct.Act, loadedPart.Dependents).
            def held_assembly():
                ps(f"Copy-Item -Force '{path('one.SLDASM')}' '{path('one-before.SLDASM')}'")
                try:
                    open_only([path("above.SLDASM"), path("one.SLDASM")], [part(0)])
                    result, _, lines = r.write("held subassembly", PROPERTY, targets=[r.describe(path("one.SLDASM"))])
                    return result, lines
                finally:
                    r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
                    ps(f"Copy-Item -Force '{path('one-before.SLDASM')}' '{path('one.SLDASM')}'")

            result, lines = both("on: edit of an assembly two levels below an open one", held_assembly, refused=False)
            named = result.get("unchangedByNotices") or []
            line = lines[-1] if lines else ""
            later = 3 if result.get("checkpointRepeated") else 2
            # Excluded: the target and its direct holder. Read for depending: the assembly above. Left out: the part.
            expect("on: the assembly above the holder is read for depending on the target",
                   not any("above.SLDASM" in name for name in named)
                   and reasons(line) == {"expected-to-change": 2 * later, "shows-written": later}
                   and counted(line, "would_skip") == later, dict(named=named, lines=lines))

            # A declared part that is closed, which the worker opens: kept by the assembly, not kept, and mated. It is to succeed, off
            # and on; a tree without the input fix refuses both, which shows nothing about the rule.
            for label, name, code in (("input kept", "kept", INSERT), ("input not kept", "not kept", MATE),
                                      ("input mated", "mated", INSERT_MATED)):
                both(f"on: closed declared part, {name}", matedit(label, code, inputs=[part(4)], drawing=False),
                     must_succeed_once=INPUT_FIX)

            # A derived part whose base is closed: reading its dependencies must not load the base.
            loaded = []

            def closed_base():
                try:
                    open_only([path("derived.SLDPRT"), part(0)])
                    before = r.ok("close the base", CLOSE, params=dict(path=part(5)))["result"]
                    result, _, lines = edit("beside a derived part")
                    loaded.append((before, r.ok("is the base open", IS_OPEN, params=dict(path=part(5)))["result"]))
                    return result, lines
                finally:
                    r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))

            name = "on: the base of a derived part stays closed"
            _, lines = both("on: edit beside a derived part whose base is closed", closed_base, refused=False)
            if any(before for before, _ in loaded):
                r.record("case", name=name, verdict="nothing shown", evidence=dict(loaded=loaded))
                print(f"NOTHING {name}: SolidWorks kept the base loaded")
                UNSHOWN.append(name)
            else:
                expect(name, len(loaded) == 2 and not any(after for _, after in loaded)
                       and "open-set" not in (lines[-1] if lines else "open-set"), dict(loaded=loaded, lines=lines))

            # This edit targets the base, so the derived part is excluded as expected to change (the log says clean=0 and
            # expected-to-change): the case does not exercise the rule that reads a document for depending on a written one.
            def derived():
                ps(f"Copy-Item -Force '{part(5)}' '{path('p5-before.SLDPRT')}'")
                try:
                    open_only([path("derived.SLDPRT"), part(5)])
                    result, _, lines = r.write("derived from the target", EDIT, targets=[r.describe(part(5))])
                    return result, lines
                finally:
                    r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
                    ps(f"Copy-Item -Force '{path('p5-before.SLDPRT')}' '{part(5)}'")

            result, lines = both("on: edit of a part another is derived from", derived)
            named = result.get("unchangedByNotices") or []
            line = lines[-1] if lines else ""
            expect("on: the derived part is not judged unchanged", not any("derived" in name for name in named)
                   and ("shows-written=" in line or "expected-to-change=" in line), dict(named=named, lines=lines))
            for name in MORE:
                _, lines = both(f"on: tamper {name}", lambda: tampered(name), miss=KNOWN_MISSES.get(name))
                if name == "derived-property":
                    # Reading dependencies must load nothing: a document it loaded would be an unexplained open one.
                    expect("on: reading dependencies opened nothing", "open-set" not in (lines[-1] if lines else "open-set"),
                           dict(lines=lines))

        def parts():
            r.setting(None)
            file = "clean-protected-parts.txt"
            result, _ = both("parts on: untouched assembly", matedit("untouched parts", MATE), refused=False, file=file)
            r.setting("on", file)
            result, lines = matedit("untouched parts, on", MATE)()
            named = result.get("protectedPartsUnchangedByNotices") or []
            expect("parts on: both untouched parts are left unread", bool(result.get("ok")) and len(named) == 2,
                   dict(result=result, lines=lines))
            both("parts on: a protected part's units", matedit("parts units", LOADED + UNITS.replace("{0}", "loaded") + MATE),
                 refused=True, file=file)
            both("parts on: a protected part's sketch relation", matedit("parts relation", LOADED + RELATION + MATE),
                 refused=True, file=file)

        def closes():
            # The mated assembly and its drawing are closed after writes whose shadow subscribed each document: the close that
            # crashed SolidWorks 2024 while an application sink was advised (docs/spikes/14).
            r.setting("shadow")
            done = 0
            try:
                for number in range(CLOSES):
                    result, lines = matedit(f"close {number}", MATE, save_first=True)()
                    r.ok("SolidWorks answers after the close", IS_OPEN, params=dict(path=path("mated.SLDASM")))
                    # Both were read as saved before the write, so every document was subscribed. The log's clean= leaves out the
                    # target, so it says 3 of 4; "shows-written" is the drawing.
                    # Every subscription has ended with the write, before the close.
                    why = reasons(lines[0]) if len(lines) == 1 else {}
                    expect(f"close {number}", bool(result.get("ok")) and counted(lines[0] if lines else "", "clean") == 3
                           and "shows-written" in why and counted(lines[0], "disagreements") == 0 and not lines[0].endswith(" mode=on"),
                           dict(result=result, shadow=lines))
                    done += 1
            finally:
                r.record("closes", done=done, of=CLOSES)
                print(f"CLOSES  {done} of {CLOSES} closes of the mated assembly and its drawing survived")

        def closes_live():
            # The same two are closed by another process while the write that subscribed them is still running: its snippet
            # sleeps after the change, and the close comes in that sleep. What the write then says is recorded, not judged.
            r.setting("shadow")
            done = 0
            try:
                for number in range(LIVE_CLOSES):
                    outside = {}

                    def close_beside():
                        sleep(8)
                        outside.update(json.loads(ps(CLOSE_OUTSIDE.replace("__PID__", str(r.sw[0]))
                                                     .replace("__FOLDER__", fixtures), timeout=120)))

                    # matedit fails the case here if SolidWorks is gone.
                    result, lines = matedit(f"close live {number}", MATE_THEN_WAIT, save_first=True, beside=close_beside)()
                    r.ok("SolidWorks answers after the close", IS_OPEN, params=dict(path=path("mated.SLDASM")))
                    record = json.loads((Path(wsl(r.data)) / "changes" / f"{result['changeId']}.json").read_text(encoding="utf-8-sig"))
                    at = {stage["stage"]: datetime.fromisoformat(stage["at"]) for stage in record["stages"]}
                    closed_at = datetime.fromisoformat(outside["at"][:26] + "+00:00")
                    during = "acting" in at and at["acting"] < closed_at < max(at.values())
                    line = lines[0] if len(lines) == 1 else ""
                    r.record("closed beside", cycle=number, closed=outside["at"], open=outside["open"], during=during,
                             stages=record["stages"])
                    expect(f"close live {number}", during and outside["open"] == [False, False] and counted(line, "clean") == 3,
                           dict(outside=outside, during=during, result=result, shadow=lines))
                    print(f"        closed during the write: {during}; write ok {result.get('ok')}: "
                          f"{(result.get('error') or {}).get('message')}")
                    done += 1
            finally:
                r.record("closes live", done=done, of=LIVE_CLOSES)
                print(f"CLOSES  {done} of {LIVE_CLOSES} closes during a write survived")

        cases = dict(closes_live=closes_live, closes=closes, off=off, sizes=sizes, assembly=assembly, creation=creation, referencing=referencing, tamper=tamper, on=on,
                     edits=edits, parts=parts)
        for case in chosen:
            # One case's failure, or crash, must not stop the others.
            try:
                cases[case]()
            except Exception as error:  # noqa: BLE001
                expect(case, False, dict(error=repr(error)))
    finally:
        # However the group ended, the test instance keeps no setting.
        for file in SETTINGS:
            Path(wsl(r.data + "\\" + file)).unlink(missing_ok=True)
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    return failed


if __name__ == "__main__":
    main()
