#!/usr/bin/env python3
"""Reproduces a save that leaves the document unsaved after SW-Agent vetoed another save (docs/spikes/write-real-gap.md).

Usage, from WSL:  python3 -I tools/save-after-veto-probe.py OUT.jsonl REPS BUILDS VARIANTS
BUILDS are test instances installed with write-speed-bench.py install (wsnew,wsold). VARIANTS: plain (no veto), hooks (the same,
with the save notifications read in the snippet), copyfirst (another unsaved document read first), vetofirst (a vetoed save
before each), vetoonce (one vetoed save, then none), vetocmd (as vetofirst, saving with swCommands_Save). Needs the smoke
fixtures of write-speed-bench.py. Takes the measuring lock and starts its own SolidWorks 2026.
"""
import importlib.util, json, sys, shutil, hashlib, argparse
from pathlib import Path
from time import strftime
spec = importlib.util.spec_from_file_location("wsb", Path(__file__).with_name("write-speed-bench.py"))
m = importlib.util.module_from_spec(spec); spec.loader.exec_module(m)
OUT = Path(sys.argv[1]); REPS = int(sys.argv[2]); BUILDS = sys.argv[3].split(","); VARIANTS = sys.argv[4].split(",")
ROOT = r"C:\SwAgentBench\save-probe"; work = ROOT + r"\work"; path = work + r"\small-02.SLDPRT"
src = Path(m.wsl(r"C:\SwAgentBench\real-fixtures-smoke\pristine"))
def log(**kw):
    kw["at"] = strftime("%H:%M:%S"); print(json.dumps(kw), flush=True)
    with OUT.open("a") as f: f.write(json.dumps(kw) + "\n")
def stat():
    p = Path(m.wsl(path)); s = p.stat()
    return dict(mtime=s.st_mtime_ns, size=s.st_size, sha=hashlib.sha256(p.read_bytes()).hexdigest()[:8])

HOOKS = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var seen = new System.Collections.Generic.List<string>();
var part = (PartDoc)doc;
DPartDocEvents_FileSavePostNotifyEventHandler post = (int t, string f) => { seen.Add("post type=" + t + " " + System.IO.Path.GetFileName(f)); return 0; };
DPartDocEvents_FileSaveNotifyEventHandler pre = (string f) => { seen.Add("pre " + System.IO.Path.GetFileName(f)); return 0; };
part.FileSavePostNotify += post; part.FileSaveNotify += pre;
var readOnly = doc.IsOpenedReadOnly(); var dirtyBefore = doc.GetSaveFlag();
int errors = 0, warnings = 0;
var saved = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
var right = doc.GetSaveFlag();
var sizeRight = new System.IO.FileInfo(ctx.Params.GetString("path")).LastWriteTimeUtc.ToString("o");
var name = doc.GetTitle(); var count = doc.GetFeatureCount();
var end = doc.GetSaveFlag();
part.FileSavePostNotify -= post; part.FileSaveNotify -= pre;
ctx.SetResult(new { saved, errors, warnings, readOnly, dirtyBefore, right, end, written = sizeRight, seen });
'''
PLAIN = r'''
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var readOnly = doc.IsOpenedReadOnly(); var dirtyBefore = doc.GetSaveFlag();
int errors = 0, warnings = 0;
var saved = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
var right = doc.GetSaveFlag();
var written = new System.IO.FileInfo(ctx.Params.GetString("path")).LastWriteTimeUtc.ToString("o");
var name = doc.GetTitle(); var count = doc.GetFeatureCount();
var end = doc.GetSaveFlag();
ctx.SetResult(new { saved, errors, warnings, readOnly, dirtyBefore, right, end, written });
'''
REOPEN = r'''
var e = 0; var w = 0;
var doc = (ModelDoc2)ctx.Sw.OpenDoc6(ctx.Params.GetString("path"), 1, 3, "", ref e, ref w);
var has = doc.Extension.get_CustomPropertyManager("").Get("Unsaved");
ctx.Sw.CloseDoc(doc.GetTitle());
ctx.SetResult(has);
'''
COMMAND = PLAIN.replace("doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings)", "ctx.Sw.RunCommand(2, \"\")")
AFTER = 'ctx.SetResult(((ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"))).GetSaveFlag());'

def run(ready):
    info = json.loads(Path(m.wsl(ready) if "\\" in str(ready) else ready).read_text(encoding="utf-8"))
    local = m.local_app_data()
    b = object.__new__(m.Bench)
    b.args, b.root = argparse.Namespace(set="real"), ROOT
    b.pid, b.ticks, b.temp, b.current, b.level, b.stuck = info["pid"], info["startTicks"], info.get("temp"), None, 0, []
    b.record = lambda *a, **k: None
    m.ps(f"New-Item -ItemType Directory -Force '{work}' | Out-Null")
    for build in BUILDS:
        inst = m.Instance(build, local)
        log(ev="build", build=build, commit=inst.product["commit"][:8])
        b.start(inst)
        try:
            for variant in VARIANTS:
                for i in range(REPS):
                    b.close_documents()
                    shutil.copy2(src / "small-02.SLDPRT", m.wsl(path))
                    before = stat()
                    if variant in ("vetofirst", "copyfirst", "vetocmd") or (variant == "vetoonce" and i == 0):
                        shutil.copy2(src / "small-00.SLDPRT", m.wsl(work + r"\small-00.SLDPRT"))
                        b.setup("open", m.REAL_CONTEXT, open="small-00.SLDPRT:unsaved")
                        b.finish(inst.client.call("sw_run_snippet", effects="unrestricted", code=(m.SAVE_DOCUMENT if "veto" in variant else AFTER), purpose="Save probe: undeclared.", params=dict(path=work + r"\small-00.SLDPRT")))
                        b.close_documents()
                    b.setup("open", m.REAL_CONTEXT, open="small-02.SLDPRT" + (":unsaved"))
                    result = b.finish(inst.client.call("sw_run_snippet", effects="unrestricted", code=HOOKS if variant in ("hooks", "vetoonce") else COMMAND if variant == "vetocmd" else PLAIN,
                                      purpose="Save probe: declared save.", params=dict(path=path), targets=[path]))
                    record = json.loads(Path(m.wsl(inst.data + rf"\changes\{result.get('changeId')}.json")).read_text(encoding="utf-8-sig"))
                    mid = stat()
                    after = b.setup("flag after", AFTER, path=path)
                    if "documents" not in record["report"]:
                        raise SystemExit("probe failed: " + json.dumps(record["report"])[:600])
                    d = record["report"]["documents"]
                    again = None
                    if d["wroteCopies"]:
                        r2 = b.finish(inst.client.call("sw_run_snippet", effects="unrestricted", code=PLAIN, purpose="Save probe: second save.", params=dict(path=path), targets=[path]))
                        rep2 = json.loads(Path(m.wsl(inst.data + rf"\changes\{r2.get('changeId')}.json")).read_text(encoding="utf-8-sig"))["report"]["documents"]
                        again = dict(saved=len(rep2["saved"]), copies=len(rep2["wroteCopies"]), stillDirty=r2.get("result", {}).get("end"))
                    b.close_documents()
                    held_change = b.setup("reopen", REOPEN, path=path)
                    log(ev="rep", again=again, fileHasChange=held_change, build=build, variant=variant, i=i, result=result.get("result"), saved=len(d["saved"]), copies=len(d["wroteCopies"]),
                        summary=record["report"]["summary"][:120], fileWritten=mid["mtime"] != before["mtime"], sha=[before["sha"], mid["sha"]], flagAfter=after, change=result.get("changeId"), ok=result.get("ok"))
        finally:
            b.close_documents(); b.stop(inst)

lock = m.MeasuringLock(m.wsl(m.LOCK), lambda: "a SolidWorks is open" if m.ps("@(Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue).Count") != "0" else "", wait=5400, rest=0)
with lock:
    log(ev="lock")
    m.held_solidworks("2026", run)
log(ev="released")
