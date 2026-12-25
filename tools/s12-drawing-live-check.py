#!/usr/bin/env python3
r"""Live check of unrestricted snippets with drawings open (fix-unrestricted-drawing), through a test-instance bridge.

Starts a disposable SolidWorks, builds a disposable part and drawing under C:\SwAgentSpikes\drawing-live, starts the
installed test-instance bridge pinned to that process and drives it through the installed shim, with the session handling
of s11-s2-acceptance.py. Writes every answer to evidence.jsonl in the run folder. Never touches the production install or
another SolidWorks: other disposable sessions may run beside it. The bridge is pinned to the process this script
starts, every job first checks that the bridge is attached to it, and every snippet that closes documents checks its
process id itself. Hold C:\\SwAgentBuild\\write-speed-measuring.lock around a run when benchmarks share the PC.

Install the test instance once, from the Windows mirror of the branch:

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\drawing-preflight\tools\dev-install.ps1 -Instance s12drawing -SkipTask

Then, from WSL:

  python3 tools/s12-drawing-live-check.py 2026
  python3 tools/s12-drawing-live-check.py 2026 --hand-drag     (optional: also measures a view dragged by hand)

Cases:
  noop     an unrestricted no-op with a drawing open: unsaved as a bystander, saved as the declared target, saved and active.
  dirty    a dirty drawing and its dirty referenced part: both live copies, the drawing copy repointed, the save of the real
           drawing vetoed, and the What's Wrong read of the drawing.
  measure  (records, does not judge) whether GetSaveFlag, the update stamp or a change notice moves when View.Position is
           changed by API, with InsertNote as the control; and what the next job copies and vetoes afterwards.
"""

import argparse
import importlib.util
from pathlib import Path
from time import strftime

_spec = importlib.util.spec_from_file_location("s2", Path(__file__).with_name("s11-s2-acceptance.py"))
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)
require, ps, wsl, Failed = s2.require, s2.ps, s2.wsl, s2.Failed

# This PC's installs: "(3)" is 2026 SP0 (34.0), "(2)" is 2024 (32.5).
s2.SOLIDWORKS = {
    "2026": r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (3)\SLDWORKS.exe",
    "2024": r"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\SLDWORKS.exe",
}

# First statement of every snippet that closes documents.
GUARD = r'''
if (ctx.Sw.GetProcessID() != ctx.Params.GetInt("pid")) throw new InvalidOperationException("Not the disposable SolidWorks.");
'''

BUILD = GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.04, 0.02, 0);
part.SketchManager.InsertSketch(true);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
var partPath = System.IO.Path.Combine(folder, "bracket.SLDPRT");
if (!part.Extension.SaveAs3(partPath, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The part was not saved ({errors}).");
var drawing = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 0, 0, 0) ?? throw new InvalidOperationException("No drawing template.");
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(partPath, "*Front", 0.12, 0.12, 0) ?? throw new InvalidOperationException("No model view.");
var drawingPath = System.IO.Path.Combine(folder, "bracket.SLDDRW");
if (!drawing.Extension.SaveAs3(drawingPath, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The drawing was not saved ({errors}).");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(new[] { partPath, drawingPath });
'''

# Every case starts from an empty session; the documents are disposable.
RESET = GUARD + "ctx.Sw.CloseAllDocuments(true); ctx.SetResult(ctx.Sw.GetDocumentCount());"

# Opens the saved drawing and then the part, or a new drawing that is never saved, and activates one of them.
ARRANGE = r'''
int errors = 0, warnings = 0;
var partPath = ctx.Params.GetString("part");
ModelDoc2 drawing;
if (ctx.Params.GetString("drawing") == "")
    drawing = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(10), 0, 0, 0) ?? throw new InvalidOperationException("No drawing template.");
else
    drawing = ctx.Sw.OpenDoc6(ctx.Params.GetString("drawing"), 3, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The drawing did not open ({errors}).");
var part = ctx.Sw.OpenDoc6(partPath, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The part did not open ({errors}).");
var active = ctx.Params.GetString("active") == "drawing" ? drawing : part;
ctx.Sw.ActivateDoc3(active.GetTitle(), true, 0, ref errors);
ctx.SetResult(new { drawing = drawing.GetTitle(), path = drawing.GetPathName(), active = ((ModelDoc2)ctx.Sw.ActiveDoc).GetTitle(), dirty = drawing.GetSaveFlag() });
'''

NOTE = r'''
var drawing = ctx.Document!;
_ = drawing.InsertNote("live check") ?? throw new InvalidOperationException("InsertNote added nothing.");
ctx.SetResult(drawing.GetSaveFlag());
'''

SAVE_DRAWING = r'''
int errors = 0, warnings = 0;
var drawing = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("drawing"));
var part = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("part"));
var whatsWrong = drawing.Extension.GetWhatsWrongCount();
var needsRebuild = drawing.Extension.NeedsRebuild2;
var saved = drawing.Save3(1, ref errors, ref warnings);
ctx.SetResult(new { saved, errors, drawingDirty = drawing.GetSaveFlag(), partDirty = part.GetSaveFlag(), whatsWrong, needsRebuild });
'''

DEPENDENCIES = r'''
var found = (object[])ctx.Sw.GetDocumentDependencies2(ctx.Params.GetString("copy"), false, false, false);
ctx.SetResult(found.OfType<string>().Where(item => item.Contains('\\')).ToArray());
'''

# Opens the drawing's live copy on its own and reads which part file its view shows, and that part's depth.
READ_DRAWING_COPY = GUARD + r'''
int errors = 0, warnings = 0;
var drawing = ctx.Sw.OpenDoc6(ctx.Params.GetString("copy"), 3, 3, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The copy did not open ({errors}).");
var model = ((View)((View)((DrawingDoc)drawing).GetFirstView()).GetNextView()).ReferencedDocument ?? throw new InvalidOperationException("The view's model is not loaded.");
var result = new { model = model.GetPathName(), depth = ((Dimension)model.Parameter("D1@Boss-Extrude1")).SystemValue };
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(result);
'''

STATE = r'''
var drawing = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("drawing"));
var view = (View)((View)((DrawingDoc)drawing).GetFirstView()).GetNextView();
ctx.SetResult(new { dirty = drawing.GetSaveFlag(), stamp = drawing.GetUpdateStamp(), position = (double[])view.Position });
'''

# One edit of a clean drawing, read at once and again after a rebuild, with the notices the drawing raised in between.
MEASURE = r'''
var drawing = ctx.Document!;
var events = (DrawingDoc)drawing;
var notices = new List<string>();
DDrawingDocEvents_ModifyNotifyEventHandler modify = () => { notices.Add("ModifyNotify"); return 0; };
DDrawingDocEvents_UndoPostNotifyEventHandler undo = () => { notices.Add("UndoPostNotify"); return 0; };
DDrawingDocEvents_RegenPostNotifyEventHandler regen = () => { notices.Add("RegenPostNotify"); return 0; };
DDrawingDocEvents_AddItemNotifyEventHandler added = (type, name) => { notices.Add("AddItemNotify " + name); return 0; };
events.ModifyNotify += modify; events.UndoPostNotify += undo; events.RegenPostNotify += regen; events.AddItemNotify += added;
try
{
    var view = (View)((View)events.GetFirstView()).GetNextView();
    object Read() => new { dirty = drawing.GetSaveFlag(), stamp = drawing.GetUpdateStamp(), position = (double[])view.Position, notices = notices.ToArray() };
    var before = Read();
    if (ctx.Params.GetString("edit") == "move")
    {
        var at = (double[])view.Position;
        view.Position = new[] { at[0] + 0.01, at[1] };
    }
    else
        _ = drawing.InsertNote("control") ?? throw new InvalidOperationException("InsertNote added nothing.");
    var after = Read();
    if (ctx.Params.GetString("rebuild") == "yes")
        drawing.EditRebuild3();
    ctx.SetResult(new { before, after, atEnd = Read() });
}
finally { events.ModifyNotify -= modify; events.UndoPostNotify -= undo; events.RegenPostNotify -= regen; events.AddItemNotify -= added; }
'''

CASES = ["noop", "dirty", "measure"]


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
        self.folder = rf"C:\SwAgentSpikes\drawing-live\{strftime('%Y%m%d-%H%M%S')}-{args.year}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.bridge = self.client = self.sw = self.awake = None
        self.stopping = True
        self.answered, self.results = [], {}

    def snippet(self, label, code, **arguments):
        attached = (self.call("sw_status").get("solidWorks") or {}).get("pid")
        require(attached == self.sw[0], "The bridge is not attached to the disposable SolidWorks", attached)
        return super().snippet(label, code, **arguments)

    def close(self):
        # Stop-Process only the process this run started: a process id can be reused after SolidWorks exits.
        if self.sw and not self.args.keep_solidworks:
            pid, ticks = self.sw
            started = ps(f"$p = Get-Process -Id {pid} -ErrorAction SilentlyContinue; if ($p) {{ $p.StartTime.ToUniversalTime().Ticks }}")
            if started != str(ticks):
                self.record("solidworks.alreadyGone", pid=pid, found=started)
                self.stopping, self.sw = True, None
        super().close()

    def ok(self, label, code, **arguments):
        result = self.snippet(label, code, **arguments)
        require(result.get("ok"), f"'{label}' failed", result)
        return result

    def arrange(self, part, drawing, active):
        self.ok("reset", RESET, params=dict(pid=self.sw[0]))
        return self.ok("arrange", ARRANGE, params=dict(part=part, drawing=drawing, active=active))["result"]


def same(a, b):
    return (a or "").lower() == (b or "").lower()


def run_noop(r, part, drawing):
    rows = {}
    for name, saved, targets, active in (("unsaved-bystander", "", [], "part"), ("saved-target", drawing, [drawing], "part"),
                                         ("saved-active", drawing, [], "drawing")):
        arranged = r.arrange(part, saved, active)
        result = r.snippet(f"no-op with a drawing open: {name}", "ctx.SetResult(1);", targets=targets)
        rows[name] = dict(ok=result.get("ok"), result=result.get("result"), arranged=arranged,
                          error=(result.get("error") or {}).get("message"), changeId=result.get("changeId"))
    r.results["noop"] = rows
    r.record("case", name="noop", rows=rows)
    require(all(row["ok"] and row["result"] == 1 for row in rows.values()), "A no-op with a drawing open failed", rows)


def run_dirty(r, part, drawing):
    r.arrange(part, drawing, "drawing")
    dimension = r.ok("find the part's dimension", s2.FIRST_DIMENSION, params=dict(path=part))["result"]
    dirtied = r.ok("dirty the part", s2.DIRTY, targets=[part], params=dict(dimension=dimension))["result"]
    noted = r.ok("dirty the drawing", NOTE, targets=[drawing])["result"]
    require(dirtied["dirty"] and noted is True, "The part and drawing are not both dirty", dict(part=dirtied, drawing=noted))
    part_before, drawing_before = r.sha(part), r.sha(drawing)
    result = r.ok("save the real dirty drawing without declaring it", SAVE_DRAWING, params=dict(drawing=drawing, part=part))
    live = (result.get("copies") or {}).get("live") or []
    drawing_row = next((row for row in live if same(row.get("path"), drawing)), {})
    part_row = next((row for row in live if same(row.get("path"), part)), {})
    copy, part_copy = drawing_row.get("copy"), part_row.get("copy")
    depends, opened, open_depends = [], {}, []
    if copy:
        # With the original part still loaded, SolidWorks answers with the loaded file of that name, so the copy is read
        # again after the originals are closed.
        open_depends = r.ok("the copy's references with the originals open", DEPENDENCIES, params=dict(copy=copy))["result"]
        r.ok("close the originals", RESET, params=dict(pid=r.sw[0]))
        depends = r.ok("the copy's references with nothing open", DEPENDENCIES, params=dict(copy=copy))["result"]
        opened = r.ok("open the drawing's live copy", READ_DRAWING_COPY, params=dict(copy=copy, pid=r.sw[0]))["result"]
    r.results["dirty"] = case = dict(
        job=result.get("result"), drawingCopy=copy, partCopy=part_copy, references=drawing_row.get("references"), copyDependsOn=depends,
        copyDependsOnWithOriginalsOpen=open_depends, openedCopy=opened, dirtyDepth=dirtied["after"],
        vetoed=result.get("vetoedSaves"), unobserved=(result.get("observation") or {}).get("unobservedDocuments"),
        recoveryLevel=(result.get("policy") or {}).get("recoveryLevel"), findings=result.get("findings"),
        healthChanges=result.get("healthChanges"), breaches=result.get("floorBreached"),
        diskUnchanged=[part_before == r.sha(part), drawing_before == r.sha(drawing)], changeId=result.get("changeId"))
    r.record("case", name="dirty", **case)
    job = case["job"] or {}
    require(copy and copy.upper().endswith(".SLDDRW") and part_copy, "A live copy is missing", case)
    require(any(item.get("repointed") and same(item.get("original"), part) and same(item.get("copy"), part_copy)
                for item in case["references"] or []) and any(same(path, part_copy) for path in depends),
            "The drawing's copy does not point at the part's copy", case)
    require(same(opened.get("model"), part_copy) and abs(opened.get("depth", 0) - case["dirtyDepth"]) < 1e-9,
            "The drawing's copy does not open with the part's unsaved state", case)
    require(any(row.get("call") == "save" and same(row.get("path"), drawing) for row in case["vetoed"] or [])
            and job.get("drawingDirty") and job.get("partDirty") and all(case["diskUnchanged"]),
            "The save of the real drawing was not vetoed", case)
    require(case["unobserved"] == [] and case["recoveryLevel"] == "unverified-copy" and not case["breaches"],
            "The job did not watch every document or keep its copies", case)


def run_measure(r, part, drawing):
    measured = {}
    for name, edit, rebuild in (("move", "move", "no"), ("moveRebuilt", "move", "yes"), ("note", "note", "no")):
        r.arrange(part, drawing, "drawing")
        result = r.ok(f"measure: {name}", MEASURE, targets=[drawing], params=dict(edit=edit, rebuild=rebuild))
        measured[name] = dict(result["result"], receiptChanged=(result.get("documents") or {}).get("changed"),
                              receiptDirtied=(result.get("documents") or {}).get("dirtied"), changeId=result.get("changeId"))
        if edit == "move":
            # What the next job does with a drawing whose only change is the moved view.
            disk_before = r.sha(drawing)
            after = r.ok(f"after {name}: save the drawing without declaring it", SAVE_DRAWING, params=dict(drawing=drawing, part=part))
            measured[name]["nextJob"] = dict(
                liveCopies=[row.get("path") for row in (after.get("copies") or {}).get("live") or []],
                vetoed=after.get("vetoedSaves"), savedToDisk=disk_before != r.sha(drawing), job=after.get("result"),
                recoveryLevel=(after.get("policy") or {}).get("recoveryLevel"), changeId=after.get("changeId"))
    r.results["measure"] = measured
    r.record("measurement", name="api-view-move", **measured)


def run_hand_drag(r, part, drawing):
    r.arrange(part, drawing, "drawing")
    before = r.ok("hand drag: before", STATE, params=dict(drawing=drawing))["result"]
    input("In the disposable SolidWorks, drag the drawing's view to another place (do not save), then press Enter. ")
    after = r.ok("hand drag: after", STATE, params=dict(drawing=drawing))["result"]
    r.results["handDrag"] = dict(before=before, after=after, moved=before["position"] != after["position"])
    r.record("measurement", name="hand-view-drag", **r.results["handDrag"])


RUNNERS = dict(noop=run_noop, dirty=run_dirty, measure=run_measure)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12drawing")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--hand-drag", action="store_true", help="Optional hand step: you drag a view when asked")
    parser.add_argument("--keep-awake", action="store_true", help="Hold the system and display on (turns a timed-out display on)")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    r = Run(args)
    failed = []
    try:
        if args.keep_awake:
            r.keep_awake()
        r.start_solidworks()
        status = r.start_bridge("auto")
        r.results["revision"] = status["solidWorks"]["revision"]
        # Its own folder: the job lists its output folder, which must not hold the evidence file being written.
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        built = r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)["result"]
        part, drawing = built
        for case in args.cases:
            try:
                RUNNERS[case](r, part, drawing)
            except Failed as error:
                failed.append(f"{case}: {error}")
                r.record("case.failed", name=case, error=str(error))
        if args.hand_drag:
            run_hand_drag(r, part, drawing)
        r.results["applicationErrors"] = r.application_errors()
        r.record("summary", passed=not failed, failed=failed, results=r.results)
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    if failed:
        raise SystemExit("FAILED: " + "; ".join(failed))
    print("PASSED (the measurement records values; read it in the evidence).")


if __name__ == "__main__":
    main()
