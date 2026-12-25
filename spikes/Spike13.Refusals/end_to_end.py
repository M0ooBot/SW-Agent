#!/usr/bin/env python3
r"""Spike 13, end to end: two of the refusals through the product, as a user's agent meets them.

Starts a disposable SolidWorks, builds disposable files under C:\SwAgentSpikes\refusals, starts the installed test-instance
bridge pinned to that process and drives it through the installed shim, with the session handling of s11-s2-acceptance.py.
Holds the measuring lock while it runs. Touches no other SolidWorks and no production install, and refuses to start while any
SolidWorks is open unless --run-beside-existing-solidworks is given.

Install the test instance, from the Windows mirror of the build to check:

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\<mirror>\tools\dev-install.ps1 -Instance spike13 -SkipTask

Then, from WSL, in the repository:

  python3 spikes/Spike13.Refusals/end_to_end.py 2026

Cases:
  windowless  checked assembly edits on a freshly opened assembly that suppress a changed and a clean windowless part, fail
              after suppressing, suppress and unsuppress at once, unload a base part held only by reference, and only mate.
  firstsave   the first save of a new part while a saved assembly with a suppressed component and a drawing are open, into a
              folder of its own; then, that file closed, a second new part onto it, which must refuse.
  suppressed  a real checkpoint of a part before, while and after a cut and a pattern are suppressed: the product's own reader
              on the part and on its reopened private copy.
"""

import argparse
import importlib.util
import json
import os
import re
from pathlib import Path
from time import strftime
from uuid import uuid4

_spec = importlib.util.spec_from_file_location("s2", Path(__file__).resolve().parents[2] / "tools" / "s11-s2-acceptance.py")
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)
require, ps, wsl, Failed = s2.require, s2.ps, s2.wsl, s2.Failed

# This PC's installs: "(3)" is 2026 SP0 (34.0), "(2)" is 2024 (32.5).
s2.SOLIDWORKS = {
    "2026": r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\SLDWORKS.exe",
    "2024": r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\SLDWORKS.exe",
}
LOCK = r"C:\SwAgentBuild\write-speed-measuring.lock"

GUARD = r'''
if (ctx.Sw.GetProcessID() != ctx.Params.GetInt("pid")) throw new InvalidOperationException("Not the disposable SolidWorks.");
'''

NEW_BOX = r'''
ModelDoc2 NewBox()
{
    var made = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    made.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    made.SketchManager.InsertSketch(true);
    made.SketchManager.CreateCenterRectangle(0, 0, 0, 0.02, 0.015, 0);
    made.SketchManager.InsertSketch(true);
    _ = made.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false, false, false,
        true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    return made;
}
'''

SAVE_AS = r'''
void SaveAs(ModelDoc2 doc, string path)
{
    int errors = 0, warnings = 0;
    if (!doc.Extension.SaveAs3(path, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"Not saved: {path} ({errors}).");
}
'''

# A saved assembly holding two saved parts, one of them suppressed, and a saved drawing of the other; both stay open.
BUILD_HOLDERS = GUARD + NEW_BOX + SAVE_AS + r'''
ctx.Sw.CloseAllDocuments(true);
var folder = ctx.Params.GetString("folder");
string first = System.IO.Path.Combine(folder, "first.SLDPRT"), second = System.IO.Path.Combine(folder, "second.SLDPRT");
SaveAs(NewBox(), first);
SaveAs(NewBox(), second);
var holder = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var assembly = (AssemblyDoc)holder;
_ = assembly.AddComponent5(first, 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("The first part was not inserted.");
var hidden = assembly.AddComponent5(second, 0, "", false, "", 0.1, 0, 0) ?? throw new InvalidOperationException("The second part was not inserted.");
hidden.SetSuppression2(0);
if (hidden.GetSuppression2() != 0) throw new InvalidOperationException("The component was not suppressed.");
holder.EditRebuild3();
var assemblyPath = System.IO.Path.Combine(folder, "holder.SLDASM");
SaveAs(holder, assemblyPath);
var drawing = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 0, 0, 0) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(first, "*Front", 0.12, 0.12, 0) ?? throw new InvalidOperationException("No model view.");
var drawingPath = System.IO.Path.Combine(folder, "holder.SLDDRW");
SaveAs(drawing, drawingPath);
// A selection left in a drawing refuses every checked write (UiOwnership), a refusal of its own that this run is not about.
drawing.ClearSelection2(true);
holder.ClearSelection2(true);
ctx.SetResult(new { assembly = assemblyPath, drawing = drawingPath });
'''

CLOSE = GUARD + r'''
var made = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path")) ?? throw new InvalidOperationException("Not open.");
ctx.Sw.CloseDoc(made.GetTitle());
if (ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path")) != null) throw new InvalidOperationException("Still open.");
ctx.SetResult(true);
'''

UNTITLED = GUARD + NEW_BOX + r'''
ctx.SetResult(NewBox().GetTitle());
'''

HOLDER_STATE = r'''
var rows = new List<object>();
foreach (var name in new[] { ctx.Params.GetString("assembly"), ctx.Params.GetString("drawing") })
{
    var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(name);
    rows.Add(new { name, open = doc != null, dirty = doc?.GetSaveFlag(), stamp = doc?.GetUpdateStamp() });
}
ctx.SetResult(rows.ToArray());
'''

FIRST_SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Document.GetTitle(), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'

# A box, a cut from a dimensioned sketch and a linear pattern of a small boss; saved and left open.
BUILD_FEATURES = GUARD + NEW_BOX + SAVE_AS + r'''
ctx.Sw.CloseAllDocuments(true);
var doc = NewBox();
void Front() { if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0)) throw new InvalidOperationException("No plane."); }
var prompt = ctx.Sw.GetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate);
ctx.Sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, false);
Feature cut;
try
{
    doc.ClearSelection2(true);
    Front();
    doc.SketchManager.InsertSketch(true);
    var lines = (object[])doc.SketchManager.CreateCornerRectangle(-0.012, -0.006, 0, -0.002, 0.006, 0);
    doc.ClearSelection2(true);
    ((SketchSegment)lines[0]).Select4(false, null);
    if (doc.AddDimension2(-0.007, 0.012, 0) == null) throw new InvalidOperationException("No dimension.");
    doc.SketchManager.InsertSketch(true);
    var sketch = (Feature)doc.FeatureByPositionReverse(0);
    Feature Cut(bool reverse)
    {
        doc.ClearSelection2(true);
        sketch.Select2(false, 0);
        return doc.FeatureManager.FeatureCut4(true, false, reverse, 0, 0, 0.004, 0, false, false, false, false, 0, 0, false, false, false,
            false, false, true, true, true, true, false, 0, 0, false, false);
    }
    cut = Cut(false) ?? Cut(true) ?? throw new InvalidOperationException("No cut.");
}
finally { ctx.Sw.SetUserPreferenceToggle((int)swUserPreferenceToggle_e.swInputDimValOnCreate, prompt); }
doc.ClearSelection2(true);
Front();
doc.SketchManager.InsertSketch(true);
doc.SketchManager.CreateCircle(0.008, 0, 0, 0.01, 0, 0);
doc.SketchManager.InsertSketch(true);
var circle = (Feature)doc.FeatureByPositionReverse(0);
doc.ClearSelection2(true);
circle.Select2(false, 0);
var seed = doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.014, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("No boss.");
doc.ClearSelection2(true);
if (!doc.Extension.SelectByID2("", "EDGE", -0.02, 0.015, 0.005, false, 1, null, 0)) throw new InvalidOperationException("No direction edge.");
seed.Select2(true, 4);
var pattern = doc.FeatureManager.FeatureLinearPattern5(2, 0.005, 1, 0.01, false, false, "NULL", "NULL", false, false, false, false, false,
    false, false, false, false, false, 0, 0, false, false) ?? throw new InvalidOperationException("No pattern.");
doc.EditRebuild3();
var path = System.IO.Path.Combine(ctx.Params.GetString("folder"), "features.SLDPRT");
SaveAs(doc, path);
ctx.SetResult(new { path, cut = cut.Name, pattern = pattern.Name });
'''

SUPPRESS = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var on = ctx.Params.GetString("on") == "yes";
var names = new[] { ctx.Params.GetString("cut"), ctx.Params.GetString("pattern") };
// Suppressed in feature order, unsuppressed in it too: the cut comes first and nothing depends on it.
foreach (var name in names)
{
    var feature = (Feature)((PartDoc)doc).FeatureByName(name);
    feature.SetSuppression2(on ? 0 : 1, 1, null);
    if (((bool[])feature.IsSuppressed2(1, null))[0] != on) throw new InvalidOperationException("The suppression did not take: " + name);
}
doc.EditRebuild3();
ctx.SetResult(true);
'''


def find(value, key):
    """The first value under a key anywhere in an answer, or None."""
    if isinstance(value, dict):
        if key in value:
            return value[key]
        value = list(value.values())
    if isinstance(value, list):
        for item in value:
            found = find(item, key)
            if found is not None:
                return found
    return None


class Run(s2.Run):
    def __init__(self, args):
        self.args = args
        self.local = ps("[Environment]::GetFolderPath('LocalApplicationData')")
        self.instance = args.instance
        self.app = wsl(self.local + rf"\SwAgent-{self.instance}\app")
        self.data = self.local + rf"\SwAgentData-{self.instance}"
        self.shim = wsl(self.data + r"\bin\SwAgent.Shim.exe")
        require(Path(self.shim).exists() and Path(self.app + "/SwAgent.Bridge.exe").exists(),
                f"Test instance '{self.instance}' is not installed (see this script's header)")
        self.folder = rf"C:\SwAgentSpikes\refusals\{strftime('%Y%m%d-%H%M%S')}-{args.year}"
        # The first save gets a folder of its own: preflight reads the whole destination folder while denying writers, which
        # fails on parts SolidWorks holds open writable.
        ps(f"New-Item -ItemType Directory -Force '{self.folder}\\fixtures', '{self.folder}\\saved' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.bridge = self.client = self.sw = self.awake = None
        self.stopping = True
        self.answered, self.results = [], {}
        self.verdicts = []

    def close(self):
        # Stop-Process only the process this run started: a process id can be reused after SolidWorks exits.
        if self.sw and not self.args.keep_solidworks:
            pid, ticks = self.sw
            started = ps(f"$p = Get-Process -Id {pid} -ErrorAction SilentlyContinue; if ($p) {{ $p.StartTime.ToUniversalTime().Ticks }}")
            if started != str(ticks):
                self.record("solidworks.alreadyGone", pid=pid, found=started)
                self.stopping, self.sw = True, None
        super().close()

    def verdict(self, experiment, question, answer, evidence):
        """answer: True, False, or None when the run could not ask the question."""
        row = dict(experiment=experiment, question=question,
                   answer="unknown" if answer is None else "yes" if answer else "no", evidence=evidence)
        self.verdicts.append(row)
        self.record("verdict", **row)

    def ok(self, label, code, **arguments):
        attached = (self.call("sw_status").get("solidWorks") or {}).get("pid")
        require(attached == self.sw[0], "The bridge is not attached to the disposable SolidWorks", attached)
        arguments.setdefault("params", {})["pid"] = self.sw[0]
        result = self.snippet(label, code, **arguments)
        require(result.get("ok"), f"'{label}' failed", result)
        return result["result"]


# The product's words for a refusal of the ownership check; any other failure proves nothing either way.
OWNERSHIP_REFUSALS = ("Write preflight could not establish ownership", "cannot be saved for the first time")
EXISTING_REFUSAL = "The destination exists; save under a new file name"


def first_save(r):
    fixtures, folder = r.folder + r"\fixtures", r.folder + r"\saved"
    built = r.ok("build the holders", BUILD_HOLDERS, params=dict(folder=fixtures), output=fixtures)

    def save(leaf, **extra):
        title = r.ok("a new untitled part", UNTITLED)
        before = r.ok("holders before", HOLDER_STATE, params=dict(built))
        answer = r.call("sw_run_snippet", code=FIRST_SAVE, purpose="Spike 13: first save beside an open assembly and drawing.",
                        effects="writes-new-files", targets=["doc:" + title], outputFolder=folder,
                        params=dict(fileName=leaf, **extra), writeContract="agent-v1", recoveryPolicy="agent-managed",
                        requestKey=uuid4().hex)
        r.record("firstSave", leaf=leaf, result=answer)
        return answer, before, r.ok("holders after", HOLDER_STATE, params=dict(built))

    saved, before, after = save("third.SLDPRT")
    succeeded = bool(saved.get("ok")) and find(saved, "destinationWasVacant") is True
    refused = any(text in json.dumps(saved) for text in OWNERSHIP_REFUSALS)
    r.verdict("e2e-firstsave", "Does the first save of a new file succeed beside an open assembly and drawing?",
              True if succeeded else False if refused else None, saved)
    r.verdict("e2e-firstsave", "Are the open assembly and drawing left as they were?",
              before == after and all(row["open"] for row in after) if succeeded else None, dict(before=before, after=after))
    question = "Is a save onto the existing, closed file refused as such, with the file unchanged?"
    if not succeeded:
        r.verdict("e2e-firstsave", question, None, "The first save did not make the file.")
        return
    path = folder + r"\third.SLDPRT"
    r.ok("close the saved part", CLOSE, params=dict(path=path))
    digest = r.sha(path)
    again, _, _ = save("third.SLDPRT", overwrite=True)
    unchanged = digest == r.sha(path)
    expected = not again.get("ok") and EXISTING_REFUSAL in json.dumps(again)
    r.verdict("e2e-firstsave", question, False if again.get("ok") or not unchanged else True if expected else None, again)


def suppressed(r):
    fixtures = r.folder + r"\fixtures"
    built = r.ok("build the part", BUILD_FEATURES, params=dict(folder=fixtures), output=fixtures)

    def checkpoint(label):
        described = r.call("sw_describe_document", target=built["path"])
        reference = find(described, "documentRef")
        require(reference, "The part was not described", described)
        answer = r.call("sw_checkpoint_document", documentRef=reference)
        r.record("checkpoint", label=label, result=answer)
        return answer

    def switch(on):
        r.ok("suppression " + on, SUPPRESS, targets=[built["path"]], params=dict(built, on=on))

    baseline = checkpoint("baseline")
    switch("yes")
    while_suppressed = checkpoint("suppressed")
    switch("no")
    after = checkpoint("unsuppressed")
    answers = (baseline, while_suppressed, after)
    hashes = [find(answer, "liveContentSha256") if answer.get("ok") else None for answer in answers]
    gaps = find(while_suppressed, "observationGaps") or []
    # A failed baseline says nothing about suppression; only the product naming it does.
    made = hashes[1] is not None
    named = "suppress" in json.dumps(while_suppressed).lower()
    r.verdict("e2e-suppressed", "Is a checkpoint of a part with a suppressed cut and pattern made and verified?",
              None if hashes[0] is None else True if made else False if named else None, while_suppressed)
    r.verdict("e2e-suppressed", "Does it state the suppressed features it did not compare in full?",
              any(gap.startswith("suppressed features: ") for gap in gaps) if made else None, gaps)
    r.verdict("e2e-suppressed", "Is the suppression noticed, and is the content after unsuppressing equal to before?",
              None if None in hashes else hashes[0] != hashes[1] and hashes[0] == hashes[2], hashes)


# A saved assembly of three saved parts, closed and opened afresh so the parts load without windows; then the second part gets
# an unsaved property.
BUILD_WINDOWLESS = GUARD + NEW_BOX + SAVE_AS + r'''
ctx.Sw.CloseAllDocuments(true);
var folder = ctx.Params.GetString("folder");
var paths = new[] { "kept", "changed", "clean" }.Select(name => System.IO.Path.Combine(folder, name + ".SLDPRT")).ToArray();
foreach (var path in paths) SaveAs(NewBox(), path);
var holder = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var x = 0.0;
foreach (var path in paths)
{
    _ = ((AssemblyDoc)holder).AddComponent5(path, 0, "", false, "", x, 0, 0) ?? throw new InvalidOperationException("A part was not inserted.");
    x += 0.1;
}
var assemblyPath = System.IO.Path.Combine(folder, "windowless.SLDASM");
SaveAs(holder, assemblyPath);
ctx.Sw.CloseAllDocuments(true);
int errors = 0, warnings = 0;
holder = (ModelDoc2)ctx.Sw.OpenDoc6(assemblyPath, 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"Not reopened ({errors}).");
var changed = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(paths[1]) ?? throw new InvalidOperationException("The part was not loaded.");
changed.Extension.get_CustomPropertyManager("").Add3("Spike13Mark", 30, "unsaved", 1);
changed.SetSaveFlag();
if (changed.Visible && changed.Extension.GetModelViewCount() != 0 || !changed.GetSaveFlag()) throw new InvalidOperationException("The part is not windowless and changed.");
holder.ClearSelection2(true);
ctx.SetResult(new { assembly = assemblyPath, changed = paths[1], clean = paths[2] });
'''

# An assembly holding only a part derived from a base part; the base is closed, so it stays loaded only through the reference.
BUILD_BASE = GUARD + NEW_BOX + SAVE_AS + r'''
ctx.Sw.CloseAllDocuments(true);
var folder = ctx.Params.GetString("folder");
string basePath = System.IO.Path.Combine(folder, "base.SLDPRT"), derivedPath = System.IO.Path.Combine(folder, "derived.SLDPRT");
SaveAs(NewBox(), basePath);
var derived = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
_ = ((PartDoc)derived).InsertPart3(basePath, 1, "") ?? throw new InvalidOperationException("The base part was not inserted.");
SaveAs(derived, derivedPath);
var holder = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
_ = ((AssemblyDoc)holder).AddComponent5(derivedPath, 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("The part was not inserted.");
var assemblyPath = System.IO.Path.Combine(folder, "derived.SLDASM");
SaveAs(holder, assemblyPath);
// A derived part does not keep its base loaded once the base is closed; opening the assembly with external references loaded does.
// The setting is the user's too, so it is put back.
var preference = (int)swUserPreferenceIntegerValue_e.swLoadExternalReferences;
var earlier = ctx.Sw.GetUserPreferenceIntegerValue(preference);
ctx.Sw.CloseAllDocuments(true);
try
{
    ctx.Sw.SetUserPreferenceIntegerValue(preference, (int)swLoadExternalReferences_e.swLoadExternalReferences_All);
    int errors = 0, warnings = 0;
    holder = (ModelDoc2)ctx.Sw.OpenDoc6(assemblyPath, 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"Not reopened ({errors}).");
}
finally { ctx.Sw.SetUserPreferenceIntegerValue(preference, earlier); }
var changed = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(basePath);
// SolidWorks shows a referenced part it loads this way: closing its window keeps it loaded if something holds it.
if (changed != null && changed.Visible)
{
    ctx.Sw.CloseDoc(changed.GetTitle());
    changed = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(basePath);
}
if (changed != null)
{
    changed.Extension.get_CustomPropertyManager("").Add3("Spike13Mark", 30, "unsaved", 1);
    changed.SetSaveFlag();
}
holder.ClearSelection2(true);
ctx.SetResult(new { assembly = assemblyPath, changed = basePath, derived = derivedPath,
    loaded = changed != null, visible = changed?.Visible, views = changed?.Extension.GetModelViewCount(), dirty = changed?.GetSaveFlag(),
    ready = changed != null && (!changed.Visible || changed.Extension.GetModelViewCount() == 0) && changed.GetSaveFlag() });
'''

COMPONENT = r'''
var wanted = ctx.Params.GetString("part");
var component = ((object[])((AssemblyDoc)ctx.Document).GetComponents(true)).Cast<Component2>()
    .Single(item => string.Equals(item.GetPathName(), wanted, StringComparison.OrdinalIgnoreCase));
component.SetSuppression2(0);
'''

SUPPRESS_COMPONENT = COMPONENT + "ctx.SetResult(component.GetSuppression2());"
SUPPRESS_AND_THROW = COMPONENT + 'throw new InvalidOperationException("Spike 13 fails after suppressing.");'
SUPPRESS_AND_RETURN = COMPONENT + "component.SetSuppression2(2);\nctx.SetResult(component.GetSuppression2());"

# Only calls on the list of those that cannot unload anything.
MATE = r'''
ctx.Document.ClearSelection2(true);
var first = ctx.Document.Extension.SelectByID2(ctx.Params.GetString("first"), "PLANE", 0, 0, 0, false, 1, null, 0);
var second = ctx.Document.Extension.SelectByID2(ctx.Params.GetString("second"), "PLANE", 0, 0, 0, true, 1, null, 0);
var status = 0;
var mate = ((AssemblyDoc)ctx.Document).AddMate5(0, 0, false, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out status);
ctx.SetResult(new { first, second, made = mate != null, status });
'''

LOADED = r'''
ctx.SetResult(ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("part")) != null);
'''

LOADED_MARK = r'''
var part = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("part"));
ctx.SetResult(part.Extension.get_CustomPropertyManager("").Get("Spike13Mark"));
'''

READ_COPY = r'''
int errors = 0, warnings = 0;
var copy = (ModelDoc2)ctx.Sw.OpenDoc6(ctx.Params.GetString("copy"), 1, 3, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The copy did not open ({errors}).");
var mark = copy.Extension.get_CustomPropertyManager("").Get("Spike13Mark");
ctx.Sw.CloseDoc(copy.GetTitle());
ctx.SetResult(mark);
'''


def windowless(r):
    def build(name, code=BUILD_WINDOWLESS):
        folder = r.folder + rf"\fixtures\{name}"
        ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
        return r.ok("build " + name, code, params=dict(folder=folder), output=folder)

    def edit(label, code, built, **params):
        answer = r.call("sw_run_snippet", code=code, purpose="Spike 13: " + label, effects="edits-open-document",
                        targets=[built["assembly"]], params=params, writeContract="agent-v1", recoveryPolicy="agent-managed",
                        requestKey=uuid4().hex)
        r.record("edit", label=label, result=answer)
        return answer

    def holds_mark(path):
        return r.ok("read the copy", READ_COPY, params=dict(copy=path)) == "unsaved"

    def named_copy(answer):
        found = re.search(r"'([^']*\.before-[0-9a-f]+\.sldprt)'", find(answer, "message") or "", re.IGNORECASE)
        return found.group(1) if found else None

    def one_dropped(experiment, question, answer, verified=True):
        rows = find(answer, "droppedUnsavedChanges") or []
        r.verdict(experiment, question, bool(answer.get("ok")) and len(rows) == 1, answer)
        if rows:
            r.verdict(experiment, "Does the named copy hold the unsaved property?", holds_mark(rows[0]["copy"]), rows)
            r.verdict(experiment, "Was the copy reopened and compared with the part as read before?" if verified
                      else "Is the copy of a part that was not read before called unverified?", rows[0]["copyVerified"] == verified, rows)

    built = build("suppress")
    edited = edit("suppress the changed part", SUPPRESS_COMPONENT, built, part=built["changed"])
    one_dropped("e2e-windowless", "Does suppressing a changed windowless part of a freshly opened assembly succeed and name its copy?",
                edited)
    loaded = r.ok("is the changed part loaded", LOADED, params=dict(part=built["changed"]))
    r.verdict("e2e-windowless", "Did SolidWorks close the part?", loaded is False if edited.get("ok") else None, loaded)
    # The loss itself, which a build without the fix shows as "no" whatever it answers to the edit.
    rows = find(edited, "droppedUnsavedChanges") or []
    kept = r.ok("the mark of the loaded part", LOADED_MARK, params=dict(part=built["changed"])) == "unsaved" if loaded else False
    r.verdict("e2e-windowless", "Are the unsaved changes still there, in the loaded part or in a named copy?",
              kept or bool(rows) and holds_mark(rows[0]["copy"]), dict(loaded=loaded, kept=kept, dropped=rows))
    clean = edit("suppress the clean part", SUPPRESS_COMPONENT, built, part=built["clean"])
    r.verdict("e2e-windowless", "Does suppressing a clean windowless part succeed and drop nothing?",
              bool(clean.get("ok")) and not find(clean, "droppedUnsavedChanges"), clean)

    for name, code, question in (
            ("failure", SUPPRESS_AND_THROW, "Does a snippet that fails after suppressing say what was dropped, and where the copy is?"),
            ("reload", SUPPRESS_AND_RETURN, "Is suppressing and unsuppressing in one snippet reported as a loss, with its copy?")):
        built = build(name)
        answer = edit(name, code, built, part=built["changed"])
        path = named_copy(answer)
        # The question is asked only if the edit failed where it should: by the snippet's own throw, or after Acting.
        reached = ("Spike 13 fails after suppressing." in json.dumps(answer) if name == "failure"
                   else find(answer, "code") == "verify_failed")
        r.verdict("e2e-" + name, question, False if answer.get("ok") else
                  path is not None and holds_mark(path) if reached else None, answer)

    built = build("base", BUILD_BASE)
    if built["ready"]:
        answer = edit("suppress the derived part", SUPPRESS_COMPONENT, built, part=built["derived"])
        stays = r.ok("is the base part still loaded", LOADED, params=dict(part=built["changed"]))
        if answer.get("ok") and stays:
            kept = r.ok("the mark of the base part", LOADED_MARK, params=dict(part=built["changed"])) == "unsaved"
            r.verdict("e2e-base", "SolidWorks kept the base part loaded: are its unsaved changes still there, with nothing called dropped?",
                      kept and not find(answer, "droppedUnsavedChanges"), answer)
        else:
            one_dropped("e2e-base", "Does suppressing the derived part copy the base part held only by reference, and name it?",
                        answer, verified=False)
    else:
        r.verdict("e2e-base", "Is the base part loaded without a window and marked changed through the reference?", None, built)

    built = build("mate")
    mated = edit("mate two planes", MATE, built, first="Front Plane@kept-1@windowless", second="Front Plane@changed-1@windowless")
    report = find(mated, "componentCopyReport") or {}
    r.verdict("e2e-mate", "Does a mate edit succeed and make no copies?",
              bool(mated.get("ok")) and (find(mated, "result") or {}).get("made") is True and report.get("made") == 0 and report.get("skipped", 0) >= 1
              and not find(mated, "componentCopies"), mated)


CASES = dict(firstsave=first_save, suppressed=suppressed, windowless=windowless)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="spike13")
    parser.add_argument("--cases", nargs="*", choices=list(CASES), default=list(CASES))
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--run-beside-existing-solidworks", action="store_true")
    parser.add_argument("--under-lock", help="First word of the measuring lock the caller already holds")
    args = parser.parse_args()
    lock, text = wsl(LOCK), f"checked-refusals-spike pid {os.getpid()} since {strftime('%Y-%m-%dT%H:%M:%S%z')}"
    try:
        with open(lock, "x", encoding="utf-8") as held:
            held.write(text + "\n")
    except FileExistsError:
        if not (args.under_lock and Path(lock).read_text(encoding="utf-8").startswith(args.under_lock + " ")):
            raise SystemExit(f"{LOCK} exists: someone is measuring. Nothing was started.") from None
        text = None  # the caller's lock stays
    try:
        running = ps("(Get-Process SLDWORKS -ErrorAction SilentlyContinue | Measure-Object).Count")
        if running != "0" and not args.run_beside_existing_solidworks:
            raise SystemExit(f"{running} SolidWorks already running; nothing was started. "
                             "Close them or pass --run-beside-existing-solidworks.")
        r = Run(args)
        failed, ran = [], set()
        # The worker's log is stamped in UTC by Windows' clock.
        begun = ps("(Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss')")

        def flag_reads():
            """The write jobs must have run with CommandInProgress in "reads", which is the default with no setting file."""
            setting = Path(wsl(r.data)) / "command-in-progress.txt"
            logs = Path(wsl(r.data)) / "logs"
            lines = [line.rstrip() for log in logs.rglob("*.log*") for line in
                     log.read_text(encoding="utf-8-sig", errors="replace").splitlines()
                     if " job.commandInProgress " in line and line[:19] >= begun]
            r.verdict("e2e-flag", "Did the write jobs run with CommandInProgress in its default, reads?",
                      None if not lines else not setting.exists() and all(line.endswith(" Reads") for line in lines),
                      dict(setting=setting.exists(), lines=lines[-5:], count=len(lines)))

        def stopped(case, error):
            failed.append(f"{case}: {error}")
            r.record("case.failed", name=case, error=str(error))
            r.verdict(f"e2e-{case}", "Did the case run to its end?", None, str(error))

        try:
            r.start_solidworks()
            r.start_bridge("auto")
            for case in args.cases:
                ran.add(case)
                try:
                    CASES[case](r)
                except Exception as error:  # noqa: BLE001 - every case leaves a row
                    stopped(case, error)
        except Exception as error:  # noqa: BLE001 - so does a run that stops before its cases
            for case in args.cases:
                if case not in ran:
                    stopped(case, error)
        finally:
            flag_reads()
            Path(wsl(r.folder) + "/spike13-end-to-end.json").write_text(json.dumps(r.verdicts, indent=2), encoding="utf-8")
            r.close()
        print(f"Evidence: {r.folder}")
        if failed or any(row["answer"] != "yes" for row in r.verdicts):
            raise SystemExit("Not every answer is yes; read the evidence. " + "; ".join(failed))
    finally:
        if Path(lock).exists() and Path(lock).read_text(encoding="utf-8").strip() == text:
            Path(lock).unlink()


if __name__ == "__main__":
    main()
