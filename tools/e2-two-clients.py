#!/usr/bin/env python3
"""Qualify concurrent clients through two Windows MCP shims from WSL.

Use a dedicated SolidWorks 2026 process and a Debug Smoke build with
EnableHoldOffProbe=true and EnableLivePartWriteCandidate=true. The run retains
the disposable part in memory and writes JSON evidence to a new file.
"""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path, PureWindowsPath
from runpy import run_path
from time import monotonic, sleep
from uuid import UUID, uuid4


def check_content(actual, baseline):
    return (actual["solidCount"] == baseline["solidCount"]
            and isclose(actual["depthMetres"], baseline["depthMetres"], abs_tol=1e-10)
            and isclose(actual["volumeM3"], baseline["volumeM3"], rel_tol=1e-7))


def check_queue(a, b, code, volume, record, require):
    with ThreadPoolExecutor(max_workers=1) as executor:
        for seconds, label in ((2, "contended"), (8, "expired")):
            deadline = monotonic() + 20
            running = executor.submit(b, "test_sleep", seconds=seconds, deadline=deadline)
            while not running.done():
                status = a("sw_status", deadline=deadline)
                holder = status.get("running") or {}
                if holder.get("tool") == "test_sleep":
                    break
                sleep(.05)
            else:
                raise RuntimeError(f"The {label} queue holder never became visible.")
            record(label + "Running", holder)
            queue = record(label + "Queue", status.get("queue") or [])
            require(queue and queue[0].get("slot") == "user" and queue[0].get("resource") == "solidworks"
                    and (queue[0].get("running") or {}).get("jobId") == holder["id"]
                    and queue[0]["running"].get("tool") == "test_sleep"
                    and isinstance(queue[0].get("waitingCount"), int),
                    f"sw_status.queue did not show the {label} holder.")
            read = record(label + "Read", a("sw_query", code=code, deadline=deadline))
            held = record(label + "Holder", running.result())
            receipt = read["queueReceipt"]
            hold = held["queueReceipt"]
            require(held["ok"] and hold["workerDispatched"] is True
                    and hold["jobId"] == holder["id"]
                    and hold["jobId"] != receipt["jobId"]
                    and hold["slot"] == receipt["slot"]
                    and hold["resource"] == receipt["resource"] == "solidworks",
                    f"Wrong queue worker or job attribution for {label}.")
            if seconds == 2:
                require(read["ok"] and isclose(read["value"], volume, rel_tol=1e-7)
                        and receipt["workerDispatched"] is True and receipt["workerRunMs"] >= 0
                        and receipt["queueWaitMs"] >= 500
                        and receipt["queueWaitMs"] > receipt["executionMs"],
                        "The accepted read did not distinguish queue wait from execution.")
            else:
                require(read["error"]["code"] == receipt["outcome"] == "sw_busy"
                        and receipt["workerDispatched"] is False
                        and receipt["executionMs"] is None and receipt["workerRunMs"] is None
                        and 4500 <= receipt["queueWaitMs"] <= 6500,
                        "The five-second queue refusal did not exclude worker execution.")
                blocked = receipt.get("blockedBy") or {}
                require(blocked.get("kind") == "job" and blocked.get("jobId") == hold["jobId"]
                        and blocked.get("tool") == "test_sleep" and blocked.get("session", "").startswith("s-")
                        and blocked.get("yours") is False
                        and blocked.get("elapsedMs", -1) >= 4000,
                        "The five-second queue refusal did not name the job it waited behind.")
            polled = record(label + "PolledByB", b("sw_change", id=receipt["jobId"]))
            require(polled == read, f"Client B did not recover client A's {label} job result.")


def exercise(args, record):
    scripts = Path(__file__).resolve().parent
    launch = run_path(str(scripts / "e2-holdoff-probe.py"))
    dim_code = run_path(str(scripts / "e2-live-part-write-candidate.py"))["CODE"]
    coordinate = run_path(str(scripts / "e2-agent-coordinate.py"))
    require = coordinate["require"]
    instance = record("instance", "e2twoclients" + uuid4().hex[:12])
    feature = "Concurrent Frame " + instance
    fixture_root = PureWindowsPath(r"C:\SwAgentSpikes\fixtures")

    with ExitStack() as stack:
        a = launch["connect"](
            args, stack, instance=instance, expected_documents=1 if args.retained_fixture else 0,
            bridge_options=("--test-sleep-job", "--test-commands", "--test-approve-writes"))
        _, b = launch["open_shim"](args, stack, instance, monotonic() + 30)
        status = record("AStatus", a("sw_status"))
        second = record("BStatus", b("sw_status"))
        capabilities = status["writeCapabilities"]
        worker = capabilities.get("workerGeneration")
        require(status["solidWorks"] == second["solidWorks"]
                and worker and worker == second["writeCapabilities"].get("workerGeneration")
                and capabilities.get("documentStatePreconditions") is True,
                "The sessions did not share a SolidWorks generation advertising state preconditions.")
        started = status["solidWorks"]["started"]

        def fixture(label, client, job, **fields):
            reply = record(label, client("test_job", what=job, args=fields, timeoutSeconds=75))
            require(reply.get("ok"), f"Fixture step {label} failed: {reply}")
            return reply["value"]

        if args.retained_fixture:
            folder = fixture_root / f"phaseD-undo-{args.retained_fixture.hex}"
        else:
            prepared = fixture("prepared", a, "undoProbe", action="prepare", pid=args.pid,
                               fixtureRun=args.fixture_run)
            folder = PureWindowsPath(prepared["folder"])
            require(folder.parent == fixture_root and folder.name.startswith("phaseD-undo-"),
                    "Fixture preparation reported an unexpected folder.")
            fixture("opened", a, "undoProbe", action="open", fixture="dimension")
        path = str(folder / "dimension.SLDPRT")

        def inventory(label, client):
            listing = record(label, client("sw_query", code="OpenDocuments()"))
            documents = listing.get("value") or []
            require(listing.get("ok") and len(documents) == 1
                    and PureWindowsPath(documents[0]["Path"]) == PureWindowsPath(path),
                    f"Expected only the exact disposable part at {label}: {listing}")

        def inspect(label, client, source=path):
            return fixture(label, client, "phaseEFixture", action="inspectCoordinate", pid=args.pid,
                           started=started, path=source, feature=feature)

        def change_depth(label, client, depth):
            result = record(label, client(
                "sw_run_snippet", code=dim_code, targets=[path], effects="edits-open-document",
                purpose="Change only the disposable extrusion and preserve the saved part.",
                params=dict(dimension="D1@Boss-Extrude1", metres=depth)))
            require(result.get("ok") and result.get("stage") == "verified" and result.get("saveFlag") is True
                    and isclose(result["afterMetres"], depth, abs_tol=1e-10),
                    f"The checked legacy write without an expectedState did not verify at {label}.")
            return result

        code = f"MassProperties({json.dumps(path)}).VolumeM3"

        def measure(label, client):
            result = record(label, client("sw_query", code=code, observeDocument=path))
            require(result.get("ok") and result["observation"]["stateToken"],
                    f"Could not measure the open part at {label}: {result}")
            return result["value"], result["observation"]

        inventory("initialInventory", a)
        initial = inspect("initialGeometry", a)
        saved_hash = initial["diskSha256"]
        require(initial["solidCount"] == 1 and "feature" not in initial, "Unexpected fixture geometry.")
        if not initial["document"]["dirty"]:
            dirty_depth = .022 if initial["depthMetres"] >= .0225 else .023
            change_depth("dirtySetup", a, dirty_depth)
        baseline = inspect("dirtyBaseline", a)
        volume, observation = measure("AMeasurement", a)
        document = baseline["document"]
        require(observation["dirty"] and baseline["diskSha256"] == saved_hash
                and isclose(volume, baseline["volumeM3"], rel_tol=1e-7)
                and all(observation[key] == document[key] for key in ("documentRef", "stamp", "dirty", "configuration")),
                "Client A did not observe the exact dirty baseline.")
        check_queue(a, b, code, volume, record, require)

        other_depth = .022 if baseline["depthMetres"] >= .0225 else .023
        edit = change_depth("BUnconditionalEdit", b, other_depth)
        moved = inspect("BAfterEdit", b)
        require(moved["document"]["dirty"] and moved["diskSha256"] == saved_hash == edit["resultingDiskSha256"]
                and moved["document"]["documentRef"] == document["documentRef"]
                and moved["document"]["configuration"] == document["configuration"]
                and not isclose(moved["volumeM3"], volume, rel_tol=1e-6)
                and "feature" not in moved, "Client B did not make a significant dirty-to-dirty change.")
        for label, backup, expected in (
                ("BCheckedLiveCopy", edit["liveBackup"], baseline),
                ("BCheckedSavedCopy", edit["diskBackup"], None)):
            checked = inspect(label, a, backup)
            require("feature" not in checked and "document" not in checked
                    and (check_content(checked, expected) if expected else checked["diskSha256"] == saved_hash),
                    f"Client B's retained copy did not verify at {label}.")

        request = record("conditionalRequest", dict(
            writeContract="agent-v1", recoveryPolicy="agent-managed", targets=[observation["documentRef"]],
            effects="edits-open-document", code=coordinate["CODE"], params=dict(feature=feature),
            purpose="Create a coordinate system on the disposable part conditional on its measured volume."))
        stale = record("AStaleEdit", a("sw_run_snippet", expectedState=observation["stateToken"], **request))
        diagnostic = stale.get("diagnostic") or {}
        require(stale.get("ok") is False and stale.get("actDispatched") is False
                and stale["expectedState"] == observation["stateToken"]
                and diagnostic.get("kind") == "stale-state" and diagnostic.get("affectedScope") == request["targets"]
                and diagnostic.get("approvalCouldProceed") is False
                and [job["changeStage"] for job in stale["queueReceipt"]["jobs"]] == ["preflight"],
                f"The stale write was not stopped before acting: {stale}")
        require(inspect("AAfterRefusal", a) == moved, "The stale write changed the model or the saved file.")

        new_volume, fresh = measure("AFreshMeasurement", a)
        require(fresh["stateToken"] != observation["stateToken"] and fresh["dirty"]
                and fresh["documentRef"] == observation["documentRef"]
                and isclose(new_volume, moved["volumeM3"], rel_tol=1e-7),
                "The new observation did not capture client B's edited state.")
        applied = record("AFreshEdit", a("sw_run_snippet", expectedState=fresh["stateToken"], **request))
        require(applied.get("ok") and applied.get("actDispatched") is True and applied.get("stage") == "verified",
                f"The edit with a fresh state token did not verify: {applied}")
        observed = inspect("BFinalGeometry", b)
        transform = observed.get("transform") or []
        identity = coordinate["IDENTITY"]
        require(observed.get("featureType") == "CoordSys" and observed.get("feature") == feature
                and len(transform) == len(identity)
                and all(isclose(actual, expected, abs_tol=1e-9) for actual, expected in zip(transform, identity))
                and check_content(observed, moved)
                and observed["document"] == applied["document"] and observed["document"]["dirty"]
                and observed["diskSha256"] == saved_hash
                and applied["verification"]["savedFilesPreserved"] is True,
                "Client B could not verify the final feature, live geometry, and saved bytes.")
        checkpoint = applied["checkpoint"]
        checked = inspect("ACheckedLiveCopy", b, checkpoint["copyPath"])
        require(checkpoint["document"] == moved["document"] and checked["diskSha256"] == checkpoint["sha256"]
                and "feature" not in checked and "document" not in checked and check_content(checked, moved),
                "Client A's independently reopened checkpoint did not contain the exact pre-edit geometry.")
        backup = inspect("ACheckedSavedCopy", b, applied["diskBackup"])
        require(backup["diskSha256"] == saved_hash and "document" not in backup and "feature" not in backup,
                "Client A's separate saved-file backup did not match the retained saved part.")

        changes = record("history", b("sw_changes_list"))
        require(changes.get("ok"), f"Could not read durable history: {changes}")
        rows = [dict(zip(changes["columns"], values, strict=True)) for values in changes["rows"]]
        rows = {row["id"]: row for row in rows}
        require(len({edit["changeId"], stale["changeId"], applied["changeId"]}) == 3,
                "Three writes should have distinct durable change IDs.")
        require(rows[stale["changeId"]]["owner"] == rows[applied["changeId"]]["owner"]
                and rows[edit["changeId"]]["owner"]["session"] != rows[applied["changeId"]]["owner"]["session"],
                "History did not attribute A's writes and B's write to their respective sessions.")
        for label, client, result in (("APollsB", a, edit), ("BPollsAStale", b, stale), ("BPollsAFresh", b, applied)):
            key = result["changeId"]
            polled = record(label, client("sw_change", id=key))
            require(polled == result and polled["queueReceipt"]["changeId"] == key
                    and rows[key]["stage"] == "done" and rows[key]["tool"] == "sw_run_snippet",
                    f"Polling did not recover the original durable result at {label}.")
        inventory("finalInventory", b)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Debug Smoke bin directory as a WSL path")
    parser.add_argument("pid", type=int, help="Dedicated SolidWorks 2026 PID")
    parser.add_argument("utc_start_ticks", type=int, help="Dedicated process start time in UTC ticks")
    parser.add_argument("evidence", type=Path, help="New JSON evidence file")
    fixture = parser.add_mutually_exclusive_group(required=True)
    fixture.add_argument("--fixture-run", help="Guarded Spike 02 run ID from which to make a fresh undo probe fixture")
    fixture.add_argument("--retained-fixture", type=UUID, help="Exact UUID of the sole already-open undo probe fixture")
    parser.add_argument("--shim-exe", type=Path, default=argparse.SUPPRESS,
                        help="Separate compatible installed Windows shim as a WSL path")
    args = parser.parse_args()
    args.tray = True
    evidence = dict(passed=False, pid=args.pid, utcStartTicks=args.utc_start_ticks)
    args.evidence.parent.mkdir(parents=True, exist_ok=True)

    def record(label, result):
        evidence[label] = result
        return result

    with args.evidence.open("x", encoding="utf-8") as stream:
        try:
            exercise(args, record)
            evidence["passed"] = True
        except Exception as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence, stream, indent=2)
            stream.write("\n")


if __name__ == "__main__":
    main()
