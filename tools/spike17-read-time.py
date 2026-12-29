#!/usr/bin/env python3
r"""Where the time of a read goes (docs/spikes/17-read-time.md). Measures, judges nothing, and changes no product code.

Starts its own disposable SolidWorks and a Debug test instance's bridge with SWAGENT_READ_STAGE_TRACE set, so the worker writes a
mark before each stage of a verified read. Each round makes the same reads twice: with CommandInProgress false, as the product
reads today, and held true from outside SW-Agent, as the write jobs' read sections hold it. Which goes first alternates, since other
programs load the PC. Values are compared between the two.

Disposable files only, under C:\SwAgentSpikes\read-time. Takes the measuring lock itself and refuses to start while it is held.

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\spike17\tools\dev-install.ps1 -Instance s17 -SkipTask
  python3 tools/spike17-read-time.py run 2026
  python3 tools/spike17-read-time.py report <run folder>...
"""

import argparse
import collections
from datetime import datetime, timezone
import importlib.util
import json
from pathlib import Path
import re
import signal
from statistics import median
import sys
from time import monotonic

_spec = importlib.util.spec_from_file_location("flag", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, ps, wsl = flag_check.drawing_check, flag_check.ps, flag_check.wsl
LIMIT = 16 * 60  # no new round after this; the hold is to stay under 20 minutes

BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
ModelDoc2 New(int template) => (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(template), 0, 0, 0) ?? throw new InvalidOperationException("No template.");
string At(string leaf) => System.IO.Path.Combine(folder, leaf);
void SaveAs(ModelDoc2 doc, string leaf) { if (!doc.Extension.SaveAs3(At(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors})."); }
foreach (var (leaf, features) in new[] { ("light.SLDPRT", 1), ("p1.SLDPRT", 1), ("p2.SLDPRT", 1), ("heavy.SLDPRT", 60) })
{
    var part = New(8);
    for (var index = 0; index < features; index++)
    {
        part.ClearSelection2(true);
        part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
        part.SketchManager.InsertSketch(true);
        part.SketchManager.CreateCornerRectangle(index * 0.03, 0, 0, index * 0.03 + 0.032, 0.02, 0);
        _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01 + index * 0.0001, 0, false, false, false, false, 0, 0, false,
            false, false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException($"Extrusion {index} failed.");
    }
    part.ClearSelection2(true);
    SaveAs(part, leaf);
}
foreach (var (leaf, component) in new[] { ("two.SLDASM", "p1.SLDPRT"), ("edit.SLDASM", "p2.SLDPRT") })
{
    var assembly = New(9);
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
ctx.SetResult(ctx.Sw.GetDocumentCount());
'''
DIRTY = r'''
foreach (var path in ctx.Params.GetString("paths").Split('|'))
{
    var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(path);
    ((Dimension)doc.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;
    _ = doc.EditRebuild3();
}
ctx.SetResult(((object[])ctx.Sw.GetDocuments()).Cast<ModelDoc2>().Count(doc => doc.GetSaveFlag()));
'''
# What agents' read scripts mostly do: walk the tree and read the dimensions.
WALK = r'''
var rows = new List<string>();
var clock = System.Diagnostics.Stopwatch.StartNew();
for (var feature = (Feature)ctx.Document!.FirstFeature(); feature != null; feature = (Feature)feature.GetNextFeature())
{
    rows.Add(feature.Name + "|" + feature.GetTypeName2());
    for (var shown = (DisplayDimension)feature.GetFirstDisplayDimension(); shown != null; shown = (DisplayDimension)feature.GetNextDisplayDimension(shown))
    {
        var dimension = (Dimension)shown.GetDimension();
        rows.Add(dimension.FullName + "=" + dimension.SystemValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
    }
}
ctx.SetResult(new { ms = clock.ElapsedMilliseconds, rows = rows.Count, text = string.Join(";", rows) });
'''


def now():
    return datetime.now(timezone.utc).replace(tzinfo=None).isoformat()


class Run(flag_check.Run):
    def environment(self):
        env = super().environment()
        if env is None:
            return None
        env["SWAGENT_READ_STAGE_TRACE"] = self.folder + r"\stages.jsonl"
        env["WSLENV"] += ":SWAGENT_READ_STAGE_TRACE"
        return env


def run(args):
    release = flag_check.take_lock()
    began = monotonic()
    try:
        measure(args, began)
    finally:
        release()
        print(f"Lock held {monotonic() - began:.0f} s")


def measure(args, began):
    r = Run(args)
    r.folder = r.folder.replace("command-flag", "read-time").replace("drawing-live", "read-time")
    fixtures = r.folder + r"\fixtures"
    ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
    r.evidence.close()
    r.evidence = open(wsl(r.folder) + "/evidence.jsonl", "a", encoding="utf-8")
    print(r.folder)

    def path(leaf):
        return fixtures + "\\" + leaf

    def script(code, target, verification):
        return lambda: r.call("sw_run_snippet", timeout=600, code=code, purpose="Spike 17: time a read.", effects="read-only",
                              targets=[path(target)], verification=verification)

    reads = {
        "verified, light part": script("ctx.SetResult(1);", "light.SLDPRT", "verified"),
        "verified, heavy part": script("ctx.SetResult(1);", "heavy.SLDPRT", "verified"),
        "observed, light part": script("ctx.SetResult(1);", "light.SLDPRT", "observed"),
        "observed, assembly": script("ctx.SetResult(1);", "two.SLDASM", "observed"),
        "observed, walk of the heavy part": script(WALK, "heavy.SLDPRT", "observed"),
        "sw_query 1": lambda: r.call("sw_query", timeout=600, code="1"),
    }

    def value(result):
        found = result.get("value", result.get("result"))
        return {key: found[key] for key in ("rows", "text")} if isinstance(found, dict) and "text" in found else found

    def rounds(case, documents, names, count):
        values = collections.defaultdict(set)
        for index in range(count + 1):  # the first is the warm-up: compiled and not counted
            for held in ((False, True) if index % 2 else (True, False)):
                if monotonic() - began > LIMIT:
                    print(f"{case}: stopped at the time limit in round {index}")
                    return
                if held:
                    r.flag("true")
                try:
                    for name in names:
                        started = now()
                        clock = monotonic()
                        result = reads[name]()
                        seconds = monotonic() - clock
                        inner = result.get("value")
                        values[name].add(json.dumps(value(result), sort_keys=True))
                        r.record("read", case=case, documents=documents, name=name, held=held, round=index, warm=index > 0, started=started,
                                 ended=now(), seconds=seconds, ok=result.get("ok"), verification=result.get("verification"),
                                 script=inner.get("ms") if isinstance(inner, dict) else None, findings=result.get("findings"),
                                 error=None if result.get("ok") else result)
                finally:
                    if held:
                        r.flag("false")
        for name, seen in values.items():
            print(f"  {case} / {name}: {'same value in both' if len(seen) == 1 else f'{len(seen)} DIFFERENT values'}")
        r.record("values", case=case, same={name: len(seen) == 1 for name, seen in values.items()})

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        r.ok("build", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)
        copies = [f"copy{index}.SLDPRT" for index in range(9)]
        ps(" ; ".join(f"Copy-Item -Force '{path('light.SLDPRT')}' '{path(leaf)}'" for leaf in copies))
        some = ["verified, light part", "verified, heavy part", "observed, light part", "observed, walk of the heavy part", "sw_query 1"]
        for case, leaves, names in (
                ("2 open", ["light.SLDPRT", "heavy.SLDPRT"], some),
                ("16 open", ["light.SLDPRT", *copies, "p1.SLDPRT", "p2.SLDPRT", "two.SLDASM", "edit.SLDASM", "one.SLDDRW", "heavy.SLDPRT"],
                 list(reads))):
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            opened = r.ok("open", OPEN, params=dict(paths="|".join(path(leaf) for leaf in leaves)))["result"]
            rounds(case, opened, names, args.rounds)
        # The owner's sessions: about one open document in seven unsaved.
        unsaved = [path(leaf) for leaf in ("copy0.SLDPRT", "heavy.SLDPRT")]
        count = r.ok("change", DIRTY, params=dict(paths="|".join(unsaved)), targets=unsaved)["result"]
        rounds(f"16 open, {count} unsaved", 16, ["verified, light part", "observed, light part"], args.rounds)
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
    finally:
        try:
            if r.sw and r.alive():
                r.clear()
        finally:
            r.close()
    report([wsl(r.folder)])


def stamp(text):
    return datetime.fromisoformat(re.sub(r"(\.\d{6})\d*Z?$", r"\1", text).rstrip("Z"))


GROUPS = (("scope.", "dependencies"), ("resolve", "dependencies"), ("inventory", "open list"), ("disk", "file watch"),
          ("notices", "notices"), ("ui.", "windows and selection"), ("baseline", "first look at each document"), ("callback", "script"),
          ("verify.compare", "second look at each document"), ("verify", "windows and selection"))


def group(stage):
    return next((name for prefix, name in GROUPS if stage.startswith(prefix)), stage)


def report(folders):
    for folder in folders:
        rows = [json.loads(line) for line in open(Path(folder) / "evidence.jsonl", encoding="utf-8")]
        reads = [row for row in rows if row["ev"] == "read" and row["warm"]]
        marks = []
        trace = Path(folder) / "stages.jsonl"
        if trace.exists():
            marks = [(stamp(mark["t"]), mark["stage"]) for mark in map(json.loads, open(trace, encoding="utf-8-sig"))]
        print(f"\n{Path(folder).name}: median seconds [least, most] of each read")
        table = collections.defaultdict(lambda: collections.defaultdict(list))
        for row in reads:
            table[row["case"], row["name"]][row["held"]].append(row)
        for (case, name), arms in table.items():
            line = []
            for held in (False, True):
                seconds = [row["seconds"] for row in arms[held]]
                if seconds:
                    inner = [row["script"] for row in arms[held] if row["script"] is not None]
                    line.append(f"{'held' if held else 'today'} {median(seconds):.2f} [{min(seconds):.2f}, {max(seconds):.2f}] n={len(seconds)}"
                                + (f" script {median(inner) / 1000:.2f}" if inner else "") + ("" if all(row["ok"] for row in arms[held]) else " NOT OK"))
            print(f"  {case:22} {name:34} " + "; ".join(line))
        for (case, name), arms in table.items():
            if not name.startswith("verified") or not marks:
                continue
            for held in (False, True):
                sums, detail, passes = collections.defaultdict(list), collections.defaultdict(list), []
                for index, row in enumerate(arms[held]):
                    inside = [mark for mark in marks if stamp(row["started"]) <= mark[0] <= stamp(row["ended"])]
                    if not inside:
                        continue
                    one, fine = collections.Counter(), collections.Counter()
                    for (at, stage), (then, _) in zip(inside, inside[1:]):
                        one[group(stage)] += (then - at).total_seconds()
                        fine[stage] += (then - at).total_seconds()
                    one["outside the worker's read"] = row["seconds"] - (inside[-1][0] - inside[0][0]).total_seconds()
                    for key, amount in one.items():
                        sums[key].append(amount)
                    for key, amount in fine.items():
                        detail[key].append(amount)
                    passes.append(sum(stage == "resolve.final" for _, stage in inside))
                if not sums:
                    continue
                print(f"  {case} / {name} / {'held' if held else 'today'}: comparison passes {sorted(set(passes))}")
                for title, found in (("", sums), ("stages: ", detail)):
                    print("     " + title + ", ".join(f"{key} {median(amounts):.3f}" for key, amounts in
                                                      sorted(found.items(), key=lambda item: -median(item[1])) if median(amounts) >= 0.005))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    one = commands.add_parser("run")
    one.add_argument("year", choices=sorted(flag_check.s2.SOLIDWORKS))
    one.add_argument("--instance", default="s17")
    one.add_argument("--rounds", type=int, default=5)
    one.add_argument("--keep-solidworks", action="store_true")
    two = commands.add_parser("report")
    two.add_argument("folders", nargs="+")
    args = parser.parse_args()
    if args.command == "report":
        return report(args.folders)
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    run(args)


if __name__ == "__main__":
    main()
