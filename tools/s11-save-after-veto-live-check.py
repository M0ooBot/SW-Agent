#!/usr/bin/env python3
r"""Live check of the unrestricted receipt after a refused save (SPEC/11 §7.3 item 4), through a Debug test-instance bridge.

After SW-Agent has refused one save, SolidWorks writes later saves to the document's own file and reports them as copies
(docs/spikes/write-real-gap.md on write-speed-bench). The receipt is to list such a write as a save of the document, with its
disk copy holding the earlier file, and to say when SolidWorks still shows the document unsaved.

A run in which SolidWorks did not keep the document unsaved after the save shows nothing about that receipt: it ends NOT
REPRODUCED, never PASSED. It also makes a first save of an untitled part and a save-as, each after a refusal, says whether
SolidWorks kept those unsaved, and saves once more to show whether the session was still affected.

It starts its own disposable SolidWorks, builds two small parts under C:\SwAgentSpikes\save-after-veto and takes the
measuring lock. Install the test instance first, then from WSL:

  python3 tools/s11-save-after-veto-live-check.py 2026 --instance s12copy
  python3 tools/s11-save-after-veto-live-check.py 2024 --instance s12copy
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import sys

_spec = importlib.util.spec_from_file_location("flag", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, ps, wsl = flag_check.drawing_check, flag_check.ps, flag_check.wsl

BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
foreach (var leaf in new[] { "target.SLDPRT", "other.SLDPRT" })
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    var path = System.IO.Path.Combine(ctx.Params.GetString("folder"), leaf);
    if (!part.Extension.SaveAs3(path, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    ctx.Sw.CloseDoc(part.GetTitle());
}
'''
OPEN = r'''
int errors = 0, warnings = 0;
_ = ctx.Sw.OpenDoc6(ctx.Params.GetString("path"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"Not opened ({errors}).");
'''
FIND = 'var document = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));\n'
# A dimension: adding a custom property leaves the save flag as it was.
CHANGE = FIND + '((Dimension)document.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;\ndocument.EditRebuild3();\nctx.SetResult(document.GetSaveFlag());'
SAVE = FIND + 'int errors = 0, warnings = 0;\nctx.SetResult(document.Save3(1, ref errors, ref warnings));'
# A save that says what SolidWorks reported of it: the types of its notices, and the document's flag and path right after.
# ctx.Document is the declared target, which for an untitled part no path or title lookup finds.
HOOKED = r'''var document = ctx.Document!;
var seen = new System.Collections.Generic.List<int>();
var part = (PartDoc)document;
DPartDocEvents_FileSavePostNotifyEventHandler post = (int type, string file) => { seen.Add(type); return 0; };
part.FileSavePostNotify += post;
int errors = 0, warnings = 0;
var ok = __SAVE__;
var flag = document.GetSaveFlag();
var path = document.GetPathName();
part.FileSavePostNotify -= post;
ctx.SetResult(new { ok, flag, path, types = seen });
'''
# Without the hook: what the quirk steps save with, as in the two runs that first showed it.
PLAIN = r'''var document = ctx.Document!;
int errors = 0, warnings = 0;
var ok = document.Save3(1, ref errors, ref warnings);
ctx.SetResult(new { ok, flag = document.GetSaveFlag() });
'''
AND_CLOSE = PLAIN + 'ctx.Sw.CloseDoc(document.GetTitle());'
CHANGE_AND_CLOSE = PLAIN + '((Dimension)document.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;\ndocument.EditRebuild3();\nctx.Sw.CloseDoc(document.GetTitle());'
# Also without the hook, which may be what kept SolidWorks from leaving these unsaved: the flag right after tells.
AS = PLAIN.replace("document.Save3(1, ref errors, ref warnings)", 'document.Extension.SaveAs3(ctx.Params.GetString("to"), 0, 1, null, null, ref errors, ref warnings)').replace(
    "flag = document.GetSaveFlag() }", "flag = document.GetSaveFlag(), path = document.GetPathName() }")
COPY = HOOKED.replace("__SAVE__", 'document.Extension.SaveAs3(ctx.Params.GetString("to"), 0, 3, null, null, ref errors, ref warnings)')
NEW = r'''
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
    false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
ctx.SetResult(part.GetTitle());
'''


def check(args):
    r = flag_check.Run(args)
    r.folder = r.folder.replace("command-flag", "save-after-veto")
    ps(f"New-Item -ItemType Directory -Force '{r.folder}\\fixtures', '{r.folder}\\out' | Out-Null")
    r.evidence.close()
    r.evidence = open(wsl(r.folder) + "/evidence.jsonl", "a", encoding="utf-8")
    failed = []
    unshown = []

    def quirk(result):
        said = result.get("result") or {}
        return said.get("flag") is True

    def reproduced(name, result):
        said = result.get("result") or {}
        print(f"        {name}: still unsaved {said.get('flag')}")
        if quirk(result):
            return True
        r.record("case", name=name, verdict="not reproduced", evidence=result)
        print(f"NOTSHOWN {name}: not reproduced, SolidWorks did not keep the document unsaved")
        unshown.append(name)
        return False

    def expect(name, ok, evidence=None):
        r.record("case", name=name, verdict="ok" if ok else "FAIL", evidence=None if ok else evidence)
        print(f"{'ok' if ok else 'FAIL':7} {name}")
        if not ok:
            failed.append(name)
            print(json.dumps(evidence, indent=1, default=str)[:3000])

    def receipt(result):
        documents = result.get("documents") or {}
        return ([row.get("title") for row in documents.get("saved", [])], [row.get("title") for row in documents.get("wroteCopies", [])],
                result.get("warnings") or [])

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        folder = r.folder + r"\fixtures"
        r.ok("build", BUILD, params=dict(folder=folder, pid=r.sw[0]), output=folder)
        target, other = folder + r"\target.SLDPRT", folder + r"\other.SLDPRT"
        # The target last, so it is the active document: the save without targets is then not of the active one.
        for path in (other, target):
            r.ok("open", OPEN, params=dict(path=path))

        def change(path):
            changed = r.ok("change", CHANGE, params=dict(path=path), targets=[path])
            expect("the change left the document unsaved", changed.get("result") is True, changed)

        def save(label, code=PLAIN):
            before = r.sha(target)
            result = r.ok(label, code, params=dict(path=target), targets=[target])
            return result, before, r.sha(target)

        def row(result):
            return ((result.get("documents") or {}).get("saved") or [{}])[0]

        def disk_copy_holds(result, before):
            rows = (result.get("documents") or {}).get("saved", [])
            copy = (rows[0].get("earlierState") or {}).get("diskCopy") if rows else None
            return copy is not None and r.sha(copy) == before

        change(target)
        result, before, after = save("a declared save before any refused one")
        saved, copies, warnings = receipt(result)
        expect("control: saved, no copy, no warning", saved == ["target.SLDPRT"] and not copies and not warnings and before != after
               and disk_copy_holds(result, before), result)

        # Closed after the save: warned about only when the snippet changed the document in between.
        for label, code, changed in (("save, change and close", CHANGE_AND_CLOSE, True), ("save and close", AND_CLOSE, False)):
            change(target)
            result, _, _ = save(label + ", before any refused one", code)
            warnings = receipt(result)[2]
            expect(f"{label}: {'a' if changed else 'no'} warning of changes lost with the close",
                   any("after that save is lost" in line for line in warnings) == changed, result)
            r.ok("open again", OPEN, params=dict(path=target))

        # SolidWorks does not do it after every refusal: up to three, each followed by a declared save.
        for attempt in range(1, 4):
            if attempt > 1:
                r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
                for path in (other, target):
                    r.ok("open again", OPEN, params=dict(path=path))
            change(other)
            refused = r.ok("an undeclared save", SAVE, params=dict(path=other))
            expect("the undeclared save is refused", len(refused.get("vetoedSaves") or []) == 1, refused)
            # Reopened, as in tools/save-after-veto-probe.py: a document open since before the refusal saved normally.
            # The target alone, as the probe does; SolidWorks does it after some refusals and not others.
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            r.ok("open again", OPEN, params=dict(path=target))
            change(target)
            result, before, after = save("a declared save after the refused one")
            print(f"        refusal {attempt}: {result.get('result')}")
            if quirk(result):
                break
        saved, copies, warnings = receipt(result)
        print(f"        summary: {result.get('summary')}")
        if reproduced("a declared save after the refused one", result):
            expect("after a refusal: listed as saved, not as a copy", saved == ["target.SLDPRT"] and not copies and before != after, result)
            expect("after a refusal: the disk copy holds the earlier file", disk_copy_holds(result, before), result)
            expect("after a refusal: the receipt says it is still marked unsaved",
                   any("still marks the document as unsaved" in line for line in warnings), result)

        change(target)
        result, before, after = save("a save and close after the refused one", AND_CLOSE)
        saved, copies, warnings = receipt(result)
        closed = [item.get("title") for item in (result.get("documents") or {}).get("closed", [])]
        print(f"        save and close: saved {saved}, copies {copies}, warnings {warnings}")
        if reproduced("a save and close after the refused one", result):
            # SolidWorks reported this save as a copy, so no notice would follow a change: the warning is given either way.
            expect("save and close: listed as saved and closed, not as a copy, warning that a later change is lost",
                   closed == ["target.SLDPRT"] and saved == ["target.SLDPRT"] and not copies and len(warnings) == 1
                   and "after that save is lost" in warnings[0] and before != after, result)
            expect("save and close: the disk copy holds the earlier file", disk_copy_holds(result, before), result)

        out = r.folder + r"\out"
        title = r.ok("an untitled part", NEW)["result"]
        first = out + r"\first.SLDPRT"
        result = r.ok("the first save of an untitled part", AS, params=dict(path=title, to=first), targets=["doc:" + title], output=out)
        said = result.get("result") or {}
        saved, copies, warnings = receipt(result)
        print(f"        first save: still unsaved {said.get('flag')}, path after {said.get('path')!r}; "
              f"saved {saved}, savedAs {row(result).get('savedAs')}, copies {copies}")
        expect("first save of an untitled part: saved under its new name, not a copy",
               saved == [title] and not copies and str(row(result).get("savedAs")).lower() == first.lower()
               and bool(warnings) == (said.get("flag") is True), result)

        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        r.ok("open again", OPEN, params=dict(path=target))
        change(target)
        renamed = out + r"\renamed.SLDPRT"
        result = r.ok("a save-as", AS, params=dict(path=target, to=renamed), targets=[target], output=out)
        said = result.get("result") or {}
        saved, copies, warnings = receipt(result)
        moved = str(said.get("path")).lower() == renamed.lower()
        print(f"        save-as: still unsaved {said.get('flag')}, path after {said.get('path')!r}; "
              f"saved {saved}, savedAs {row(result).get('savedAs')}, copies {copies}")
        expect("save-as: saved under the new name if the document took it, else a copy",
               (saved == ["target.SLDPRT"] and not copies and str(row(result).get("savedAs")).lower() == renamed.lower()) if moved
               else (not saved and copies == ["target.SLDPRT"]), result)

        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        r.ok("open again", OPEN, params=dict(path=target))
        change(target)
        result, _, _ = save("a last save, to see that the session is still affected")
        reproduced("a last save after the first save and the save-as", result)
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        r.ok("open again", OPEN, params=dict(path=target))
        elsewhere = out + r"\copy.SLDPRT"
        result = r.ok("a copy to another path", COPY, params=dict(path=target, to=elsewhere), targets=[target], output=out)
        saved, copies, warnings = receipt(result)
        expect("a copy elsewhere stays a copy", not saved and copies == ["target.SLDPRT"] and not warnings, result)
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    return failed, unshown


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(flag_check.s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12copy")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = flag_check.take_lock()
    try:
        failed, unshown = check(args)
    finally:
        release()
    not_shown = "NOT REPRODUCED: " + ", ".join(unshown) if unshown else ""
    if failed:
        raise SystemExit("; ".join(filter(None, ["FAILED: " + ", ".join(failed), not_shown])))
    if not_shown:
        raise SystemExit(not_shown)
    print("PASSED")


if __name__ == "__main__":
    main()
