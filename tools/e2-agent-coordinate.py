#!/usr/bin/env python3
"""Run a SPEC/06 coordinate case from WSL on a dedicated empty SolidWorks 2026 (2024 or 2026 for the closed case).

Use Debug Smoke built with EnableHoldOffProbe=true and
EnableLivePartWriteCandidate=true, a guarded spike 02 box run, and a new
evidence path per case. The clean case discards the write response and recovers
it through a separate shim. Live cases verify replay and retain the scratch part.
"""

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


FEATURE = "Acceptance Cartesian Frame"
IDENTITY = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]
# SOLIDWORKS API Help: IFeatureManager.CreateCoordinateSystem
CODE = """
var model = ctx.Document ?? throw new InvalidOperationException("Expected the approved part.");
var manager = model.SketchManager;
model.ClearSelection2(true);
manager.Insert3DSketch(true);
SolidWorks.Interop.sldworks.SketchSegment x;
SolidWorks.Interop.sldworks.SketchSegment y;
try {
    x = manager.CreateLine(0, 0, 0, .010, 0, 0);
    y = manager.CreateLine(0, 0, 0, 0, .010, 0);
} finally {
    manager.Insert3DSketch(true);
}
var origin = ((SolidWorks.Interop.sldworks.SketchLine)x).GetStartPoint2();
model.ClearSelection2(true);
var feature = model.FeatureManager.CreateCoordinateSystem(origin, new object[] { x }, new object[] { y }, null)
    ?? throw new InvalidOperationException("Coordinate-system creation failed.");
feature.Name = ctx.Params.GetString("feature");
if (feature.Name != ctx.Params.GetString("feature") || !model.EditRebuild3())
    throw new InvalidOperationException("The named feature did not rebuild.");
model.ClearSelection2(true);
"""


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def command(argv, timeout=15):
    result = run(argv, text=True, capture_output=True, timeout=timeout)
    require(result.returncode == 0, result.stderr.strip())
    return result.stdout.strip()


def exercise(args, evidence):
    scripts = Path(__file__).resolve().parent
    launch = run_path(str(scripts / "e2-holdoff-probe.py"))
    connect = launch["connect"]
    pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    dimension_code = run_path(str(scripts / "e2-live-part-write-candidate.py"))["CODE"]
    instance = "e2coordinates" + uuid4().hex[:12]
    evidence["instance"] = instance
    powershell = ["powershell.exe", "-NoProfile", "-NonInteractive"]
    appdata = command([*powershell, "-Command", "[Environment]::GetFolderPath('LocalApplicationData')"])
    changes = Path(command(["wslpath", "-u", appdata])) / f"SwAgentData-{instance}" / "changes"
    approval_helper = args.approval_helper or scripts / "approve-dev-write.ps1"
    driver = command(["wslpath", "-w", str(approval_helper.resolve())])

    def record(label, result):
        evidence[label] = result
        return result

    with ExitStack() as stack:
        tool = connect(args, stack, instance=instance, bridge_options=("--test-commands", "--test-approve-writes"),
                       majors=("34",) if args.case != "closed" else ("32", "34"))
        status = record("status", tool("sw_status"))
        require("agent-v1" in json.dumps(status.get("writeCapabilities", {})), "The worker did not advertise agent-v1.")
        started = status["solidWorks"]["started"]

        def fixture(label, job, **fields):
            reply = record(label, tool("test_job", what=job, args=fields, timeoutSeconds=75))
            require(reply.get("ok"), f"Could not run {label}: {reply}")
            return reply["value"]

        def inspect(label, path):
            return fixture(label, "phaseEFixture", action="inspectCoordinate", pid=args.pid,
                           started=started, path=path, feature=FEATURE)

        prepared = fixture("fixture", "undoProbe", action="prepare", pid=args.pid, fixtureRun=args.fixture_run)
        path = str(PureWindowsPath(prepared["folder"]) / "dimension.SLDPRT")
        live = args.case != "closed"
        if live:
            fixture("opened", "undoProbe", action="open", fixture="dimension")
        initial = inspect("initial", path)
        require(isclose(initial["depthMetres"], .020, abs_tol=1e-10), "The initial extrusion is not 20 mm.")
        expected_depth = .022 if args.case == "dirty" else .020
        baseline = initial
        if args.case == "dirty":
            edit = record("unsavedGeometryChange", tool(
                "sw_run_snippet", code=dimension_code, purpose="Prepare a disposable unsaved 22 mm extrusion.",
                effects="edits-open-document", targets=[path], params=dict(dimension="D1@Boss-Extrude1", metres=.022)))
            require(edit.get("ok"), f"Could not establish the dirty fixture: {edit}")
            baseline = inspect("dirtyBaseline", path)
            require(baseline["diskSha256"] == initial["diskSha256"]
                    and isclose(baseline["depthMetres"], expected_depth, abs_tol=1e-10)
                    and not isclose(baseline["volumeM3"], initial["volumeM3"], rel_tol=1e-6),
                    "The dirty baseline needs geometry different from disk.")
        require("feature" not in baseline and baseline["solidCount"] == 1, "Unexpected geometry or existing feature.")
        target = path
        if live:
            description = record("beforeDescribe", tool("sw_describe_document", target=path))
            described = description.get("value") or description
            require(description.get("ok") and all(described.get(key) == value
                                                 for key, value in baseline["document"].items())
                    and baseline["document"]["dirty"] is (args.case == "dirty"),
                    "The live fixture did not have the expected dirty state.")
            target = described["documentRef"]
        request = record("request", dict(
            code=CODE if live else CODE + "\nKit.Docs.SaveNativePart(model);",
            purpose="Create a named coordinate system on the disposable fixture.",
            effects="edits-open-document" if live else "modifies-models", targets=[target],
            params=dict(feature=FEATURE), writeContract="agent-v1", recoveryPolicy="agent-managed", requestKey=instance))

        def approve_change(name, action, destination, label=None, **arguments):
            """Submit one confirmed write, drive its real tray confirmation and return the change, approval and result."""
            with ThreadPoolExecutor(max_workers=1) as executor:
                operation = executor.submit(tool, name, deadline=monotonic() + 120, **arguments)
                try:
                    change = pending(changes, operation, name, args.pid)
                    approval_args = [*powershell, "-File", driver, "-Instance", instance,
                                     "-SolidWorksProcessId", str(args.pid),
                                     "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                     "-Action", action, "-Destination", destination, "-AsJson"]
                    if args.allow_unavailable_input_desktop:
                        approval_args.append("-AllowUnavailableInputDesktop")
                    approval = record(label or (name + "Approval"), json.loads(command(approval_args, timeout=45)))
                    return change, approval, operation.result(timeout=125)
                except BaseException as error:
                    try:
                        stack.close()
                    except Exception as shutdown_error:
                        error.add_note(f"Stopping the disposable bridge also failed: {shutdown_error}")
                    raise

        def new_changes(history):
            require(history.get("ok"), history)
            rows = [dict(zip(history["columns"], row, strict=True)) for row in history["rows"]]
            return [row for row in rows if row["id"] not in prior_ids]

        if live:
            before_history = record("historyBeforeWrite", tool("sw_changes_list"))
            require(before_history.get("ok"), before_history)
            prior_ids = {row[before_history["columns"].index("id")] for row in before_history["rows"]}
            if args.case == "clean":
                with ExitStack() as sender:
                    send, _ = launch["open_shim"](args, sender, instance, monotonic() + 30, submission_only=True)
                    deadline = monotonic() + 120
                    request_id = send("tools/call", dict(name="sw_run_snippet", arguments=request), deadline=deadline)
                    record("discardedWriteResponse", dict(jsonRpcRequestId=request_id))
                    while monotonic() < deadline:
                        admitted = new_changes(tool("sw_changes_list", deadline=deadline))
                        if admitted:
                            break
                        sleep(.1)
                    else:
                        raise TimeoutError("The observer did not discover the submitted write.")
                    require(len(admitted) == 1 and admitted[0]["tool"] == "sw_run_snippet", admitted)
                    result = record("write", tool("sw_change", id=admitted[0]["id"], waitSeconds=3, deadline=deadline))
                retry = tool
            else:
                result = record("write", tool("sw_run_snippet", **request))
                _, retry = launch["open_shim"](args, stack, instance, monotonic() + 30)
        else:
            change, approval, result = approve_change("sw_run_snippet", "Edit", path, label="approval", **request)
            record("write", result)
        require(result.get("ok") and result.get("outcome") == "success" and result.get("actDispatched") is True
                and result.get("writeContract") == request["writeContract"]
                and result.get("recoveryPolicy") == request["recoveryPolicy"]
                and result.get("route") == ("live-edit" if live else "closed-native-edit")
                and result.get("stage") == "verified",
                f"The negotiated coordinate write did not succeed: {result}")
        if not live:
            require(result.get("changeId") == change and result.get("planHash") == approval["planHash"],
                    "The result belongs to a different review.")
        after = inspect("after", path)
        transform = after.get("transform") or []
        require(after.get("feature") == FEATURE and after.get("featureType") == "CoordSys"
                and len(transform) == len(IDENTITY)
                and all(isclose(a, b, abs_tol=1e-9) for a, b in zip(transform, IDENTITY)),
                f"Independent inspection did not recover the intended feature and transform: {after}")
        require(after["solidCount"] == baseline["solidCount"]
                and isclose(after["depthMetres"], expected_depth, abs_tol=1e-10)
                and isclose(after["volumeM3"], baseline["volumeM3"], rel_tol=1e-7),
                "The coordinate system changed the original geometry.")
        verification = result.get("verification") or {}
        if live:
            checkpoint = result.get("checkpoint") or {}
            require(after["document"]["documentRef"] == target and after["document"]["dirty"]
                    and PureWindowsPath(after["document"]["path"]) == PureWindowsPath(path)
                    and after["document"] == result.get("document") and after["diskSha256"] == baseline["diskSha256"]
                    and verification.get("bystandersPreserved") is True and verification.get("savedFilesPreserved") is True,
                    "The live result failed identity, bystander, or saved-file verification.")
            require(result.get("checkpointId") and result["checkpointId"] == checkpoint.get("checkpointId")
                    and checkpoint.get("document") == baseline["document"], "Missing exact live-baseline checkpoint.")
            copy = inspect("verifiedCheckpoint", checkpoint["copyPath"])
            require(isclose(copy["volumeM3"], baseline["volumeM3"], rel_tol=1e-7)
                    and isclose(copy["depthMetres"], expected_depth, abs_tol=1e-10)
                    and copy["diskSha256"] == checkpoint["sha256"]
                    and "feature" not in copy, "The checkpoint omitted the pre-edit live geometry.")

            history = record("retryClientHistory", retry("sw_changes_list"))
            new_rows = new_changes(history)
            require(len(new_rows) == 1 and new_rows[0]["tool"] == "sw_run_snippet"
                    and new_rows[0]["stage"] == "done" and new_rows[0]["outcome"] == "success",
                    f"The retry client did not discover exactly one completed snippet: {history}")
            recovered = record("retryClientLookup", retry("sw_change", id=new_rows[0]["id"]))
            replayed = record("retryClientReplay", retry("sw_run_snippet", **request))
            require(recovered == replayed == result, "History lookup and replay must return the original completed receipt.")
            altered = request | {"params": {"feature": FEATURE + " conflict"}}
            conflict = record("retryClientConflict", retry("sw_run_snippet", **altered))
            require(not conflict.get("ok") and not conflict.get("changeId") and not conflict.get("pending")
                    and conflict.get("error", {}).get("code") == "invalid_argument"
                    and "requestKey already identifies a different request" in conflict.get("error", {}).get("message", ""),
                    f"The changed request was not refused before admission: {conflict}")
            require(record("retryClientFinalHistory", retry("sw_changes_list")) == history,
                    "Replay or conflict created another durable change.")
            require(inspect("afterRetry", path) == after, "Replay or conflict changed the live stamp, geometry, or saved bytes.")
        else:
            require("document" not in after and after["diskSha256"] != baseline["diskSha256"]
                    and PureWindowsPath(result["destination"]) == PureWindowsPath(path)
                    and result.get("staged", {}).get("sha256") == after["diskSha256"]
                    and all(verification.get(check) is True for check in (
                        "protectedSessionUnchanged", "stageHashMatched", "nativeStageIndependentlyReopened")),
                    "The native feature was not recovered from a closed saved part.")
            backup = result.get("originalBackup") or {}
            require(result.get("backupDir") and result.get("recoveryGuarantee") == "backup-restore"
                    and backup.get("sha256") == baseline["diskSha256"],
                    "The original native backup did not match the pre-edit bytes.")
            backup_path = PureWindowsPath(result["backupDir"]) / ("original-backup" + PureWindowsPath(path).suffix)
            archive = inspect("verifiedDiskBackup", str(backup_path))
            require("document" not in archive and "feature" not in archive
                    and archive["diskSha256"] == baseline["diskSha256"]
                    and isclose(archive["depthMetres"], expected_depth, abs_tol=1e-10),
                    "The independent reopen did not verify the original native backup.")
            _, _, restored = approve_change("sw_undo_change", "Restore", path, label="undoApproval", changeId=result["changeId"])
            record("undo", restored)
            require(restored.get("ok") and restored.get("outcome") == "restored", f"The confirmed undo failed: {restored}")
            reverted = inspect("afterUndo", path)
            require("document" not in reverted and "feature" not in reverted
                    and reverted["diskSha256"] == baseline["diskSha256"]
                    and isclose(reverted["depthMetres"], expected_depth, abs_tol=1e-10),
                    "The undo did not restore the original native part bytes and geometry.")
        inventory = record("finalInventory", tool("sw_query", code="OpenDocuments()"))
        require(inventory.get("ok") and len(inventory["value"]) == int(live),
                "The final document inventory changed unexpectedly.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Debug Smoke bin directory as a WSL path")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run", help="Existing guarded spike 02 fixture run ID")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("case", choices=("closed", "clean", "dirty"))
    parser.add_argument("--shim-exe", type=Path, default=argparse.SUPPRESS,
                        help="Separate compatible Windows shim executable as a WSL path")
    parser.add_argument("--approval-helper", type=Path,
                        help="Windows-local copy of approve-dev-write.ps1 as a WSL path, if UNC scripts are blocked")
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true",
                        help="Allow the development approval driver's fallback on a pinned noninteractive desktop")
    args = parser.parse_args()
    args.tray = True
    evidence = dict(passed=False, case=args.case, pid=args.pid, utcStartTicks=args.utc_start_ticks)
    args.evidence.parent.mkdir(parents=True, exist_ok=True)
    with args.evidence.open("x", encoding="utf-8") as stream:
        try:
            exercise(args, evidence)
            evidence["passed"] = True
        except Exception as error:
            evidence["error"] = str(error)
            if notes := getattr(error, "__notes__", None):
                evidence["errorNotes"] = notes
            raise
        finally:
            json.dump(evidence, stream, indent=2)
            stream.write("\n")


if __name__ == "__main__":
    main()
