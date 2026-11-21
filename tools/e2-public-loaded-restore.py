#!/usr/bin/env python3
"""Verify the opted-in public two-part restore and its fresh inverse."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path
from runpy import run_path
from shutil import copyfile
from subprocess import run
from tempfile import TemporaryDirectory
from time import monotonic, sleep
from uuid import uuid4


BATCH_CODE = ('foreach (var target in ctx.Params.GetFiles("targets")) { Kit.Docs.EditClosedPart(target, '
              'part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, '
              'ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); }); }')


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--resume", type=Path, help="Resume a completed closed edit from the previous harness evidence")
    parser.add_argument("--exercise-release", action="store_true",
                        help="Pause after first component release for the coordinator's tray Release input")
    args = parser.parse_args()
    args.tray = True
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    earlier = json.loads(args.resume.read_text(encoding="utf-8")) if args.resume else None
    instance = earlier["instance"] if earlier else "e2loaded" + uuid4().hex[:12]
    local = run(["cmd.exe", "/d", "/c", "echo %LOCALAPPDATA%"], check=True,
                capture_output=True, text=True).stdout.strip()
    root = Path(run(["wslpath", "-u", local], check=True,
                    capture_output=True, text=True).stdout.strip()) / f"SwAgentData-{instance}"
    evidence = {"instance": instance, "passed": False}

    try:
        with ExitStack() as stack:
            local_tools = Path(stack.enter_context(TemporaryDirectory(dir=args.app)))
            helper_copy = local_tools / "approve-dev-write.ps1"
            copyfile(scripts / "approve-dev-write.ps1", helper_copy)
            helper = run(["wslpath", "-w", str(helper_copy)], check=True,
                         capture_output=True, text=True).stdout.strip()
            bridge_options = ("--test-commands", "--test-approve-writes")
            if args.exercise_release:
                bridge_options += ("--test-delay-work", "1")
            tool = connect(args, stack, instance=instance, bridge_options=bridge_options, expected_documents=3 if earlier else 0)

            def fixture(action, **fields):
                result = tool("test_job", what="undoProbe", args=dict(action=action, **fields), timeoutSeconds=90,
                              deadline=monotonic() + 100)
                require(result.get("ok"), f"The test fixture action {action} failed.")
                return result["value"]

            def action(label, verb, name, **fields):
                with ThreadPoolExecutor(max_workers=1) as executor:
                    result = executor.submit(tool, name, deadline=monotonic() + 300, **fields)
                    change = pending(root / "changes", result, name, args.pid)
                    status = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", helper,
                                  "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                                  "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                  "-Action", verb, "-Destination", first, "-AsJson"],
                                 capture_output=True, text=True, timeout=45)
                    require(status.returncode == 0, f"The scoped {verb} review was refused: {status.stderr}")
                    evidence[label + "Approval"] = json.loads(status.stdout)
                    if label == "restore" and args.exercise_release:
                        limit = monotonic() + 75
                        while monotonic() < limit and not result.done():
                            if any(f"{change}: first-release" in log.read_text(encoding="utf-8", errors="replace")
                                   for log in (root / "logs").glob("worker-*.log")):
                                print(f"First component released for {change}. Use the tray Release input now.", flush=True)
                                break
                            sleep(.15)
                    report = result.result(timeout=240)
                evidence[label] = report
                require(report.get("changeId") == change, "The final report differs from the approved change.")
                return report

            prepared = earlier["prepared"] if earlier else fixture("restoreAssemblyComponent", mode="public-batch-prepare", pid=args.pid)
            evidence["prepared"] = prepared
            require(prepared.get("prepared") and prepared.get("remainingDocuments") == 0, "Fixture preparation failed.")
            first, second = prepared["targetPath"], prepared["followerPath"]
            edit = earlier["edit"] if earlier else action("edit", "Edit", "sw_run_snippet", code=BATCH_CODE, effects="modifies-models",
                          purpose="Save both exact closed disposable parts at 30 mm", targets=[first, second],
                          params={"dimension": "D1@Boss-Extrude1", "metres": .030})
            require(edit.get("outcome") == "ok" and edit.get("undo") == "backup", "The public closed batch did not verify.")
            before = fixture("openPublicBatch", changeId=edit["changeId"])
            evidence["before"] = before
            check_pair(before, .030, .030)
            restored = action("restore", "Restore", "sw_undo_change", changeId=edit["changeId"])
            require(restored.get("outcome") == "restored" and restored.get("undo") == "backup",
                    "The public loaded assembly restore did not verify.")
            if args.exercise_release:
                require(any(item.get("kind") == "inputHoldOff" and "released input from the tray" in item.get("detail", "")
                            for item in restored.get("findings", [])), "The loaded restore did not record the actual tray release.")
            after = fixture("samplePublicBatch")
            evidence["afterRestore"] = after
            check_pair(after, .020, .010)
            inverse = action("inverse", "Restore", "sw_undo_change", changeId=restored["changeId"])
            require(inverse.get("outcome") == "restored", "The loaded assembly inverse did not verify.")
            final = fixture("samplePublicBatch")
            evidence["afterInverse"] = final
            check_pair(final, .030, .030)
            require(all(final[key] == before[key] for key in ("firstDiskSha256", "secondDiskSha256", "parentDiskSha256")),
                    "The exact pre-restore disk fingerprints were not recovered.")
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


def check_pair(pair, first, second):
    require(isclose(pair["firstLive"]["Depth"], first, abs_tol=1e-7)
            and isclose(pair["secondLive"]["Depth"], second, abs_tol=1e-7)
            and not pair["firstLive"]["Dirty"] and not pair["secondLive"]["Dirty"]
            and pair["assembly"]["ParentDirty"] and pair["assembly"]["UnrelatedParentEdit"]
            and pair["assembly"]["MateHealthy"] and pair["assembly"]["AssemblyDiagnostics"] == 0,
            "The exact child pair or protected parent did not verify.")


if __name__ == "__main__":
    main()
