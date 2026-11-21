#!/usr/bin/env python3
"""Verify an explicit save and restore of a disposable standalone open part."""

import argparse
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path
from runpy import run_path
from time import monotonic


def verify(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("instance")
    parser.add_argument("prior_restore", help="Verified live-part restore whose fixture still has its 22 mm unsaved edit")
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    args.tray = True
    connect = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["connect"]
    trace = {"passed": False}
    with ExitStack() as stack:
        tool = connect(args, stack, instance=args.instance, expected_documents=1)

        def sample(label, change, outcome, dirty, saved_volume):
            reply = tool("test_job", what="undoProbe", timeoutSeconds=75,
                         args={"action": "sampleRetainedLiveWritePair", "changeId": change, "outcome": outcome})
            trace[label] = reply
            verify(reply.get("ok") and reply.get("value"), f"Could not sample {label}.")
            pair = reply["value"]
            live = pair["live"]
            verify(live["depthMetres"] == .022 and live["saveFlag"] is dirty and
                   live["configuration"] == "Default" and live["path"] == source, f"Unexpected live state at {label}.")
            disk = tool("sw_query", code=f'MassProperties({json.dumps(pair["privateDiskCopy"])}).VolumeM3')
            trace[label]["diskGeometry"] = disk
            verify(disk.get("ok") and isclose(disk["value"], saved_volume, rel_tol=1e-6), f"Saved geometry differs at {label}.")
            verify(pair["savedSha256"] == pair["privateDiskCopySha256"], f"Disk-copy digest differs at {label}.")
            return pair

        def keep():
            args.evidence.write_text(json.dumps(trace, indent=2) + "\n", encoding="utf-8")

        try:
            prior = tool("sw_change", id=args.prior_restore)
            verify(prior.get("outcome") == "restored" and prior.get("undo") == "backup", "The prior fixture receipt is unavailable.")
            source = prior["target"]
            volume20 = .00011483517687777564
            volume22 = .00012485942477796078
            before = sample("before", args.prior_restore, "restored", True, volume20)
            verify(before["savedSha256"] == prior["resultingDiskSha256"] and before["live"]["updateStamp"] == 148,
                   "The approved disposable fixture's baseline has changed.")
            keep()
            input("Explicit save is ready. Press Enter after coordinating the visible approval. ")
            saved = tool("sw_run_snippet", code='Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);',
                         purpose="Save the verified disposable 22 mm part to its exact existing path.",
                         effects="modifies-models", targets=[source],
                         params={"dimension": "D1@Boss-Extrude1", "metres": .022}, deadline=monotonic() + 1200)
            trace["save"] = saved
            verify(saved.get("outcome") == "ok" and saved.get("undo") == "backup", "The explicit save did not verify.")
            after = sample("afterSave", saved["changeId"], "ok", False, volume22)
            verify(after["savedSha256"] == saved["resultingDiskSha256"] != before["savedSha256"],
                   "The independently reopened saved bytes differ from the receipt.")
            keep()
            input("Undo of explicit save is ready. Press Enter after coordinating the visible approval. ")
            undo = tool("sw_undo_change", changeId=saved["changeId"], deadline=monotonic() + 1200)
            trace["undo"] = undo
            verify(undo.get("outcome") == "restored", "The undo of the explicit save did not verify.")
            restored = sample("afterUndo", undo["changeId"], "restored", True, volume20)
            verify(restored["savedSha256"] == before["savedSha256"] == undo["resultingDiskSha256"],
                   "Undo failed to recover the original saved bytes.")
            trace["passed"] = True
        finally:
            trace["inventory"] = tool("sw_query", code="OpenDocuments()")
            keep()


if __name__ == "__main__":
    main()
