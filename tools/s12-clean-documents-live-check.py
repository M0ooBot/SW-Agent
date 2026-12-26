#!/usr/bin/env python3
r"""Live check of the clean-documents shadow (SPEC/12 "Clean documents"), through a Debug test-instance bridge.

It starts its own disposable SolidWorks and builds disposable files under C:\SwAgentSpikes\clean-documents. It never touches
the installed SW-Agent, its data, or another SolidWorks.

Install the test instance once, from a Windows mirror of the branch:

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\clean-documents\tools\dev-install.ps1 -Instance s12clean -SkipTask

Then, from WSL:

  python3 tools/s12-clean-documents-live-check.py 2026
  python3 tools/s12-clean-documents-live-check.py 2024      (if that SolidWorks is installed)

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held. --cases keeps a
hold short.

Cases (each runs even when an earlier one fails):
  off       with no setting file a write logs no shadow line.
  sizes     a checked edit at 1, 15 and 50 open documents: the write passes, the line counts them and shows no disagreement.
  assembly  a checked assembly edit among clean bystanders: the same.
  tamper    the snippet also changes a clean bystander, one way at a time: the rule must send that document to the full read
            (or agree with it), never disagree with it. Whether the write is refused is today's full read's verdict, recorded.

A case whose write fails for another reason, or that writes no line, ends FAIL.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import re
import signal
import sys
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("flag", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
drawing_check, s2, ps, wsl = flag_check.drawing_check, flag_check.s2, flag_check.ps, flag_check.wsl

CASES = ["off", "sizes", "assembly", "tamper"]
SIZES = [1, 15, 50]

# Each saved document is closed, so that the fixtures do not run SolidWorks out of GDI objects.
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
    Save(part, $"p{index}.SLDPRT");
}
ctx.Sw.DocumentVisible(false, 1);
try { _ = ctx.Sw.OpenDoc6(Path("p0.SLDPRT"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("p0 did not open."); }
finally { ctx.Sw.DocumentVisible(true, 1); }
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
_ = ((AssemblyDoc)assembly).AddComponent5(Path("p0.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
assembly.ForceRebuild3(false);
Save(assembly, "one.SLDASM");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(1);
'''

# The documents named in "hidden" are loaded without a window; those in "shown" get one, the last of them active.
OPEN = r'''
int errors = 0, warnings = 0;
void Open(string path)
{
    var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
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
INSERT = r'''
_ = ((AssemblyDoc)ctx.Document!).AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.1, 0) ?? throw new InvalidOperationException("No component.");
'''
OTHER = 'var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("other"));\n'
TAMPERS = {
    "property-add": '_ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1);',
    "property-delete": '_ = other.Extension.get_CustomPropertyManager("").Delete2("seed");',
    "feature-rename": '((Feature)((PartDoc)other).FeatureByName("Boss-Extrude1")).Name = "Renamed";',
    "dimension": '((Dimension)other.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;',
    "select": '_ = other.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);',
    "save-after-change": 'int e = 0, w = 0; _ = other.Extension.get_CustomPropertyManager("").Add3("tamper", 30, "x", 1); _ = other.Save3(1, ref e, ref w);',
    "reload": '_ = other.ReloadOrReplace(false, "", true);',
}
# Why the rule may send a changed document to the full read.
CAUGHT = ["notice", "stamp", "save-flag", "selection", "configuration", "visibility", "path", "open-set", "active-document"]


class Run(flag_check.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("command-flag", "clean-documents")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def setting(self, value):
        """Read once per worker, so the bridge is restarted."""
        self.stop_bridge()
        path = Path(wsl(self.data + r"\clean-documents.txt"))
        if value is None:
            path.unlink(missing_ok=True)
        else:
            path.write_text(value, encoding="ascii")
        self.start_bridge("auto")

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


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12clean")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--sizes", nargs="*", type=int, default=SIZES)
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
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        parts = max([2, *args.sizes]) if "sizes" in args.cases else 15
        r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0], parts=parts), output=fixtures)

        def part(index):
            return fixtures + f"\\p{index}.SLDPRT"

        def open_only(shown, hidden=()):
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            r.ok("open", OPEN, params=dict(shown="|".join(shown), hidden="|".join(hidden)))

        def edit(label, code=EDIT, **params):
            return r.write(label, code, targets=[r.describe(part(0))], params=params)

        def passed(name, result, lines, documents, seconds):
            line = lines[0] if len(lines) == 1 else ""
            good = bool(result.get("ok")) and counted(line, "documents") == documents and counted(line, "disagreements") == 0 \
                and (documents == 1 or counted(line, "would_skip") > 0)
            expect(name, good, dict(result=result, shadow=lines))
            print(f"        {seconds:.1f} s; {line.split(' route=')[-1]}")

        def off():
            r.setting(None)
            open_only([part(0)])
            result, seconds, lines = edit("off")
            expect("off: no shadow line", bool(result.get("ok")) and not lines, dict(result=result, shadow=lines))
            print(f"        {seconds:.1f} s")

        def sizes():
            for size in args.sizes:
                for value in (None, "shadow"):
                    r.setting(value)
                    open_only([part(0)], [part(index) for index in range(1, size)])
                    result, seconds, lines = edit(f"{size} documents {value or 'off'}")
                    if value:
                        passed(f"{size} documents", result, lines, size, seconds)
                    else:
                        print(f"        {size} documents with the shadow off: {seconds:.1f} s (ok {result.get('ok')})")

        def assembly():
            r.setting("shadow")
            assembly_path = fixtures + "\\one.SLDASM"
            open_only([part(1), assembly_path], [part(index) for index in range(2, 8)])
            result, seconds, lines = r.write("assembly", INSERT, targets=[r.describe(assembly_path), part(1)],
                                             params=dict(input=part(1)))
            # The assembly, its component, the declared part and six more.
            passed("assembly edit", result, lines, 9, seconds)

        def tamper():
            r.setting("shadow")
            for name, code in TAMPERS.items():
                try:
                    open_only([part(0)], [part(1)])
                    result, _, lines = edit(f"tamper {name}", OTHER + code + EDIT, other=part(1))
                    line = lines[0] if len(lines) == 1 else ""
                    fell = re.search(r"fell_back=\d+\(([^)]*)\)", line)
                    reasons = [item.split("=")[0] for item in fell.group(1).split(",")] if fell else []
                    # A tamper the write was never checked against (refused before any later read) shows nothing.
                    good = counted(line, "disagreements") == 0 and any(reason in CAUGHT for reason in reasons)
                    expect(f"tamper {name}", good, dict(result=result, shadow=lines))
                    print(f"        refused by the full read: {not result.get('ok')}; rule: {reasons}")
                except Exception as error:  # noqa: BLE001
                    expect(f"tamper {name}", False, dict(error=repr(error)))

        cases = dict(off=off, sizes=sizes, assembly=assembly, tamper=tamper)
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
        raise SystemExit("FAILED: " + ", ".join(failed))
    print("PASSED")


if __name__ == "__main__":
    main()
