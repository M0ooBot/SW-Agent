#!/usr/bin/env python3
"""Drive the isolated U2 assembly fixture through an existing Windows Debug bridge."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from dataclasses import replace
from datetime import datetime, timezone
from hashlib import file_digest
import json
import os
from pathlib import Path
import re
from runpy import run_path
from secrets import token_hex
from subprocess import run
import sys
from time import monotonic
from uuid import uuid4

TOOLS = Path(__file__).resolve().parent
NAMES = ("Layout.sldprt", "P.sldprt", "W.sldprt")
ACT_MARKER = "u2-public-edit-ran"
def require(value, detail):
    if not value:
        raise RuntimeError(str(detail))


def sha(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def normalize_measurement(payload, root):
    if not payload.get("truncated"):
        return payload
    queue = payload["queueReceipt"]
    job = queue["jobId"]
    expected = root.resolve(strict=True) / "results" / f"{job}.json"
    supplied = Path(payload["fullResultPath"])
    require(re.fullmatch(r"j_[A-Z0-9]{26}", job) and expected.resolve(strict=True) == expected and
            supplied.resolve(strict=True) == expected, "The whole measurement does not bind its exact worker job.")
    complete = json.loads(expected.read_text(encoding="utf-8-sig"))
    if isinstance(complete, dict) and "ok" in complete:
        require(complete["ok"] == payload["ok"], "The whole measurement differs from its terminal receipt.")
        return {**complete, "queueReceipt": queue}
    return {**payload, "value": complete}


def probe_create(args, root, report, tool, read_pending, paths):
    code = 'ctx.Log("U2 create probe: user snippet entered"); ctx.SetResult(true);'
    formed = report["creationProbe"] = tool("sw_run_snippet", code=code,
        purpose="U2 assembly allocation boundary only", newDocument="assembly", effects="edits-open-document",
        targets=list(map(str, paths)), writeContract="agent-v1", recoveryPolicy="agent-managed",
        requestKey=uuid4().hex)
    require(formed.get("ok") and formed.get("result") is True and formed.get("document", {}).get("path") == "", formed)
    artifacts = formed.get("artifacts", [])
    require(len(artifacts) == 1 and artifacts[0].get("document") == formed["document"], formed)
    artifact = artifacts[0]["artifactRef"]
    title = formed["document"]["title"]
    with ThreadPoolExecutor(max_workers=1) as workers:
        pending = workers.submit(tool, "sw_cleanup_change", changeId=formed["changeId"], artifactRefs=[artifact],
                                 deadline=monotonic() + 120)
        cleanup = read_pending(root / "changes", pending, "sw_cleanup_change", args.pid)
        approval = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            str(TOOLS / "approve-dev-write.ps1"), "-Instance", args.instance, "-SolidWorksProcessId", str(args.pid),
            "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", cleanup, "-Action", "Close", "-Destination", title,
            "-DocumentKind", "assembly", "-PriorChangeId", formed["changeId"], "-PriorProof", artifact,
            "-AsJson", "-AllowUnavailableInputDesktop"], capture_output=True, text=True, timeout=45, check=True)
        closed = report["creationProbeCleanup"] = pending.result(timeout=90)
    require(closed.get("ok") and closed.get("outcome") == "success" and closed.get("changeId") == cleanup and
            closed.get("planHash") == json.loads(approval.stdout)["planHash"] and
            [row["artifactRef"] for row in closed.get("artifacts", [])] == [artifact], closed)


def pinned_assembly_request(app, paths):
    api = app["ap"]
    box, _ = app["fixture"]()
    box = api.with_layout(box, str(paths[0]))
    first = api.place_plan(box, "P", str(paths[1]), on_shaft="S1", at_mm=0, hold=api.HOLD_TURNING)
    second = api.place_plan(first.box, "W", str(paths[2]), on_shaft="S2", at_mm=0,
                            hold=api.HOLD_TURNING, phase_to="P")
    frames = {**first.frames, **second.frames}
    # The strict baseline cannot place W through assembly.edit once the live P spline is protected.
    # Keep the pinned placement and mesh operations; admit them together on the fresh owned assembly.
    mesh = api.mesh_plan(second.box, "P", "W",
        read_frames={part.handle: part.frame for part in second.box.placements}, turn_test=False)
    require(mesh.sends and mesh.mesh.ratio == (20, 60) and not mesh.mesh.same, "Unexpected pinned fixture ratio.")
    placements = mesh.box.placements
    motion = api.motion.MotionPlan(mates=first.mates + second.mates + (mesh.mate,), fixed=())
    mounted = api.motion.motion_assembly_plan(str(paths[0]),
        [(part.handle, part.part_path, part.frame) for part in placements],
        {part.gear: part.handle for part in placements}, motion, "", "")
    combined = replace(first, ops=api._without_save(mounted.ops), box=mesh.box,
                       creates=first.creates + second.creates, frames=frames,
                       summary="Session A fixture placements and external mesh in a single owned creation")
    asv = app["asv"]
    key = app["new_request_key"]()
    require(not combined.problems(), combined.problems())
    fields = combined.job_fields()
    fields["senses"] = mesh.job_fields()["senses"]
    job = asv.assemble_job(fields, key, {})
    inserted = tuple((operation["id"], operation["path"]) for operation in job["plan"]["ops"]
                     if operation["op"] == "AddComponent")
    route = asv.build_route([path for _, path in inserted], extension=app["EXTENSION"],
                            purpose="U2 assembly pinned placements and mesh")
    gear_of = {api.layout.LAYOUT_HANDLE: "", **{part.handle: part.gear for part in placements}}
    request = asv.AssemblyRequest(asv.ENTRY_BUILD, key, job, route, None, inserted, gear_of, {}, None)
    request.input()
    return request


def create_pinned_assembly(args, stack, rpc, report, paths):
    require(args.gear and args.gear.is_absolute(), "Supply the absolute pinned Gear Generator fixture source.")
    sys.path.insert(0, str(args.gear / "probe" / "csharp"))
    app = run_path(str(args.gear / "probe" / "csharp" / "m2_session_a.py"))
    request = pinned_assembly_request(app, paths)
    service = app["service"]
    transport = stack.enter_context(service.ServiceTransport(instance=args.instance, service_name=app["SERVICE"],
        owner_token=token_hex(32), operations=app["OPERATIONS"]))
    granted = rpc("tools/call", {"name": "sw_grant_service", "arguments":
        {"service": app["SERVICE"], "effects": "modifies-models", "minutes": 20}}, deadline=monotonic() + 30)
    grant = json.loads(granted["content"][0]["text"])
    require(grant.get("ok") and re.fullmatch("[0-9a-fA-F]{64}", grant.get("grant", "")),
            "The owning shim could not grant the already connected Gear Generator fixture.")
    transport.set_grant(grant["grant"])
    log = stack.enter_context(args.evidence.with_suffix(".creation.jsonl").open("x", encoding="utf-8"))
    driver = app["Run"](transport, log, 240, args.revision)
    placed = driver.assembly("pinned one-shot placements and mesh", request)
    ref = placed.record.document.document_ref
    require(re.fullmatch(r"document:[0-9a-f]{32}", ref), "The assembly build returned no exact owned reference.")
    report["creation"] = {"changeId": placed.change_id, "documentRef": ref,
                          "extension": app["EXTENSION"], "ratio": [20, 60]}
    return ref


def qualify(args, report):
    require(re.fullmatch(r"e3saveset[a-f0-9]{14}", args.instance), "Use the exact fixture instance.")
    local = Path(os.environ["LOCALAPPDATA"])
    require(local.is_absolute() and local.resolve(strict=True) == local,
            "Use the canonical isolated LOCALAPPDATA inherited from the fixture launcher.")
    root = local / ("SwAgentData-" + args.instance)
    require(args.data_root.is_absolute() and args.data_root == root and root.resolve(strict=True) == root,
            "The explicit data root must match the exact isolated fixture instance and inherited profile.")
    expected_folder = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
    require(args.fixture_root.resolve(strict=True) == expected_folder.resolve(strict=True),
            "The fixture folder must be owned by the exact acceptance instance.")
    status_path = root / "status.json"
    require(status_path.resolve(strict=True) == status_path, "The published bridge status is redirected.")
    published = json.loads(status_path.read_text(encoding="utf-8-sig"))
    bridge_pid = published.get("bridge", {}).get("pid")
    require(type(bridge_pid) is int and bridge_pid > 0 and published.get("solidWorks", {}).get("pid") == args.pid,
            "The isolated data root does not publish the exact ready fixture attachment.")
    bridge_image = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
        f"(Get-Process -Id {bridge_pid} -ErrorAction Stop).Path"], capture_output=True, text=True, timeout=15, check=True)
    require(Path(bridge_image.stdout.strip()).resolve(strict=True) == (args.app / "SwAgent.Bridge.exe").resolve(strict=True),
            "The isolated data root does not belong to the bridge binary in the supplied app.")
    report["dataRoot"] = str(root)
    report["bridgePid"] = bridge_pid
    paths = [args.fixture_root / name for name in NAMES]
    assembly = args.fixture_root / "U2Drive.sldasm"
    require(not assembly.exists(), "Use a previously absent disposable assembly destination.")
    start_hashes = {path.name: sha(path) for path in paths}
    stack_helpers = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    read_pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    with ExitStack() as stack:
        rpc, tool = stack_helpers["open_shim"](args, stack, args.instance, monotonic() + 30, client_name="U2 assembly")
        status = report["status"] = tool("sw_status", detail="full")
        sw = status.get("solidWorks", {})
        started = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?\+00:00", sw.get("started") or "")
        require(started is not None, "The pinned bridge did not report its UTC start.")
        elapsed = datetime.fromisoformat(started[1]).replace(tzinfo=timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
        ticks = (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + int((started[2] or "").ljust(7, "0"))
        require(status.get("state") == "ready" and status.get("connection") == "attached" and
                sw.get("pid") == args.pid and sw.get("revision") == args.revision and ticks == args.ticks,
                "The installed bridge did not select the authorized fixture generation.")
        initial = tool("sw_query", code="OpenDocuments().ToArray()")
        require(initial.get("ok") and all(not doc["Dirty"] and
                str(doc["Path"]).casefold() in {str(path).casefold() for path in paths} for doc in initial["value"]),
                "The bridge has a pre-existing unrelated or dirty document.")
        common = dict(writeContract="agent-v1", recoveryPolicy="agent-managed")
        report["healthBefore"] = tool("sw_query", code="Health()")
        require(report["healthBefore"].get("ok"), report["healthBefore"])
        if args.create_probe:
            probe_create(args, root, report, tool, read_pending, paths)
            if args.phase == "allocation":
                return
        require(args.phase != "allocation", "The allocation phase requires --create-probe.")
        ref = create_pinned_assembly(args, stack, rpc, report, paths)
        source = json.dumps(ref)
        destination = json.dumps(str(assembly))
        with ThreadPoolExecutor(max_workers=1) as workers:
            pending = workers.submit(tool, "sw_run_snippet", deadline=monotonic() + 120,
                code=f"Kit.Docs.FirstSaveOwned({source}, SwPath.FromString({destination}));",
                purpose="Save the disposable U2 gear-mate assembly", effects="writes-new-files", targets=[ref],
                outputFolder=str(args.fixture_root), params={"fileNames": [assembly.name]}, requestKey=uuid4().hex, **common)
            change = read_pending(root / "changes", pending, "sw_run_snippet", args.pid)
            record = json.loads((root / "changes" / (change + ".json")).read_text(encoding="utf-8-sig"))
            approval = record["approval"]
            plan = approval["plan"]
            members = plan["evidence"]["saveSet"]["targets"]
            require(plan["route"] == "first-native-save-set" and plan["requiresApproval"] and len(members) == 1 and
                members[0]["document"]["documentRef"] == ref and not members[0]["document"]["path"] and
                members[0]["destination"].casefold() == str(assembly).casefold(), plan)
            invoke = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                str(TOOLS / "approve-dev-write.ps1"), "-Instance", args.instance, "-SolidWorksProcessId", str(args.pid),
                "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", change, "-Action", "Save", "-Destination", str(assembly),
                "-AsJson", "-AllowUnavailableInputDesktop"], capture_output=True, text=True, timeout=45)
            require(invoke.returncode == 0, invoke.stderr)
            approved = report["approval"] = json.loads(invoke.stdout)
            require(approved["planHash"] == approval["planHash"], approved)
            saved = report["firstSave"] = pending.result(timeout=90)
        files = saved.get("files", [])
        require(saved.get("ok") and saved.get("changeId") == change and saved.get("planHash") == approved["planHash"] and
            len(files) == 1 and files[0].get("verified") is True and files[0]["previousDocumentRef"] == ref and
            files[0]["destination"].casefold() == str(assembly).casefold() and
            files[0]["nativeSha256"].casefold() == sha(assembly), saved)
        assembly_hash = sha(assembly)
        if args.phase in ("baseline", "both"):
            refused = report["publicEdit"] = tool("sw_run_snippet", code=f'ctx.SetResult("{ACT_MARKER}");',
                purpose="Reproduce strict protected gear spline refusal", effects="edits-open-document",
                targets=[str(assembly)], params={"expectNoNetChange": True}, requestKey=uuid4().hex, **common)
            change_id = refused.get("changeId", "")
            require(re.fullmatch(r"c_[A-Z0-9]{26}", change_id), refused)
            require(not refused.get("ok") and refused.get("route") == "live-assembly-edit" and
                    refused.get("stage") == "acting" and refused.get("actDispatched") is True and
                    refused.get("requestedWriteCompleted") is False and "result" not in refused and
                    ACT_MARKER not in json.dumps(refused.get("findings", [])) and
                    refused.get("error", {}).get("code") == "query_failed" and
                    "spline segment" in refused["error"]["message"] and "Tooth Space Sketch" in refused["error"]["message"],
                    refused)
            jobs = refused["queueReceipt"]["jobs"]
            require(any(job.get("changeStage") == "preflight" and job.get("workerDispatched") is True for job in jobs)
                    and any(job.get("changeStage") == "act" and job.get("workerDispatched") is True for job in jobs), jobs)
            durable = report["publicEditDurable"] = tool("sw_change", id=change_id)
            require(all(durable.get(field) == refused.get(field) for field in (
                "changeId", "planHash", "route", "stage", "actDispatched", "requestedWriteCompleted", "error")),
                durable)
            require([row.get("jobId") for row in durable["queueReceipt"]["jobs"]] ==
                    [row.get("jobId") for row in jobs], durable)
        if args.phase in ("measure", "both"):
            measurement = report["measurement"] = tool("test_job", what="phaseEFixture", timeoutSeconds=120,
                deadline=monotonic() + 145,
                args=dict(action="measureProtectedAssembly", pid=args.pid, started=sw["started"], path=str(assembly),
                    sha256=assembly_hash, feature=json.dumps(start_hashes, separators=(",", ":"))))
            measurement = report["measurement"] = normalize_measurement(measurement, root)
            values = measurement.get("value") or {}
            drift = values.get("observedRawDrift") or []
            report["rawRangeChanges"] = list(dict.fromkeys(row["observation"] for row in drift))
            report["stop"] = bool(drift)
            stages = [("afterRebuild", "rebuildStable"), ("afterTurn", "turnStable"),
                      ("afterRestoration", "restorationStable"), ("afterFullDepthRebuild", "fullDepthStable")]
            report["comparisonFailures"] = [stage for stage, stable in stages
                                            if stage in values and values.get(stable) is not True]
            report["measurementErrors"] = values.get("errors", [])
            report["turnVerified"] = values.get("turnVerified")
            report["restored"] = values.get("restored")
            require(measurement.get("ok") and measurement.get("queueReceipt", {}).get("jobId"), measurement)
            require(not report["measurementErrors"] and values.get("diskVerified") is True,
                    report["measurementErrors"] or "The diagnostic did not verify native files and pinned backups.")
            if not report["stop"]:
                require(values.get("measurementCompleted") is True and values.get("turnVerified") is True and
                        values.get("restored") is True and not report["comparisonFailures"],
                        "The fixture did not prove its real gear-mate turn, restoration and full-depth rebuild.")
                report["healthAfter"] = tool("sw_query", code="Health()")
                require(report["healthAfter"].get("ok"), report["healthAfter"])
        require(assembly_hash == sha(assembly) and start_hashes == {path.name: sha(path) for path in paths},
                "The disposable assembly or saved component bytes changed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--instance", required=True)
    parser.add_argument("--data-root", type=Path, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--ticks", type=int, required=True)
    parser.add_argument("--revision", choices=("32.5.0", "34.0.0"), required=True)
    parser.add_argument("--fixture-root", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--gear", type=Path)
    parser.add_argument("--create-probe", action="store_true", help="Probe and clean up allocation before placement.")
    parser.add_argument("--phase", choices=("allocation", "baseline", "measure", "both"), default="both")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    report = {"passed": False, "phase": args.phase, "revision": args.revision, "pid": args.pid}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, report)
            report["passed"] = not report.get("stop", False)
            return 0 if report["passed"] else 10
        except Exception as error:
            report["failure"] = str(error)
            if report.get("stop"):
                return 10
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    raise SystemExit(main())
