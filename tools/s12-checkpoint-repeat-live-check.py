#!/usr/bin/env python3
r"""Live check of the repeated assembly capture and the open-part export refusal (SPEC/12, SPEC/11 §6.5), through a Debug
test-instance bridge.

It starts its own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\checkpoint-repeat. It never touches
the installed SW-Agent, its data, or another SolidWorks.

Install the test instance once, from the Windows mirror of the branch (tools/s12-read-savings-tests.sh makes it):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\write-speed-reads\tools\dev-install.ps1 -Instance s12repeat -SkipTask

Then, from WSL:

  python3 tools/s12-checkpoint-repeat-live-check.py 2026
  python3 tools/s12-checkpoint-repeat-live-check.py 2024      (if that SolidWorks is installed)

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held.

Cases (each runs even when an earlier one fails):
  repeat  a freshly opened assembly: the write succeeds, reports checkpointRepeated, keeps one checkpoint folder and adds one
          component, once.
  dirty   the same with an unsaved component open in no window of its own, which is copied first and stays unsaved.
  large   the same on an assembly of --parts parts; prints the write's time against the job's 600 s limit.
  input   the same as repeat with the declared part closed: the worker opens it itself.
  spline  the STEP export of an open part with a spline is refused as not overridable; the same part, closed, exports.

A write that succeeds without a repeat shows nothing about it: the case ends unknown. Only all ok is PASSED.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import sys
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("flag", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, s2, ps, wsl = flag_check.drawing_check, flag_check.s2, flag_check.ps, flag_check.wsl

CASES = ["repeat", "dirty", "large", "input", "spline"]

BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
var count = ctx.Params.GetInt("parts");
string Path(string leaf) => System.IO.Path.Combine(folder, leaf);
ModelDoc2 Box(double width)
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, width, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    return part;
}
// Each saved document is closed: a window per part runs SolidWorks out of GDI objects long before the large assembly's count.
void Save(ModelDoc2 model, string leaf)
{
    if (!model.Extension.SaveAs3(Path(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    ctx.Sw.CloseDoc(model.GetTitle());
}
void Assemble(string leaf, string[] parts)
{
    // AddComponent5 needs each part loaded; loaded hidden, none gets a window.
    ctx.Sw.DocumentVisible(false, 1);
    try
    {
        foreach (var part in parts)
            _ = ctx.Sw.OpenDoc6(Path(part), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{part} did not open ({errors}).");
    }
    finally { ctx.Sw.DocumentVisible(true, 1); }
    var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
    for (var index = 0; index < parts.Length; index++)
        _ = ((AssemblyDoc)assembly).AddComponent5(Path(parts[index]), 0, "", false, "", 0.05 * index, 0, 0) ?? throw new InvalidOperationException("No component.");
    assembly.ForceRebuild3(false);
    Save(assembly, leaf);
    ctx.Sw.CloseAllDocuments(true);
}
Save(Box(0.04), "a.SLDPRT");
Save(Box(0.03), "extra.SLDPRT");
var many = Enumerable.Range(0, count).Select(index => $"p{index}.SLDPRT").ToArray();
for (var index = 0; index < count; index++)
    Save(Box(0.02 + 0.0005 * index), many[index]);
Assemble("one.SLDASM", new[] { "a.SLDPRT" });
Assemble("large.SLDASM", many);
var spline = Box(0.04);
spline.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
spline.SketchManager.InsertSketch(true);
_ = spline.SketchManager.CreateSpline2(new double[] { 0, 0.03, 0, 0.01, 0.04, 0, 0.02, 0.03, 0, 0.03, 0.035, 0 }, false)
    ?? throw new InvalidOperationException("No spline.");
spline.SketchManager.InsertSketch(true);
Save(spline, "spline.SLDPRT");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(1);
'''

# A declared part is inserted: the assembly route refuses an occurrence of a part the request does not declare.
INSERT = r'''
var assembly = (AssemblyDoc)ctx.Document!;
_ = assembly.AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.1, 0) ?? throw new InvalidOperationException("No component.");
ctx.SetResult(((object[])assembly.GetComponents(true)).Length);
'''
COUNT = 'ctx.SetResult(((object[])((AssemblyDoc)ctx.Sw.ActiveDoc).GetComponents(true)).Length);'
# Through the assembly, so that the part gets no window: an unsaved part with one is not copied before the edit.
DIRTY = r'''
var assembly = (AssemblyDoc)ctx.Sw.ActiveDoc;
var part = (ModelDoc2)((object[])assembly.GetComponents(true)).Cast<Component2>().First().GetModelDoc2();
part.Extension.get_CustomPropertyManager("").Add3("unsaved", 30, "yes", 1);
part.SetSaveFlag();
ctx.SetResult(part.GetSaveFlag());
'''
DIRTY_FLAG = 'ctx.SetResult(((ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"))).GetSaveFlag());'


class Run(flag_check.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("command-flag", "checkpoint-repeat")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def write(self, label, code, **arguments):
        """A checked write to its final report, and the seconds it took."""
        started = monotonic()
        result = self.checked(label, code, **arguments)
        while result.get("pending"):
            sleep(2)
            result = self.call("sw_change", timeout=600, id=result["id"])
        seconds = monotonic() - started
        self.record("written", label=label, seconds=round(seconds, 1), result=result)
        return result, seconds

    def checkpoint_folders(self, result):
        folder = Path(wsl(self.data)) / "backups" / str(result.get("changeId"))
        return [found for found in folder.rglob("checkpoint-*") if found.is_dir()]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12repeat")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--parts", type=int, default=60)
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = flag_check.take_lock()
    try:
        check(args)
    finally:
        release()


def check(args):
    r = Run(args)
    failed, unknown = [], []

    def expect(name, ok, evidence=None):
        """ok is True, False or "unknown"."""
        verdict = "unknown" if ok == "unknown" else "ok" if ok else "FAIL"
        r.record("case", name=name, verdict=verdict, evidence=None if verdict == "ok" else evidence)
        print(f"{verdict:7} {name}")
        if verdict != "ok":
            (unknown if verdict == "unknown" else failed).append(name)
            print(json.dumps(evidence, indent=1, default=str)[:4000])

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0], parts=args.parts), output=fixtures)

        def open_only(*leaves):
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            r.ok("open", flag_check.OPEN, params=dict(paths="|".join(fixtures + "\\" + leaf for leaf in leaves)))

        extra = fixtures + "\\extra.SLDPRT"

        def insert(name, leaf):
            return r.write(name, INSERT, targets=[r.describe(fixtures + "\\" + leaf), extra], params=dict(input=extra))

        def added(name, leaf, before, dirty=None):
            result, seconds = insert(name, leaf)
            repeated = result.get("checkpointRepeated")
            count = r.ok("count the components", COUNT)["result"]
            good = bool(result.get("ok")) and count == before + 1
            if dirty:
                # A successful edit drops the copies it did not need from the list, so the report says how many were made.
                copied = "componentCopies" in result and (result.get("componentCopyReport") or {}).get("made", 0) >= 1
                good = good and copied and r.ok("still unsaved", DIRTY_FLAG, params=dict(path=dirty))["result"] is True
            if good and repeated:
                good = len(r.checkpoint_folders(result)) == 1
            verdict = good if not good or repeated else "unknown"
            expect(name, verdict, dict(result=result, components=count, seconds=seconds))
            print(f"        {seconds:.1f} s of the 600 s limit; repeated: {json.dumps(repeated)}")
            if good and repeated:
                # The same kind of write again on the same open assembly, which needs no repeat: what the repeat costs.
                again, single = insert(name + "-single", leaf)
                print(f"        {single:.1f} s for the next write (ok {again.get('ok')}, repeated "
                      f"{bool(again.get('checkpointRepeated'))}); the repeated one took {seconds:.1f} s")

        def repeat():
            open_only("extra.SLDPRT", "a.SLDPRT", "one.SLDASM")
            added("repeat", "one.SLDASM", 1)

        def dirty():
            open_only("extra.SLDPRT", "one.SLDASM")
            r.ok("change the component's part", DIRTY)
            added("dirty", "one.SLDASM", 1, dirty=fixtures + "\\a.SLDPRT")

        def large():
            open_only("extra.SLDPRT", "large.SLDASM")
            added("large", "large.SLDASM", args.parts)

        def declared():
            open_only("a.SLDPRT", "one.SLDASM")
            added("input", "one.SLDASM", 1)

        def spline():
            part = fixtures + "\\spline.SLDPRT"

            def export(name, target):
                output = r.folder + "\\out-" + name
                ps(f"New-Item -ItemType Directory '{output}' | Out-Null")
                result, _ = r.write(name, flag_check.EXPORT, effects="writes-new-files", targets=[target],
                                    params=dict(fileName="spline.step"), output=output)
                return result

            open_only("spline.SLDPRT")
            refused = export("spline-open", r.describe(part))
            error = refused.get("error") or {}
            expect("spline: the open part's export is refused as not overridable",
                   not refused.get("ok") and error.get("ruleId") == "backup.checkpoint-unverifiable-geometry"
                   and error.get("overridable") is False and "Ask the user before saving" in str(error.get("message")), refused)
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            closed = export("spline-closed", part)
            expect("spline: the closed file exports", bool(closed.get("ok")), closed)

        cases = dict(repeat=repeat, dirty=dirty, large=large, input=declared, spline=spline)
        for case in args.cases:
            # One case's failure, or crash, must not stop the others.
            try:
                cases[case]()
            except Exception as error:  # noqa: BLE001
                expect(case, False, dict(error=repr(error)))
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    if failed:
        raise SystemExit("FAILED: " + ", ".join(failed) + ("; unknown: " + ", ".join(unknown) if unknown else ""))
    if unknown:
        raise SystemExit("UNKNOWN, not passed: " + ", ".join(unknown))
    print("PASSED")


if __name__ == "__main__":
    main()
