#!/usr/bin/env python3
"""Run the opt-in assembly study-capture proof through the pinned Windows worker."""

import argparse
from contextlib import ExitStack
from hashlib import sha256
import json
import os
from pathlib import Path, PureWindowsPath
from runpy import run_path
from subprocess import run
from time import monotonic


def to_wsl_path(path):
    if os.name == "nt":
        return Path(path)
    return Path(run(["wslpath", "-u", path], check=True, capture_output=True, text=True).stdout.strip())


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Debug app built with EnableHoldOffProbe=true")
    parser.add_argument("pid", type=int, help="Exact visible disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("evidence", type=Path, help="New JSON report path")
    parser.add_argument("--disposable", action="store_true", required=True,
                        help="Confirm the pinned process is a disposable empty SolidWorks session")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--retain", action="store_true", help="Keep the verified disposable source assembly open")
    mode.add_argument("--release-manifest", help="Close the exact retained fixture from this Windows capture.json path")
    parser.add_argument("--release-sha256", help="Expected fingerprint from the capture producer")
    parser.add_argument("--inspect", action="store_true", help="Measure the setup-free preflight of the retained input")
    args = parser.parse_args()
    if args.release_sha256 is not None and not args.release_manifest:
        parser.error("--release-sha256 requires --release-manifest.")
    if args.inspect and not args.retain:
        parser.error("--inspect requires --retain so the source assembly remains open.")
    args.tray = False
    if args.evidence.exists() or not args.evidence.parent.is_dir():
        parser.error("Choose a new report in an existing directory.")
    if not (args.app / "SwAgent.Bridge.exe").is_file() or not (args.app / "SwAgent.Shim.exe").is_file():
        parser.error("The selected app must contain the matching Debug bridge and shim.")

    summary = {"pid": args.pid, "utcStartTicks": args.utc_start_ticks, "passed": False}
    connect = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["connect"]
    try:
        with ExitStack() as stack:
            tool = connect(args, stack, expected_documents=3 if args.release_manifest else 0)
            status = tool("sw_status")
            summary["solidWorks"] = status.get("solidWorks")
            if args.release_manifest:
                result = tool("test_job", what="undoProbe", args={
                    "action": "releaseStudyFixture", "manifest": args.release_manifest,
                    "captureSha256": args.release_sha256,
                }, timeoutSeconds=45)
                summary["release"] = result
                require(result.get("ok") and result["value"].get("released"), "The exact retained fixture did not close.")
            else:
                capture(tool, args, summary)
            expected = 3 if args.retain else 0
            require(tool("sw_query", code="OpenDocuments().Count").get("value") == expected,
                    "The pinned session did not return to the expected document inventory.")
            summary["passed"] = True
    except Exception as error:
        summary["failure"] = str(error)
    finally:
        with args.evidence.open("x", encoding="utf-8") as report:
            json.dump(summary, report, indent=2)
            report.write("\n")
    print(args.evidence)
    return 0 if summary["passed"] else 1


def capture(tool, args, summary):
    for takeover in (True, False):
        field = "takeover" if takeover else "capture"
        result = tool("test_job", what="undoProbe", args={
            "action": "captureStudyFixture",
            "pid": args.pid,
            "takeover": takeover,
            "retain": args.retain and not takeover,
        }, timeoutSeconds=110, deadline=monotonic() + 130)
        summary[field] = result
        require(result.get("ok"), f"The {field} fixture did not run.")
        proof = result["value"]
        require(proof.get("verified") and proof.get("originalsPreserved") and proof.get("remainingDocuments") == (3 if args.retain and not takeover else 0),
                f"The {field} fixture failed its preservation, capture, or cleanup checks.")
        if takeover:
            require(proof.get("takeoverRejected") and not proof.get("capturePublished"),
                  "The input-release control published an incomplete capture.")
            continue
        require(all(proof.get(check) for check in ("originalLinksRejected", "unresolvedReferenceRejected",
                                                  "originalIdentityAliasRejected")),
                "A reference-closure control failed.")
        require(proof.get("capturedChildDepthMetres") == proof.get("liveChildDepthMetres") and
                proof.get("savedChildDepthMetres") != proof.get("liveChildDepthMetres"),
                "The captured child did not reproduce the unsaved depth.")
        published = to_wsl_path(proof["manifest"]).read_bytes()
        require(sha256(published).hexdigest().upper() == proof.get("captureSha256", "").upper(),
                "The final capture manifest differs from the writer's pinned publication fingerprint.")
        manifest = json.loads(published)
        require(manifest["capturedFiles"] == proof["capturedFiles"], "The retained manifest differs from the verified receipt.")
        require(manifest["verified"] and manifest["originalsPreserved"] and manifest["capturePublished"],
                "The worker's retained manifest lacks the verification and publication evidence.")
        if args.inspect:
            inspect_candidate(tool, proof, summary)


def inspect_candidate(tool, proof, summary):
    requested_run = str(PureWindowsPath(proof["runFolder"]).parent / "candidate-run")

    def inspect(run_folder):
        return tool("test_job", what="undoProbe", args={
            "action": "inspectStudyCaptureCandidate",
            "source": proof["parentPath"],
            "runFolder": run_folder,
        }, timeoutSeconds=45)

    report = summary["setupFreeEligibility"] = inspect(requested_run)
    require(report.get("ok"), f"The concrete retained assembly preflight failed: {report}")
    candidate = report["value"]
    require(candidate["eligible"] and len(candidate["planSha256"]) == 64 and
            candidate["plan"]["runFolder"] == requested_run and len(candidate["plan"]["inputs"]) == 3 and
            any(child["dirty"] for child in candidate["plan"]["inputs"][1:]) and not to_wsl_path(requested_run).exists(),
            "The setup-free eligibility proof did not bind the current live inputs without creating output.")
    occupied = summary["occupiedRunRefusal"] = inspect(proof["runFolder"])
    require(not occupied.get("ok") and "fresh run folder" in occupied["error"]["message"],
            "The setup-free preflight did not refuse an occupied run folder.")


if __name__ == "__main__":
    raise SystemExit(main())
