#!/usr/bin/env python3
"""What a checked write says when a document is closed under it (SPEC/12 "Closes"): a probe that records, it judges nothing.

Usage, from WSL:  python3 tools/s12-closed-document-probe.py OUT.jsonl INSTANCES
INSTANCES are installed test instances, comma-separated, each run on its own SolidWorks 2026 under the measuring lock.
"""
import argparse, hashlib, importlib.util, json, sys, signal
from pathlib import Path
from threading import Thread
from time import sleep, strftime, monotonic
spec = importlib.util.spec_from_file_location("c", Path(__file__).with_name("s12-clean-documents-live-check.py"))
c = importlib.util.module_from_spec(spec); spec.loader.exec_module(c)
for number in (signal.SIGTERM, signal.SIGHUP):
    signal.signal(number, lambda received, frame: sys.exit(128 + received))
OUT = Path(sys.argv[1])
def log(**kw):
    kw["at"] = strftime("%H:%M:%S"); print(json.dumps(kw, default=str)[:1500], flush=True)
    with OUT.open("a") as f: f.write(json.dumps(kw, default=str) + "\n")
STATE = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
if (doc is null) { ctx.SetResult(null); return; }
var dirty = doc.GetSaveFlag();
for (var feature = (Feature)doc.FirstFeature(); feature is not null; feature = (Feature)feature.GetNextFeature())
    for (var mate = (Feature)feature.GetFirstSubFeature(); mate is not null; mate = (Feature)mate.GetNextSubFeature())
    {
        if (mate.GetTypeName2() != "MateDistanceDim") continue;
        var distance = (Dimension)((DisplayDimension)mate.GetFirstDisplayDimension()).GetDimension2(0);
        ctx.SetResult(new { dirty, metres = distance.SystemValue });
        return;
    }
ctx.SetResult(new { dirty, metres = -1.0 });
'''
CLOSE_OWN = 'ctx.Sw.CloseDoc("mated.SLDDRW"); ctx.Sw.CloseDoc("mated.SLDASM"); ctx.SetResult(ctx.Sw.GetDocumentCount());'
CLOSE_TOUCH = '''var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
ctx.Sw.CloseDoc("mated.SLDDRW"); ctx.Sw.CloseDoc("mated.SLDASM");
ctx.SetResult(doc.GetTitle());'''
CHECKED_CLOSE = c.MATE.replace("return;", 'ctx.Sw.CloseDoc("mated.SLDDRW"); ctx.Sw.CloseDoc("mated.SLDASM");\n        return;')

def session(instance):
    args = argparse.Namespace(year="2026", instance=instance, sizes=c.SIZES, keep_solidworks=False, cases=[])
    fixtures = c.fixtures_for(args)
    r = c.Run(args)
    path = lambda leaf: fixtures + "\\" + leaf
    asm, drw = path("mated.SLDASM"), path("mated.SLDDRW")
    sha = lambda: hashlib.sha256(Path(c.wsl(asm)).read_bytes()).hexdigest()[:10]
    workers = lambda: c.ps("(Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'SwAgent.Host.exe' -and $_.CommandLine -match '" + instance + "' }).ProcessId -join ','")
    alive = lambda: c.ps(f"@(Get-Process -Id {r.sw[0]} -ErrorAction SilentlyContinue).Count") == "1"
    def attached():
        began = monotonic()
        while True:
            s = r.call("sw_status")
            if (s.get("solidWorks") or {}).get("pid") == r.sw[0] and s.get("state") == "ready":
                return dict(after=round(monotonic() - began, 1), state="ready")
            if monotonic() - began > 30:
                return dict(after=None, state=s.get("state"), solidWorks=s.get("solidWorks"))
            sleep(1)
    def arrange():
        if attached()["after"] is None:
            r.stop_bridge(); r.start_bridge("auto")
        r.ok("close all", c.drawing_check.RESET, params=dict(pid=r.sw[0]))
        c.ps(f"Copy-Item -Force '{path('pristine-asm.bin')}' '{asm}'; Copy-Item -Force '{path('pristine-drw.bin')}' '{drw}'")
        # 7303395 refuses every unrestricted snippet while a drawing is open, so it runs without one.
        shown = [asm] if instance == "wsold" else [drw, asm]
        r.ok("open", c.OPEN, params=dict(shown="|".join(shown), hidden="|".join([path("p2.SLDPRT"), path("p3.SLDPRT")])))
        for leaf in shown:
            r.ok("save", c.SAVE_SHOWN, params=dict(path=leaf), targets=[leaf])
        return r.ok("state", STATE, params=dict(path=asm))["result"], sha()
    def finish(result, seconds=240):
        deadline = monotonic() + seconds
        while result.get("pending") and monotonic() < deadline:
            sleep(2); result = r.call("sw_change", timeout=600, id=result["id"])
        return result
    def after_case(name, result, before, disk, outside=None):
        row = dict(case=name, instance=instance, result=result, swAlive=alive(), outside=outside, before=before, diskBefore=disk)
        row["attached"] = attached()
        row["workers"] = workers()
        if row["attached"]["after"] is None:
            r.stop_bridge(); r.start_bridge("auto"); row["restartedBridge"] = True
        row["after"] = r.ok("state after", STATE, params=dict(path=asm)).get("result")
        row["diskAfter"] = sha()
        row["result"] = {k: result.get(k) for k in ("ok", "error", "summary", "outcome", "stage", "findings", "documents",
                         "requestedWriteCompleted", "changeId", "result", "scriptError", "undoAvailable", "diagnostic")}
        log(**row)
    try:
        c.ps(f"Copy-Item -Force '{asm}' '{path('pristine-asm.bin')}'; Copy-Item -Force '{drw}' '{path('pristine-drw.bin')}'")
        r.start_solidworks(); r.start_bridge("auto")
        def checked(code, label):
            return finish(r.checked(label, code, targets=[r.describe(asm)]))
        def outside_close(leaves):
            script = c.CLOSE_OUTSIDE.replace("__PID__", str(r.sw[0])).replace("__FOLDER__", fixtures)
            script = script.replace("$leaves = 'mated.SLDDRW', 'mated.SLDASM'", "$leaves = @(" + ",".join(f"'{x}'" for x in leaves) + ")")
            return json.loads(c.ps(script, timeout=120))
        for name, leaves in (("outside closes drawing+target during write", ["mated.SLDDRW", "mated.SLDASM"]),
                             ("outside closes only the drawing during write", ["mated.SLDDRW"])):
            if instance == "wsold" and len(leaves) == 1:
                continue
            try:
                before, disk = arrange()
                log(case=name, instance=instance, workersBefore=workers())
                target = r.describe(asm)
                box = {}
                def act():
                    sleep(8); box.update(outside_close(leaves))
                t = Thread(target=act); t.start()
                try:
                    result = finish(r.checked(name, c.MATE_THEN_WAIT, targets=[target]))
                finally:
                    t.join()
                after_case(name, result, before, disk, box)
            except Exception as error:
                log(case=name, instance=instance, probeFailed=repr(error)[:900])
        for name, run in (("unrestricted snippet closes its target", lambda: finish(r.snippet("close own", CLOSE_OWN, targets=[asm]))),
                          ("unrestricted snippet closes its target then reads it", lambda: finish(r.snippet("close and touch", CLOSE_TOUCH, targets=[asm], params=dict(path=asm)))),
                          ("checked snippet closes its own target", lambda: checked(CHECKED_CLOSE, "checked close own"))):
            try:
                before, disk = arrange()
                log(case=name, instance=instance, workersBefore=workers())
                after_case(name, run(), before, disk)
            except Exception as error:
                log(case=name, instance=instance, probeFailed=repr(error)[:900])
        try:
            before, disk = arrange()
            stale = r.describe(asm)
            outside = outside_close(["mated.SLDDRW", "mated.SLDASM"])
            result = finish(r.checked("stale ref", c.MATE, targets=[stale]))
            after_case("outside closes between calls, then a write with the old reference", result, before, disk, outside)
        except Exception as error:
            log(case="gap", instance=instance, probeFailed=repr(error)[:900])
    finally:
        for file in c.SETTINGS:
            Path(c.wsl(r.data + "\\" + file)).unlink(missing_ok=True)
        r.close()
        log(ev="evidence", instance=instance, folder=r.folder)

release = c.waited_lock(); began = monotonic(); log(ev="lock")
try:
    for instance in sys.argv[2].split(","):
        try:
            session(instance)
        except Exception as error:
            log(ev="session failed", instance=instance, error=repr(error)[:900])
        log(ev="elapsed", minutes=round((monotonic() - began) / 60, 1))
        if monotonic() - began > 14 * 60:
            break
finally:
    release(); log(ev="released")
