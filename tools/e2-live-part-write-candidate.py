#!/usr/bin/env python3
"""Exercise the opt-in standalone part edit and both confirmed public restores."""

import argparse
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path
from runpy import run_path
from time import monotonic


CODE = ('Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) { '
        'Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), '
        'ctx.Params.GetNumber("metres")); } });')
BASELINE_VOLUME = 0.00011483517687777564


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def trial(args, evidence):
    connect = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["connect"]
    with ExitStack() as stack:
        tool = connect(args, stack)

        def fixture(action, **fields):
            return tool("test_job", what="undoProbe", args=dict(action=action, **fields), timeoutSeconds=75)

        def sample(name, depth, dirty):
            reply = fixture("sampleLiveWritePair", fixture="dimension")
            evidence[name] = reply
            pair = reply.get("value")
            require(reply.get("ok") and pair, f"Could not sample {name}.")
            live = pair["live"]
            require(isclose(live["depthMetres"], depth, abs_tol=1e-10) and live["saveFlag"] is dirty
                    and live["configuration"] == "Default" and live["path"] == source,
                    f"Unexpected visible part at {name}.")
            copy = pair["privateDiskCopy"]
            disk = tool("sw_query", code=f"MassProperties({json.dumps(copy)}).VolumeM3")
            evidence[name]["savedGeometry"] = disk
            require(disk.get("ok") and isclose(disk["value"], BASELINE_VOLUME, rel_tol=1e-6),
                    f"The independently reopened saved part differed at {name}.")
            require(pair["savedSha256"] == pair["privateDiskCopySha256"], f"Saved copy fingerprint mismatch at {name}.")
            return pair

        def restore(name, previous):
            input(f"{name} is ready. Press Enter after coordinating the visible approval. ")
            report = tool("sw_undo_change", changeId=previous["changeId"], deadline=monotonic() + 605)
            evidence[name] = report
            require(report.get("outcome") == "restored" and report.get("undo") == "backup",
                    f"The public {name} did not verify.")
            return report

        try:
            prepared = fixture("prepare", pid=args.pid, fixtureRun=args.fixture_run)
            evidence["prepared"] = prepared
            require(prepared.get("ok"), "The disposable fixture was not prepared.")
            opened = fixture("open", fixture="dimension")
            evidence["opened"] = opened
            require(opened.get("ok"), "The disposable part did not open.")
            source = opened["value"]["path"]
            baseline = sample("baseline", 0.020, False)
            edit = tool("sw_run_snippet", code=CODE, purpose="Set the disposable live extrusion to 22 mm.",
                        effects="edits-open-document", targets=[source],
                        params={"dimension": "D1@Boss-Extrude1", "metres": 0.022})
            evidence["edit"] = edit
            require(edit.get("outcome") == "ok" and edit.get("undo") == "backup", "The public live edit did not verify.")
            edited = sample("afterEdit", 0.022, True)
            require(edited["savedSha256"] == baseline["savedSha256"] == edit["resultingDiskSha256"]
                    and edited["savedIdentity"] == baseline["savedIdentity"], "The live edit changed the saved file.")

            undo = restore("undo", edit)
            restored = sample("afterUndo", 0.020, False)
            require(restored["savedSha256"] == undo["resultingDiskSha256"], "The restored disk bytes differed from the receipt.")

            redo = restore("undoOfRestore", undo)
            redone = sample("afterUndoOfRestore", 0.022, True)
            require(redone["savedSha256"] == edited["savedSha256"] == redo["resultingDiskSha256"],
                    "Undoing the restore failed to recover the exact pre-restore disk bytes.")
            evidence["passed"] = True
        finally:
            evidence["finalInventory"] = tool("sw_query", code="OpenDocuments()")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run")
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    args.tray = True
    evidence = {"passed": False, "pid": args.pid, "utcStartTicks": args.utc_start_ticks}
    try:
        trial(args, evidence)
    except Exception as error:
        evidence["error"] = str(error)
        raise
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
