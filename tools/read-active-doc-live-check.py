#!/usr/bin/env python3
r"""Live check of SPEC/11 §6.1 item 8: a verified read must not take its value from whichever window is active.

Starts a disposable SolidWorks, builds two disposable parts (target: 12 mm deep, other: 30 mm) under
C:\SwAgentSpikes\read-active-doc, starts the test-instance bridge pinned to that process and runs read snippets that a second
process (PowerShell, through the running object table) disturbs while they run:

  back       activates the other part before the script reads, and the target again before it ends.
  selection  activates the other part, selects its Front Plane and stays there. The selection is made through the API, not by
             a person: there is no way to make a user's own without driving the desktop's mouse, and the PC is in use. A
             ctx.Document read that fails in this case with activationUnattributed or uiChanged is therefore reported as
             inconclusive, not as a product fault. Everything else is judged as in the other case.

--stage before (a build of 872add1e) runs the ActiveDoc read in Guarded and records whether the other part's depth comes back
marked verified. It records and does not judge: read the evidence.
--stage after (this branch) requires: the ActiveDoc read is refused in Guarded and Ask and observed with the reason in Auto, and a
read through ctx.Document returns the target's depth, verified, in every mode.

Never touches the production install or another SolidWorks, the desktop's mouse or its keyboard. The script takes
C:\SwAgentBuild\write-speed-measuring.lock itself, waits --wait-lock minutes for it, and releases only its own.
Install the test instance from the Windows mirror of the build to check, once per stage:

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\<mirror>\tools\dev-install.ps1 -Instance readactive -SkipTask -SkipWsl

(<mirror> holds 872add1e for "before", this branch for "after".) Then, from WSL, 2026 first and then 2024:

  python3 tools/read-active-doc-live-check.py 2026 --stage before     python3 tools/read-active-doc-live-check.py 2024 --stage before
  python3 tools/read-active-doc-live-check.py 2026 --stage after      python3 tools/read-active-doc-live-check.py 2024 --stage after
"""

import argparse
import importlib.util
import os
from pathlib import Path
import signal
import sys
from threading import Thread
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("s2", Path(__file__).with_name("s11-s2-acceptance.py"))
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)
require, ps, wsl, Failed = s2.require, s2.ps, s2.wsl, s2.Failed

RULE, NOTE = "proof.read-unchecked-document", "observedByRule"
TARGET_DEPTH, OTHER_DEPTH = 0.012, 0.030
SWITCHES = ["back", "selection"]
LOCK = Path("/mnt/c/SwAgentBuild/write-speed-measuring.lock")

BUILD = r'''
if (ctx.Sw.GetProcessID() != ctx.Params.GetInt("pid")) throw new InvalidOperationException("Not the disposable SolidWorks.");
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string Part(string leaf, double depth)
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.04, 0.02, 0);
    part.SketchManager.InsertSketch(true);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, depth, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    var path = System.IO.Path.Combine(folder, leaf);
    if (!part.Extension.SaveAs3(path, 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    return path;
}
var target = Part("target.SLDPRT", ctx.Params.GetNumber("targetDepth"));
var other = Part("other.SLDPRT", ctx.Params.GetNumber("otherDepth"));
ctx.SetResult(new[] { target, other });
'''

# The script tells the driver where it is through files, and waits with Join, which lets the STA take SolidWorks' event calls.
READ = r'''
var signals = ctx.Params.GetString("signals");
void Signal(string name) => System.IO.File.WriteAllText(System.IO.Path.Combine(signals, name), "");
void Wait(string name)
{
    for (var i = 0; i < 600 && !System.IO.File.Exists(System.IO.Path.Combine(signals, name)); i++) System.Threading.Thread.CurrentThread.Join(100);
    if (!System.IO.File.Exists(System.IO.Path.Combine(signals, name))) throw new InvalidOperationException("The driver did not signal " + name);
}
Signal("ready");
Wait("away");
var doc = __DOCUMENT__;
var result = new { title = doc.GetTitle(), depth = ((Dimension)doc.Parameter("D1@Boss-Extrude1")).SystemValue };
Signal("read");
if (ctx.Params.GetString("switch") == "back") Wait("back");
ctx.SetResult(result);
'''
ACTIVE = READ.replace("__DOCUMENT__", "(ModelDoc2)ctx.Sw.ActiveDoc")
DECLARED = READ.replace("__DOCUMENT__", "ctx.Document!")

# The second process. __SWITCH__ is reset, back or selection; it gives up when the run writes "stop" (the read was refused).
DRIVER = r"""
$ErrorActionPreference = 'Stop'
$interop = Join-Path (Split-Path '__EXE__') 'SolidWorks.Interop.sldworks.dll'
[void][Reflection.Assembly]::LoadFrom($interop)
Add-Type -ReferencedAssemblies $interop -TypeDefinition @'
using System; using System.IO; using System.Threading; using System.Runtime.InteropServices; using System.Runtime.InteropServices.ComTypes;
using SolidWorks.Interop.sldworks;
public static class Driver {
  [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
  [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx context);
  static string seen = "";
  static object Find(string name) {
    seen = "";
    IRunningObjectTable table; GetRunningObjectTable(0, out table); IEnumMoniker all; table.EnumRunning(out all);
    IBindCtx context; CreateBindCtx(0, out context); var one = new IMoniker[1];
    while (all.Next(1, one, IntPtr.Zero) == 0) {
      string shown; one[0].GetDisplayName(context, null, out shown);
      seen += shown + "; ";
      if (shown == name) { object found; table.GetObject(one[0], out found); return found; }
    }
    return null;
  }
  static bool Wait(string folder, string name) {
    for (var i = 0; i < 900; i++) {
      if (File.Exists(Path.Combine(folder, name))) return true;
      if (File.Exists(Path.Combine(folder, "stop"))) return false;
      Thread.Sleep(100);
    }
    return false;
  }
  static void Activate(ISldWorks sw, string title) {
    var errors = 0; sw.ActivateDoc3(title, false, 0, ref errors);
    var active = (ModelDoc2)sw.ActiveDoc;
    if (active == null) throw new InvalidOperationException("No active document after activating " + title + " (errors " + errors + ", open " + sw.GetDocumentCount() + ").");
    if (!String.Equals(Path.GetFileName(active.GetPathName()), title, StringComparison.OrdinalIgnoreCase))
      throw new InvalidOperationException("Not activated: " + title);
  }
  public static string Run(int pid, string how, string folder) {
    var sw = (ISldWorks)Find("SolidWorks_PID_" + pid);
    if (sw == null) throw new InvalidOperationException("SolidWorks " + pid + " is not in the running object table, which holds: " + seen);
    if (how == "reset") {
      Activate(sw, "other.SLDPRT"); ((ModelDoc2)sw.ActiveDoc).ClearSelection2(true);
      Activate(sw, "target.SLDPRT"); ((ModelDoc2)sw.ActiveDoc).ClearSelection2(true);
      return "reset";
    }
    if (!Wait(folder, "ready")) return "notRun";
    Activate(sw, "other.SLDPRT");
    if (how == "selection" && !((ModelDoc2)sw.ActiveDoc).Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
      throw new InvalidOperationException("Nothing was selected.");
    File.WriteAllText(Path.Combine(folder, "away"), "");
    if (how == "selection") return "stayed";
    if (!Wait(folder, "read")) return "notRead";
    Activate(sw, "target.SLDPRT");
    File.WriteAllText(Path.Combine(folder, "back"), "");
    return "returned";
  }
}
'@
[Driver]::Run(__PID__, '__SWITCH__', '__SIGNALS__')
"""


class Run(s2.Run):
    def __init__(self, args):
        super().__init__(args)
        require(Path(self.shim).exists() and Path(self.app + "/SwAgent.Bridge.exe").exists(),
                f"Test instance '{self.instance}' is not installed (see this script's header)")
        self.evidence.close()
        self.folder = rf"C:\SwAgentSpikes\read-active-doc\{strftime('%Y%m%d-%H%M%S')}-{args.year}-{args.stage}"
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def driver(self, how, signals=""):
        return ps(DRIVER.replace("__EXE__", s2.SOLIDWORKS[self.args.year]).replace("__PID__", str(self.sw[0]))
                  .replace("__SWITCH__", how).replace("__SIGNALS__", signals), timeout=180)

    def disturbed(self, label, code, switch, target):
        """One read with the second process switching windows under it: the answer, and what the driver did."""
        self.driver("reset")
        signals = rf"{self.folder}\{label}"
        ps(f"New-Item -ItemType Directory -Force '{signals}' | Out-Null")
        done = {}

        def drive():
            try:
                done["driver"] = self.driver(switch, signals)
            except Exception as error:  # noqa: BLE001 - reported with the case
                done["driver"] = f"failed: {error}"

        thread = Thread(target=drive)
        thread.start()
        try:
            answer = self.call("sw_run_snippet", code=code, purpose=f"Read the part's depth ({label}).", effects="read-only",
                               targets=[target], params=dict(signals=signals, switch=switch))
        finally:
            Path(wsl(signals) + "/stop").write_text("", encoding="utf-8")
            thread.join(200)
        value = answer.get("value", answer.get("result")) or {}
        row = dict(ok=answer.get("ok"), verification=answer.get("verification"), title=value.get("title"), depth=value.get("depth"),
                   ruleId=(answer.get("error") or {}).get("ruleId"), message=(answer.get("error") or {}).get("message"),
                   findings=answer.get("findings"), driver=done.get("driver"))
        self.record("case", name=label, **row, answer=answer)
        return row


def take_lock(wait_minutes):
    """Takes the measuring lock, waiting that long for it; returns what releases it, and only if it is still this run's."""
    mine = f"read-active-doc live check pid {os.getpid()} since {strftime('%Y-%m-%dT%H:%M:%S')}\n"
    deadline = monotonic() + wait_minutes * 60
    while True:
        try:
            with open(LOCK, "x", encoding="utf-8") as handle:
                handle.write(mine)
            break
        except FileExistsError:
            if monotonic() > deadline:
                raise SystemExit(f"The measuring lock is held: {LOCK.read_text(encoding='utf-8').strip()}")
            sleep(1)
    print(f"{strftime('%H:%M:%S')} took the measuring lock", flush=True)

    def release():
        if LOCK.exists() and LOCK.read_text(encoding="utf-8") == mine:
            LOCK.unlink()
            print(f"{strftime('%H:%M:%S')} released the measuring lock", flush=True)
    return release


def is_depth(row, depth):
    return row["depth"] is not None and abs(row["depth"] - depth) < 1e-9


def before(r, target):
    for switch in SWITCHES:
        row = r.disturbed(f"before-guarded-{switch}", ACTIVE, switch, target)
        reproduced = bool(row["ok"] and row["verification"] == "verified" and is_depth(row, OTHER_DEPTH))
        r.results[switch] = dict(row, wrongValueMarkedVerified=reproduced,
                                 inconclusive=switch == "selection" and not reproduced)


def under_api_selection(row, switch):
    """Whether a read failed only because the selection came through the API: it failed, and the worker could not say a person
    switched windows. A value that came back, above all a wrong one marked verified, is never this."""
    return (switch == "selection" and not row["ok"]
            and any(item.get("kind") in ("activationUnattributed", "uiChanged") for item in row["findings"] or []))


def after(r, target):
    """What failed, and what failed only under the API selection and so shows nothing about the product."""
    failed, inconclusive = [], []
    for mode in ("guarded", "ask", "auto"):
        r.set_mode(mode)
        for switch in SWITCHES:
            active = r.disturbed(f"after-{mode}-{switch}-active", ACTIVE, switch, target)
            if mode == "auto":
                notes = [item for item in active["findings"] or [] if item.get("kind") == NOTE]
                if not (active["ok"] and active["verification"] == "observed" and len(notes) == 1
                        and all(word in str(notes[0]) for word in (RULE, "ActiveDoc", "ctx.Document"))):
                    failed.append(f"{mode}/{switch}: the ActiveDoc read")
            # A refused read never runs, so the selection has no part in it.
            elif active["ok"] or active["ruleId"] != RULE or "ActiveDoc" not in (active["message"] or ""):
                failed.append(f"{mode}/{switch}: the ActiveDoc read")
            declared = r.disturbed(f"after-{mode}-{switch}-declared", DECLARED, switch, target)
            if not (declared["ok"] and declared["verification"] == "verified" and is_depth(declared, TARGET_DEPTH)):
                (inconclusive if under_api_selection(declared, switch) else failed).append(f"{mode}/{switch}: the ctx.Document read")
            r.results[f"{mode}/{switch}"] = dict(active=active, declared=declared)
    return failed, inconclusive


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--stage", choices=["before", "after"], required=True)
    parser.add_argument("--instance", default="readactive")
    parser.add_argument("--wait-lock", type=float, default=0, help="Minutes to wait for the measuring lock")
    parser.add_argument("--keep-awake", action="store_true", help="Hold the system and display on (turns a timed-out display on)")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = take_lock(args.wait_lock)
    try:
        check(args)
    finally:
        release()


def check(args):
    r = Run(args)
    failed, inconclusive = [], []
    try:
        if args.keep_awake:
            r.keep_awake()
        r.start_solidworks()
        status = r.start_bridge("auto")
        r.results["revision"] = status["solidWorks"]["revision"]
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        built = r.snippet("build the fixtures", BUILD, output=fixtures, params=dict(
            folder=fixtures, pid=r.sw[0], targetDepth=TARGET_DEPTH, otherDepth=OTHER_DEPTH))
        require(built.get("ok"), "The fixtures were not built", built)
        target = built["result"][0]
        if args.stage == "before":
            r.set_mode("guarded")
            before(r, target)
        else:
            failed, inconclusive = after(r, target)
        r.results["applicationErrors"] = r.application_errors()
        r.record("summary", stage=args.stage, passed=not failed, failed=failed, inconclusive=inconclusive, results=r.results)
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    if failed:
        raise SystemExit("FAILED: " + "; ".join(failed))
    if args.stage == "after":
        print("PASSED" if not inconclusive else
              f"PASSED EXCEPT INCONCLUSIVE (API selection), not shown either way: {'; '.join(inconclusive)}")
    else:
        for switch in SWITCHES:
            row = r.results[switch]
            note = ", inconclusive (API selection)" if row["inconclusive"] else ""
            print(f"{switch}: wrong value marked verified = {row['wrongValueMarkedVerified']}{note} (driver {row['driver']})")


if __name__ == "__main__":
    main()
