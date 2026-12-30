"""Times verified reads of two builds in one disposable SolidWorks, alternating: what looking instead of listening costs on 2024.

    python3 spikes/Spike14.CloseCrash/timing.py 2024 --old <instance> --old-commit <commit> --new <instance> --new-commit <commit>

Both are installed test instances, and nothing starts unless each was built from the sources of the commit given for it. Takes the measuring lock; times compare only within the run.
"""

import argparse
import collections
import importlib.util
import json
from pathlib import Path
import signal
from statistics import median
import sys
from time import monotonic

TOOLS = Path(__file__).resolve().parents[2] / "tools"
_spec = importlib.util.spec_from_file_location("reads", TOOLS / "s12-reads-flag-live-check.py")
reads = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(reads)
flag_check, spike, drawing_check = reads.flag_check, reads.spike, reads.drawing_check
_spec = importlib.util.spec_from_file_location("live", Path(__file__).resolve().parent / "live.py")
live = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(live)


TRIVIAL = "ctx.SetResult(1);"
# Borrows the window for a part that is not the active one, so that SW-Agent switches to it and back.
BORROW = r'''
var active = ((ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("target"))).GetTitle();
var other = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("other"));
var title = "";
Kit.Docs.WithActiveDocument(other, () => title = other.GetTitle());
ctx.SetResult(new[] { active, title });
'''


# A borrow needs the active document to be a part among the targets.
ACTIVATE = r'''
var model = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetString("path"));
var errors = 0;
ctx.Sw.ActivateDoc3(model.GetTitle(), false, 0, ref errors);
ctx.SetResult(errors);
'''


def use(r, instance):
    if r.arm is not None:
        r.stop_bridge()
    r.instance = instance
    r.app = reads.wsl(r.local + rf"\SwAgent-{instance}\app")
    r.data = r.local + rf"\SwAgentData-{instance}"
    r.shim = reads.wsl(r.data + r"\bin\SwAgent.Shim.exe")
    r.arm = None
    r.use("on")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(flag_check.s2.SOLIDWORKS))
    parser.add_argument("--old", required=True)
    parser.add_argument("--old-commit", required=True)
    parser.add_argument("--new", required=True)
    parser.add_argument("--new-commit", required=True)
    parser.add_argument("--rounds", type=int, default=3)
    args = parser.parse_args()
    args.instance, args.keep_solidworks = args.old, False
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    for instance, commit in ((args.old, args.old_commit), (args.new, args.new_commit)):
        record = live.installed_record(instance, commit)
        print(f"BUILD {instance}: {json.dumps(record)}", flush=True)
    release = flag_check.take_lock()
    r = reads.Run(args)
    seconds = collections.defaultdict(list)
    try:
        r.start_solidworks()
        folder = reads.fixtures_of(r)
        others = ["p1.SLDPRT", "p2.SLDPRT", "two.SLDASM", "edit.SLDASM", "one.SLDDRW", "heavy.SLDPRT"]
        sixteen = ["light.SLDPRT", *[f"copy{i}.SLDPRT" for i in range(9)], *others]
        r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
        r.ok("build the assembly of many", reads.MANY, params=dict(folder=folder), output=folder)
        for count, leaves in ((16, sixteen), (50, [*sixteen, "many.SLDASM"])):
            r.ok("close all", drawing_check.RESET, params=dict(pid=r.sw[0]))
            for first in range(0, len(leaves), 10):
                opened = r.ok("open", spike.OPEN, params=dict(paths="|".join(folder + "\\" + leaf for leaf in leaves[first:first + 10])))["result"]
            r.ok("activate", ACTIVATE, params=dict(path=folder + r"\light.SLDPRT"))
            for index in range(args.rounds):
                for build in ((args.old, args.new) if index % 2 == 0 else (args.new, args.old)):
                    use(r, build)
                    for warm, kind in ((True, "trivial"), (False, "trivial"), (False, "trivial"), (False, "borrow"), (False, "borrow")):
                        clock = monotonic()
                        result = r.call("sw_run_snippet", timeout=900, code=TRIVIAL if kind == "trivial" else BORROW,
                                        purpose="Spike 14: time a read.", effects="read-only",
                                        # A borrow reaches only documents among the targets.
                                        targets=[folder + r"\light.SLDPRT", folder + r"\copy0.SLDPRT"],
                                        params=dict(other=folder + r"\copy0.SLDPRT", target=folder + r"\light.SLDPRT"), verification="verified")
                        took = monotonic() - clock
                        r.record("read", documents=opened, build=build, kind=kind, warm=warm, seconds=took, ok=result.get("ok"),
                                 value=result.get("result", result.get("value")), error=result.get("error"))
                        reads.require(result.get("ok"), "A read failed", result)
                        if not warm:
                            seconds[count, kind, build].append(took)
        for (count, kind, build), taken in sorted(seconds.items()):
            r.record("timing", documents=count, kind=kind, build=build, median=median(taken), n=len(taken))
            print(f"TIMING {count} documents, {kind}, {build}: median {median(taken):.2f} s (n={len(taken)}, beside CFD)", flush=True)
    finally:
        try:
            r.close()
        finally:
            release()


if __name__ == "__main__":
    main()
