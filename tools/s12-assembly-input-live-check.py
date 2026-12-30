#!/usr/bin/env python3
r"""Live check of the watch over a closed part a live assembly edit opens itself (SPEC/05 §3), through a Debug test-instance
bridge, on the disposable fixtures of s12-clean-documents-live-check.py.

Install the test instance once from a Windows mirror of the branch (tools\dev-install.ps1 -Instance s12input -SkipTask), then:

  python3 tools/s12-assembly-input-live-check.py 2026
  python3 tools/s12-assembly-input-live-check.py 2024

It takes the measuring lock for one hold and starts its own SolidWorks. It never touches the installed SW-Agent or its data.

Cases: the closed part inserted and kept, inserted and mated, declared but not inserted (the worker closes it again), and
inserted by a snippet that then fails, each followed by the cleanup (once with the part
shown meanwhile); another program rewriting the part's file before SolidWorks opens it, and while the
snippet runs after the open; and the kept and not-kept writes with the clean-documents rule off, shadow and on.
"""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import signal
import sys
from threading import Thread
from time import sleep, strftime

_spec = importlib.util.spec_from_file_location("c", Path(__file__).with_name("s12-clean-documents-live-check.py"))
c = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(c)

STATE = r'''
var asm = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("asm"));
var input = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("input"));
var components = asm is null ? new object[0] : (object[])((AssemblyDoc)asm).GetComponents(true);
ctx.SetResult(new { components = components.Length, dirty = asm is not null && asm.GetSaveFlag(), inputOpen = input is not null });
'''
# The user takes over the part SW-Agent had opened hidden, then goes back to the assembly.
SHOW = r'''
var input = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("input"));
input.Visible = true;
var errors = 0;
ctx.Sw.ActivateDoc3(ctx.Params.GetString("asm"), false, 0, ref errors);
ctx.SetResult(errors);
'''
FAIL_AFTER = c.INSERT + 'throw new InvalidOperationException("Stopped after the insert.");\n'
# The snippet waits with the part loaded, so that another program can write its file then.
INSERT_THEN_WAIT = c.INSERT + 'System.Threading.Thread.Sleep(30000);\n'
# Rewrites the file with its own bytes as soon as this write's checkpoint exists, which is before SolidWorks opens the input.
BEFORE_OPEN = r'''
$ErrorActionPreference = 'Stop'
$start = (Get-Date).ToUniversalTime()
$deadline = (Get-Date).AddSeconds(240)
while ((Get-Date) -lt $deadline) {
  $copy = Get-ChildItem -Path '__BACKUPS__\*\checkpoint-*\*.sldasm' -ErrorAction SilentlyContinue | Where-Object { $_.CreationTimeUtc -gt $start }
  if ($copy) {
    [IO.File]::WriteAllBytes('__FILE__', [IO.File]::ReadAllBytes('__FILE__'))
    return "rewritten " + (Get-Date).ToUniversalTime().ToString('HH:mm:ss.fff')
  }
  Start-Sleep -Milliseconds 5
}
"no checkpoint seen"
'''
# SolidWorks holds the loaded part's file: where it forbids the rewrite, only the write time can be changed.
AFTER_OPEN = r'''
Start-Sleep -Seconds 12
try { [IO.File]::WriteAllBytes('__FILE__', [IO.File]::ReadAllBytes('__FILE__')); "rewritten" }
catch { [IO.File]::SetLastWriteTimeUtc('__FILE__', (Get-Date).ToUniversalTime()); "rewrite refused, write time changed: " + $_.Exception.Message }
'''


def check(args):
    fixtures = c.fixtures_for(args)
    r = c.Run(args)
    failed = []

    def expect(name, ok, evidence=None):
        r.record("case", name=name, verdict="ok" if ok else "FAIL", evidence=None if ok else evidence)
        print(f"{'ok' if ok else 'FAIL':7} {name}")
        if not ok:
            failed.append(name)
            print(json.dumps(evidence, default=str)[:2500])

    path = lambda leaf: fixtures + "\\" + leaf
    asm, part = path("mated.SLDASM"), path("p4.SLDPRT")

    def stamp():
        file = Path(c.wsl(part))
        return hashlib.sha256(file.read_bytes()).hexdigest()[:12], file.stat().st_mtime_ns

    def state():
        return r.ok("state", STATE, params=dict(asm=asm, input=part))["result"]

    def run(label, code, beside=None):
        """One write on a freshly opened assembly with the part closed; returns what was said and what was left."""
        r.ok("close all", c.drawing_check.RESET, params=dict(pid=r.sw[0]))
        c.ps(f"Copy-Item -Force '{path('asm.pristine')}' '{asm}'; Copy-Item -Force '{path('input.pristine')}' '{part}'")
        r.ok("open", c.OPEN, params=dict(shown=asm, hidden="|".join([path("p2.SLDPRT"), path("p3.SLDPRT")])))
        before, was = state(), stamp()
        said = {}
        other = Thread(target=lambda: said.update(other=c.ps(beside, timeout=300))) if beside else None
        if other:
            other.start()
        try:
            result, seconds, lines = r.write(label, code, targets=[r.describe(asm), part], params=dict(input=part))
        finally:
            if other:
                other.join()
        out = dict(ok=bool(result.get("ok")), message=str((result.get("error") or {}).get("message") or result.get("summary")),
                   findings=[item.get("kind") for item in result.get("findings") or []], before=before, after=state(),
                   artifacts=[item.get("path") for item in result.get("findings") or [] if item.get("kind") == "artifactRetained"],
                   change=result.get("changeId"),
                   partSame=stamp() == was, lines=lines, other=said.get("other"), seconds=round(seconds, 1))
        r.record("run", label=label, **out)
        print(f"        {label}: ok {out['ok']}; components {before['components']} -> {out['after']['components']}; "
              f"input open after {out['after']['inputOpen']}; part file same {out['partSame']}; {out['seconds']} s"
              + (f"; other program: {out['other']}" if out["other"] else ""))
        if not out["ok"]:
            print(f"        {out['message'][:600]}")
            print(f"        findings {out['findings']}")
        return out

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        c.ps(f"Copy-Item -Force '{asm}' '{path('asm.pristine')}'; Copy-Item -Force '{part}' '{path('input.pristine')}'")

        kept = run("kept", c.INSERT)
        expect("kept: inserted, the part stays loaded and its file untouched", kept["ok"] and kept["after"]["components"] == 3
               and kept["after"]["inputOpen"] and kept["partSame"], kept)
        mated = run("mated", c.INSERT_MATED)
        expect("mated: inserted and mated", mated["ok"] and mated["after"]["components"] == 3 and mated["partSame"], mated)
        unused = run("declared, not inserted", c.MATE)
        expect("not kept: the worker closes the part again, its file untouched", unused["ok"] and unused["after"]["components"] == 2
               and not unused["after"]["inputOpen"] and unused["partSame"], unused)
        broke = run("failed after the insert", FAIL_AFTER)
        expect("a failure after the insert is refused and leaves the part's file untouched", not broke["ok"] and broke["partSame"], broke)
        # The component stays, named as the change's artifact: the cleanup of it restores the assembly's components and closes
        # the part the edit opened, unless someone else has taken it over.
        for shown in (False, True):
            if shown:
                broke = run("failed after the insert, part then shown", FAIL_AFTER)
                r.ok("show", SHOW, params=dict(asm=asm, input=part))
            was = stamp()
            cleaned = r.call("sw_cleanup_change", timeout=600, artifactRefs=broke["artifacts"], changeId=broke["change"])
            while cleaned.get("pending"):
                sleep(2)
                cleaned = r.call("sw_change", timeout=600, id=cleaned["id"])
            after = state()
            findings = [item.get("kind") for item in cleaned.get("findings") or []]
            retained = cleaned.get("retainedComponentInputs")
            r.record("cleanup", shown=shown, result=cleaned, after=after)
            print(f"        cleanup: ok {cleaned.get('ok')}; components {after['components']}; input open {after['inputOpen']}; "
                  f"retained {retained}; findings {findings}; "
                  f"{str((cleaned.get('error') or {}).get('message') or cleaned.get('summary'))[:300]}")
            removed = bool(cleaned.get("ok")) and after["components"] == 2 and stamp() == was
            if shown:
                expect("the cleanup leaves a part the user has taken over open and names it", removed and after["inputOpen"]
                       and retained == [part] and "componentInputRetained" in findings, dict(cleaned=cleaned, after=after))
            else:
                expect("the cleanup removes the inserted component and closes the part the edit opened", removed
                       and not after["inputOpen"] and retained == [] and "componentInputClosed" in findings,
                       dict(cleaned=cleaned, after=after))

        early = run("another program writes before the open", c.INSERT,
                    BEFORE_OPEN.replace("__BACKUPS__", r.data + r"\backups").replace("__FILE__", part))
        expect("a write before the open is refused, nothing inserted", str(early["other"]).startswith("rewritten") and not early["ok"]
               and early["after"]["components"] == 2 and "protectedFileChanged" in early["findings"]
               and "componentInputOpened" not in early["findings"], early)
        late = run("another program writes after the open", INSERT_THEN_WAIT, AFTER_OPEN.replace("__FILE__", part))
        expect("a write after the open is refused for the file it changed", not late["ok"] and "protectedFileChanged" in late["findings"],
               late)

        for label, code in (("kept", c.INSERT), ("not kept", c.MATE)):
            said = {}
            for value in (None, "shadow", "on"):
                r.setting(value)
                said[value] = run(f"clean documents {value or 'off'}, {label}", code)
            r.setting(None)
            shadow = said["shadow"]["lines"]
            expect(f"clean documents, {label}: off, shadow and on answer alike", len({(item["ok"], item["message"], item["partSame"],
                   item["after"]["components"], item["after"]["inputOpen"]) for item in said.values()}) == 1 and said["on"]["ok"]
                   and len(shadow) == 1 and c.counted(shadow[0], "disagreements") == 0,
                   {str(key): value for key, value in said.items()})
            for key, value in said.items():
                if value["lines"]:
                    print(f"        {key}: {value['lines'][0].split(' route=')[-1]}")
        r.ok("close all", c.drawing_check.RESET, params=dict(pid=r.sw[0]))
    finally:
        for file in c.SETTINGS:
            Path(c.wsl(r.data + "\\" + file)).unlink(missing_ok=True)
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    return failed


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(c.s2.SOLIDWORKS))
    parser.add_argument("--instance", default="s12input", choices=["s12input"])
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    args.sizes, args.cases = c.SIZES, []
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    release = c.waited_lock()
    try:
        failed = check(args)
    finally:
        release()
    if failed:
        raise SystemExit("FAILED: " + ", ".join(failed))
    print("PASSED")


if __name__ == "__main__":
    main()
