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
  python3 tools/s12-command-flag-live-check.py 2026 --cases writes --default-mode

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held.

Cases (each runs even when an earlier one fails):
  counted  the flag as SolidWorks keeps it: a count, which does not go below zero.
  writes   in off, reads and reads+snippet: writes of every batched kind leave it off; the log proves which mode ran.
  left     an unrestricted batch the snippet never disposes, in off and reads+snippet.
  outside  an outside holder's true survives a write, and its own false clears it, in off and reads+snippet.
  killed   the worker killed while its snippet holds the flag: read 60 s without a replay, then with one.

A check ends ok, FAIL or unknown (the run could not show it either way). Only all ok is PASSED.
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
# How the worker's log names each mode.
LOGGED = {"off": "Off", "reads": "Reads", "reads+snippet": "ReadsAndSnippet", "default": "Reads"}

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
# Through IDispatch: PowerShell's $sw.CommandInProgress reads nothing on this object and its assignment is silently dropped.
function Flag($how, $values) { [System.__ComObject].InvokeMember('CommandInProgress', [System.Reflection.BindingFlags]$how, $null, $sw, $values) }
if ('__OPERATION__' -ne 'read') { $null = Flag 'SetProperty' @('__OPERATION__' -eq 'true') }
Flag 'GetProperty' $null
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
# The marker shows that the snippet itself runs, so that a flag read true then is the snippet's hold and not a read section's.
SLEEP = r'''
System.IO.File.WriteAllText(ctx.Params.GetString("marker"), "in");
System.Threading.Thread.Sleep(30000);
ctx.SetResult(1);
'''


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
        setting = Path(wsl(self.data + r"\command-in-progress.txt"))
        if name == "default":
            setting.unlink(missing_ok=True)  # the product's own default is what runs
        else:
            setting.write_text(name, encoding="utf-8")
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
        """Every log line about the flag: the journal's, the jobs' and the replay's."""
        logs = Path(wsl(self.data)) / "logs"
        return {line for log in logs.rglob("*.log") for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
                if "commandInProgress" in line}

    def worker_pids(self):
        return ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe'\" | "
                  f"Where-Object {{ $_.CommandLine -match '{self.instance}' }} | ForEach-Object {{ $_.ProcessId }}").split()

    def kill_bridge(self):
        """The test instance's own bridge: killing the WSL stub does not stop the Windows process."""
        ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Bridge.exe'\" | "
           f"Where-Object {{ $_.CommandLine -match '--instance {self.instance}' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force }}")


def findings(result, kind):
    return [row for row in result.get("findings") or [] if row.get("kind") == kind]


def mode_proof(lines, mode):
    """True, False, or "unknown" when the log lacks the lines: the write's snippet ran under this mode and the flag was off
    before and after the job."""
    ran = [line for line in lines if " job.commandInProgressSnippet " in line]
    after = [line for line in lines if " job.commandInProgressAfter " in line]
    if not ran or not after:
        return "unknown"
    start = "True" if mode == "reads+snippet" else "False"
    return (all(f" {LOGGED[mode]} start={start} end=" in line for line in ran)
            and all(line.rstrip().endswith("before=False after=False") for line in after))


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
    parser.add_argument("--default-mode", action="store_true", help="writes: with no settings file, so the default itself runs")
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
    failed, unknown = [], []

    def expect(name, ok, evidence=None):
        """ok is True, False or "unknown"."""
        verdict = "unknown" if ok == "unknown" else "ok" if ok else "FAIL"
        r.record("case", name=name, verdict=verdict, evidence=None if verdict == "ok" else evidence)
        print(f"{verdict:7} {name}")
        if verdict != "ok":
            (unknown if verdict == "unknown" else failed).append(name)
            print(json.dumps(evidence, indent=1, default=str)[:4000])

    def each_mode(case, modes, body):
        # One mode's setup error must not skip the others.
        for mode in modes:
            try:
                body(mode)
            except Exception as error:  # noqa: BLE001
                expect(f"{case} in {mode}", False, dict(error=repr(error)))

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

        def after(name, mode, result, before):
            on = r.flag()
            new = sorted(r.flag_lines() - before)
            stray = [line for line in new if " journal.commandInProgress" in line]
            good = bool(result.get("ok")) and not on and not findings(result, FINDING) and not stray
            expect(name, good and mode_proof(new, mode), dict(result=result, flag=on, log=new))

        def two_targets():
            open_only(solo, other)
            before = r.flag_lines()
            return r.snippet("a Kit save inside a batch, then a second batch", TWO_BATCHES, targets=[solo, other],
                             params=dict(first=solo, second=other)), before

        def counted():
            def reads(*operations):
                for operation in operations:
                    value = r.flag(operation)
                return value

            r.clear()
            expect("counted: two true need two false", reads("true", "true", "false") and not reads("false"))
            r.clear()
            expect("counted: three true need three false",
                   reads("true", "true", "true", "false", "false") and not reads("false"))
            r.clear()
            expect("counted: false does not go below zero",
                   not reads("false", "false") and reads("true") and not reads("false"))
            r.clear()

        def writes():
            def run(mode):
                r.mode(mode)
                r.clear()

                def write(name, label, code, **arguments):
                    before = r.flag_lines()
                    after(f"{mode}: {name}", mode, r.checked(label, code, **arguments), before)

                open_only(solo)
                write("dimension in Kit.Batch", "dimension", DIMENSION, targets=[r.describe(solo)], params=dict(metres=0.014))
                write("STEP export", "export", EXPORT, effects="writes-new-files", targets=[r.describe(solo)],
                      params=dict(fileName="solo.step"), output=empty_folder())
                title = r.ok("a new part", NEW_PART)["result"]
                write("first save", "first save", FIRST_SAVE, effects="writes-new-files", targets=[r.describe("doc:" + title)],
                      params=dict(title=title, fileName="first.SLDPRT"), output=empty_folder())
                # The part is open too: suppressing its only instance would otherwise unload it, which the assembly route refuses.
                open_only(fixtures + r"\a.SLDPRT", assembly)
                suppression = dict(targets=[r.describe(assembly)], params=dict(state=0))
                # A freshly opened assembly's first checkpoint can be refused because its update stamp moves (known before this
                # branch: docs/spikes/write-speed-after-1.md). That refusal is a path of its own that must leave the flag off.
                before = r.flag_lines()
                result = r.checked("suppress", SUPPRESS, **suppression)
                if "update stamp changed during checkpoint capture" in str((result.get("error") or {}).get("message")):
                    new = sorted(r.flag_lines() - before)
                    expect(f"{mode}: a suppression refused at its checkpoint leaves the flag off",
                           not r.flag() and not any(" journal.commandInProgress" in line for line in new), dict(result=result, log=new))
                    before = r.flag_lines()
                    result = r.checked("suppress again", SUPPRESS, **suppression)
                after(f"{mode}: component suppression 0 in Kit.Batch", mode, result, before)
                write("component suppression 2 in Kit.Batch", "resolve", SUPPRESS, targets=[r.describe(assembly)], params=dict(state=2))
                result, before = two_targets()
                after(f"{mode}: Kit save in a batch, then a second batch", mode, result, before)

            each_mode("writes", ["default"] if args.default_mode else MODES, run)

        def left():
            def run(mode):
                r.mode(mode)
                r.clear()
                open_only(solo)
                before = r.flag_lines()
                result = r.snippet("a batch left open", LEFT_OPEN, targets=[solo], params=dict(first=solo))
                on = r.flag()
                new = sorted(r.flag_lines() - before)
                good = bool(result.get("ok")) and not on and bool(findings(result, "batchLeftOpen")) and not findings(result, FINDING)
                expect(f"{mode}: a batch never disposed", good and mode_proof(new, mode), dict(result=result, flag=on, log=new))

            # In off only the batch's own cleanup can give the flag back.
            each_mode("left", ["off", "reads+snippet"], run)

        def outside():
            def run(mode):
                r.mode(mode)
                r.clear()
                open_only(solo)
                r.flag("true")
                before = r.flag_lines()
                result = r.checked("dimension under an outside hold", DIMENSION, targets=[r.describe(solo)], params=dict(metres=0.016))
                new = sorted(r.flag_lines() - before)
                said = findings(result, FINDING)
                ran = [line for line in new if " job.commandInProgressSnippet " in line]
                expect(f"{mode}: outside, the write says it was already on",
                       bool(result.get("ok") and said and "already on" in said[0]["detail"]), result)
                expect(f"{mode}: outside, the mode that ran",
                       all(f" {LOGGED[mode]} start=" in line for line in ran) if ran else "unknown", new)
                expect(f"{mode}: outside, its true survives the write", r.flag())
                expect(f"{mode}: outside, its own false clears it", not r.flag("false"))

            each_mode("outside", ["off", "reads+snippet"], run)

        def sleeping():
            """A snippet that holds the flag for 30 s, submitted on another thread. Returns once the snippet runs and the flag
            reads true twice, 3 s apart."""
            marker = r.folder + f"\\marker-{next(rounds)}.txt"

            def submit():
                try:
                    r.snippet("hold the flag", SLEEP, targets=[solo], params=dict(marker=marker))
                except Exception as error:  # noqa: BLE001 - the kill ends this call however it ends
                    r.record("killed.call", error=repr(error))

            thread = Thread(target=submit, daemon=True)
            thread.start()
            deadline = monotonic() + 90
            while not Path(wsl(marker)).exists():
                require(monotonic() < deadline and thread.is_alive(), "The snippet never started")
                sleep(1)
            require(r.flag(), "The flag is off while the snippet runs")
            sleep(3)
            require(r.flag(), "The flag went off while the snippet ran")
            return thread

        def recovered(name, before):
            """Off after a new worker proves a recovery only if that worker's replay says it gave the false."""
            on = r.flag()
            new = sorted(r.flag_lines() - before)
            gave = any(" replay.commandInProgress set back to False" in line for line in new)
            expect(name, False if on else True if gave else "unknown", dict(flag=on, log=new))

        def killed():
            r.mode("reads+snippet")
            r.clear()
            open_only(solo)
            thread = sleeping()
            workers = r.worker_pids()
            require(workers, "No worker process of the test instance was found")
            before = r.flag_lines()
            # Without a replay: the shim first, so that nothing starts a bridge again, then the bridge and the worker.
            r.client.shim_process.kill()
            r.kill_bridge()
            r.kill_worker()
            r.bridge.wait(timeout=60)
            r.client = r.bridge = None
            thread.join(timeout=60)
            require(not set(workers) & set(r.worker_pids()), "The worker was not killed", workers)
            r.record("killed.worker", pids=workers)
            series = []
            for second in range(0, 61, 5):
                series.append((second, r.flag()))
                sleep(5)
            r.record("measurement", name="killed-holder-without-replay", series=series)
            print("killed holder, without a replay:", series)
            held = series[-1][1]
            r.start_bridge("auto")
            sleep(10)
            if held:
                recovered("killed: the next bridge's worker gives it back", before)
            else:
                expect("killed: the next bridge's worker gives it back", "unknown",
                       dict(why="the flag was already off before that worker started", series=series))
            # With the recovering worker: only the worker is killed.
            r.clear()
            open_only(solo)
            thread = sleeping()
            before = r.flag_lines()
            pids = r.kill_worker().split()
            require(pids, "No worker process was killed")
            r.record("killed.worker", pids=pids)
            thread.join(timeout=300)
            deadline = monotonic() + 120
            while monotonic() < deadline and r.flag():
                sleep(3)
            recovered("killed: the recovering worker gives it back", before)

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
        raise SystemExit("FAILED: " + ", ".join(failed) + ("; unknown: " + ", ".join(unknown) if unknown else ""))
    if unknown:
        raise SystemExit("UNKNOWN, not passed: " + ", ".join(unknown))
    print("PASSED (the killed holder's 60 s without a replay is a measurement; read it above).")


if __name__ == "__main__":
    main()
