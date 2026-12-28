#!/usr/bin/env python3
r"""Checked writes that change another open document's unit settings, and legitimate writes beside documents in other units.

It starts its own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\bystander-units. It never touches
the installed SW-Agent, its data, or another SolidWorks. Install the test instance once, from a Windows mirror of the branch:

  powershell.exe -ExecutionPolicy Bypass -File <mirror>\tools\dev-install.ps1 -Instance <name> -SkipTask -SkipWsl -SkipWindowsClaude -SkipWindowsCodex

Then, from WSL:

  python3 tools/s12-bystander-units-live-check.py 2026 --instance <name>                      (the fix: every change is refused)
  python3 tools/s12-bystander-units-live-check.py 2026 --instance <name> --expect accepted   (a build without it: reproduces)

The caller holds C:\SwAgentBuild\write-speed-measuring.lock.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import sys
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("flagcheck", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, s2, require, ps, wsl = flag_check.drawing_check, flag_check.s2, flag_check.require, flag_check.ps, flag_check.wsl

# Millimetres everywhere but inch.SLDPRT, which is in inches.
BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string At(string leaf) => System.IO.Path.Combine(folder, leaf);
ModelDoc2 New(int template) => (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(template), 0, 0, 0) ?? throw new InvalidOperationException("No template.");
void SaveAs(ModelDoc2 doc, string leaf)
{
    if (!doc.Extension.SaveAs3(At(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
}
void Units(ModelDoc2 doc, int system) => _ = doc.Extension.SetUserPreferenceInteger(263, 0, system);
foreach (var leaf in new[] { "p0", "p1", "p2", "inch" })
{
    var part = New(8);
    Units(part, leaf == "inch" ? 3 : 4);
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.02, 0.01, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false, false, false,
        true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    SaveAs(part, leaf + ".SLDPRT");
}
foreach (var (leaf, component) in new[] { ("two.SLDASM", "p1.SLDPRT"), ("edit.SLDASM", "p2.SLDPRT") })
{
    var assembly = New(9);
    Units(assembly, 4);
    _ = ((AssemblyDoc)assembly).AddComponent5(At(component), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
    assembly.ForceRebuild3(false);
    SaveAs(assembly, leaf);
}
var drawing = New(10);
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(At("p2.SLDPRT"), "*Front", 0.1, 0.1, 0) ?? throw new InvalidOperationException("No view.");
SaveAs(drawing, "one.SLDDRW");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(1);
'''

OPEN = r'''
int errors = 0, warnings = 0;
foreach (var path in ctx.Params.GetString("paths").Split('|'))
{
    var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : path.EndsWith(".SLDDRW", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
    _ = ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open ({errors}).");
    _ = ctx.Sw.ActivateDoc3(System.IO.Path.GetFileName(path), false, 0, ref errors);
}
'''
# The unit system and the length unit of the other document: neither its stamp nor its save flag moves.
CHANGE = r'''
var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("other"));
_ = other.Extension.SetUserPreferenceInteger((int)SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e.swUnitSystem, 0, 4);
if (!other.Extension.SetUserPreferenceInteger((int)SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e.swUnitsLinear, 0, 3))
    throw new InvalidOperationException("The unit was not set.");
'''
LENGTH_UNIT = r'''
var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
ctx.SetResult(new { unit = other.Extension.GetUserPreferenceInteger((int)SolidWorks.Interop.swconst.swUserPreferenceIntegerValue_e.swUnitsLinear, 0),
    dirty = other.GetSaveFlag(), stamp = other.GetUpdateStamp() });
'''
# Reading the unit settings of every open document, as the comparison does (DocumentUnits: 24 preferences), beside the nine it read
# first. The two take turns round by round, so that whatever else the PC does falls on both.
COST = r'''
int[] nine = { 263, 47, 49, 254, 51, 52, 258, 259, 260 };
int[] all = { 263, 47, 49, 254, 51, 52, 258, 259, 260, 261, 48, 50, 255, 256, 257, 262, 332, 333, 334, 335, 336, 337, 338, 522 };
var rows = new List<object>();
// The product's reads run with CommandInProgress set (SPEC/12, "reads"), so it is measured so, and without it beside.
foreach (var held in new[] { true, false })
{
    if (held) ctx.Sw.CommandInProgress = true;
    try
    {
        foreach (var item in (object[])ctx.Sw.GetDocuments())
        {
            var doc = (ModelDoc2)item;
            var samples = new[] { new List<double>(), new List<double>() };
            for (var round = 0; round < 14; round++)
            {
                var ids = round % 2 == 0 ? nine : all;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var extension = doc.Extension;
                foreach (var id in ids) _ = extension.GetUserPreferenceInteger(id, 0);
                samples[round % 2].Add(clock.Elapsed.TotalMilliseconds);
            }
            foreach (var list in samples) list.Sort();
            rows.Add(new { held, type = doc.GetType(), nine = samples[0][3], ms = samples[1][3] });
        }
    }
    finally { if (held) ctx.Sw.CommandInProgress = false; }
}
ctx.SetResult(rows);
'''
# The other settings of the units page: which can a change alter while the nine compared ones stay?
SETTINGS = r'''
int[] nine = { 263, 47, 49, 254, 51, 52, 258, 259, 260 };
int[] candidates = { 48, 50, 255, 256, 257, 261, 262, 332, 333, 334, 335, 336, 337, 338, 522 };
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var extension = doc.Extension;
var rows = new List<object>();
foreach (var system in new[] { 5, 4 })
{
    _ = extension.SetUserPreferenceInteger(263, 0, system);
    foreach (var id in candidates)
    {
        var before = nine.Select(key => extension.GetUserPreferenceInteger(key, 0)).ToArray();
        var was = extension.GetUserPreferenceInteger(id, 0);
        var alone = false;
        var at = was;
        foreach (var value in new[] { was + 1, was - 1, 0, 1, 2, 3, 4, 8, 16 })
        {
            if (value == was || value < 0) continue;
            _ = extension.SetUserPreferenceInteger(id, 0, value);
            at = extension.GetUserPreferenceInteger(id, 0);
            var same = before.SequenceEqual(nine.Select(key => extension.GetUserPreferenceInteger(key, 0)));
            if (at != was && same) { alone = true; break; }
            _ = extension.SetUserPreferenceInteger(263, 0, system);
        }
        rows.Add(new { system, id, was, now = at, alone });
        _ = extension.SetUserPreferenceInteger(id, 0, was);
        _ = extension.SetUserPreferenceInteger(263, 0, system);
    }
}
ctx.SetResult(rows);
'''
EDIT = r'''
var depth = (Dimension)ctx.Document!.Parameter("D1@Boss-Extrude1");
depth.SetSystemValue3(depth.SystemValue + 0.001, 1, null);
'''
PROPERTY = '_ = ctx.Document!.Extension.get_CustomPropertyManager("").Add3("edited", 30, "x", 1);'
INSERT = r'''
_ = ((AssemblyDoc)ctx.Document!).AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.1, 0) ?? throw new InvalidOperationException("No component.");
'''
BOX = r'''
var part = ctx.Document!;
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0, false, false, false, false, 0, 0, false, false,
    false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
'''
NEW_PART = flag_check.NEW_PART
EXPORT = flag_check.EXPORT
CLOSED_INPUT = "Continuous saved-file observation ended without a verified change"
FIRST_SAVE = flag_check.FIRST_SAVE


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12units")
    parser.add_argument("--expect", choices=["refused", "accepted"], default="refused")
    parser.add_argument("--cases", nargs="*", choices=["changes", "legit", "cost", "query", "settings"],
                        default=["changes", "legit", "cost"])
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--build", default="not said", help="the commit the test instance was built from, written into the evidence")
    parser.add_argument("--beside", default="", help="what else loads the PC, written into the evidence")
    args = parser.parse_args()
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    r = flag_check.Run(args)
    r.folder = r.folder.replace("command-flag", "bystander-units")
    ps(f"New-Item -ItemType Directory -Force '{r.folder}' | Out-Null")
    failed, unshown = [], []

    def report(name, ok, evidence=None):
        r.record("case", name=name, ok=ok, evidence=evidence)
        print(f"{'ok' if ok else 'FAIL':4} {name}", flush=True)
        if not ok:
            failed.append(name)
            print("     ", str(evidence)[:1500], flush=True)

    fixtures = r.folder + r"\fixtures"
    work = r.folder + r"\work"

    def path(leaf):
        return work + "\\" + leaf

    def fresh(*leaves):
        """Closes everything, restores the files and opens the given ones; the last is active."""
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        ps(f"Copy-Item -Force '{fixtures}\\*' '{work}'")
        r.ok("open", OPEN, params=dict(paths="|".join(path(leaf) for leaf in leaves)))

    rounds = iter(range(1000))

    def empty_folder():
        folder = r.folder + f"\\out-{next(rounds)}"
        ps(f"New-Item -ItemType Directory '{folder}' | Out-Null")
        return folder

    def write(label, code, effects="edits-open-document", targets=(), params=None, new_document=None, output=None):
        arguments = dict(code=code, purpose=f"SPEC/12 bystander units: {label}.", effects=effects, targets=list(targets),
                         params=params or {}, writeContract="agent-v1", recoveryPolicy="agent-managed")
        if new_document:
            arguments["newDocument"] = new_document
        if output:
            arguments["outputFolder"] = output
        result = r.call("sw_run_snippet", timeout=600, **arguments)
        while result.get("pending"):
            sleep(2)
            result = r.call("sw_change", timeout=600, id=result["id"])
        r.record("written", label=label, result=result)
        return result

    def unit(full):
        return r.ok("read the unit", LENGTH_UNIT, params=dict(path=full))["result"]

    # Each write: (name, documents open beside what it needs, how to make it with extra code and params).
    def live_edit(extra="", params=None):
        return write("edit p0", extra + EDIT, targets=[r.describe(path("p0.SLDPRT"))], params=params)

    def loaded_edit(extra="", params=None):
        return write("edit p1, which two.SLDASM loads", extra + EDIT, targets=[r.describe(path("p1.SLDPRT"))], params=params)

    def assembly_edit(extra="", params=None):
        return write("edit edit.SLDASM", extra + PROPERTY, targets=[r.describe(path("edit.SLDASM"))], params=params)

    def create_part(extra="", params=None):
        return write("create a part", extra + BOX, new_document="part", params=params)

    def export(extra="", params=None):
        return write("export p0", extra + EXPORT, effects="writes-new-files", targets=[r.describe(path("p0.SLDPRT"))],
                     params=dict(params or {}, fileName="p0.step"), output=empty_folder())

    def first_save(title):
        def attempt(extra="", params=None):
            return write("first save", extra + FIRST_SAVE, effects="writes-new-files", targets=[r.describe("doc:" + title)],
                         params=dict(params or {}, title=title, fileName=f"first{next(rounds)}.SLDPRT"), output=empty_folder())
        return attempt

    def changes():
        # (name, files to open with the target last, the bystander whose units change, the write)
        cases = [
            ("edit: a part bystander", ["p1.SLDPRT", "p0.SLDPRT"], "p1.SLDPRT", live_edit),
            ("edit: an assembly bystander", ["two.SLDASM", "p0.SLDPRT"], "two.SLDASM", live_edit),
            ("edit: a drawing bystander", ["one.SLDDRW", "p0.SLDPRT"], "one.SLDDRW", live_edit),
            ("loaded part: the assembly that loads it", ["two.SLDASM", "p1.SLDPRT"], "two.SLDASM", loaded_edit),
            ("assembly edit: a part it does not load", ["p1.SLDPRT", "edit.SLDASM"], "p1.SLDPRT", assembly_edit),
            ("part creation: a part bystander", ["p1.SLDPRT"], "p1.SLDPRT", create_part),
            ("export: a part bystander", ["p1.SLDPRT", "p0.SLDPRT"], "p1.SLDPRT", export),
            ("first save: a part bystander", ["p1.SLDPRT"], "p1.SLDPRT", None),
        ]
        for name, files, other, attempt in cases:
            try:
                fresh(*files)
                if attempt is None:
                    attempt = first_save(r.ok("a new part", NEW_PART)["result"])
                before = unit(path(other))
                result = attempt(CHANGE, dict(other=path(other)))
                after = unit(path(other))
                said = result.get("error") or {}
                # The stamp and save flag stay, except on the assembly that loads an edited part: the edit's rebuild moves them.
                changed = before["unit"] != after["unit"] and (
                    name.startswith("loaded part") or (before["stamp"], before["dirty"]) == (after["stamp"], after["dirty"]))
                if args.expect == "accepted":
                    ok = changed and bool(result.get("ok"))
                else:
                    # The refusal quotes the document's title, a drawing's with its sheet; an export's names it in its findings.
                    ok = changed and not result.get("ok") and f"'{Path(other).stem.lower()}" in json.dumps(result).lower()
                report(f"{name}: {args.expect}", ok, dict(before=before, after=after, result=result) if not ok else said.get("message"))
            except Exception as error:  # noqa: BLE001 - one case's setup must not skip the others
                report(f"{name}: {args.expect}", False, repr(error))

    def legit():
        """Beside documents in other units, and with inputs in other units: nothing is refused."""
        cases = [
            ("edit beside inches, a drawing and an assembly", ["inch.SLDPRT", "one.SLDDRW", "two.SLDASM", "p0.SLDPRT"], live_edit),
            ("loaded part edit", ["inch.SLDPRT", "two.SLDASM", "p1.SLDPRT"], loaded_edit),
            ("assembly edit inserting a part in inches", ["p1.SLDPRT", "edit.SLDASM"],
             lambda: write("insert", INSERT, targets=[r.describe(path("edit.SLDASM")), path("inch.SLDPRT")],
                           params=dict(input=path("inch.SLDPRT")))),
            ("assembly edit inserting a part in millimetres", ["edit.SLDASM"],
             lambda: write("insert mm", INSERT, targets=[r.describe(path("edit.SLDASM")), path("p1.SLDPRT")],
                           params=dict(input=path("p1.SLDPRT")))),
            ("assembly edit inserting an open part in inches", ["inch.SLDPRT", "edit.SLDASM"],
             lambda: write("insert open", INSERT, targets=[r.describe(path("edit.SLDASM")), path("inch.SLDPRT")],
                           params=dict(input=path("inch.SLDPRT")))),
            ("assembly creation from a part in inches", ["inch.SLDPRT", "p1.SLDPRT"],
             lambda: write("create an assembly", INSERT, new_document="assembly", targets=[path("inch.SLDPRT")],
                           params=dict(input=path("inch.SLDPRT")))),
            ("part creation beside inches", ["inch.SLDPRT", "two.SLDASM"], create_part),
            ("export beside inches", ["inch.SLDPRT", "p0.SLDPRT"], export),
            ("first save beside inches", ["inch.SLDPRT", "two.SLDASM"], None),
        ]
        for rule in (None, "on"):
            if rule is not None:
                r.stop_bridge()
                Path(wsl(r.data + r"\clean-documents.txt")).write_text(rule, encoding="ascii")
                r.start_bridge("auto")
            for name, files, attempt in cases:
                try:
                    fresh(*files)
                    if attempt is None:
                        attempt = first_save(r.ok("a new part", NEW_PART)["result"])
                    result = attempt()
                    said = str((result.get("error") or {}).get("message"))
                    # The closed input's own refusal, which the unfixed build gives too: nothing is shown until it is fixed.
                    if name.startswith("assembly edit inserting a part ") and not result.get("ok") and CLOSED_INPUT in said:
                        r.record("case", name=name, ok=None, evidence=result)
                        print(f"nothing shown  legitimate, rule {rule or 'off'}: {name}: {said}", flush=True)
                        unshown.append(name)
                        continue
                    report(f"legitimate, rule {rule or 'off'}: {name}", bool(result.get("ok")), result)
                except Exception as error:  # noqa: BLE001
                    report(f"legitimate, rule {rule or 'off'}: {name}", False, repr(error))
        r.stop_bridge()
        Path(wsl(r.data + r"\clean-documents.txt")).unlink(missing_ok=True)
        r.start_bridge("auto")

    def open_many():
        """Fifteen open documents and one more, of every type the read covers; returns one part among them."""
        copies = [f"copy{index}.SLDPRT" for index in range(10)]
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        ps(f"Copy-Item -Force '{fixtures}\\*' '{work}'")
        ps(" ; ".join(f"Copy-Item -Force '{fixtures}\\p0.SLDPRT' '{work}\\{leaf}'" for leaf in copies))
        r.ok("open", OPEN, params=dict(paths="|".join(path(leaf) for leaf in
                                                       [*copies, "p1.SLDPRT", "inch.SLDPRT", "two.SLDASM", "edit.SLDASM", "one.SLDDRW"])))
        return path("p1.SLDPRT")

    def query():
        """A trivial verified query with 15 documents open, timed as the client sees it."""
        target = open_many()
        seconds = []
        for _ in range(16):
            started = monotonic()
            result = r.call("sw_run_snippet", timeout=600, code="ctx.SetResult(1);", purpose="Time a trivial verified read.",
                            effects="read-only", targets=[target], verification="verified")
            seconds.append(monotonic() - started)
            if not result.get("ok"):
                report("query", False, result)
                return
        r.record("query", build=args.build, beside=args.beside, documents=16, seconds=seconds, result=result)
        timed = sorted(seconds[1:])
        print(f"query (build {args.build}, {args.beside or 'idle'}, 16 documents): median {timed[len(timed) // 2]:.3f} s, least {timed[0]:.3f} s, most {timed[-1]:.3f} s of {len(timed)}; "
              f"verification {result.get('verification')}")

    def settings():
        fresh("p0.SLDPRT")
        rows = r.ok("which other settings change alone", SETTINGS, params=dict(path=path("p0.SLDPRT")))["result"]
        r.record("settings", rows=rows)
        for system in (5, 4):
            print(f"settings, unit system {system}: change alone "
                  f"{[row['id'] for row in rows if row['system'] == system and row['alone']]}, not "
                  f"{[row['id'] for row in rows if row['system'] == system and not row['alone']]}")

    def cost():
        open_many()
        rows = r.ok("time the unit read", COST)["result"]
        for held in (True, False):
            of = [row for row in rows if row["held"] == held]
            for kind, label in ((1, "part"), (2, "assembly"), (3, "drawing")):
                values = sorted(row["ms"] for row in of if row["type"] == kind)
                print(f"cost held={held} {label}: {len(values)} documents, median {values[len(values) // 2]:.2f} ms, most {values[-1]:.2f} ms")
            total = sum(row["ms"] for row in of)
            first = sum(row["nine"] for row in of)
            r.record("cost", held=held, build=args.build, beside=args.beside, rows=of)
            print(f"cost held={held} (build {args.build}, {args.beside or 'idle'}): {len(of)} documents, 24 settings {total:.1f} ms "
                  f"in all, 9 settings {first:.1f} ms")
            if held:
                report(f"cost held={held}: {len(of)} documents, {total:.1f} ms in all, under 20 ms each",
                       max(row["ms"] for row in of) < 20, of)
            else:
                # The product never reads so (the session capture holds the flag): reported, with no limit.
                pass

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        ps(f"New-Item -ItemType Directory -Force '{fixtures}','{work}' | Out-Null")
        r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)
        for name, case in (("changes", changes), ("legit", legit), ("cost", cost), ("query", query), ("settings", settings)):
            if name in args.cases:
                case()
    finally:
        try:
            r.close()
        finally:
            print("evidence", Path(r.evidence.name).parent)
    print(f"FAILED: {len(failed)}" if failed else "INCOMPLETE: nothing shown: " + ", ".join(sorted(set(unshown))) if unshown
          else "PASSED")
    sys.exit(1 if failed or unshown else 0)


if __name__ == "__main__":
    main()
