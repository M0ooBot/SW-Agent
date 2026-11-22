#!/usr/bin/env python3
"""Run one opt-in two-component restore or failure injection on a pinned test instance."""

import argparse
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path
from runpy import run_path
from time import monotonic


EXPECTED = {
    "multi-success": ("restored", ["replaced", "replaced"], [False, False]),
    "multi-release-failure": ("compensated", ["untouched", "untouched"], [False, False]),
    "multi-replace-failure": ("compensated", ["put_back", "untouched"], [False, False]),
    "multi-compensation-interrupted": ("partial", ["replaced", "untouched"], [True, False]),
    "multi-refuse-parent-close": ("preflight_failed", ["untouched", "untouched"], [False, False]),
}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("mode", choices=EXPECTED)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--instance")
    parser.add_argument("--confirm-retry", action="store_true",
                        help="Pause after the expected partial state for approval to restore the pair")
    args = parser.parse_args()
    args.tray = False
    trace = {"passed": False, "mode": args.mode, "pid": args.pid, "utcStartTicks": args.utc_start_ticks}
    try:
        connect = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["connect"]
        with ExitStack() as stack:
            tool = connect(args, stack, instance=args.instance)
            reply = tool("test_job", what="undoProbe", timeoutSeconds=120, deadline=monotonic() + 180,
                         args=dict(action="restoreAssemblyComponent", pid=args.pid, mode=args.mode))
            trace["trial"] = reply
            trace["inventory"] = tool("sw_query", code="OpenDocuments()")
            outcome, disk, read_only = EXPECTED[args.mode]
            trace["passed"] = passed(reply, trace["inventory"], outcome, disk, read_only)
            if not trace["passed"]:
                raise RuntimeError("The fixture did not establish the requested restore or interruption outcome.")
            if args.confirm_retry:
                result = reply["value"]
                if outcome != "partial" or not result.get("retryToken"):
                    raise RuntimeError("A verified interrupted fixture in this worker is required for retry.")
                args.evidence.write_text(json.dumps(trace, indent=2) + "\n", encoding="utf-8")
                answer = input("Type 'restore disposable pair' to approve recovering both retained components. ")
                if answer != "restore disposable pair":
                    raise RuntimeError("The interrupted assembly was preserved without retry.")
                recovered = tool("test_job", what="undoProbe", timeoutSeconds=120, deadline=monotonic() + 180,
                                 args=dict(action="retryAssemblyComponentRestore", pid=args.pid,
                                           retryToken=result["retryToken"]))
                trace["recovery"] = recovered
                trace["finalInventory"] = tool("sw_query", code="OpenDocuments()")
                trace["passed"] = passed(recovered, trace["finalInventory"], "recovered",
                                         ["put_back", "untouched"], [False, False])
                if not trace["passed"]:
                    raise RuntimeError("The explicitly approved retry did not recover the exact test pair.")
    finally:
        args.evidence.write_text(json.dumps(trace, indent=2) + "\n", encoding="utf-8")


def passed(reply, inventory, outcome, disk, read_only):
    result = reply.get("value") or {}
    files = result.get("files") or []
    parent = result.get("parentLive") or {}
    parent_preserved = (result.get("parentStillActive") and parent.get("ParentDirty") and
                        parent.get("UnrelatedParentEdit") and parent.get("MateHealthy"))
    live_depths = (.030, .014) if outcome == "restored" else (.020, .010)
    live_matches = len(files) == 2 and all(
        isinstance(item.get("live", {}).get("Depth"), (int, float))
        and isclose(item["live"]["Depth"], depth, abs_tol=1e-7)
        and item["live"].get("Dirty") is False
        for item, depth in zip(files, live_depths)
    )
    remaining = inventory.get("value")
    cleanup_verified = (len(remaining or []) == 3 and result.get("remainingDocuments") == 3
                        if outcome == "partial" else remaining == [] and result.get("closedOwnedFixtures"))
    return bool(
        reply.get("ok") and result.get("outcome") == outcome
        and (outcome == "partial" or result.get("verified") is True)
        and [item.get("diskOutcome") for item in files] == disk
        and [item.get("readOnly") for item in files] == read_only
        and all(item.get("preRestoreDiskCopy") and item.get("replacementCopy") for item in files)
        and live_matches and parent_preserved and cleanup_verified
    )


if __name__ == "__main__":
    main()
