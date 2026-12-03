#!/usr/bin/env python3
"""Run the disposable live SolidWorks read and STEP export through the public E3 pipe (Windows)."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, contextmanager
from hashlib import sha256
import json
from math import isclose
import os
from pathlib import Path
from runpy import run_path
from secrets import token_hex
import struct
from subprocess import run
from time import monotonic, sleep
from uuid import uuid4

import win32con
import win32file
import win32pipe


READ = "listOpenDocuments"
EXPORT = "exportOpenPartStep"
LIMIT = 256 * 1024
TOOLS = Path(__file__).resolve().parent


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


class Service:
    """One sequential exchange per frame on the bridge's current-user Windows pipe."""

    def __init__(self, pipe):
        self.pipe = pipe

    def read(self, size, deadline):
        data = bytearray()
        while len(data) < size:
            if monotonic() >= deadline:
                raise TimeoutError("Timed out waiting for the service pipe.")
            _, available, _ = win32pipe.PeekNamedPipe(self.pipe, 0)
            if available:
                _, chunk = win32file.ReadFile(self.pipe, min(size - len(data), available))
                data.extend(chunk)
            else:
                sleep(0.01)
        return bytes(data)

    def write(self, payload):
        _, written = win32file.WriteFile(self.pipe, payload)
        require(written == len(payload), "The service pipe accepted an incomplete message.")

    def request(self, kind, **fields):
        payload = json.dumps({"type": f"service.{kind}", **fields}, separators=(",", ":")).encode()
        require(0 < len(payload) <= LIMIT, "Invalid outgoing frame size.")
        self.write(struct.pack("<I", len(payload)) + payload)
        deadline = monotonic() + 15
        size = struct.unpack("<I", self.read(4, deadline))[0]
        require(0 < size <= LIMIT, "Invalid service reply size.")
        reply = json.loads(self.read(size, deadline))
        require(reply.get("type") == "service.reply", f"Unexpected message: {reply}")
        return reply["result"]


@contextmanager
def connect_service(name, owner_token, operations=(READ, EXPORT), *, service_name="sim", version=1):
    win32pipe.WaitNamedPipe(name, 5000)
    pipe = win32file.CreateFile(name, win32con.GENERIC_READ | win32con.GENERIC_WRITE, 0, None,
                               win32con.OPEN_EXISTING, 0, None)
    try:
        service = Service(pipe)
        hello = dict(role="app", protocol=2, client="e3-live-probe", sessionId=str(uuid4()), caller="windows",
                     service=dict(name=service_name, ownerToken=owner_token, versions=[version], operations=list(operations)))
        service.write((json.dumps(hello, separators=(",", ":")) + "\n").encode())
        deadline = monotonic() + 10
        line = bytearray()
        while not line.endswith(b"\n") and len(line) < 4096:
            line.extend(service.read(1, deadline))
        reply = json.loads(line)
        require(reply.get("ok") and reply["service"]["version"] == version and
                set(reply["service"]["operations"]) == set(operations), f"Service hello refused: {reply}")
        yield service
    finally:
        pipe.Close()


def poll(service, job, until, *, seconds, interval=1):
    deadline = monotonic() + seconds
    observations = []
    while monotonic() < deadline:
        before = monotonic()
        result = service.request("poll", jobId=job)
        require(result.get("ok") and result["id"] == job, f"Job poll failed: {result}")
        observations.append(dict(state=result["state"], latencyMs=round((monotonic() - before) * 1000, 3)))
        if until(result):
            return result, observations
        if result["state"] == "done":
            raise RuntimeError(f"The job ended early: {result}")
        sleep(interval)
    raise TimeoutError(f"Job {job} did not reach the expected stage. Observed: {observations}")


def dispatches(root):
    return [line for path in sorted((root / "logs").glob("bridge-*.log"))
            for line in path.read_text(encoding="utf-8-sig").splitlines() if "job.dispatched" in line]


def approved_button(args, instance, change, action, destination):
    approval = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-File", str(args.approval_helper), "-Instance", instance, "-SolidWorksProcessId",
                    str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                    "-Action", action, "-Destination", str(destination), "-AsJson", "-AllowUnavailableInputDesktop"],
                   capture_output=True, text=True, timeout=35, check=False)
    require(approval.returncode == 0, f"The exact {action} approval failed: {approval.stderr}")
    return json.loads(approval.stdout)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Windows-local probe-enabled bridge directory")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--sample-faces", action="store_true")
    parser.add_argument("--exercise-restore", action="store_true")
    parser.add_argument("--exercise-cancel", action="store_true")
    parser.add_argument("--cancel-only", action="store_true", help="Run the guarded owner-cancellation control without publishing STEP.")
    parser.add_argument("--approval-helper", type=Path, required=True)
    args = parser.parse_args()
    args.tray = True
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The Windows-local approval helper must match the repository copy.")

    instance = "e3live" + uuid4().hex[:12]
    owner_token, initiator, study = token_hex(32), str(uuid4()), f"study-{uuid4().hex[:12]}"
    sid = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
               "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
              check=True, capture_output=True, text=True, timeout=10).stdout.strip()
    require(sid.startswith("S-1-"), "Could not determine the Windows user SID.")
    pipe_name = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    root = Path(os.environ["LOCALAPPDATA"]) / f"SwAgentData-{instance}"
    connect = run_path(str(TOOLS / "e2-holdoff-probe.py"))["connect"]
    solid_volume = run_path(str(TOOLS / "e2-open-step-overwrite.py"))["solid_volume_mm3"]
    evidence = dict(instance=instance, pid=args.pid, utcStartTicks=str(args.utc_start_ticks), studyId=study,
                    initiatingSessionId=initiator)
    with args.evidence.open("x", encoding="utf-8") as stream:
        try:
            with ExitStack() as stack:
                tool = connect(args, stack, instance=instance,
                               bridge_options=("--test-commands", "--test-approve-writes"))

                def fixture(action, **fields):
                    reply = tool("test_job", what="undoProbe", args={"action": action, **fields}, timeoutSeconds=75)
                    require(reply.get("ok"), f"Fixture {action} failed: {reply}")
                    return reply["value"]

                evidence["solidWorks"] = tool("sw_status")["solidWorks"]
                evidence["prepare"] = fixture("prepare", pid=args.pid, fixtureRun=args.fixture_run)
                setup = evidence["setup"] = fixture("prepareOpenStep", fixture="dimension")
                def clean_fixture_after_failure():
                    if "savedReopen" not in evidence:
                        try:
                            evidence["failureCleanup"] = fixture("reopenRecordedCapture", fixture="dimension",
                                                                  cleanupToken=setup["cleanupToken"])
                        except Exception as error:
                            evidence["failureCleanupError"] = str(error)

                stack.callback(clean_fixture_after_failure)
                model = setup["live"]
                source, output = Path(model["path"]), Path(setup["outputFolder"])
                require(output.is_relative_to(Path(r"C:\SwAgentSpikes\fixtures")) and output.parent.parent == source.parent,
                        "The worker must return the prepared disposable output directory.")
                require(model["depthMetres"] == 0.022 and model["saveFlag"], "Expected an unsaved 22 mm fixture.")
                destination = output / "service.step"
                require(not destination.exists(), "The new STEP destination must not exist before confirmation.")
                live = tool("sw_query", code=f"MassProperties({json.dumps(str(source))}).VolumeM3")
                require(live.get("ok"), f"Could not measure live SolidWorks volume: {live}")
                evidence["liveVolumeMm3"] = live["value"] * 1e9
                if args.sample_faces:
                    evidence["planarBefore"] = fixture("samplePlanarFaces", fixture="dimension")

                read = dict(requestKey="read-open-documents", operation=READ, input={},
                            initiatingSessionId=initiator, studyId=study)
                export = dict(requestKey="export-dirty-part", operation=EXPORT,
                              input=dict(source=str(source), outputFolder=str(output), fileName=destination.name),
                              initiatingSessionId=initiator, studyId=study)
                with connect_service(pipe_name, owner_token) as service:
                    read_ack = evidence["readAck"] = service.request("submit", **read)
                    require(read_ack.get("ok"), f"Read submission failed: {read_ack}")
                    read_final, evidence["readPolls"] = poll(
                        service, read_ack["id"], lambda receipt: receipt["state"] == "done", seconds=45)
                    evidence["readFinal"] = read_final
                    require(read_final["outcome"].get("ok"), f"Read failed: {read_final}")
                    documents = read_final["outcome"]["value"]
                    require(len(documents) == 1 and Path(documents[0]["Path"]) == source and documents[0]["Dirty"],
                            f"Service read did not identify the dirty source: {documents}")
                    if args.exercise_cancel or args.cancel_only:
                        cancel_path = output / "cancelled.step"
                        cancelled = export | dict(requestKey="cancel-control",
                                                  input=export["input"] | {"fileName": cancel_path.name})
                        cancel_ack = service.request("submit", **cancelled)
                        require(cancel_ack.get("changeId"), f"Cancellation control was not admitted: {cancel_ack}")
                        cancel_job = cancel_ack["id"]
                        poll(service, cancel_job, lambda r: r["state"] == "confirming", seconds=45)
                        with connect_service(pipe_name, token_hex(32)) as foreign:
                            denied = foreign.request("cancel", jobId=cancel_job)
                        require(denied["error"]["code"] == "not_found", "Another service cancelled the held job.")
                        accepted = service.request("cancel", jobId=cancel_job)
                        require(accepted.get("ok"), f"The owner could not cancel its job: {accepted}")
                        cancelled_done, _ = poll(service, cancel_job, lambda r: r["state"] == "done", seconds=45)
                        evidence["cancelControl"] = cancelled_done
                        require(cancelled_done["outcome"]["error"]["code"] == "cancelled" and not cancel_path.exists(),
                                f"The cancelled change produced an unexpected outcome or output: {cancelled_done}")
                        if args.cancel_only:
                            require(fixture("sample", fixture="dimension") == model,
                                    "Cancellation changed the live part.")
                            disk = evidence["savedReopen"] = fixture("reopenRecordedCapture", fixture="dimension",
                                                                     cleanupToken=setup["cleanupToken"])
                            require(disk["depthMetres"] == 0.025 and not disk["saveFlag"], "Cancellation affected the saved part.")
                            evidence["finalInventory"] = tool("sw_query", code="OpenDocuments()")["value"]
                            require(evidence["finalInventory"] == [], "The disposable instance must finish empty.")
                            evidence["passed"] = True
                            return
                    export_ack = evidence["exportAck"] = service.request("submit", **export)
                    require(export_ack.get("ok") and export_ack.get("changeId"),
                            f"Export submission failed: {export_ack}")

                job, change = export_ack["id"], export_ack["changeId"]
                with connect_service(pipe_name, owner_token) as service:
                    duplicate = evidence["duplicateWhileActive"] = service.request("submit", **export)
                    require(duplicate["id"] == job and duplicate["changeId"] == change,
                            f"Reconnect resubmitted the export: {duplicate}")
                    _, evidence["preapprovalPolls"] = poll(service, job, lambda r: r["state"] == "confirming", seconds=45)
                    status = tool("sw_status")["writeChange"]
                    # sw_status and status.json name the initiating session by its label, never its id.
                    label = "s-" + sha256(initiator.encode("utf-8")).hexdigest()[:12]
                    attribution = dict(client="sim", initiatingSession=label, studyId=study, jobId=job)
                    status_path = root / "status.json"
                    deadline = monotonic() + 8
                    while monotonic() < deadline:
                        try:
                            status_file = json.loads(status_path.read_text(encoding="utf-8-sig")).get("writeChange")
                            if status_file and status_file.get("changeId") == change and status_file.get("stage") == "confirming":
                                break
                        except OSError:
                            pass
                        sleep(0.1)
                    else:
                        raise TimeoutError("status.json did not report the confirming service change.")
                    for entry in (status, status_file):
                        require(entry["changeId"] == change and entry["service"] == attribution and "session" not in entry,
                                f"Status did not attribute the service change: {entry}")
                    evidence["statusAtConfirmation"], evidence["statusJsonAtConfirmation"] = status, status_file
                    before = dispatches(root)
                    started = monotonic()
                    for index in range(3):
                        receipt = service.request("poll", jobId=job)
                        require(receipt["state"] == "confirming", f"Expected the unapproved change: {receipt}")
                        sleep(max(0, started + index + 1 - monotonic()))
                    require(dispatches(root) == before, "Polling emitted a worker dispatch during confirmation.")
                    require(not destination.exists(), "STEP appeared before approval.")
                    evidence["confirmationPollControl"] = dict(polls=3, cadenceSeconds=1, extraWorkerDispatches=0)
                    evidence["approval"] = approved_button(args, instance, change, "Create", destination)
                    final, evidence["postapprovalPolls"] = poll(
                        service, job, lambda receipt: receipt["state"] == "done", seconds=100)
                    evidence["export"] = final

                outcome = final["outcome"]
                require(outcome.get("ok") and outcome.get("outcome") == "ok" and
                        outcome["sourceState"]["sha256"] == outcome["sourceBackup"]["sha256"] == setup["diskSha256"] and
                        outcome["verification"]["sessionPreserved"],
                        f"The export did not preserve the live and saved source: {outcome}")
                change_record = json.loads((root / "changes" / f"{change}.json").read_text(encoding="utf-8-sig"))
                history_attribution = dict(clientName="sim", initiatingSessionId=initiator, studyId=study, bridgeJobId=job)
                require(change_record["owner"]["service"] == history_attribution and
                        change_record["owner"]["serviceJobId"] == job and
                        change_record["approval"]["planHash"] == evidence["approval"]["planHash"],
                        "Durable history does not match the service owner and exact approved plan.")
                evidence["change"] = dict(id=change, service=attribution, stages=change_record["stages"])
                with connect_service(pipe_name, owner_token) as service:
                    retrieved = service.request("submit", **export)
                    require(retrieved["id"] == job and retrieved["changeId"] == change and retrieved["outcome"] == outcome,
                            "Reconnected duplicate could not retrieve the durable terminal export.")
                    evidence["duplicateAfterCompletion"] = retrieved

                published = destination.read_bytes()
                exported_hash = sha256(published).hexdigest().upper()
                require(published.startswith(b"ISO-10303-21;") and exported_hash == outcome["staged"]["sha256"],
                        "Published STEP bytes do not match the verified staged bytes.")
                archive = args.evidence.with_suffix(".step")
                with archive.open("xb") as copy:
                    copy.write(published)
                evidence["published"] = dict(path=str(destination), retainedPath=str(archive), sha256=exported_hash,
                                             volumeMm3=solid_volume(archive))
                require(isclose(evidence["published"]["volumeMm3"], evidence["liveVolumeMm3"], rel_tol=1e-6) and
                        isclose(evidence["published"]["volumeMm3"], 124859.42, rel_tol=1e-6),
                        "Independent STEP geometry does not match the unsaved 22 mm SolidWorks part.")
                if args.exercise_restore:
                    from OCP.BRepPrimAPI import BRepPrimAPI_MakeBox
                    from OCP.IFSelect import IFSelect_RetDone
                    from OCP.STEPControl import STEPControl_AsIs, STEPControl_Writer

                    replacement_path = output / "replacement.step"
                    seed_step = STEPControl_Writer()
                    require(not replacement_path.exists() and
                            seed_step.Transfer(BRepPrimAPI_MakeBox(10.0, 12.0, 14.0).Shape(), STEPControl_AsIs) == IFSelect_RetDone and
                            seed_step.Write(str(replacement_path)) == IFSelect_RetDone, "Could not create the STEP seed.")
                    seed = replacement_path.read_bytes()
                    require(isclose(solid_volume(replacement_path), 1680.0, rel_tol=1e-6), "Unexpected STEP seed volume.")
                    replace = export | dict(requestKey="replace-step",
                                            input=export["input"] | {"fileName": replacement_path.name})
                    with connect_service(pipe_name, owner_token) as service:
                        replace_ack = service.request("submit", **replace)
                        require(replace_ack.get("changeId"), f"Replacement submission failed: {replace_ack}")
                        replace_job, replace_change = replace_ack["id"], replace_ack["changeId"]
                        poll(service, replace_job, lambda r: r["state"] == "confirming", seconds=45)
                        replace_approval = approved_button(args, instance, replace_change, "Replace", replacement_path)
                        replace_done, _ = poll(service, replace_job, lambda r: r["state"] == "done", seconds=100)
                    evidence["replacement"] = replace_done
                    evidence["replacementApproval"] = replace_approval
                    report = replace_done["outcome"]
                    seed_hash = sha256(seed).hexdigest().upper()
                    require(report.get("outcome") == "ok" and report["original"]["sha256"] == seed_hash and
                            report["originalBackup"]["sha256"] == seed_hash and
                            isclose(solid_volume(replacement_path), evidence["liveVolumeMm3"], rel_tol=1e-6),
                            f"The service replacement did not back up and replace the distinct seed: {report}")

                    pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
                    with ThreadPoolExecutor(max_workers=1) as pool:
                        future = pool.submit(tool, "sw_undo_change", changeId=replace_change, deadline=monotonic() + 135)
                        restore_change = pending(root / "changes", future, "sw_undo_change", args.pid)
                        evidence["restoreApproval"] = approved_button(args, instance, restore_change, "Restore", replacement_path)
                        evidence["restore"] = future.result(timeout=100)
                    require(evidence["restore"].get("outcome") == "restored" and replacement_path.read_bytes() == seed,
                            f"Restore did not recover the exact STEP seed bytes: {evidence['restore']}")
                evidence["afterExport"] = fixture("sample", fixture="dimension")
                require(evidence["afterExport"] == model, "The exact live source state changed during export.")
                if args.sample_faces:
                    evidence["planarAfter"] = fixture("samplePlanarFaces", fixture="dimension")
                disk = evidence["savedReopen"] = fixture("reopenRecordedCapture", fixture="dimension",
                                                          cleanupToken=setup["cleanupToken"])
                require(disk["depthMetres"] == 0.025 and not disk["saveFlag"],
                        f"The saved source no longer reopens cleanly at 25 mm: {disk}")
                with connect_service(pipe_name, owner_token) as service:
                    closed = export | dict(requestKey="closed-source-control",
                                           input=export["input"] | {"fileName": "closed-source.step"})
                    closed_ack = service.request("submit", **closed)
                    require(closed_ack.get("ok"), f"Could not submit the closed-source control: {closed_ack}")
                    closed_done, _ = poll(service, closed_ack["id"], lambda r: r["state"] == "done", seconds=45)
                evidence["closedSourceControl"] = closed_done
                require(not closed_done["outcome"]["ok"] and not (output / "closed-source.step").exists(),
                        f"A closed source escaped the open-only service routing: {closed_done}")
                if args.sample_faces:
                    fixture("open", fixture="dimension")
                    evidence["planarChanged"] = fixture("samplePlanarFaces", fixture="dimension")
                    fixture("close", fixture="dimension")
                evidence["finalInventory"] = tool("sw_query", code="OpenDocuments()")["value"]
                require(evidence["finalInventory"] == [], "The disposable instance must finish empty.")
                evidence["passed"] = True
        finally:
            stream.write(json.dumps(evidence, indent=2) + "\n")


if __name__ == "__main__":
    main()
