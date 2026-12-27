"""The full fixture build of spike 14, sent as one sw_run_snippet through an installed SW-Agent test instance.

    python3 spikes/Spike14.CloseCrash/agent.py --instance s14crash --sessions 5 --cycles 3 [--no-mate] [--no-drawing]

Sessions are started and ended by the acceptance harness.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import shutil
import signal
import subprocess
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("drawing", Path(__file__).resolve().parents[2] / "tools" / "s12-drawing-live-check.py")
drawing_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(drawing_check)
s2, ps, wsl = drawing_check.s2, drawing_check.ps, drawing_check.wsl

# The build of tools/s12-clean-documents-live-check.py, with the mate and the drawing optional.
BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
var withMate = ctx.Params.GetInt("mate") == 1;
var withDrawing = ctx.Params.GetInt("drawing") == 1;
string In(string leaf) => System.IO.Path.Combine(folder, leaf);
ModelDoc2 New(int preference, int paper = 0, double width = 0, double height = 0) =>
    (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(preference), paper, width, height) ?? throw new InvalidOperationException("No template.");
void SaveAs(ModelDoc2 model, string leaf, int options = 1)
{
    if (!model.Extension.SaveAs3(In(leaf), 0, options, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
}
void Save(ModelDoc2 model, string leaf) { SaveAs(model, leaf); ctx.Sw.CloseDoc(model.GetTitle()); }
void Hidden(int type, params string[] leaves)
{
    ctx.Sw.DocumentVisible(false, type);
    try
    {
        foreach (var leaf in leaves)
            _ = ctx.Sw.OpenDoc6(In(leaf), type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{leaf} did not open.");
    }
    finally { ctx.Sw.DocumentVisible(true, type); }
}
for (var index = 0; index < ctx.Params.GetInt("parts"); index++)
{
    var part = New(8);
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.02 + 0.0005 * index, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    _ = part.Extension.get_CustomPropertyManager("").Add3("seed", 30, "1", 1);
    if (index == 1)
    {
        _ = part.Extension.get_CustomPropertyManager("").Add3("changed", 30, "1", 1);
        SaveAs(part, "p1-changed.SLDPRT", 3);
        _ = part.Extension.get_CustomPropertyManager("").Delete2("changed");
    }
    Save(part, $"p{index}.SLDPRT");
}
foreach (var (leaf, component) in new[] { ("one.SLDASM", "p0.SLDPRT"), ("two.SLDASM", "p1.SLDPRT") })
{
    ModelDoc2 assembly;
    if (component == "p0.SLDPRT") { Hidden(1, component); assembly = New(9); }
    else { assembly = New(9); Hidden(1, component); }
    _ = ((AssemblyDoc)assembly).AddComponent5(In(component), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
    assembly.ForceRebuild3(false);
    Save(assembly, leaf);
}
var drawing = New(10, 12, 0.297, 0.21);
_ = ((DrawingDoc)drawing).CreateDrawViewFromModelView3(In("p1.SLDPRT"), "*Front", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
Save(drawing, "one.SLDDRW");

var mated = New(9);
var title = mated.GetTitle();
Hidden(1, "p2.SLDPRT", "p3.SLDPRT");
ctx.Sw.ActivateDoc3(title, false, 0, ref errors);
var holder = (AssemblyDoc)mated;
_ = holder.AddComponent5(In("p2.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
var second = (Component2)(holder.AddComponent5(In("p3.SLDPRT"), 0, "", false, "", 0, 0, 0.1) ?? throw new InvalidOperationException("No component."));
mated.ClearSelection2(true);
if (withMate)
{
    var picked = mated.Extension.SelectByID2("Front Plane@" + second.Name2 + "@" + System.IO.Path.GetFileNameWithoutExtension(title), "PLANE", 0, 0, 0, false, 1, null, 0)
        && mated.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, true, 1, null, 0);
    if (!picked || holder.AddMate5(5, 0, false, 0.05, 0.05, 0.05, 0, 0, 0, 0, 0, false, false, 0, out _) is null) throw new InvalidOperationException("No distance mate.");
    mated.ClearSelection2(true);
}
mated.ForceRebuild3(false);
SaveAs(mated, "mated.SLDASM");
if (withDrawing)
{
    var sheet = New(10, 12, 0.297, 0.21);
    _ = ((DrawingDoc)sheet).CreateDrawViewFromModelView3(In("mated.SLDASM"), "*Right", 0.12, 0.1, 0) ?? throw new InvalidOperationException("No view.");
    _ = ((DrawingDoc)sheet).InsertModelAnnotations3(0, 32776, true, false, true, true);
    Save(sheet, "mated.SLDDRW");
}
ctx.Sw.CloseDoc(mated.GetTitle());

Hidden(1, "p5.SLDPRT");
var derived = New(8);
_ = ((PartDoc)derived).InsertPart3(In("p5.SLDPRT"), 1, "Default") ?? throw new InvalidOperationException("The base part was not inserted.");
_ = derived.Extension.get_CustomPropertyManager("").Add3("mass", 30, "\"SW-Mass\"", 1);
derived.ForceRebuild3(false);
Save(derived, "derived.SLDPRT");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(1);
'''


def session(args, number):
    run = drawing_check.Run(argparse.Namespace(year=args.year, instance=args.instance, keep_solidworks=False))
    variant = dict(mate=int(not args.no_mate), drawing=int(not args.no_drawing))
    result = {"session": number, "variant": variant, "done": 0, "gone": None,
              "build": "minimal (driver, out of process)" if args.external else "full fixture build as one snippet"}
    try:
        run.start_solidworks()
        diag = args.diag.split(";")[(number - 1) % len(args.diag.split(";"))] if args.diag else None
        if diag is not None:
            base = run.environment
            # Read by a locally patched worker only (not committed): which parts of a write job it leaves out.
            run.environment = lambda: dict(base(), SWAGENT_DIAG=diag, WSLENV=base()["WSLENV"] + ":SWAGENT_DIAG")
            result["diag"] = diag
            shutil.copy(args.diff, wsl(run.folder) + "/worker-diag.diff")
        run.start_bridge("auto")
        if args.external:
            # SW-Agent attached and idle; the build is the driver's own, out of process.
            output = subprocess.run([wsl(args.external), "--pid", str(run.sw[0]), "--work", run.folder + r"\work", "--cycles",
                                     str(args.cycles), "--settle-ms", "3000"], capture_output=True, text=True, timeout=1200)
            Path(wsl(run.folder) + "/driver.jsonl").write_text(output.stdout + output.stderr, encoding="utf-8")
            if output.returncode == 2:
                raise SystemExit(f"The driver refused its options: {output.stderr.strip()}")
            result["done"] = output.stdout.count('"cycle.survived"')
            result["sequence"] = next((json.loads(line) for line in output.stdout.splitlines() if '"ev":"sequence"' in line), None)
            result.update(gone=not run.alive(), exit=output.returncode, pid=run.sw[0],
                          attached=(run.call("sw_status").get("solidWorks") or {}).get("pid") == run.sw[0])
        for cycle in range(1, 1 if args.external else args.cycles + 1):
            folder = run.folder + rf"\fixtures{cycle}"
            ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
            try:
                built = run.snippet("build", BUILD, params=dict(folder=folder, pid=run.sw[0], parts=8, **variant), output=folder)
                ok = built.get("ok")
                if not ok:
                    result["error"] = str(built.get("error"))[:600]
            except Exception as error:  # noqa: BLE001 - a fault shows as a failed call; whether it is gone decides
                ok, result["error"] = False, str(error)[:600]
            sleep(3)
            result["gone"] = not run.alive()
            if result["gone"] or not ok:
                break
            result["done"] = cycle
        result["pid"] = run.sw[0]
    finally:
        try:
            run.close()
        finally:
            result["crash"] = getattr(run, "crash", None)
            result["folder"] = run.folder
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--year", choices=sorted(s2.SOLIDWORKS), default="2024")
    parser.add_argument("--instance", default="s14crash")
    parser.add_argument("--sessions", type=int, default=1)
    parser.add_argument("--cycles", type=int, default=3)
    parser.add_argument("--minutes", type=float, default=22, help="no session is started after this long")
    parser.add_argument("--no-mate", action="store_true")
    parser.add_argument("--no-drawing", action="store_true")
    parser.add_argument("--summary", default=None)
    parser.add_argument("--diag", default=None, help="arms, ';'-separated, one per session in turn (needs a patched worker)")
    parser.add_argument("--diff", default=None, help="the worker patch, copied into each run folder")
    parser.add_argument("--external", default=None, help="Spike14.CloseCrash.exe: it builds, SW-Agent only attached")
    args = parser.parse_args()
    signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    began = monotonic()
    for number in range(1, args.sessions + 1):
        if monotonic() - began > args.minutes * 60:
            break
        line = json.dumps(session(args, number))
        print("SESSION " + line, flush=True)
        if args.summary:
            with open(args.summary, "a", encoding="utf-8") as out:
                out.write(line + "\n")


if __name__ == "__main__":
    main()
