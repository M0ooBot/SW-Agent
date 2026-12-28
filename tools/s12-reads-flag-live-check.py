#!/usr/bin/env python3
r"""Live check of CommandInProgress in read jobs (SPEC/12 "CommandInProgress in reads"), through a Debug test-instance bridge.

It starts its own disposable SolidWorks, builds disposable files under C:\SwAgentSpikes\reads-flag, and reads the flag and changes
the session from outside SW-Agent through the running object table. It never touches the installed SW-Agent, its data, or another
SolidWorks. "off" is the read setting off (today's behaviour), "on" the default; both are the same build.

  powershell.exe -ExecutionPolicy Bypass -File C:\SwAgentBuild\reads-command-flag\tools\dev-install.ps1 -Instance s18 -SkipTask -SkipWsl \
      -SkipWindowsClaude -SkipWindowsCodex
  python3 tools/s12-reads-flag-live-check.py 2026 --cases timing
  python3 tools/s12-reads-flag-live-check.py 2026 --cases changes,killed,left

Cases:
  timing   the same reads with 16 and with 50 documents open, off and on alternating; values compared; the worker's own log gives
           the longest continuous hold.
  changes  a second process edits, saves, closes, opens, switches window or selects while a read is stopped at a named point (the
           worker waits there, pumping COM, when the park file names it). Each is run off and on; outcome and words must be equal.
  killed   the worker is killed, and a read runs past its deadline, while the flag is held: it must not stay on.
  left     after reads: selection, active document, view, rollback state, suppression, feature tree rows and the undo step are as
           they were, and the window's picture is the same as after a forced redraw.

The script takes C:\SwAgentBuild\write-speed-measuring.lock itself and refuses to start while it is held.
"""

import argparse
import collections
import importlib.util
import json
from pathlib import Path
import re
import signal
from statistics import median
import sys
from threading import Thread
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("spike17", Path(__file__).with_name("spike17-read-time.py"))
spike = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(spike)
flag_check, drawing_check, ps, wsl = spike.flag_check, spike.drawing_check, spike.ps, spike.wsl
require, Failed = flag_check.require, flag_check.Failed

CASES = ["timing", "changes", "killed", "left"]
ARMS = ["off", "on"]
LIMIT = 20 * 60  # nothing new is started after this; a hold stays under 25 minutes

# The disposable SolidWorks' objects through IDispatch, from a second process.
ACT = flag_check.FLAG.split("# Through IDispatch")[0] + r"""
function Call($on, $name, $how, $values) { [System.__ComObject].InvokeMember($name, [System.Reflection.BindingFlags]$how, $null, $on, $values) }
$path = '__PATH__'
$title = [System.IO.Path]::GetFileName($path)
switch ('__WHAT__') {
  'edit' { $doc = Call $sw 'GetOpenDocumentByName' InvokeMethod @($path); $dim = Call $doc 'Parameter' InvokeMethod @('D1@Boss-Extrude1')
           $null = Call $dim 'SystemValue' SetProperty @([double]((Call $dim 'SystemValue' GetProperty $null) + 0.001))
           $null = Call $doc 'EditRebuild3' 'InvokeMethod, GetProperty' $null; 'edited' }
  'save' { $doc = Call $sw 'GetOpenDocumentByName' InvokeMethod @($path); $null = Call $doc 'Save2' InvokeMethod @($true); 'saved' }
  'close' { $null = Call $sw 'CloseDoc' InvokeMethod @($title); 'closed' }
  'open' { $null = Call $sw 'OpenDoc' InvokeMethod @($path, 1); 'opened' }
  'switch' { $null = Call $sw 'ActivateDoc' InvokeMethod @($title); 'switched' }
  'select' { $doc = Call $sw 'GetOpenDocumentByName' InvokeMethod @($path)
             Call $doc 'SelectByID' InvokeMethod @('Front Plane', 'PLANE', [double]0, [double]0, [double]0) }
}
"""

# What a read must leave as it was.
STATE = r'''
var rows = new List<string>();
rows.Add("active=" + ((ModelDoc2?)ctx.Sw.ActiveDoc)?.GetTitle());
foreach (var doc in ((object[])ctx.Sw.GetDocuments()).Cast<ModelDoc2>().OrderBy(d => d.GetTitle()))
{
    var selection = (SelectionMgr)doc.SelectionManager;
    rows.Add($"{doc.GetTitle()} visible={doc.Visible} dirty={doc.GetSaveFlag()} stamp={doc.GetUpdateStamp()} selected={selection.GetSelectedObjectCount2(-1)}");
    var view = (ModelView?)doc.ActiveView;
    if (view != null)
        rows.Add($"view scale={view.Scale2:R} orientation={string.Join(",", (double[])view.Orientation3.ArrayData)} translation={string.Join(",", (double[])view.Translation3.ArrayData)}");
    for (var feature = (Feature?)doc.FirstFeature(); feature != null; feature = (Feature?)feature.GetNextFeature())
        rows.Add($"  {feature.Name} rolledBack={feature.IsRolledBack()} suppressed={feature.IsSuppressed()}");
}
ctx.SetResult(rows);
'''
# A selection, a turned view and a rollback bar for the reads to leave alone; the dimension change is the undo step.
MARK = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
int errors = 0;
_ = ctx.Sw.ActivateDoc3(doc.GetTitle(), false, 0, ref errors);
doc.ShowNamedView2("*Isometric", -1);
doc.ViewZoomtofit2();
_ = doc.FeatureManager.EditRollback((int)SolidWorks.Interop.swconst.swMoveRollbackBarTo_e.swMoveRollbackBarToBeforeFeature, "Boss-Extrude50");
doc.ClearSelection2(true);
_ = doc.Extension.SelectByID2("Boss-Extrude10", "BODYFEATURE", 0, 0, 0, false, 0, null, 0);
var suppressed = doc.EditSuppress2();
doc.ClearSelection2(true);
_ = doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
ctx.SetResult(suppressed);
'''
UNDO = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
bool Suppressed() => ((Feature)((PartDoc)doc).FeatureByName("Boss-Extrude10")).IsSuppressed();
var before = Suppressed();
doc.EditUndo2(1);
var after = Suppressed();
_ = doc.FeatureManager.EditRollback((int)SolidWorks.Interop.swconst.swMoveRollbackBarTo_e.swMoveRollbackBarToEnd, "");
ctx.SetResult(new[] { before, after });
'''
# 50 documents as a real session holds them, most loaded by an assembly and without a window: opening 50 windows ends
# the disposable SolidWorks.
MANY = r'''
int errors = 0, warnings = 0;
var folder = ctx.Params.GetString("folder");
var assembly = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(9), 0, 0, 0) ?? throw new InvalidOperationException("No assembly template.");
var title = assembly.GetTitle();
ctx.Sw.DocumentVisible(false, 1);
try
{
    for (var index = 9; index < 42; index++)
    {
        var path = System.IO.Path.Combine(folder, $"copy{index}.SLDPRT");
        _ = ctx.Sw.OpenDoc6(path, 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"{path} did not open ({errors}).");
        _ = ctx.Sw.ActivateDoc3(title, false, 0, ref errors);
        _ = ((AssemblyDoc)assembly).AddComponent5(path, 0, "", false, "", index * 0.05, 0, 0) ?? throw new InvalidOperationException("No component.");
    }
}
finally { ctx.Sw.DocumentVisible(true, 1); }
assembly.ForceRebuild3(false);
if (!assembly.Extension.SaveAs3(System.IO.Path.Combine(folder, "many.SLDASM"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException($"Not saved ({errors}).");
ctx.Sw.CloseAllDocuments(true);
ctx.SetResult(1);
'''
PICTURE = r"""
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class Shot { public struct R { public int L, T, Ri, B; }
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr w, out R r); [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr w, IntPtr dc, uint flags); }'
$w = (Get-Process -Id __SWPID__).MainWindowHandle
$r = New-Object Shot+R; $null = [Shot]::GetWindowRect($w, [ref]$r)
$bmp = New-Object System.Drawing.Bitmap(($r.Ri - $r.L), ($r.B - $r.T)); $g = [System.Drawing.Graphics]::FromImage($bmp)
$dc = $g.GetHdc(); $null = [Shot]::PrintWindow($w, $dc, 2); $g.ReleaseHdc($dc); $bmp.Save('__FILE__'); "$($bmp.Width)x$($bmp.Height)"
"""


class Run(spike.Run):
    def __init__(self, args):
        super().__init__(args)
        self.folder = self.folder.replace("command-flag", "reads-flag").replace("drawing-live", "reads-flag")
        ps(f"New-Item -ItemType Directory -Force '{self.folder}\\park' | Out-Null")
        self.evidence.close()
        self.evidence = open(wsl(self.folder) + "/evidence.jsonl", "a", encoding="utf-8")
        self.arm = None
        self.began = monotonic()

    def environment(self):
        env = super().environment()
        if env is None:
            return None
        env["SWAGENT_READ_STAGE_PARK"] = self.folder + r"\park"
        env["WSLENV"] += ":SWAGENT_READ_STAGE_PARK"
        return env

    def late(self):
        return monotonic() - self.began > LIMIT

    def use(self, arm):
        """The setting is read once per worker, so the bridge is restarted."""
        if arm == self.arm:
            return
        if self.arm is not None:
            self.stop_bridge()
        Path(wsl(self.data + r"\command-in-progress-reads.txt")).write_text(arm, encoding="utf-8")
        self.start_bridge("auto")
        self.arm = arm

    def act(self, what, path):
        script = ACT.replace("__SWPID__", str(self.sw[0])).replace("__WHAT__", what).replace("__PATH__", path)
        answer = ps(script)
        self.record("act", what=what, path=path, answer=answer)
        require(answer and answer != "missing" and answer != "False", f"The second process could not {what}", answer)

    def park(self, point):
        Path(wsl(self.folder + r"\park\park")).write_text(point, encoding="utf-8")

    def parked(self, timeout=90):
        file = Path(wsl(self.folder + r"\park\parked"))
        deadline = monotonic() + timeout
        while monotonic() < deadline:
            if file.exists():
                return True
            sleep(0.2)
        return False

    def go(self):
        for name in ("park", "parked"):
            Path(wsl(self.folder + rf"\park\{name}")).unlink(missing_ok=True)

    def log_lines(self, event):
        lines = []
        for log in Path(wsl(self.data + r"\logs")).glob("*"):
            if log.is_file():
                lines += [line for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if event in line]
        return sorted(lines)


class Reading:
    """One sw_run_snippet on its own thread, so the second process can act while it runs."""

    def __init__(self, r, **arguments):
        self.result = None
        self.error = None

        def call():
            try:
                self.result = r.call("sw_run_snippet", timeout=600, **arguments)
            except Exception as error:  # noqa: BLE001
                self.error = repr(error)

        self.thread = Thread(target=call, daemon=True)
        self.thread.start()

    def done(self):
        self.thread.join(timeout=600)
        require(not self.thread.is_alive() and self.error is None, "The read did not come back", self.error)
        return self.result


def normal(result, folder):
    """What the agent is told, without what differs from run to run."""
    error = result.get("error") or {}

    def plain(text):
        return re.sub(r"\d+ ?ms|[0-9a-f]{8}-[0-9a-f-]{27,}|\b[cj]_[0-9A-Z]{26}\b", "#", (text or "").replace(folder, "<run>"))

    findings = result.get("findings") or error.get("findings") or []
    return dict(ok=result.get("ok"), value="value" in result or "result" in result, verification=result.get("verification"),
                code=error.get("code"), ruleId=error.get("ruleId"), message=plain(error.get("message")),
                findings=sorted((f.get("kind"), plain(f.get("path")), plain(f.get("detail"))) for f in findings))


def fixtures_of(r):
    folder = r.folder + r"\fixtures"
    ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
    r.use("on")
    r.ok("build", spike.BUILD, params=dict(folder=folder, pid=r.sw[0]), output=folder)
    ps(" ; ".join(f"Copy-Item -Force '{folder}\\light.SLDPRT' '{folder}\\copy{index}.SLDPRT'" for index in range(43)))
    return folder


def timing(r, folder, expect, rounds, counts):
    def path(leaf):
        return folder + "\\" + leaf

    others = ["p1.SLDPRT", "p2.SLDPRT", "two.SLDASM", "edit.SLDASM", "one.SLDDRW", "heavy.SLDPRT"]
    cases = {16: ["light.SLDPRT", *[f"copy{i}.SLDPRT" for i in range(9)], *others],
             50: ["light.SLDPRT", *[f"copy{i}.SLDPRT" for i in range(9)], *others, "many.SLDASM"]}
    if 50 in counts:
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        r.ok("build the assembly of many", MANY, params=dict(folder=folder), output=folder)

    def snippet(code, target, verification):
        return lambda: r.call("sw_run_snippet", timeout=900, code=code, purpose="SPEC/12 reads: time a read.", effects="read-only",
                              targets=[path(target)], verification=verification)

    reads = {
        "verified, trivial": snippet("ctx.SetResult(1);", "light.SLDPRT", "verified"),
        "observed, trivial": snippet("ctx.SetResult(1);", "light.SLDPRT", "observed"),
        "observed, walk of the heavy part": snippet(spike.WALK, "heavy.SLDPRT", "observed"),
        "sw_feature_tree, heavy part": lambda: r.call("sw_feature_tree", timeout=900, file=path("heavy.SLDPRT")),
    }
    values = collections.defaultdict(set)
    seconds = collections.defaultdict(list)
    holds = collections.defaultdict(list)
    for count, leaves in cases.items():
        if count not in counts:
            continue
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        for first in range(0, len(leaves), 10):  # in steps: 50 opens in one call are a long snippet
            opened = r.ok("open", spike.OPEN, params=dict(paths="|".join(path(leaf) for leaf in leaves[first:first + 10])))["result"]
            r.record("opened", documents=opened)
        for index in range(rounds):
            for arm in (ARMS if index % 2 == 0 else ARMS[::-1]):
                if r.late():
                    break
                r.use(arm)
                reads["observed, trivial"]()  # the new worker's warm-up, not counted
                for name, read in reads.items():
                    if count == 50 and name.startswith("sw_feature"):
                        continue
                    before = len(r.log_lines("job.readCommandFlag"))
                    clock = monotonic()
                    result = read()
                    took = monotonic() - clock
                    found = result.get("value", result.get("result"))
                    if isinstance(found, dict) and "text" in found:
                        found = found["text"]
                    values[count, name].add(json.dumps(found if found is not None else result.get("rows"), sort_keys=True))
                    lines = r.log_lines("job.readCommandFlag")[before:]
                    r.record("read", documents=opened, name=name, arm=arm, round=index, seconds=took, ok=result.get("ok", True),
                             holds=lines, error=result.get("error"))
                    require(not r.flag(), "The flag is on after a read", name)
                    seconds[count, name, arm].append(took)
                    for line in lines:
                        holds[count, name].append(int(re.search(r"longestMs=(\d+)", line).group(1)))
    print(f"{'documents':9} {'read':34} {'off s':>8} {'on s':>8} {'longest hold ms':>16}")
    for count, name in sorted({key[:2] for key in seconds}):
        off, on = seconds[count, name, "off"], seconds[count, name, "on"]
        row = dict(documents=count, name=name, off=median(off) if off else None, on=median(on) if on else None,
                   longestMs=max(holds[count, name], default=None), n=(len(off), len(on)))
        r.record("timing", **row)
        print(f"{count:9} {name:34} {row['off'] or 0:8.2f} {row['on'] or 0:8.2f} {str(row['longestMs']):>16}")
        expect(f"timing: same value off and on, {count} open, {name}", len(values[count, name]) == 1, list(values[count, name])[:3])


def changes(r, folder, expect, wanted, verifications):
    def path(leaf):
        return folder + "\\" + leaf

    target, bystander, third, spare = path("light.SLDPRT"), path("copy0.SLDPRT"), path("copy1.SLDPRT"), path("copy2.SLDPRT")
    keep = folder + r"\keep"
    ps(f"New-Item -ItemType Directory -Force '{keep}' | Out-Null; Copy-Item -Force '{target}','{bystander}' '{keep}'")
    kinds = dict(edit=("edit", target), editOther=("edit", bystander), save=("save", target), close=("close", bystander),
                 open=("open", spare), switch=("switch", bystander), select=("select", target))
    # (verification, point, the park point to stop at first). "held" says whether the flag is held there when it is on.
    points = [("verified", "baseline.capture|copy1", None, True), ("verified", "callback", None, False),
              ("verified", "verify.compare|copy1", None, True), ("observed", "observed.document|copy1", None, True),
              ("observed", "observed.script", None, False), ("observed", "observed.document|copy1", "observed.script", True)]
    outcomes = {}
    points = [row for row in points if not verifications or row[0] in verifications]
    cells = [(row, kind) for row in points for kind in kinds if not wanted or kind in wanted]
    # One worker restart for each arm, not for each case.
    for arm in ARMS:
        for (verification, point, first, held), kind in cells:
            label = f"{verification} at {point}" + (" after the script" if first else "")
            if r.late():
                break
            what, on = kinds[kind]
            r.use(arm)
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            ps(f"Copy-Item -Force '{keep}\\light.SLDPRT','{keep}\\copy0.SLDPRT' '{folder}'")
            r.ok("open", spike.OPEN, params=dict(paths="|".join([bystander, third, target])))
            if kind == "save":
                r.ok("dirty", spike.DIRTY, params=dict(paths=target), targets=[target])
            r.go()
            r.park(first or point)
            reading = Reading(r, code="ctx.SetResult(1);", purpose="SPEC/12 reads: a change during a read.", effects="read-only",
                              targets=[target], verification=verification)
            stopped = r.parked(60)
            if stopped and first:
                Path(wsl(r.folder + r"\park\park")).write_text(point, encoding="utf-8")
                Path(wsl(r.folder + r"\park\parked")).unlink()
                stopped = r.parked(60)
            flag = None
            if stopped:
                flag = r.flag()
                r.act(what, on)
            r.go()
            result = reading.done()
            seen = normal(result, r.folder)
            r.record("change", point=label, kind=kind, arm=arm, stopped=stopped, flag=flag, seen=seen, result=result)
            outcomes[label, kind, arm] = (stopped, flag, seen, held)
            require(not r.flag(), "The flag is on after a read", label)
            print(f"        {arm} {label}, {kind}: ok={seen['ok']} code={seen['code']} findings={[f[0] for f in seen['findings']]}", flush=True)
    for (verification, point, first, held), kind in cells:
        label = f"{verification} at {point}" + (" after the script" if first else "")
        name = f"changes: {label}, {kind}"
        off, on = outcomes.get((label, kind, "off")), outcomes.get((label, kind, "on"))
        if not (off and on and off[0] and on[0]):
            expect(name, "unknown", dict(why="not run, or the read did not stop at the point", off=off and off[:2], on=on and on[:2]))
            continue
        expect(f"{name}: flag held only where it should be", off[1] is False and on[1] is held, dict(off=off[1], on=on[1], held=held))
        expect(f"{name}: same outcome and words", off[2] == on[2], dict(off=off[2], on=on[2]))


def killed(r, folder, expect):
    target = folder + "\\light.SLDPRT"
    r.use("on")
    # A read past its deadline is ended the same way, by the bridge ending the worker.
    for verification, point in (("verified", "baseline.capture"), ("observed", "observed.document")):
        name = f"killed: the worker is killed in the {verification} read"
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        r.ok("open", spike.OPEN, params=dict(paths=target))
        r.go()
        r.park(point)
        reading = Reading(r, code="ctx.SetResult(1);", purpose="SPEC/12 reads: killed while held.", effects="read-only",
                          targets=[target], verification=verification)
        stopped = r.parked()
        before = r.flag() if stopped else None
        pids = r.worker_pids()
        if stopped:
            r.kill_worker()
        result = reading.done()
        r.go()
        after = []
        for _ in range(20):
            after.append(r.flag())
            if not after[-1]:
                break
            sleep(3)
        replaced = set(pids) != set(r.worker_pids())
        r.record("killed", name=name, stopped=stopped, before=before, after=after, replaced=replaced, result=result)
        expect(name, bool(stopped and before and after and not after[-1] and replaced),
               dict(stopped=stopped, before=before, after=after, replaced=replaced, result=result))
        r.clear()


def left(r, folder, expect):
    def path(leaf):
        return folder + "\\" + leaf

    target = path("heavy.SLDPRT")
    r.use("on")
    r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
    r.ok("open", spike.OPEN, params=dict(paths="|".join([path("light.SLDPRT"), path("copy0.SLDPRT"), target])))

    def state():
        return r.ok("state", STATE)["result"]

    def picture(name):
        file = r.folder + rf"\{name}.png"
        r.record("picture", name=name, size=ps(PICTURE.replace("__SWPID__", str(r.sw[0])).replace("__FILE__", file)))
        return Path(wsl(file)).read_bytes()

    for arm in ARMS:
        r.use(arm)
        require(r.ok("mark", MARK, params=dict(path=target), targets=[target])["result"] is True, "The feature was not suppressed")
        before = state()
        sleep(3)
        first = picture(f"before-{arm}")
        for verification in ("verified", "observed"):
            result = r.call("sw_run_snippet", timeout=600, code="ctx.SetResult(1);", purpose="SPEC/12 reads: what a read leaves.",
                            effects="read-only", targets=[target], verification=verification)
            require(result.get("ok"), "The read failed", result)
        r.call("sw_feature_tree", timeout=600, file=target)
        require(not r.flag(), "The flag is on after the reads")
        sleep(3)
        second = picture(f"after-{arm}")
        after = state()
        expect(f"left {arm}: selection, active document, view, rollback, suppression and tree as before", before == after,
               dict(before=before, after=after))
        expect(f"left {arm}: the window's picture is unchanged", first == second, dict(files=[f"before-{arm}.png", f"after-{arm}.png"]))
        # The undo step the mark left is still the next one.
        values = r.ok("undo", UNDO, params=dict(path=target), targets=[target])["result"]
        expect(f"left {arm}: undo still takes back the edit made before the reads", values == [True, False], values)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(flag_check.s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s18")
    parser.add_argument("--cases", default=",".join(CASES))
    parser.add_argument("--kinds", default="", help="changes: only these, comma separated")
    parser.add_argument("--verifications", default="", help="changes: verified, observed")
    parser.add_argument("--counts", default="16,50", help="timing: how many documents open")
    parser.add_argument("--rounds", type=int, default=2)
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = flag_check.take_lock()
    began = monotonic()
    try:
        check(args)
    finally:
        release()
        print(f"Lock held {monotonic() - began:.0f} s")


def check(args):
    r = Run(args)
    failed, unknown = [], []

    def expect(name, ok, evidence=None):
        verdict = "unknown" if ok == "unknown" else "ok" if ok else "FAIL"
        r.record("case", name=name, verdict=verdict, evidence=None if verdict == "ok" else evidence)
        print(f"{verdict:7} {name}", flush=True)
        if verdict != "ok":
            (unknown if verdict == "unknown" else failed).append(name)
            print(json.dumps(evidence, indent=1, default=str)[:3000])

    print(r.folder, flush=True)
    r.record("note", text="beside CFD (cores 0-7): times compare only within this run")
    try:
        r.start_solidworks()
        folder = fixtures_of(r)
        for case in args.cases.split(","):
            try:
                if case == "timing":
                    timing(r, folder, expect, args.rounds, [int(n) for n in args.counts.split(",")])
                elif case == "changes":
                    changes(r, folder, expect, args.kinds.split(",") if args.kinds else [],
                            args.verifications.split(",") if args.verifications else [])
                elif case == "killed":
                    killed(r, folder, expect)
                else:
                    left(r, folder, expect)
            except Exception as error:  # noqa: BLE001
                expect(case, False, dict(error=repr(error)))
            finally:
                r.go()
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
    finally:
        try:
            if r.sw and r.alive():
                r.clear()
        finally:
            r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    print("PASSED" if not failed and not unknown else f"FAIL {len(failed)}: {failed[:20]}  unknown {len(unknown)}: {unknown[:20]}")


if __name__ == "__main__":
    main()
