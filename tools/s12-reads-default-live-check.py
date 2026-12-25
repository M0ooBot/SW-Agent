#!/usr/bin/env python3
r"""The comparison SPEC/12 asks for before "reads" may be the default on a user's PC: off against reads.

The one thing "reads" adds is that CommandInProgress is held during SW-Agent's read sections; it is always given back before the
snippet. So the weight is on what SolidWorks does while the flag is held, and SW-Agent's own guards get one pass in each mode.

It starts its own disposable SolidWorks, uses disposable files under C:\SwAgentSpikes\reads-default, and drives a second client
process (tools/s12-reads-default-client.cs) against that SolidWorks only. It never touches the installed SW-Agent, its data, or
another SolidWorks. Each step says ok, FAIL or unknown; only all ok is PASSED.

Install the test instance once, from the Windows mirror of the branch (tools/s12-command-flag-tests.sh makes it):

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\command-flag\tools\dev-install.ps1 -Instance s12flag -SkipTask -SkipWsl -SkipWindowsClaude -SkipWindowsCodex

Then, from WSL:

  python3 tools/s12-reads-default-live-check.py 2026
  python3 tools/s12-reads-default-live-check.py 2024

The check by hand (docs/spikes/reads-default-hand-check.md) is run by an agent for a person, in the background:

  python3 tools/s12-reads-default-live-check.py 2026 --hand

It starts its own SolidWorks and, for each of two rounds, prints the file to create once the person says "done". The first
round has the flag false and the second holds it true: do not tell the person which is which before both are done.

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held.

Cases:
  notices  a second process renames a feature, changes its dimension, adds a property, selects, saves and closes, on an assembly
           and a part, with the flag false and held true (read true before and after, or the round is unknown), with the window
           visible and minimised. The notices a subscriber receives must match, and the window must show the changes without
           being forced to redraw; minimised, this is judged right after restoring. SolidWorks raises no RenameItemNotify or
           DimensionChangeNotify for changes made through the API (docs/spikes/12-change-notices.md, write-speed-notices): those
           are reported as known gaps, and the notices that do come are compared.
  veto     an unrestricted snippet's save of an undeclared dirty part is refused.
  busy     an open sketch, command or dialog, each begun from outside while the flag is held, survives the release, refuses a
           checked write as user_busy, and the write works once it is ended.
  watchdog a dialog raised inside a snippet, with the flag held and not, is noticed by the bridge.
  ui       after a write a command still starts and ends.
  times    a few checked writes with the window visible.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import shutil
import signal
from statistics import median
import subprocess
import sys
from threading import Thread
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("flagcheck", Path(__file__).with_name("s12-command-flag-live-check.py"))
flag_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(flag_check)
_spec = importlib.util.spec_from_file_location("bench", Path(__file__).with_name("write-speed-bench.py"))
bench = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bench)
drawing_check, s2 = flag_check.drawing_check, flag_check.s2
require, ps, wsl, Failed = flag_check.require, flag_check.ps, flag_check.wsl, flag_check.Failed

CASES = ["notices", "veto", "busy", "watchdog", "ui", "times"]
MODES = ["off", "reads"]
CLIENT = Path(__file__).with_name("s12-reads-default-client.cs")

# The notice a step is about. A step proves nothing unless the flag-false round heard it, except for the two that SolidWorks does
# not raise for API changes: a rename raises nothing to require, and a rebuilt dimension change is shown by its rebuild.
OWN_NOTICE = {"rename": "RenameItemNotify", "dimension": "DimensionChangeNotify", "property": "AddCustomPropertyNotify",
              "select": "NewSelectionNotify", "save": "FileSavePostNotify", "close": "DestroyNotify2"}
NOT_RAISED_FOR_API = {"rename": None, "dimension": "RegenPostNotify2"}

# A part with an extrusion, and an assembly of another part with an offset plane, whose distance is its dimension.
BUILD = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
string Path(string leaf) => System.IO.Path.Combine(folder, leaf);
ModelDoc2 Part(string leaf)
{
    var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
    part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
    part.SketchManager.InsertSketch(true);
    part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.04, 0.02, 0);
    _ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
        false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
    part.ClearSelection2(true);
    if (!part.Extension.SaveAs3(Path(leaf), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"{leaf} was not saved ({errors}).");
    return part;
}
_ = Part("solo.SLDPRT");
_ = Part("other.SLDPRT");
_ = Part("a.SLDPRT");
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
_ = ((AssemblyDoc)assembly).AddComponent5(Path("a.SLDPRT"), 0, "", false, "", 0, 0, 0) ?? throw new InvalidOperationException("No component.");
assembly.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
var plane = (Feature)assembly.FeatureManager.InsertRefPlane(8, 0.02, 0, 0, 0, 0) ?? throw new InvalidOperationException("No plane.");
plane.Name = "Plane1";
assembly.ForceRebuild3(false);
if (!assembly.Extension.SaveAs3(Path("one.SLDASM"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"The assembly was not saved ({errors}).");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(new[] { Path("solo.SLDPRT"), Path("other.SLDPRT"), Path("one.SLDASM") });
'''

VETO = r'''
int errors = 0, warnings = 0;
var bystander = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var saved = bystander.Save3(1, ref errors, ref warnings);
ctx.SetResult(new { saved, stillDirty = bystander.GetSaveFlag() });
'''
# Unsaved changes in a part before the write that saves it: only those are what the veto keeps from the file (SPEC/11 §9).
DIRTY = r'''
var doc = ctx.Document!;
var dimension = (Dimension)doc.Parameter("D1@Boss-Extrude1");
dimension.SystemValue += 0.004;
doc.EditRebuild3();
ctx.SetResult(doc.GetSaveFlag());
'''
# Setting the flag here is what a test does and a snippet must not: it reads false in a snippet in both modes tested.
DIALOG = r'''
var hold = ctx.Params.GetString("hold") == "yes";
if (hold) ctx.Sw.CommandInProgress = true;
try { ctx.Sw.SendMsgToUser2("reads default check", 2, 2); }
finally { if (hold) ctx.Sw.CommandInProgress = false; }
ctx.SetResult(1);
'''

# Presses OK on every message box of the disposable SolidWorks, and says how many there were.
ANSWER = r"""
Add-Type -Namespace RD -Name W -MemberDefinition @'
public delegate bool Cb(System.IntPtr h, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumWindows(Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool EnumChildWindows(System.IntPtr p, Cb cb, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(System.IntPtr h, out uint p);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsWindowVisible(System.IntPtr h);
[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr SendMessage(System.IntPtr h, uint m, System.IntPtr w, System.IntPtr l);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetClassName(System.IntPtr h, System.Text.StringBuilder s, int n);
[System.Runtime.InteropServices.DllImport("user32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)] public static extern int GetWindowText(System.IntPtr h, System.Text.StringBuilder s, int n);
'@
$script:pressed = 0
$button = [RD.W+Cb]{ param($h, $l)
  $c = New-Object System.Text.StringBuilder 64; [void][RD.W]::GetClassName($h, $c, 64)
  $t = New-Object System.Text.StringBuilder 64; [void][RD.W]::GetWindowText($h, $t, 64)
  if ($c.ToString() -eq 'Button' -and $t.ToString().Replace('&', '') -eq 'OK') { [void][RD.W]::SendMessage($h, 0xF5, [IntPtr]::Zero, [IntPtr]::Zero); $script:pressed++ }
  return $true }
$box = [RD.W+Cb]{ param($h, $l)
  $p = 0; [void][RD.W]::GetWindowThreadProcessId($h, [ref]$p)
  $c = New-Object System.Text.StringBuilder 64; [void][RD.W]::GetClassName($h, $c, 64)
  if ($p -eq __PID__ -and [RD.W]::IsWindowVisible($h) -and $c.ToString() -eq '#32770') { [void][RD.W]::EnumChildWindows($h, $button, [IntPtr]::Zero) }
  return $true }
[void][RD.W]::EnumWindows($box, [IntPtr]::Zero)
$script:pressed
"""

MINIMISE = r"""
Add-Type -Namespace RM -Name W -MemberDefinition '[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr h, int how); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool IsIconic(System.IntPtr h);'
$window = (Get-Process -Id __PID__).MainWindowHandle
[void][RM.W]::ShowWindow($window, __HOW__)
Start-Sleep -Seconds 2
[RM.W]::IsIconic($window)
"""

# The share of pixels that differ between two screenshots; 1 when their sizes differ.
DIFFERENCE = r"""
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System; using System.Drawing; using System.Drawing.Imaging; using System.Runtime.InteropServices;
public static class RdDiff {
  static int[] Pixels(Bitmap image) {
    var data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    var values = new int[image.Width * image.Height]; Marshal.Copy(data.Scan0, values, 0, values.Length); image.UnlockBits(data); return values;
  }
  public static double Share(string one, string two) {
    using (var a = new Bitmap(one)) using (var b = new Bitmap(two)) {
      if (a.Size != b.Size) return 1;
      var x = Pixels(a); var y = Pixels(b); var different = 0;
      for (var i = 0; i < x.Length; i++) if (x[i] != y[i]) different++;
      return (double)different / x.Length;
    }
  }
}
'@
[RdDiff]::Share('__ONE__', '__TWO__').ToString([System.Globalization.CultureInfo]::InvariantCulture)
"""


class Run(flag_check.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("command-flag", "reads-default")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        redist = s2.SOLIDWORKS[args.year].rsplit("\\", 1)[0] + r"\api\redist"
        shutil.copy(CLIENT, wsl(self.folder) + "/client.cs")
        Path(wsl(self.folder) + "/client.ps1").write_text(
            "param([int]$SwPid, [string]$Action, [string]$A = '', [string]$B = '', [string]$C = '')\n"
            "$ErrorActionPreference = 'Stop'\n"
            f"$interop = '{redist}\\SolidWorks.Interop.sldworks.dll', '{redist}\\SolidWorks.Interop.swcommands.dll'\n"
            "foreach ($dll in $interop) { [void][Reflection.Assembly]::LoadFrom($dll) }\n"
            f"Add-Type -TypeDefinition (Get-Content -Raw '{self.folder}\\client.cs') "
            "-ReferencedAssemblies ($interop + 'System.Windows.Forms' + 'System.Core')\n"
            "[Client]::Run($SwPid, $Action, $A, $B, $C)\n", encoding="utf-8")

    def command(self, action, a="", b="", c=""):
        line = ["powershell.exe", "-STA", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", self.folder + r"\client.ps1",
                "-SwPid", str(self.sw[0]), "-Action", action]
        # An empty argument can be lost on the way to Windows, so only the ones given are passed.
        return line + [item for name, value in (("-A", a), ("-B", b), ("-C", c)) if value for item in (name, value)]

    def second(self, action, a="", b="", c=""):
        done = subprocess.run(self.command(action, a, b, c), capture_output=True, text=True, timeout=300)
        self.record("client", action=action, exit=done.returncode, out=done.stdout.strip()[-500:], error=done.stderr.strip()[-1500:])
        require(done.returncode == 0, f"The second client's '{action}' failed", done.stderr.strip()[-1500:])
        return done.stdout.strip()

    def window(self, how):
        """4 restores without activating, 6 minimises. Returns whether the window is then minimised."""
        return ps(MINIMISE.replace("__PID__", str(self.sw[0])).replace("__HOW__", str(how))) == "True"

    def screenshot(self, name):
        path = self.folder + "\\" + name + ".png"
        ps(bench.SCREENSHOT.replace("PID", str(self.sw[0])).replace("FILE", path), timeout=60)
        return path

    def difference(self, one, two):
        return float(ps(DIFFERENCE.replace("__ONE__", one).replace("__TWO__", two), timeout=120))

    def bridge_lines(self, text):
        logs = Path(wsl(self.data)) / "logs"
        return {line for log in logs.glob("bridge-*.log") for line in log.read_text(encoding="utf-8", errors="replace").splitlines()
                if text in line}


def notices_by_step(folder):
    """{step: {"part ModifyNotify", ...}} from the client's two logs; a notice belongs to the last step begun before it."""
    def lines(name):
        path = Path(wsl(folder)) / name
        return [line.split("|", 1) for line in path.read_text(encoding="utf-8-sig").splitlines() if "|" in line] if path.exists() else []

    steps = sorted((int(at), text[len("step "):]) for at, text in lines("steps.log"))
    found = {step: set() for _, step in steps}
    for at, text in lines("notices.log"):
        begun = [step for start, step in steps if start <= int(at)]
        if begun:
            found[begun[-1]].add(text)
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12flag")
    parser.add_argument("--cases", nargs="*", choices=CASES, default=CASES)
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--hand", action="store_true", help="The check by hand: two rounds, ended by files (see above)")
    args = parser.parse_args()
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
        r.record("case", name=name, verdict=verdict, evidence=evidence)
        print(f"{verdict:7} {name}")
        if verdict != "ok":
            (unknown if verdict == "unknown" else failed).append(name)
            print(json.dumps(evidence, indent=1, default=str)[:3000])

    def guarded(name, body):
        # One step's error must not skip the others.
        try:
            body()
        except Exception as error:  # noqa: BLE001
            expect(name, False, dict(error=repr(error)))

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        fixtures = r.folder + r"\fixtures"
        ps(f"New-Item -ItemType Directory -Force '{fixtures}' | Out-Null")
        solo, other, assembly = r.ok("build the fixtures", BUILD, params=dict(folder=fixtures, pid=r.sw[0]), output=fixtures)["result"]
        pristine = Path(wsl(r.folder)) / "pristine"
        shutil.copytree(wsl(fixtures), pristine)
        count = iter(range(1000))

        def folder(name):
            path = r.folder + f"\\{name}-{next(count)}"
            ps(f"New-Item -ItemType Directory '{path}' | Out-Null")
            return path

        def open_fresh(*paths):
            ps(ANSWER.replace("__PID__", str(r.sw[0])))  # a box a failed step left up
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            for source in pristine.iterdir():
                if source.suffix.upper() in (".SLDPRT", ".SLDASM"):
                    shutil.copyfile(source, Path(wsl(fixtures)) / source.name)
            r.ok("open", flag_check.OPEN, params=dict(paths="|".join(paths)))

        if args.hand:
            by_hand()
            return

        def by_hand():
            readings = []
            for number, held in ((1, False), (2, True)):
                open_fresh(solo)
                r.clear()
                r.window(9)
                r.second("view", solo)
                if held:
                    require(r.flag("true"), "The flag could not be set")
                done = r.folder + f"\\done-{number}"
                print(f"ROUND {number} is ready. Ask the person to do the steps; when they say done, create {wsl(done)}", flush=True)
                deadline = monotonic() + 1800
                while not Path(wsl(done)).exists():
                    require(monotonic() < deadline, "Nobody answered within 30 minutes")
                    sleep(1)
                readings.append(r.flag())
                if held:
                    r.flag("false")
                r.record("hand.round", number=number, held=held, flagAtDone=readings[-1])
            print(f"Round 1 had the flag false and read {readings[0]} at the end; round 2 held it true and read {readings[1]}.")
            if readings != [False, True]:
                raise SystemExit("unknown: the flag was not as intended at the end of a round, so the comparison shows nothing")

        def round_of_changes(window, held):
            where = folder("notices")
            steps = where + r"\steps.log"
            open_fresh(solo, assembly)
            r.clear()
            r.window(4)
            for path in (assembly, solo):
                r.second("view", path)
            before = r.screenshot(f"before-{window}-{held}")
            require(r.window(6 if window == "minimised" else 4) == (window == "minimised"), "The window is not " + window)
            observer = subprocess.Popen(r.command("observe", solo, assembly, where), stdout=subprocess.PIPE,
                                        stderr=subprocess.PIPE, text=True)
            proven = True  # the held round really ran with the flag true, from start to end of each phase

            def phase(action):
                nonlocal proven
                if not held:
                    r.second(action, solo + "|" + assembly, steps)
                    proven = proven and not r.flag()
                    return
                proven = r.flag("true") and proven
                try:
                    r.second(action, solo + "|" + assembly, steps)
                    proven = r.flag() and proven
                finally:
                    r.flag("false")

            try:
                deadline = monotonic() + 120
                while not Path(wsl(where + r"\ready")).exists():
                    require(observer.poll() is None and monotonic() < deadline, "The observer did not start",
                            observer.poll() is not None and observer.stderr.read()[-1500:])
                    sleep(1)
                phase("edit")
                sleep(2)
                # Nothing is activated or redrawn between the change and this picture. Minimised, it is taken right after restoring.
                shown = r.screenshot(f"after-{window}-{held}")
                r.second("redraw", solo)
                redrawn = r.screenshot(f"redrawn-{window}-{held}")
                changed, stale = r.difference(before, redrawn), r.difference(shown, redrawn)
                label = "right after restoring" if window == "minimised" else window
                expect(f"drawn: {label}, flag {'held' if held else 'false'}",
                       "unknown" if not proven or changed < 0.02 else stale < changed / 4,
                       dict(changed=changed, stale=stale, flagProven=proven, pictures=r.folder))
                phase("close")
                sleep(2)
                require(observer.poll() is None, "The observer ended before the changes did")
            finally:
                Path(wsl(where + r"\stop")).write_text("stop", encoding="utf-8")
                try:
                    observer.wait(timeout=60)
                except subprocess.TimeoutExpired:
                    observer.kill()
            require(not r.flag(), "The flag is left on")
            return notices_by_step(where), proven

        def judge(name, step, free, held, proven):
            document, kind = step.split()
            own = f"{document} {OWN_NOTICE[kind]}"
            evidence = dict(free=sorted(free), held=sorted(held))
            if not proven:
                expect(name, "unknown", dict(why="the flag was not read as intended through the round", **evidence))
            elif own in free or own in held:
                expect(name, free == held if own in free else "unknown", evidence)
            elif kind in NOT_RAISED_FOR_API:
                print(f"known gap: {name}: {OWN_NOTICE[kind]} was not raised with the flag false or held (API change)")
                r.record("knownGap", name=name, notice=OWN_NOTICE[kind], **evidence)
                stands_in = NOT_RAISED_FOR_API[kind]
                if stands_in and f"{document} {stands_in}" not in free:
                    expect(name, "unknown", evidence)
                elif free or held:
                    expect(name, free == held, evidence)
            else:
                expect(name, "unknown", evidence)

        def notices():
            for window in ("visible", "minimised"):
                def compare(window=window):
                    free, free_proven = round_of_changes(window, False)
                    held, held_proven = round_of_changes(window, True)
                    r.record("notices", window=window, free={k: sorted(v) for k, v in free.items()},
                             held={k: sorted(v) for k, v in held.items()}, flagProven=[free_proven, held_proven])
                    label = "right after restoring" if window == "minimised" else window
                    expect(f"notices: {label}, all steps ran", len(free) == 12 and set(free) == set(held),
                           dict(free=sorted(free), held=sorted(held)))
                    for step in free:
                        judge(f"notices: {label}, {step}", step, free[step], held.get(step, set()), free_proven and held_proven)

                guarded(f"notices {window}", compare)
            r.window(4)

        def write(label, metres, reference=None):
            return r.checked(label, flag_check.DIMENSION, targets=[reference or r.describe(solo)], params=dict(metres=metres))

        def ran_as(mode, before):
            new = r.flag_lines() - before
            return any(line.rstrip().endswith(flag_check.LOGGED[mode]) for line in new if " job.commandInProgress " in line)

        def veto(mode):
            open_fresh(solo, other)
            dirtied = r.ok("unsaved changes in the bystander", DIRTY, targets=[other])
            require(dirtied.get("result") is True, "The bystander has no unsaved changes", dirtied)
            digest, before = r.sha(other), r.flag_lines()
            result = r.snippet("save an undeclared part", VETO, params=dict(path=other))
            refused = [row for row in result.get("vetoedSaves") or [] if (row.get("path") or "").lower() == other.lower()]
            expect(f"{mode}: veto", bool(ran_as(mode, before) and result.get("ok") and refused
                   and (result.get("result") or {}).get("saved") is False and (result.get("result") or {}).get("stillDirty")
                   and r.sha(other) == digest), result)

        def busy(mode):
            def one(kind, begin, state, end):
                open_fresh(solo)
                r.clear()
                reference = r.describe(solo)  # before SolidWorks is busy
                dialog = None
                r.flag("true")
                try:
                    if kind == "dialog":
                        dialog = subprocess.Popen(r.command("dialog"), stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True)
                        deadline = monotonic() + 60
                        while not (during := bool(r.dialogs())) and dialog.poll() is None and monotonic() < deadline:
                            sleep(2)
                    else:
                        r.second(begin, solo)
                        during = r.second("state")
                finally:
                    r.flag("false")
                after = bool(r.dialogs()) if kind == "dialog" else r.second("state")
                if (during is not True) if kind == "dialog" else (state not in during):
                    failure = dialog.stderr.read()[-800:] if dialog is not None and dialog.poll() is not None else None
                    expect(f"{mode}: busy, {kind}", "unknown",
                           dict(why="it did not start from outside", during=during, clientError=failure, windows=r.dialogs()))
                else:
                    before = r.flag_lines()
                    refused = write(f"under an open {kind}", 0.014, reference)
                    ran = ran_as(mode, before)
                    code = (refused.get("error") or {}).get("code")
                    expect(f"{mode}: busy, {kind} survives the release and refuses a write",
                           bool(ran and after == during and code == "user_busy"), dict(during=during, after=after, result=refused))
                if kind == "dialog":
                    ps(ANSWER.replace("__PID__", str(r.sw[0])))
                    dialog.wait(timeout=60)
                else:
                    r.second(end, solo)
                done = write(f"after the {kind}", 0.016)
                expect(f"{mode}: busy, the write works after the {kind}", bool(done.get("ok")), done)

            for case in (("sketch", "sketch", "sketch=True", "unsketch"), ("command", "command", "command=True", "cancel"),
                         ("dialog", None, None, None)):
                guarded(f"{mode}: busy, {case[0]}", lambda case=case: one(*case))

        def watchdog(mode):
            for hold in ("yes", "no"):
                open_fresh(solo)
                seen_before = r.bridge_lines("watchdog.dialog ")
                answer = {}

                def submit():
                    try:
                        answer["result"] = r.snippet("raise a dialog", DIALOG, params=dict(hold=hold))
                    except Exception as error:  # noqa: BLE001
                        answer["error"] = repr(error)

                thread = Thread(target=submit, daemon=True)
                thread.start()
                deadline, seen = monotonic() + 90, set()
                while monotonic() < deadline and not seen:
                    sleep(2)
                    seen = {line for line in r.bridge_lines("watchdog.dialog ") - seen_before if str(r.sw[0]) in line}
                pressed = ps(ANSWER.replace("__PID__", str(r.sw[0])))
                thread.join(timeout=120)
                name = f"{mode}: watchdog, dialog {'in a hold' if hold == 'yes' else 'after the read sections'}"
                expect(name, bool(seen and answer.get("result", {}).get("ok") and not r.flag()),
                       dict(seen=sorted(seen), pressed=pressed, answer=answer))

        def ui(mode):
            open_fresh(solo)
            r.clear()
            done = write("before the command", 0.018)
            r.second("command")
            started = r.second("state")
            r.second("cancel")
            ended = r.second("state")
            expect(f"{mode}: ui, a command starts and ends after a write",
                   bool(done.get("ok") and "command=True" in started and "command=False" in ended),
                   dict(write=done, started=started, ended=ended))

        def times(mode):
            for window, how in (("visible", 4), ("minimised", 6)):
                seconds = {"dimension": [], "first save": []}
                open_fresh(solo)
                require(r.window(how) == (window == "minimised"), "The window is not " + window)
                for sample in range(3):
                    started = monotonic()
                    done = write("timed", 0.02 + sample / 1000)
                    seconds["dimension"].append(monotonic() - started)
                    require(done.get("ok"), "The timed write failed", done)
                    title = r.ok("a new part", flag_check.NEW_PART)["result"]
                    reference = r.describe("doc:" + title)
                    started = monotonic()
                    done = r.checked("timed first save", flag_check.FIRST_SAVE, effects="writes-new-files", targets=[reference],
                                     params=dict(title=title, fileName="first.SLDPRT"), output=folder("first"))
                    seconds["first save"].append(monotonic() - started)
                    require(done.get("ok"), "The timed first save failed", done)
                require(r.window(how) == (window == "minimised"), "The window did not stay " + window)
                summary = {name: round(median(values), 2) for name, values in seconds.items()}
                print(f"{mode}: median seconds, window {window}: {summary}")
                expect(f"{mode}: times with the window {window}", True, dict(median=summary, all=seconds))
            r.window(4)

        if "notices" in args.cases:
            r.mode("off")
            notices()
        for mode in MODES:
            passes = [(name, body) for name, body in (("veto", veto), ("busy", busy), ("watchdog", watchdog), ("ui", ui),
                                                      ("times", times)) if name in args.cases]
            if passes:
                guarded(f"{mode}: the bridge", lambda mode=mode: r.mode(mode))
            for name, body in passes:
                guarded(f"{mode}: {name}", lambda body=body, mode=mode: body(mode))
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    if failed:
        raise SystemExit("FAILED: " + ", ".join(failed) + ("; unknown: " + ", ".join(unknown) if unknown else ""))
    if unknown:
        raise SystemExit("UNKNOWN, not passed: " + ", ".join(unknown))
    if not args.hand:
        print("PASSED")


if __name__ == "__main__":
    main()
