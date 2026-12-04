"""Check the live receipt of a successful U3b.1 gear cleanup."""
import argparse
from collections import Counter
import json
from pathlib import Path


def callsites(phase):
    calls = Counter(row["callSite"] for row in phase["entries"])
    if phase["complete"] is not True or not calls or "timingsTruncated" in calls:
        raise ValueError("Expected a complete cleanup timing journal.")
    return calls


def require_once(calls, *names):
    for name in names:
        if calls[name] != 1:
            raise ValueError(f"Expected one completed {name}, found {calls[name]}.")


def forbid(calls, *names_or_prefixes):
    for name in calls:
        if any(name == prefix or name.startswith(prefix + ".") for prefix in names_or_prefixes):
            raise ValueError(f"Unexpected repeated proof stage {name}.")


def verify_receipt(receipt):
    if receipt["outcome"] != "success" or receipt["stage"] != "verified":
        raise ValueError("Expected a successful, verified cleanup.")
    [artifact] = receipt["artifacts"]
    checkpoint = receipt["checkpoint"]
    if (artifact["disposition"] != "closed" or artifact["document"]["type"] != 1
            or artifact["document"] != checkpoint["document"]):
        raise ValueError("Expected one closed part with a checkpoint for its exact document.")

    ref = artifact["artifactRef"]
    phases = receipt["cleanupTimings"]
    preflight = callsites(phases["preflight"])
    act = callsites(phases["act"])
    require_once(preflight, f"{ref}.bodyCount", f"{ref}.readPartContent", f"{ref}.inspectIncomingReferences")
    forbid(preflight, f"{ref}.originatingGeometry")
    recheck = f"recheck.{ref}"
    backup = f"{ref}.backup"
    close = f"{ref}.beforeClose"
    proof = f"{close}.beforeReferenceInspection"
    require_once(
        act,
        f"{recheck}.bodyCount",
        f"{recheck}.readPartContent",
        f"{recheck}.originatingGeometry.matchGeometry",
        f"{backup}.readBaselineContent",
        f"{backup}.captureBaselineGeometry",
        f"{backup}.saveCopy",
        f"{backup}.hiddenCopy.reopen",
        f"{backup}.compareCopy.readReopenedContent",
        f"{backup}.compareCopy.geometry.matchGeometry",
        f"{backup}.readFinalLiveContent",
        f"{backup}.finalLiveGeometry.matchGeometry",
        f"{close}.validateCheckpointBytes",
        f"{proof}.bodyCount",
        f"{proof}.readPartContent",
        f"{proof}.originatingGeometry.matchGeometry",
        f"{close}.inspectIncomingReferences",
        f"{close}.closeAfterFinalChecks",
        f"{close}.verifyClosed",
    )
    forbid(act, f"{close}.readValidationContent", f"{close}.validateCheckpoint", f"{close}.afterReferenceInspection")
    if sum(count for name, count in act.items() if name.endswith(".readPartContent")) != 2:
        raise ValueError("Expected exactly two originating structural reads during the act.")
    if any("full clamped knot support" in observation for observation in checkpoint["verifiedChecks"]):
        require_once(act,
                     f"{backup}.compareCopy.fullSupportIdentity.readLiveContent",
                     f"{backup}.compareCopy.fullSupportIdentity.readReopenedContent")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("receipts", nargs="+", type=Path, help="direct successful sw_cleanup_change JSON receipts")
    args = parser.parse_args()
    for path in args.receipts:
        try:
            verify_receipt(json.loads(path.read_text(encoding="utf-8-sig")))
        except (ValueError, KeyError, TypeError, OSError) as error:
            parser.exit(1, f"{path}: {error}\n")
        print(f"{path}: verified U3b.1 proof timings")
