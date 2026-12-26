#!/usr/bin/env python3
r"""Which sketch values move across forced rebuilds, and whether SW-Agent's reading of the parts moves with them.

Through a Debug test-instance bridge. It starts its own disposable SolidWorks, generates disposable parts under
C:\SwAgentSpikes\assembly-reads, reads every sketch value raw from the API, and reads each part with SW-Agent's checkpoint
reader (test job cheapReads), before and after each of two forced rebuilds. It never touches the installed SW-Agent, its data,
or another SolidWorks, and it takes the measuring lock and releases only its own.

Install the test instance once, from the Windows mirror of the branch (Debug):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\fix-negative-zero\tools\dev-install.ps1 -Instance negzero -SkipTask

Then, from WSL, once per revision:

  python3 tools/signed-zero-live-check.py 2026 --wait-lock 60
  python3 tools/signed-zero-live-check.py 2024 --wait-lock 60
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import sys
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("assembly", Path(__file__).with_name("s12-assembly-reads-live-check.py"))
assembly = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(assembly)
savings, ps, require = assembly.savings, assembly.ps, assembly.require

FIXTURES = {
    "sheetmetal": assembly.PARTS["sheetmetal"],
    "equation": assembly.PARTS["equation"],
    "equationfront": assembly.PARTS["equation"].replace('"Top Plane"', '"Front Plane"').replace("equation.SLDPRT",
                                                                                            "equationfront.SLDPRT"),
    # Two bodies, sketched on the other two default planes.
    "multibody": r'''
var d = Part();
Sketch(d, () => _ = d.SketchManager.CreateCornerRectangle(-0.02, -0.02, 0, 0.02, 0.02, 0), "Top Plane");
_ = Boss(d, 0.01);
Sketch(d, () => _ = d.SketchManager.CreateCornerRectangle(0.05, 0.02, 0, 0.09, 0.05, 0), "Right Plane");
_ = Boss(d, 0.01);
ctx.SetResult(Done(d, "multibody.SLDPRT"));
''',
}

# Every number of every sketch of the open parts, as the API reports it, round-trip text so that -0 shows.
RAW = assembly.GUARD + r'''
var rows = new System.Collections.Generic.SortedDictionary<string, string>(StringComparer.Ordinal);
string Text(double value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
void Numbers(string key, object? values)
{
    if (values is double[] numbers) rows[key] = string.Join(" ", numbers.Select(Text));
}
void Point(string key, object? value)
{
    if (value is SketchPoint p) Numbers(key, new[] { p.X, p.Y, p.Z });
}
foreach (var doc in ((object[])ctx.Sw.GetDocuments()).Cast<ModelDoc2>())
{
    var queue = new System.Collections.Generic.Queue<Feature>();
    for (var f = (Feature)doc.FirstFeature(); f is not null; f = (Feature)f.GetNextFeature())
    {
        queue.Enqueue(f);
        for (var s = (Feature)f.GetFirstSubFeature(); s is not null; s = (Feature)s.GetNextSubFeature()) queue.Enqueue(s);
    }
    foreach (var f in queue)
    {
        var at = System.IO.Path.GetFileName(doc.GetPathName()) + "/" + f.Name;
        for (var shown = (DisplayDimension)f.GetFirstDisplayDimension(); shown is not null;
             shown = (DisplayDimension)f.GetNextDisplayDimension(shown))
        {
            var dimension = shown.GetDimension2(0);
            Numbers(at + "/dimension " + dimension.Name, new[] { dimension.SystemValue });
        }
        if (f.GetSpecificFeature2() is not Sketch sketch) continue;
        Numbers(at + "/transform", sketch.ModelToSketchTransform.ArrayData);
        var index = 0;
        foreach (var p in (sketch.GetSketchPoints2() as object[]) ?? Array.Empty<object>()) Point(at + "/point " + index++, p);
        index = 0;
        foreach (var item in (sketch.GetSketchSegments() as object[]) ?? Array.Empty<object>())
        {
            var key = at + "/segment " + index++;
            if (item is SketchArc arc)
            {
                Numbers(key + " radius", new[] { arc.GetRadius() });
                Point(key + " centre", arc.GetCenterPoint2());
            }
            if (item is not SketchSpline) continue;
            var curve = (Curve)((SketchSegment)item).GetCurve();
            double start, end;
            bool closed, periodic;
            curve.GetEndParams(out start, out end, out closed, out periodic);
            Numbers(key + " curve range", new[] { start, end });
            var data = curve.GetBCurveParams5(false, false, false, closed);
            object controls, knots;
            data.GetControlPoints(out controls);
            data.GetKnotPoints(out knots);
            Numbers(key + " control points", controls);
            Numbers(key + " knots", knots);
        }
    }
}
ctx.SetResult(System.Text.Json.JsonSerializer.Serialize(rows));
'''


def moved(before, after):
    for key in sorted(set(before) | set(after)):
        if before.get(key) == after.get(key):
            continue
        old, new = (before.get(key) or "").split(), (after.get(key) or "").split()
        if len(old) != len(new):
            yield f"{key}: {len(old)} values -> {len(new)}"
            continue
        for index, (left, right) in enumerate(zip(old, new)):
            if left != right:
                sign = "  (under the rows' 12 decimals)" if abs(float(left) - float(right)) < 5e-13 else ""
                yield f"{key} [{index}]: {left} -> {right}{sign}"


def run(r, folder):
    paths = [r.ok(name, assembly.COMMON + code, params=dict(folder=folder, pid=r.sw[0]), output=folder)["result"]
             for name, code in FIXTURES.items()]
    r.open(paths)
    readings = []
    for round_ in range(3):
        if round_:
            r.ok(f"forced rebuild {round_}", assembly.REBUILD, targets=paths, params=dict(pid=r.sw[0]))
        raw = r.ok(f"raw values {round_}", RAW, params=dict(pid=r.sw[0]))["result"]
        read = r.compare()
        readings.append((json.loads(raw), read))
    for round_ in (1, 2):
        (before, read_before), (after, read_after) = readings[round_ - 1], readings[round_]
        print(f"\nforced rebuild {round_}: values that moved", flush=True)
        lines = list(moved(before, after))
        print("\n".join("  " + line for line in lines) or "  none")
        r.record("moved", round=round_, lines=lines)
        print(f"forced rebuild {round_}: SW-Agent's reading of each part")
        for path, row in sorted(read_after.items()):
            old, new = (read_before.get(path) or {}).get("oneWalk") or {}, row.get("oneWalk") or {}
            same = old.get("oldHash") == new.get("oldHash")
            print(f"  {assembly.leaf(path)}: {'same' if same else 'MOVED'}" + ("" if old.get("oldHash") else " (unread)"))
            r.record("reading", round=round_, part=assembly.leaf(path), same=same, row=row)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(savings.s2.SOLIDWORKS))
    parser.add_argument("--instance", default="negzero")
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--wait-lock", type=float, default=0, help="Minutes to wait for the measuring lock")
    args = parser.parse_args()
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
            sleep(5)
    print(f"{strftime('%H:%M:%S')} took the measuring lock", flush=True)
    try:
        r = assembly.Run(args)
        try:
            r.start_solidworks()
            r.start_bridge("auto")
            folder = r.folder + r"\fixtures"
            ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
            run(r, folder)
            print(f"{strftime('%H:%M:%S')} done. Evidence: {r.folder}\\evidence.jsonl")
        finally:
            r.close()
    finally:
        release()
        print(f"{strftime('%H:%M:%S')} released the measuring lock", flush=True)


if __name__ == "__main__":
    main()
