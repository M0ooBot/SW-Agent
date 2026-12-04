#!/usr/bin/env python3
"""Exercise Save and Restore through real Debug bridge confirmation windows without desktop input."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path, PureWindowsPath
from runpy import run_path
from subprocess import run
from time import monotonic, sleep
from uuid import uuid4


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def read_pending(folder, worker, tool_name, pid, *, timeout=30):
    limit = monotonic() + timeout
    while monotonic() < limit and not worker.done():
        pending = []
        for path in folder.glob("c_*.json"):
            record = json.loads(path.read_text(encoding="utf-8"))
            if (record["tool"] == tool_name and record["instance"]["pid"] == pid
                    and record["stages"][-1]["stage"] == "confirming"):
                pending.append(record["id"])
        check(len(pending) <= 1, "More than one matching confirmation is pending.")
        if pending:
            return pending[0]
        sleep(0.1)
    if worker.done():
        raise RuntimeError(f"The request ended without a confirmation: {worker.result()}")
    raise TimeoutError("The expected confirmation did not become pending.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Debug Smoke bin directory as a WSL path")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run", help="Existing guarded spike 02 fixture run ID")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--release-bridge", type=Path,
                        help="Also verify the supplied Release bridge rejects the Debug instance switches")
    args = parser.parse_args()
    args.tray = True
    instance = "e2devapproval" + uuid4().hex[:12]
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    candidate = run_path(str(scripts / "e2-live-part-write-candidate.py"))
    windows_local_appdata = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                                 "[Environment]::GetFolderPath('LocalApplicationData')"],
                                capture_output=True, text=True, check=True).stdout.strip()
    data = Path(run(["wslpath", "-u", windows_local_appdata], capture_output=True, text=True,
                    check=True).stdout.strip()) / f"SwAgentData-{instance}"
    helper = run(["wslpath", "-w", str(scripts / "approve-dev-write.ps1")],
                 capture_output=True, text=True, check=True).stdout.strip()
    evidence = {"instance": instance}

    def invoke(change, action, destination, endpoint=instance, timeout=15):
        return run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", helper,
                    "-Instance", endpoint, "-SolidWorksProcessId", str(args.pid),
                    "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                    "-Action", action, "-Destination", destination, "-TimeoutSeconds", str(timeout), "-AsJson"],
                   capture_output=True, text=True, timeout=timeout + 15)

    try:
        wrong_instance = invoke("c_" + "A" * 26, "Save", r"C:\SwAgentSpikes\approval-unused.test",
                                endpoint=instance + "x", timeout=1)
        evidence["wrongInstanceRejected"] = wrong_instance.returncode != 0
        check(evidence["wrongInstanceRejected"], "An absent test endpoint was accepted.")
        if args.release_bridge:
            release = run([args.release_bridge, "--test-approve-writes"],
                          capture_output=True, text=True, timeout=10)
            evidence["releaseRejectedDebugSwitches"] = release.returncode == 2
            check(evidence["releaseRejectedDebugSwitches"], "The Release bridge accepted Debug switches.")

        with ExitStack() as stack:
            tool = connect(args, stack, instance=instance, bridge_options=("--test-commands", "--test-approve-writes"))

            def fixture(action, **extra):
                result = tool("test_job", what="undoProbe", args={"action": action, **extra}, timeoutSeconds=75)
                check(result.get("ok"), f"Fixture action failed: {result}")
                return result["value"]

            def pair():
                sample = fixture("sampleLiveWritePair", fixture="dimension")
                check(sample["savedSha256"] == sample["privateDiskCopySha256"], "Independent disk copy changed bytes.")
                return sample

            def disk_volume(sample):
                volume = tool("sw_query", code="MassProperties(" + json.dumps(sample["privateDiskCopy"]) + ").VolumeM3")
                check(volume.get("ok"), f"Independent saved geometry could not be read: {volume}")
                return volume["value"]

            fixture("prepare", pid=args.pid, fixtureRun=args.fixture_run)
            model = fixture("open", fixture="dimension")
            check(model["depthMetres"] == 0.02 and model["saveFlag"] is False, "Wrong disposable fixture baseline.")
            target = model["path"]
            evidence["initial"] = pair()
            edit = tool("sw_run_snippet", effects="edits-open-document", purpose="Prepare the disposable approval fixture",
                        targets=[target], params={"dimension": "D1@Boss-Extrude1", "metres": 0.022}, code=candidate["CODE"])
            check(edit.get("outcome") == "ok", f"The in-memory fixture edit failed: {edit}")
            evidence["beforeSave"] = pair()
            check(evidence["beforeSave"]["live"]["saveFlag"] is True, "The save control requires a dirty live part.")

            def confirm(label, action, tool_name, **params):
                with ThreadPoolExecutor(max_workers=1) as executor:
                    operation = executor.submit(tool, tool_name, deadline=monotonic() + 180, **params)
                    try:
                        change = read_pending(data / "changes", operation, tool_name, args.pid)
                        if label == "save":
                            wrong_target = str(PureWindowsPath(target).parent.parent / PureWindowsPath(target).name)
                            rejected = invoke(change, action, wrong_target, timeout=6)
                            evidence["wrongDestinationRejected"] = (rejected.returncode != 0 and not operation.done()
                                and "does not match the requested change" in rejected.stderr)
                            check(evidence["wrongDestinationRejected"], f"A different destination was not safely refused: {rejected.stderr}")
                        accepted = invoke(change, action, target)
                        check(accepted.returncode == 0, f"The exact {action} review was refused: {accepted.stderr}")
                        evidence[label + "Invocation"] = json.loads(accepted.stdout)
                        result = operation.result(timeout=140)
                    except Exception:
                        stack.close()
                        raise
                evidence[label] = result
                measured = evidence[label + "Invocation"]
                check(result.get("changeId") == change and result.get("planHash") == measured["planHash"],
                      f"The {action} receipt did not match the approved plan.")
                return result

            save = confirm("save", "Save", "sw_run_snippet", effects="modifies-models",
                           purpose="Save the disposable approval fixture through the actual review window",
                           targets=[target], params={"dimension": "D1@Boss-Extrude1", "metres": 0.022},
                           code='Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);')
            check(save.get("outcome") == "ok", f"Save failed: {save}")
            evidence["afterSave"] = pair()
            stale = invoke(save["changeId"], "Save", target, timeout=6)
            evidence["staleApprovalRejected"] = stale.returncode != 0 and "not in confirmation" in stale.stderr
            check(evidence["staleApprovalRejected"], "A completed confirmation was accepted again.")

            restore = confirm("restore", "Restore", "sw_undo_change", changeId=save["changeId"])
            check(restore.get("outcome") == "restored", f"Restore failed: {restore}")
            evidence["afterRestore"] = pair()
            saved, restored, initial = (evidence[key] for key in ("afterSave", "afterRestore", "initial"))
            evidence["afterSaveDiskVolumeM3"] = disk_volume(saved)
            evidence["afterRestoreDiskVolumeM3"] = disk_volume(restored)
            check(saved["live"]["depthMetres"] == 0.022 and saved["live"]["saveFlag"] is False
                  and saved["savedSha256"] != initial["savedSha256"]
                  and isclose(evidence["afterSaveDiskVolumeM3"], 0.00012485942, rel_tol=1e-6),
                  "Save did not persist the approved dirty edit.")
            check(restored["live"]["depthMetres"] == 0.022 and restored["live"]["saveFlag"] is True
                  and restored["savedSha256"] == initial["savedSha256"]
                  and isclose(evidence["afterRestoreDiskVolumeM3"], candidate["BASELINE_VOLUME"], rel_tol=1e-6),
                  "Restore did not recover the divergent live and disk states.")
            evidence["cleanup"] = fixture("closeRetainedLiveWritePair", changeId=restore["changeId"])
            evidence["openDocuments"] = tool("sw_query", code="OpenDocuments().Count").get("value")
            check(evidence["openDocuments"] == 0, "The disposable run left a document open.")
            for action in ("save", "restore"):
                measured = evidence[action + "Invocation"]
                check(measured["pointerPreservedAtInvoke"] and measured["foregroundPreservedAtInvoke"],
                      f"The cursor or foreground moved during {action} approval.")
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
