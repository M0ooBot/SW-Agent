#!/usr/bin/env python3
r"""Live check of the counted CommandInProgress flag (SPEC/12 "The flag is counted"), through a Debug test-instance bridge.

It starts its own disposable SolidWorks, builds disposable files under C:\SwAgentSpikes\command-flag, and reads and sets the
flag from outside SW-Agent through the running object table. It never touches the installed SW-Agent, its data, or another
SolidWorks.

Install the test instance once, from the Windows mirror of the branch (tools/s12-command-flag-tests.sh makes it):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\command-flag\tools\dev-install.ps1 -Instance s12flag -SkipTask

Then, from WSL:

  python3 tools/s12-command-flag-live-check.py 2026
  python3 tools/s12-command-flag-live-check.py 2024      (if that SolidWorks is installed)

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held.

Cases (each runs even when an earlier one fails):
  counted  the flag as SolidWorks keeps it: a count, which does not go below zero.
  writes   in off, reads and reads+snippet: writes of every batched kind leave it off, with nothing about it in the log.
  left     an unrestricted batch the snippet never disposes.
  outside  an outside holder's true survives a write, and its own false clears it.
  killed   the worker killed while its snippet holds the flag: read 60 s without a replay, then with one.
"""

import argparse
import importlib.util
import json
import os
from pathlib import Path
import signal
import sys
from threading import Thread
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("drawing", Path(__file__).with_name("s12-drawing-live-check.py"))
drawing_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(drawing_check)
s2, require, ps, wsl, Failed = drawing_check.s2, drawing_check.require, drawing_check.ps, drawing_check.wsl, drawing_check.Failed

LOCK = Path("/mnt/c/SwAgentBuild/write-speed-measuring.lock")
CASES = ["counted", "writes", "left", "outside", "killed"]
MODES = ["off", "reads", "reads+snippet"]
FINDING = "commandInProgressOn"

# The disposable SolidWorks' own object, by process id; OPERATION is read, true or false. Answers what the flag reads after it.
FLAG = r"""
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
public static class FlagRot {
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
$sw = [FlagRot]::Find("SolidWorks_PID___SWPID__")
if ($null -eq $sw) { 'missing'; exit 0 }
if ('__OPERATION__' -eq 'true') { $sw.CommandInProgress = $true }
if ('__OPERATION__' -eq 'false') { $sw.CommandInProgress = $false }
[bool]$sw.CommandInProgress
"""

BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string Path(string leaf) => System.IO.Path.Combine(folder, leaf);
void Part(string leaf)
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.04, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    if (!part.Extension.SaveAs3(Path(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
}
Part("solo.SLDPRT");
Part("other.SLDPRT");
Part("a.SLDPRT");
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
_ = ((AssemblyDoc)assembly).AddComponent5(Path("a.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
assembly.ForceRebuild3(false);
if (!assembly.Extension.SaveAs3(Path("one.SLDASM"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The assembly was not saved ({errors}).");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(new[] { Path("solo.SLDPRT"), Path("other.SLDPRT"), Path("one.SLDASM") });
'''

OPEN = r'''
int errors = 0, warnings = 0;
foreach (var path in ctx.Params.GetString("paths").Split('|'))
{
    var type = path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    _ = ctx.Sw.OpenDoc6(path, type, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open ({errors}).");
    _ = ctx.Sw.ActivateDoc3(System.IO.Path.GetFileName(path), false, 0, ref errors);
}
'''

NEW_PART = r'''
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCircleByRadius(0, 0, 0, 0.01);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false, false, false,
    true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
ctx.SetResult(part.GetTitle());
'''

DIMENSION = r'''
var depth = (Dimension)ctx.Document!.Parameter("D1@Boss-Extrude1");
using (Kit.Batch(ctx.Document!))
    depth.SetSystemValue3(ctx.Params.GetNumber("metres"), 1, null);
ctx.SetResult(depth.SystemValue);
'''
SUPPRESS = r'''
var component = ((object[])((AssemblyDoc)ctx.Document!).GetComponents(true)).Cast<Component2>().First();
using (Kit.Batch(ctx.Document!))
    component.SetSuppression2(ctx.Params.GetInt("state"));
'''
EXPORT = 'Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
FIRST_SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("title"), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
# A Kit save inside one batch, then a second batch on another target: both must open and both leave the flag off.
TWO_BATCHES = r'''
var first = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("first"));
var second = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("second"));
using (Kit.Batch(first))
{
    ((Dimension)first.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;
    Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);
}
using (Kit.Batch(second))
    ((Dimension)second.Parameter("D1@Boss-Extrude1")).SystemValue += 0.001;
ctx.SetResult(1);
'''
LEFT_OPEN = r'''
var first = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("first"));
_ = Kit.Batch(first);
ctx.SetResult(1);
'''
SLEEP = 'System.Threading.Thread.Sleep(30000); ctx.SetResult(1);'


class Run(drawing_check.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("drawing-live", "command-flag")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def flag(self, operation="read"):
        answer = ps(FLAG.replace("__SWPID__", str(self.sw[0])).replace("__OPERATION__", operation))
        require(answer in ("True", "False"), "The flag could not be read from outside", answer)
        self.record("flag", operation=operation, reads=answer == "True")
        return answer == "True"

    def clear(self):
        for _ in range(8):
            if not self.flag():
                return
            self.flag("false")
        raise Failed("The flag does not clear.")

    def mode(self, name):
        """The setting is read once per worker, so the bridge is restarted."""
        self.stop_bridge()
        Path(wsl(self.data + r"\command-in-progress.txt")).write_text(name, encoding="utf-8")
        self.start_bridge("auto")

    def describe(self, path):
        answer = self.call("sw_describe_document", target=path)
        self.record("described", path=path, answer=answer)
        return answer["documentRef"]

    def checked(self, label, code, effects="edits-open-document", targets=(), params=None, output=None):
        arguments = dict(code=code, purpose=f"SPEC/12 counted flag: {label}.", effects=effects, targets=list(targets),
                         params=params or {}, writeContract="agent-v1", recoveryPolicy="agent-managed")
        if output:
            arguments["outputFolder"] = output
        result = self.call("sw_run_snippet", timeout=600, **arguments)
        self.record("checked", label=label, result=result)
        return result

    def flag_lines(self):
        logs = Path(wsl(self.data)) / "logs"
        return {line for log in logs.rglob("*.log") for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
                if "journal.commandInProgress" in line}

    def kill_bridge(self):
        """The test instance's own bridge: killing the WSL stub does not stop the Windows process."""
        ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Bridge.exe'\" | "
           f"Where-Object {{ $_.CommandLine -match '--instance {self.instance}' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force }}")


def findings(result, kind):
    return [row for row in result.get("findings") or [] if row.get("kind") == kind]


def take_lock():
    """Takes the measuring lock or refuses to start; returns what releases it, and only if it is still this run's."""
    mine = f"command-flag live check pid {os.getpid()} since {strftime('%Y-%m-%dT%H:%M:%S')}\n"
    try:
        with open(LOCK, "x", encoding="utf-8") as handle:
            handle.write(mine)
    except FileExistsError:
        raise SystemExit(f"The measuring lock is held: {LOCK.read_text(encoding='utf-8').strip()}")

    def release():
        if LOCK.exists() and LOCK.read_text(encoding="utf-8") == mine:
            LOCK.unlink()
    return release


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12flag")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = take_lock()
    try:
        check(args)
    finally:
        release()


def check(args):
    r = Run(args)
    failed = []

    def expect(name, ok, evidence=None):
        r.record("case", name=name, passed=bool(ok), evidence=None if ok else evidence)
        print(f"{'ok  ' if ok else 'FAIL'} {name}")
        if not ok:
            failed.append(name)
            print(json.dumps(evidence, indent=1, default=str)[:4000])

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        solo, other, assembly = r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)["result"]
        rounds = iter(range(1000))

        def empty_folder():
            path = r.folder + f"\\out-{next(rounds)}"
            ps(f"New-Item -ItemType Directory '{path}' | Out-Null")
            return path

        def open_only(*paths):
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            r.ok("open", OPEN, params=dict(paths="|".join(paths)))

        def after(name, result, before):
            on = r.flag()
            lines = sorted(r.flag_lines() - before)
            expect(name, result.get("ok") and not on and not findings(result, FINDING) and not lines,
                   dict(result=result, flag=on, log=lines))

        def two_targets():
            open_only(solo, other)
            return r.snippet("a Kit save inside a batch, then a second batch", TWO_BATCHES, targets=[solo, other],
                             params=dict(first=solo, second=other))

        def counted():
            r.clear()

            def reads(*operations):
                for operation in operations:
                    value = r.flag(operation)
                return value

            expect("counted: two true need two false", reads("true", "true", "false") and not reads("false"))
            expect("counted: three true need three false",
                   reads("true", "true", "true", "false", "false") and not reads("false"))
            expect("counted: false does not go below zero",
                   not reads("false", "false") and reads("true") and not reads("false"))

        def writes():
            for mode in MODES:
                r.mode(mode)
                r.clear()
                open_only(solo)
                before = r.flag_lines()
                after(f"{mode}: dimension in Kit.Batch", r.checked("dimension", DIMENSION, targets=[r.describe(solo)],
                                                                   params=dict(metres=0.014)), before)
                before = r.flag_lines()
                after(f"{mode}: STEP export", r.checked("export", EXPORT, effects="writes-new-files", targets=[r.describe(solo)],
                                                        params=dict(fileName="solo.step"), output=empty_folder()), before)
                title = r.ok("a new part", NEW_PART)["result"]
                before = r.flag_lines()
                after(f"{mode}: first save", r.checked("first save", FIRST_SAVE, effects="writes-new-files",
                                                       targets=[r.describe("doc:" + title)],
                                                       params=dict(title=title, fileName="first.SLDPRT"), output=empty_folder()), before)
                open_only(assembly)
                before = r.flag_lines()
                for state in (0, 2):
                    after(f"{mode}: component suppression {state} in Kit.Batch",
                          r.checked("suppress", SUPPRESS, targets=[r.describe(assembly)], params=dict(state=state)), before)
                before = r.flag_lines()
                after(f"{mode}: Kit save in a batch, then a second batch", two_targets(), before)

        def left():
            r.mode("reads+snippet")
            r.clear()
            open_only(solo)
            result = r.snippet("a batch left open", LEFT_OPEN, targets=[solo], params=dict(first=solo))
            on = r.flag()
            expect("left: a batch never disposed", not on and findings(result, "batchLeftOpen") and not findings(result, FINDING),
                   dict(result=result, flag=on))

        def outside():
            r.mode("off")
            r.clear()
            open_only(solo)
            r.flag("true")
            result = r.checked("dimension under an outside hold", DIMENSION, targets=[r.describe(solo)], params=dict(metres=0.016))
            said = findings(result, FINDING)
            expect("outside: the write says it was already on",
                   result.get("ok") and said and "already on" in said[0]["detail"], result)
            expect("outside: the outside true survives the write", r.flag())
            expect("outside: its own false clears it", not r.flag("false"))

        def sleeping():
            """A snippet that holds the flag for 30 s, submitted on another thread; returns once the outside read is true."""
            def submit():
                try:
                    r.snippet("hold the flag", SLEEP, targets=[solo])
                except Exception as error:  # noqa: BLE001 - the kill ends this call however it ends
                    r.record("killed.call", error=repr(error))

            thread = Thread(target=submit, daemon=True)
            thread.start()
            deadline = monotonic() + 90
            while monotonic() < deadline:
                if r.flag():
                    sleep(3)
                    return thread
                sleep(1)
            raise Failed("The snippet's hold was never seen.")

        def killed():
            r.mode("reads+snippet")
            r.clear()
            open_only(solo)
            thread = sleeping()
            # Without a replay: the bridge goes first, so nothing recovers.
            # The shim first, so that nothing starts a bridge again.
            r.client.shim_process.kill()
            r.kill_bridge()
            r.kill_worker()
            r.bridge.wait(timeout=60)
            r.client = r.bridge = None
            thread.join(timeout=60)
            series = []
            for second in range(0, 61, 5):
                series.append((second, r.flag()))
                sleep(5)
            r.record("measurement", name="killed-holder-without-replay", series=series)
            print("killed holder, without a replay:", series)
            r.start_bridge("auto")
            sleep(10)
            expect("killed: the next bridge's worker leaves it off", not r.flag(), series)
            # With the recovering worker: only the worker is killed.
            open_only(solo)
            thread = sleeping()
            r.kill_worker()
            thread.join(timeout=300)
            deadline = monotonic() + 120
            while monotonic() < deadline and r.flag():
                sleep(3)
            expect("killed: the recovering worker leaves it off", not r.flag(), sorted(r.flag_lines())[-10:])

        cases = dict(counted=counted, writes=writes, left=left, outside=outside, killed=killed)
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
    print("PASSED (the killed holder's 60 s without a replay is a measurement; read it above).")


if __name__ == "__main__":
    main()
