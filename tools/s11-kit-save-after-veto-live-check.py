#!/usr/bin/env python3
r"""Live check of the Kit save of an unrestricted snippet in a session a refused save left behind (SPEC/11 §7.2 item 3).

After SW-Agent has refused one save and the refused part is closed, SolidWorks can write a later save to the document's own
file but report a copy and keep the save flag set (docs/spikes/16-save-veto-state.md). It does not do so every time: this
repeats until a Kit save shows it, and a run whose plain probe save never showed it, or whose Kit save never did, ends NOT
REPRODUCED. `--expect fail` is for a build without the fix (the Kit save throws although the file was written), `--expect
pass` for one with it (the Kit save passes and says that the document stays shown as unsaved). Both check the file's content
by opening a copy of it, and a Kit save in the clean session, which is to say nothing of an unsaved mark.

It starts its own disposable SolidWorks, builds two small parts under C:\SwAgentSpikes\kit-save-after-veto and takes the
measuring lock. Install the test instance first, then from WSL:

  python3 tools/s11-kit-save-after-veto-live-check.py 2026 --instance kitfix --expect pass
"""

import argparse
import importlib.util
import json
from pathlib import Path
import shutil
import signal
import sys

_spec = importlib.util.spec_from_file_location("veto", Path(__file__).with_name("s11-save-after-veto-live-check.py"))
veto = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(veto)
flag_check, drawing_check, ps, wsl = veto.flag_check, veto.drawing_check, veto.ps, veto.wsl

KIT_SAVE = 'Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);'
SET = veto.FIND + '((Dimension)document.Parameter("D1@Boss-Extrude1")).SystemValue = ctx.Params.GetNumber("depth");\ndocument.EditRebuild3();'
CLOSE = veto.FIND + 'ctx.Sw.CloseDoc(document.GetTitle());'
DEPTH_OF_COPY = r'''
int errors = 0, warnings = 0;
var copy = ctx.Sw.OpenDoc6(ctx.Params.GetString("path"), 1, 3, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"Not opened ({errors}).");
ctx.SetResult(((Dimension)copy.Parameter("D1@Boss-Extrude1")).SystemValue);
ctx.Sw.CloseDoc(copy.GetTitle());
'''
# A whole session can stay clean (docs/spikes/16-save-veto-state.md), so after a few attempts SolidWorks is started anew; after
# the last session the run ends NOT REPRODUCED.
ATTEMPTS = 4
SESSIONS = 4


def check(args):
    r = flag_check.Run(args)
    r.folder = r.folder.replace("command-flag", "kit-save-after-veto")
    ps(f"New-Item -ItemType Directory -Force '{r.folder}\\fixtures', '{r.folder}\\out' | Out-Null")
    r.evidence.close()
    r.evidence = open(wsl(r.folder) + "/evidence.jsonl", "a", encoding="utf-8")
    failed, unshown = [], []
    saves = [0]

    def expect(name, ok, evidence=None):
        r.record("case", name=name, verdict="ok" if ok else "FAIL", evidence=None if ok else evidence)
        print(f"{'ok' if ok else 'FAIL':7} {name}")
        if not ok:
            failed.append(name)
            print(json.dumps(evidence, indent=1, default=str)[:3000])

    try:
        r.start_solidworks()
        r.start_bridge("auto")
        folder = r.folder + r"\fixtures"
        r.ok("build", veto.BUILD, params=dict(folder=folder, pid=r.sw[0]), output=folder)
        target, other = folder + r"\target.SLDPRT", folder + r"\other.SLDPRT"

        def change(depth):
            r.ok("change", SET, params=dict(path=target, depth=depth), targets=[target])

        def kit_save():
            """A changed target saved by the Kit: the result, the depth it holds, and whether its file changed."""
            saves[0] += 1
            depth = 0.012 + 0.0005 * saves[0]
            change(depth)
            before = r.sha(target)
            result = r.snippet("kit save", KIT_SAVE, targets=[target])
            return result, depth, r.sha(target) != before

        def reopened(depth):
            copy = r.folder + rf"\out\copy{saves[0]}.SLDPRT"
            shutil.copy2(wsl(target), wsl(copy))
            read = r.ok("read a copy", DEPTH_OF_COPY, params=dict(path=copy))
            return abs((read.get("result") or 0) - depth) < 1e-9, read

        def seen(result):
            documents = result.get("documents") or {}
            return dict(ok=result.get("ok"), error=(result.get("error") or {}).get("message"),
                        kit=[row.get("detail") for row in result.get("findings") or [] if row.get("kind") == "kitSave"],
                        saved=[row.get("title") for row in documents.get("saved", [])],
                        copies=[row.get("title") for row in documents.get("wroteCopies", [])],
                        warnings=result.get("warnings") or [])

        r.ok("open", veto.OPEN, params=dict(path=target))
        result, depth, written = kit_save()
        said = seen(result)
        print("CLEAN " + json.dumps(said))
        expect("clean session: the Kit save passes, saved, no warning", said["ok"] and written and said["saved"] == ["target.SLDPRT"]
               and not said["warnings"] and len(said["kit"]) == 1 and "unsaved" not in said["kit"][0], result)
        expect("clean session: a reopened copy holds the change", *reopened(depth))
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))

        probed, shown = False, False
        for attempt in range(1, ATTEMPTS + 1):
            r.ok("open", veto.OPEN, params=dict(path=other))
            r.ok("change", veto.CHANGE, params=dict(path=other), targets=[other])
            refused = r.ok("an undeclared save", veto.SAVE, params=dict(path=other))
            expect("the undeclared save is refused", len(refused.get("vetoedSaves") or []) == 1, refused)
            r.ok("close the refused part", CLOSE, params=dict(path=other))
            r.ok("open", veto.OPEN, params=dict(path=target))
            saves[0] += 1
            change(0.012 + 0.0005 * saves[0])
            probe = r.ok("a probe save", veto.PLAIN, params=dict(path=target), targets=[target])
            flag = (probe.get("result") or {}).get("flag") is True
            probed = probed or flag
            result, depth, written = kit_save()
            said = seen(result)
            message = said["error"] or ""
            affected = "still unsaved True" in message or any("still shows" in line for line in said["kit"])
            print(f"ATTEMPT {attempt} probe unsaved={flag} kit affected={affected} " + (json.dumps(said) if affected else f"ok={said['ok']}"))
            if affected and probed:
                shown = True
                expect("affected session: the file was written", written, result)
                expect("affected session: a reopened copy holds the change", *reopened(depth))
                if args.expect == "fail":
                    expect("without the fix: the Kit save fails", not said["ok"], result)
                else:
                    expect("with the fix: the Kit save passes and says the document stays shown as unsaved", said["ok"]
                           and len(said["kit"]) == 1 and "for the user to decide" in said["kit"][0], result)
                    expect("with the fix: listed as saved, not a copy, with one warning naming the restart",
                           said["saved"] == ["target.SLDPRT"] and not said["copies"] and len(said["warnings"]) == 1
                           and "for the user to decide" in said["warnings"][0], result)
                break
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        if not shown:
            unshown.append(f"a Kit save in an affected session (probe affected: {probed})")
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
    finally:
        r.close()
    print(f"Evidence: {r.folder}\\evidence.jsonl")
    return failed, unshown


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(flag_check.s2.SOLIDWORKS))
    parser.add_argument("--instance", default="kitfix")
    parser.add_argument("--expect", choices=("pass", "fail"), default="pass")
    parser.add_argument("--keep-solidworks", action="store_true")
    args = parser.parse_args()
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    for session in range(1, SESSIONS + 1):
        print(f"SESSION {session}")
        # The lock is held for one session at a time, so no hold is long.
        release = flag_check.take_lock()
        try:
            failed, unshown = check(args)
        finally:
            release()
        if failed or not unshown:
            break
    not_shown = "NOT REPRODUCED: " + ", ".join(unshown) if unshown else ""
    if failed:
        raise SystemExit("; ".join(filter(None, ["FAILED: " + ", ".join(failed), not_shown])))
    if not_shown:
        raise SystemExit(not_shown)
    print("PASSED")


if __name__ == "__main__":
    main()
