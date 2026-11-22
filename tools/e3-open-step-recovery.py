#!/usr/bin/env python3
"""Interrupt one disposable SP1.1 service STEP publication and test restart recovery."""

import argparse
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
from runpy import run_path
from secrets import token_hex
from subprocess import run
from time import monotonic, sleep
from uuid import uuid4

import win32api
import win32con
import win32event


TOOLS = Path(__file__).resolve().parent
FIXTURE_STEP = b"ISO-10303-21;\nHEADER;\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def checkpoint(root, change, destination, bridge, args):
    backup = root / "backups" / change
    limit = monotonic() + 40
    marker_path = backup / "service-step-published.json"
    while monotonic() < limit:
        if marker_path.is_file():
            try:
                marker = read_json(marker_path)
                record = read_json(root / "changes" / f"{change}.json")
                manifest = read_json(backup / "manifest.json")
                status = read_json(root / "status.json")
            except OSError:
                sleep(.1)
                continue
            sw = status["solidWorks"]
            require(bridge.poll() is None and bridge.pid == status["bridge"]["pid"] and sw["pid"] == args.pid and
                    sw["revision"] == "34.1.1" and marker["solidWorksPid"] == args.pid and
                    marker["solidWorksStartUtcTicks"] == str(args.utc_start_ticks) and
                    marker["changeId"] == record["id"] == change and
                    marker["planHash"] == record["approval"]["planHash"] and
                    marker["ownerSessionId"] == record["owner"]["sessionId"] and
                    record["approval"]["plan"]["serviceOpenStep"] ==
                        {"jobId": record["owner"]["serviceJobId"], "revision": "34.1.1"} and
                    record["stages"][-1]["stage"] == "acting" and manifest["stage"] == "published" and
                    Path(marker["destination"]) == Path(manifest["destination"]) == destination and
                    sha(destination) == marker["staged"]["sha256"] == manifest["staged"]["sha256"],
                    "The paused STEP publication did not match its exact bridge, CAD generation and durable intent.")
            return marker, backup
        sleep(.1)
    raise TimeoutError("The exact durable post-publication checkpoint did not appear.")


def stale_claim(root, change, destination, args, bridge):
    control = destination.parent.parent
    marker_path = control / "service-step-approved.json"
    deadline = monotonic() + 25
    while monotonic() < deadline:
        if marker_path.is_file():
            marker = read_json(marker_path)
            record = read_json(root / "changes" / f"{change}.json")
            status = read_json(root / "status.json")
            require(bridge.poll() is None and bridge.pid == status["bridge"]["pid"] and
                    marker["solidWorksPid"] == args.pid and
                    marker["solidWorksStartUtcTicks"] == str(args.utc_start_ticks) and
                    marker["changeId"] == record["id"] == change and marker["planHash"] == record["approval"]["planHash"] and
                    record["stages"][-1]["stage"] == "backup" and Path(marker["destination"]) == destination,
                    "The stale control is outside the exact approved Create and backup boundary.")
            with destination.open("xb") as later:
                later.write(FIXTURE_STEP)
                later.flush()
                os.fsync(later.fileno())
            with (control / "stale-control-ready.signal").open("xb"):
                pass
            return marker
        sleep(.1)
    raise TimeoutError("The post-approval pre-backup checkpoint did not appear.")


def worker_generation(pid):
    require(isinstance(pid, int) and pid > 0, "Invalid checkpoint worker PID.")
    command = (f"$w=Get-Process -Id {pid}; "
               f"$p=Get-CimInstance Win32_Process -Filter 'ProcessId={pid}'; "
               "@{pid=$w.Id; parent=$p.ParentProcessId; exe=$w.Path;"
               " ticks=$w.StartTime.ToUniversalTime().Ticks.ToString()} | ConvertTo-Json -Compress")
    observed = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
                   check=True, capture_output=True, text=True, timeout=8)
    return json.loads(observed.stdout)


def fixture(tool, action, **fields):
    reply = tool("test_job", what="undoProbe", args={"action": action, **fields}, timeoutSeconds=75)
    require(reply.get("ok"), f"Fixture action {action} failed: {reply}")
    return reply["value"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Windows-local Debug app built with both hold-off and SP1.1 probe flags")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--approval-helper", type=Path, required=True)
    scenario = parser.add_mutually_exclusive_group()
    scenario.add_argument("--conflict", action="store_true", help="Replace the crashed publication with a later disposable STEP writer")
    scenario.add_argument("--stale-after-approval", action="store_true", help="Claim the approved Create leaf before backup")
    parser.add_argument("--cleanup-proof", type=Path, help="Close an exact disposable source retained after an unsuccessful trial")
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true",
                        help="Allow guarded desktop approval if cursor and foreground evidence are inaccessible")
    parser.add_argument("--disposable", action="store_true", required=True, help="Confirm the exact pinned CAD process is disposable")
    args = parser.parse_args()
    args.tray = True
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The Windows-local approval helper must match the repository copy.")

    connect = run_path(str(TOOLS / "e2-holdoff-probe.py"))["connect"]
    live = run_path(str(TOOLS / "e3-live-service-proof.py"))
    connect_service, poll = live["connect_service"], live["poll"]
    instance = "e3recovery" + uuid4().hex[:12]
    sid = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
               "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
              check=True, capture_output=True, text=True, timeout=10).stdout.strip()
    require(sid.startswith("S-1-"), "Unable to establish the Windows user SID for the disposable bridge.")
    pipe_name = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    root = Path(os.environ["LOCALAPPDATA"]) / f"SwAgentData-{instance}"
    options = ("--test-commands", "--test-approve-writes")
    token = token_hex(32)
    evidence = dict(instance=instance, pid=args.pid, utcStartTicks=str(args.utc_start_ticks),
                    conflict=args.conflict, staleAfterApproval=args.stale_after_approval, passed=False)

    with args.evidence.open("x", encoding="utf-8") as report:
        try:
            if args.cleanup_proof:
                with ExitStack() as stack:
                    tool = connect(args, stack, instance=instance, expected_documents=1, bridge_options=options)
                    evidence["fixtureAfter"] = fixture(tool, "finishOpenStepRecovery", proof=str(args.cleanup_proof))
                    evidence["passed"] = evidence["fixtureAfter"]["remainingDocuments"] == 0
                return
            processes = []
            with ExitStack() as stack:
                tool = connect(args, stack, instance=instance, bridge_options=options, bridge_started=processes.append)
                fixture(tool, "prepare", pid=args.pid, fixtureRun=args.fixture_run)
                setup = evidence["setup"] = fixture(tool, "prepareOpenStep", fixture="dimension")
                arm = "armStaleOpenStepApproval" if args.stale_after_approval else "armOpenStepRecovery"
                armed = evidence["armed"] = fixture(tool, arm, fixture="dimension")
                destination = Path(armed["destination"])
                source = Path(setup["live"]["path"])
                require(destination.parent == Path(setup["outputFolder"]) and destination.name == "interrupted.step" and
                        destination.parent.parent.parent == source.parent and not destination.exists(),
                        "The selected output is not vacant inside the prepared disposable fixture.")
                request = dict(requestKey="interrupted-service-step", operation="exportOpenPartStep",
                               input=dict(source=str(source), outputFolder=str(destination.parent), fileName=destination.name),
                               initiatingSessionId=str(uuid4()), studyId="study-" + uuid4().hex[:12])
                with connect_service(pipe_name, token) as service:
                    submitted = evidence["submit"] = service.request("submit", **request)
                    require(submitted.get("ok") and submitted.get("changeId"), f"Service write admission failed: {submitted}")
                    job, change = submitted["id"], submitted["changeId"]
                    _, evidence["approvalPolls"] = poll(service, job, lambda receipt: receipt["state"] == "confirming", seconds=40)
                    approval = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                    "-File", str(args.approval_helper), "-Instance", instance, "-SolidWorksProcessId",
                                    str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                    "-Action", "Create", "-Destination", str(destination), "-AsJson",
                                    *(["-AllowUnavailableInputDesktop"] if args.allow_unavailable_input_desktop else [])],
                                   capture_output=True, text=True, timeout=35, check=False)
                    require(approval.returncode == 0, f"Guarded Create approval failed: {approval.stderr}")
                    evidence["approval"] = json.loads(approval.stdout)
                    bridge = processes[0]
                    if args.stale_after_approval:
                        evidence["approvalCheckpoint"] = stale_claim(root, change, destination, args, bridge)
                        settled, evidence["stalePolls"] = poll(service, job, lambda receipt: receipt["state"] == "done", seconds=30)
                        evidence["settled"] = settled
                        prior = evidence["changeHistory"] = read_json(root / "changes" / f"{change}.json")
                        phases = [entry["stage"] for entry in prior["stages"]]
                        require(not settled["outcome"].get("ok") and phases[-2:] == ["backup", "done"] and
                                "acting" not in phases and destination.read_bytes() == FIXTURE_STEP,
                                f"The stale approved create acted or altered the later writer: {settled}")
                        evidence["lateWriterSha256"] = sha(destination)
                        evidence["fixtureAfter"] = fixture(tool, "finishOpenStepRecovery", proof=armed["sourceProof"])
                        require(evidence["fixtureAfter"]["originalDiskPreserved"], "The stale control changed the saved source.")
                        evidence["passed"] = True
                        return
                    boundary, backup = checkpoint(root, change, destination, bridge, args)
                    evidence["publicationCheckpoint"] = boundary
                    worker = win32api.OpenProcess(win32con.SYNCHRONIZE, False, boundary["workerPid"])
                    try:
                        measured = worker_generation(boundary["workerPid"])
                        require(measured["pid"] == boundary["workerPid"] and measured["parent"] == bridge.pid and
                                measured["ticks"] == boundary["workerStartUtcTicks"] and
                                Path(measured["exe"]) == args.app / "worker" / "SwAgent.Host.exe",
                                "The checkpoint worker does not belong to the exact isolated bridge generation.")
                        evidence["interruptedWorker"] = measured
                        bridge.kill()
                        evidence["interruptedBridgePid"] = bridge.pid
                        evidence["interruptedBridgeExitCode"] = bridge.wait(timeout=12)
                        require(win32event.WaitForSingleObject(worker, 15000) == win32event.WAIT_OBJECT_0,
                                "The interrupted bridge's exact worker did not exit.")
                        evidence["interruptedWorkerExited"] = True
                    finally:
                        worker.Close()
                    require(sha(destination) == boundary["staged"]["sha256"], "Published output changed before restart.")

            if args.conflict:
                displaced = destination.with_name("test-displaced-publication.step")
                require(not displaced.exists(), "The later-writer control needs a vacant archive leaf.")
                destination.rename(displaced)
                require(sha(displaced) == boundary["staged"]["sha256"], "The exact published fixture was not displaced.")
                with destination.open("xb") as later:
                    later.write(FIXTURE_STEP)
                    later.flush()
                    os.fsync(later.fileno())
                evidence["conflictingWriterSha256"] = sha(destination)

            with ExitStack() as stack:
                tool = connect(args, stack, instance=instance, expected_documents=1, bridge_options=options,
                               bridge_started=processes.append)
                evidence["restartedBridgePid"] = processes[1].pid
                require(processes[1].pid != processes[0].pid, "The disposable bridge did not restart.")
                with connect_service(pipe_name, token) as service:
                    settled, evidence["recoveryPolls"] = poll(service, job, lambda receipt: receipt["state"] == "done", seconds=50)
                    evidence["settled"] = settled
                    outcome = settled["outcome"]
                    expected = "conflict" if args.conflict else "restored"
                    require(settled["changeId"] == change and not outcome.get("ok") and
                            outcome["recovery"]["stage"] == expected and
                            outcome["error"]["code"] == "bridge_restarted",
                            f"The interrupted service job did not retain its identity and exact recovery result: {settled}")
                    duplicate = evidence["duplicate"] = service.request("submit", **request)
                    require(duplicate["id"] == job and duplicate["changeId"] == change and duplicate["outcome"] == outcome,
                            "Resubmission after recovery dispatched again or changed the durable outcome.")
                prior = evidence["changeHistory"] = read_json(root / "changes" / f"{change}.json")
                phases = [entry["stage"] for entry in prior["stages"]]
                require(phases.count("acting") == 1 and "verifying" not in phases and
                        phases[-3:] == ["needs_recovery", "restore_pending", "done"],
                        f"The durable change history did not show one interrupted act followed by recovery: {phases}")
                if args.conflict:
                    require(sha(destination) == evidence["conflictingWriterSha256"],
                            "Recovery changed the later writer's STEP bytes.")
                else:
                    recovered = backup / "recovered-published.step"
                    require(not destination.exists() and sha(recovered) == boundary["staged"]["sha256"],
                            "Recovery did not safely move the unverified publication back to its own archive.")
                evidence["fixtureAfter"] = fixture(tool, "finishOpenStepRecovery", proof=armed["sourceProof"])
                require(evidence["fixtureAfter"]["originalDiskPreserved"] and
                        evidence["fixtureAfter"]["sourceSha256"] == setup["diskSha256"],
                        "The exact live/source disk preservation check failed after restart.")
                evidence["passed"] = True
        except Exception as error:
            evidence["failure"] = str(error)
            raise
        finally:
            report.write(json.dumps(evidence, indent=2) + "\n")


if __name__ == "__main__":
    main()
