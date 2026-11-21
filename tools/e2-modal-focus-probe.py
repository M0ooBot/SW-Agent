#!/usr/bin/env python3
"""Measure a nonce-labelled SolidWorks modal against a disposable foreground witness."""

import argparse
from contextlib import ExitStack
from datetime import datetime
import json
from pathlib import Path
from runpy import run_path


def check_trial(result, before, after, auto_close):
    state = result.get("value") or {}
    if not result.get("ok") or not all(state.get(key) for key in (
            "maximized", "placementRestored", "inputHoldRemoved", "modalIdentified", "modalCloseVerified")):
        return "The modal or scoped cleanup could not be verified."
    if not state.get("foregroundPreserved") or any(
            state.get(key) != before["hwnd"] for key in ("foregroundBeforeShow", "foregroundAfter")):
        return "The witness did not retain foreground throughout the observed interval."

    samples = state.get("evidence") or []
    if not samples or any(not 0 <= point["modalZ"] < point["holdZ"] for point in samples):
        return "The modal was not observed above the input shield."
    if auto_close:
        return None

    for point in samples:
        modal, witness = point["modalBounds"], point["witnessBounds"]
        if (not 0 <= point["witnessZ"] < point["modalZ"] or point["estimatedUnobscuredModalBounds"]
                or witness["left"] > modal["left"] or witness["right"] < modal["right"]
                or witness["top"] > modal["top"] or witness["bottom"] < modal["bottom"]):
            return "The foreground witness did not fully cover the modal's observed rectangle."
    typed = after.get("typedAt")
    if (not after.get("typedMarker") or not typed or typed == before.get("typedAt")
            or after["pid"] != before["pid"] or after["hwnd"] != before["hwnd"]):
        return "The same witness did not receive a fresh marker during the trial."
    times = [datetime.fromisoformat(point["observedAt"]) for point in samples]
    if not min(times) <= datetime.fromisoformat(typed) <= max(times):
        return "The marker timestamp falls outside the observed modal interval."
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("instance", help="Isolated Bridge data root from the completed live-part restore")
    parser.add_argument("change", help="Successful restore receipt for the sole visible fixture")
    parser.add_argument("witness", type=Path, help="JSON from the disposable FocusWitness GUI")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--auto-close", action="store_true", help="Use the three-second dress rehearsal")
    args = parser.parse_args()
    args.tray = True
    before = json.loads(args.witness.read_text(encoding="utf-8"))
    connect = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["connect"]
    with ExitStack() as stack:
        tool = connect(args, stack, instance=args.instance, expected_documents=1)
        result = tool("test_job", what="undoProbe", timeoutSeconds=75,
                      args={"action": "holdOffModal", "changeId": args.change,
                            "witnessPid": before["pid"], "autoClose": args.auto_close})
        after = json.loads(args.witness.read_text(encoding="utf-8"))
        inventory = tool("sw_query", code="OpenDocuments()")
    error = check_trial(result, before, after, args.auto_close)
    data = {"passed": error is None, "error": error, "modal": result, "witnessBefore": before,
            "witnessAfter": after, "inventory": inventory}
    args.evidence.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    return 0 if error is None else 1


if __name__ == "__main__":
    raise SystemExit(main())
