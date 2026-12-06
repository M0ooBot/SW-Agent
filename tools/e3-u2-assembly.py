#!/usr/bin/env python3
"""Drive the isolated U2 assembly fixture through an existing Windows Debug bridge."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime, timezone
import json
import os
from pathlib import Path, PureWindowsPath
import re
from runpy import run_path
from subprocess import run
import sys
from time import monotonic
from uuid import uuid4

TOOLS = Path(__file__).resolve().parent
NAMES = ("Layout.sldprt", "P.sldprt", "W.sldprt")
ACT_MARKER = "u2-public-edit-ran"
STYLE_ASSEMBLY = "U2StyleAssembly.sldasm"
STYLE_PART = "U2StyleSpline.sldprt"
STYLE_SKETCH = "U2 Acceptance Style Spline"


def require(value, detail):
    if not value:
        raise RuntimeError(str(detail))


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


def create_blank(report, tool, common):
    result = report["blankCreation"] = tool("sw_run_snippet", code="ctx.SetResult(true);",
        purpose="Create the disposable U2 blank assembly", newDocument="assembly",
        effects="edits-open-document", targets=[], requestKey=uuid4().hex, **common)
    doc = result.get("document") or {}
    ref = doc.get("documentRef") or ""
    artifacts = result.get("artifacts") or []
    require(result.get("ok") and result.get("result") is True and doc.get("path") == "" and
            doc.get("dirty") is False and re.fullmatch(r"document:[0-9a-f]{32}", ref) and
            len(artifacts) == 1 and artifacts[0].get("document") == doc, result)
    return ref


def assert_style_refusal(direct, replay, ledger, part_title):
    change = direct.get("changeId", "")
    require(re.fullmatch(r"c_[A-Z0-9]{26}", change), direct)
    expected_error = {
        "code": "preflight_failed",
        "message": (f"The assembly component part '{part_title}' could not be verified. "
                    f"Sketch '{STYLE_SKETCH}' includes a spline that is not an Equation Driven Curve. "
                    "Only an equation-driven spline has a definition that can be verified."),
    }
    action_fields = ("result", "checkpoint", "checkpointId", "retainedArtifacts", "artifacts", "output", "outputs")
    for receipt in (direct, replay):
        findings = receipt.get("findings", [])
        require(receipt.get("ok") is False and receipt.get("outcome") == "failed" and
                receipt.get("route") == "live-assembly-edit" and receipt.get("recoveryGuarantee") == "no-act" and
                receipt.get("actDispatched") is False and receipt.get("requestedWriteCompleted") is False and
                receipt.get("stage") == "backup" and not receipt.get("pending") and
                receipt.get("writeContract") == "agent-v1" and receipt.get("recoveryPolicy") == "agent-managed" and
                re.fullmatch(r"[a-f0-9]{64}", receipt.get("planHash") or "") and
                receipt.get("error") == expected_error and all(field not in receipt for field in action_fields) and
                ACT_MARKER not in json.dumps(receipt) and isinstance(findings, list) and
                all(isinstance(row, dict) and row.get("kind") in ("inputHoldOff", "backupRetained") for row in findings),
                receipt)
    fields = ("changeId", "planHash", "findings", "queueReceipt")
    require(all(replay.get(field) == direct.get(field) for field in fields), replay)
    queue = direct["queueReceipt"]
    jobs = queue.get("jobs")
    native_jobs = ledger.get("queueJobs")
    # The public receipt adds a resource label. The persisted queue records
    # carry the shared fields but intentionally omit that public projection.
    time_fields = ("queueWaitMs", "executionMs", "workerRunMs")
    queue_fields = ("jobId", "changeStage", "slot", "workerDispatched", "outcome", *time_fields)
    require(isinstance(jobs, list) and isinstance(native_jobs, list) and len(jobs) == len(native_jobs) == 2 and
            all(isinstance(job, dict) and all(field in job for field in queue_fields)
                for job in (*jobs, *native_jobs)), ledger)
    require(queue.get("changeId") == ledger.get("id") == change and
            queue.get("slot") == ledger.get("queueSlot") == "user" and queue.get("resource") == "solidworks" and
            queue.get("workerDispatched") is True and queue.get("outcome") == "failed" and
            ledger.get("tool") == "sw_run_snippet" and ledger.get("outcome") == "failed" and
            ledger.get("reportError") == expected_error["code"] and ledger.get("undoAvailable") is False and
            ledger.get("recovery") is None and ledger.get("interruption") is None and
            ledger.get("report") == {key: value for key, value in direct.items() if key != "queueReceipt"} and
            [tuple(job[field] for field in queue_fields) for job in jobs] ==
            [tuple(job[field] for field in queue_fields) for job in native_jobs] and
            [(job["changeStage"], job["outcome"]) for job in jobs] ==
            [("preflight", "succeeded"), ("act", "preflight_failed")] and
            all(job.get("resource") == "solidworks" for job in jobs) and
            all(job.get("resource", "solidworks") == "solidworks" for job in native_jobs) and
            all(job["slot"] == "user" and job["workerDispatched"] is True and job.get("blockedBy") is None and
                isinstance(job["jobId"], str) and re.fullmatch(r"j_[A-Z0-9]{26}", job["jobId"]) and
                all(type(job[field]) is int and job[field] >= 0 for field in time_fields)
                for job in (*jobs, *native_jobs)) and len({job["jobId"] for job in jobs}) == 2, ledger)
    stages = [row["stage"] for row in ledger.get("stages", [])]
    require(stages == ["queued", "preflight", "backup", "done"], ledger)


def style_measurement(report, tool, root, args, started, key, action):
    path = args.fixture_root / STYLE_ASSEMBLY
    report["styleLastOperation"] = key
    result = tool("test_job", what="phaseEFixture", timeoutSeconds=180, deadline=monotonic() + 200,
                  args=dict(action=action, path=str(path), pid=args.pid, started=started))
    result = report[key] = normalize_measurement(result, root)
    if action == "prepareU2StyleAssembly":
        diagnostics = args.fixture_root / "style-sketch-evidence.json"
        if diagnostics.is_file():
            require(diagnostics.resolve(strict=True) == diagnostics, "The native sketch evidence path is redirected.")
            report["styleSketchEvidence"] = json.loads(diagnostics.read_text(encoding="utf-8-sig"))
    value = result.get("value") or {}
    assembly, part = value.get("assembly", {}), value.get("part", {})
    occurrence = value.get("occurrence", {})
    require(result.get("ok") and result.get("queueReceipt", {}).get("jobId") and
            assembly.get("path", "").casefold() == str(path).casefold() and
            part.get("path", "").casefold() == str(args.fixture_root / STYLE_PART).casefold() and
            assembly.get("dirty") is part.get("dirty") is False and assembly.get("visible") is True and
            all(re.fullmatch(r"document:[0-9a-f]{32}", row.get("documentRef", "")) for row in (assembly, part)) and
            assembly["documentRef"] != part["documentRef"] and occurrence.get("identity") and
            occurrence.get("path", "").casefold() == part["path"].casefold() and
            occurrence.get("virtual") is False and occurrence.get("documentDirty") is False and
            value.get("sketch") == STYLE_SKETCH and value.get("isStyleSpline") is True and
            type(value.get("styleFeatureId")) is int and
            re.fullmatch(r"-?\d+:-?\d+", value.get("styleSegmentId", "")) and
            re.fullmatch(r"[0-9a-f]{64}", value.get("nativeStyleGeometrySha256", "")) and
            re.fullmatch(r"[0-9a-f]{64}", value.get("controlPolygonSha256", "")) and
            value.get("controlPolygonEdges") == 9, result)
    return value


def qualify_style(args, report, tool, root, started):
    before = style_measurement(report, tool, root, args, started, "preparation", "prepareU2StyleAssembly")
    require(before.get("reopened") is True and {"assembly", "part"} == before.get("backup", {}).keys(), before)
    assembly = args.fixture_root / STYLE_ASSEMBLY
    fingerprints = report["fileWitnessBefore"] = style_file_witnesses(before, args.fixture_root)
    try:
        report["styleLastOperation"] = "publicEdit"
        direct = report["publicEdit"] = tool(
            "sw_run_snippet", code=f'ctx.SetResult("{ACT_MARKER}");',
            purpose="Verify a saved native style spline blocks protected assembly editing", effects="edits-open-document",
            targets=[str(assembly)], params={"expectNoNetChange": True},
            requestKey=uuid4().hex, writeContract="agent-v1", recoveryPolicy="agent-managed")
        change = direct.get("changeId", "")
        require(re.fullmatch(r"c_[A-Z0-9]{26}", change), direct)
        replay = report["publicEditDurable"] = tool("sw_change", id=change)
        ledger = report["publicEditLedger"] = json.loads(
            (root / "changes" / f"{change}.json").read_text(encoding="utf-8-sig"))
        assert_style_refusal(direct, replay, ledger, before["part"]["title"])
    finally:
        if "publicEdit" in report and not report["publicEdit"].get("pending"):
            after = style_measurement(report, tool, root, args, started, "afterRefusal", "observeU2StyleAssembly")
            report["healthAfter"] = tool("sw_query", code="Health().Where(d => d.Problems.Count > 0).ToArray()")
            report["fileWitnessAfter"] = style_file_witnesses(after, args.fixture_root)
            require_clean_style_fixture(report, before, after, fingerprints)


def require_clean_style_fixture(report, before, after, fingerprints):
    require({key: value for key, value in before.items() if key != "reopened"} == after and
            report["fileWitnessAfter"] == fingerprints and report["healthAfter"].get("ok") and
            report["healthAfter"]["value"] == [],
            "The exact live or saved fixture changed across the public edit's refusal.")
    report["cleanFixtureRetained"] = True


def style_file_witnesses(receipt, folder):
    files = {}
    for key, leaf in (("assembly", STYLE_ASSEMBLY), ("part", STYLE_PART)):
        path = folder / leaf
        saved = receipt[key + "File"]
        backup = receipt["backup"][key]
        archive = folder / "backup" / leaf
        original = backup["state"]
        require(Path(backup["path"]) == archive and
                all(file.get("identity") and re.fullmatch(r"[0-9a-fA-F]{64}", file.get("sha256", ""))
                    for file in (saved, original)) and
                saved["sha256"].casefold() != original["sha256"].casefold() and
                saved["identity"] != original["identity"], receipt)
        files[str(path)] = {**saved, "writeNs": path.stat().st_mtime_ns}
        files[str(archive)] = {**original, "writeNs": archive.stat().st_mtime_ns}
    return files


def style_failure_files(args, evidence):
    folder = args.fixture_root
    progress = folder / "style-progress.json"
    expected = (folder / STYLE_ASSEMBLY, folder / STYLE_PART)
    if not progress.is_file() or progress.resolve(strict=True) != progress or progress.stat().st_size > 32_768:
        return
    stage = evidence["nativeProgress"] = json.loads(progress.read_text(encoding="utf-8-sig"))
    require(stage.get("instance") == args.instance and
            [stage.get(key) for key in ("assembly", "part")] == [str(path) for path in expected],
            "The native progress does not belong to the exact private style fixture.")
    metadata = evidence["fileMetadata"] = {}
    for path in expected:
        for file in (path, folder / "backup" / path.name):
            if file.is_file() and file.resolve(strict=True) == file:
                state = file.stat()
                metadata[str(file)] = dict(fileId=state.st_ino, writeNs=state.st_mtime_ns, length=state.st_size)


def style_failure_windows(args, evidence):
    path = args.app.parent / "windows.jsonl"
    if not path.is_file() or path.resolve(strict=True) != path:
        return
    # The launcher samples the exact private desktop independently. Read only the last
    # complete record so a concurrent append cannot turn an old window into a new witness.
    with path.open("rb") as stream:
        end = stream.seek(0, 2)
        stream.seek(max(0, end - 65_536))
        tail = stream.read(65_536)
    if b"\n" not in tail:
        return
    last = tail.rsplit(b"\n", 2)[-2]
    if last.startswith(b"["):
        windows = json.loads(last)
        evidence["latestPrivateDesktopWindows"] = [row for row in windows if row.get("pid") == args.pid]


def capture_style_failure(args, report, tool, started):
    evidence = report["styleFailureEvidence"] = {
        "observedUtc": datetime.now(timezone.utc).isoformat(),
        "operation": report.get("styleLastOperation"),
        "bridgePid": report["bridgePid"],
    }
    terminal = report.get(evidence["operation"]) or {}
    evidence["jobId"] = terminal.get("queueReceipt", {}).get("jobId")
    evidence["changeId"] = terminal.get("changeId")
    errors = evidence["observationErrors"] = {}
    try:
        style_failure_files(args, evidence)
    except (OSError, ValueError, RuntimeError) as error:
        errors["files"] = str(error)
    try:
        style_failure_windows(args, evidence)
    except (OSError, ValueError) as error:
        errors["windows"] = str(error)

    end = monotonic() + 18

    def inspect(name, **arguments):
        return tool(name, deadline=min(end, monotonic() + 5), **arguments)

    try:
        status = evidence["status"] = inspect("sw_status")
        sw = status.get("solidWorks") or {}
        queue = status.get("queue")
        if (not terminal or type(terminal.get("ok")) is not bool or terminal.get("pending") or
                status.get("state") != "ready" or
                status.get("connection") != "attached" or status.get("notResponding") is not False or
                status.get("dialog") or status.get("userDialog") or (status.get("health") or {}).get("state") != "ok" or
                sw.get("pid") != args.pid or sw.get("started") != started or sw.get("revision") != args.revision or
                not isinstance(queue, list) or not queue or
                any(slot.get("running") or slot.get("waitingCount") != 0 for slot in queue)):
            evidence["nativeReadsSkipped"] = "No terminal job and exact idle healthy fixture generation could be jointly verified."
            return
        inventory = evidence["inventory"] = inspect("sw_query", code="OpenDocuments().ToArray()", timeoutSeconds=3)
        rows = inventory.get("value")
        known = {str(args.fixture_root / leaf).casefold() for leaf in (STYLE_ASSEMBLY, STYLE_PART)}
        if inventory.get("ok") is not True or not isinstance(rows, list) or any(
                not isinstance(row.get("Path"), str) for row in rows):
            evidence["nativeReadsSkipped"] = "The bridge did not return a readable native open-document inventory."
            return
        observed = {row["Path"].casefold() for row in rows}
        if len(observed) != len(rows) or not observed <= known:
            evidence["nativeReadsSkipped"] = "The exact private open-document inventory could not be verified."
            return
        evidence["health"] = inspect("sw_query", code="Health().ToArray()", timeoutSeconds=3)
    except (OSError, ValueError, RuntimeError) as error:
        errors["publicReads"] = str(error)


GEAR_MATE_EDIT = r"""
var model = ctx.Document!;
var assembly = (AssemblyDoc)model;
var stem = System.IO.Path.GetFileNameWithoutExtension(model.GetPathName());
model.ClearSelection2(true);
if (!model.Extension.SelectByID2($"Gear Axis@PINION_OCCURRENCE@{stem}", "AXIS", 0, 0, 0, false, 1, null, 0) ||
    !model.Extension.SelectByID2($"Gear Axis@WHEEL_OCCURRENCE@{stem}", "AXIS", 0, 0, 0, true, 1, null, 0))
    throw new System.IO.IOException("Could not select both resolved gear axes.");
var mate = assembly.AddMate5((int)swMateType_e.swMateGEAR, (int)swMateAlign_e.swMateAlignCLOSEST,
    false, 0, 0, 0, 20, 60, 0, 0, 0, false, false, 0, out var status);
model.ClearSelection2(true);
if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
    throw new System.IO.IOException($"Could not add gear mate ({status}).");
ctx.SetResult("gear-mate-added");
"""


def verify_successful_spline_edit(reply, replay, marker):
    for observed in (reply, replay):
        change = observed.get("changeId", "")
        require(observed.get("ok") is True and observed.get("route") == "live-assembly-edit" and
                observed.get("actDispatched") is True and observed.get("stage") == "verified" and
                observed.get("outcome") == "success" and "error" not in observed and
                observed.get("requestedWriteCompleted") is not False and observed.get("result") == marker and
                re.fullmatch(r"c_[A-Z0-9]{26}", change) and re.fullmatch(r"[a-f0-9]{64}", observed.get("planHash", "")),
                observed)
        queue = observed["queueReceipt"]
        jobs = queue["jobs"]
        require(queue.get("changeId") == change and queue.get("resource") == "solidworks" and
                queue.get("slot") == "user" and queue.get("workerDispatched") is True and
                queue.get("outcome") == "success" and [job.get("changeStage") for job in jobs] == ["preflight", "act"] and
                len({job["jobId"] for job in jobs}) == 2 and
                all(job.get("workerDispatched") is True and job.get("outcome") == "succeeded" and
                    re.fullmatch(r"j_[A-Z0-9]{26}", job["jobId"]) for job in jobs), observed)
    require(all(replay.get(key) == reply.get(key) for key in
                ("changeId", "planHash", "result", "created", "removed", "changed",
                 "moved", "dirtyComponents", "unprotected", "nativeRebuildSamples", "checkpointId")) and
            [job["jobId"] for job in reply["queueReceipt"]["jobs"]] ==
            [job["jobId"] for job in replay["queueReceipt"]["jobs"]],
            {"immediate": reply, "durable": replay})


def verified_measurement(reply, disk_files):
    value = reply.get("value") or {}
    require(reply.get("ok") is True and
            re.fullmatch(r"j_[A-Z0-9]{26}", reply.get("queueReceipt", {}).get("jobId", "")) and
            value.get("errors") == [] and value.get("diskVerified") is True and
            value.get("files") == disk_files, reply)
    return value


def part_digests(rows):
    require(len(rows) == len(NAMES) and {PureWindowsPath(row["document"]["path"]).name for row in rows} == set(NAMES)
            and len({row.get("occurrenceId") for row in rows}) == len(NAMES)
            and all(row.get("occurrenceId") and row["document"].get("documentRef") and
                    re.fullmatch(r"[a-f0-9]{64}", row.get("contentSha256", "")) for row in rows), rows)
    return {PureWindowsPath(row["document"]["path"]).name:
                (row["occurrenceId"], row["document"]["documentRef"], row["contentSha256"]) for row in rows}


def verify_native_rebuild(native):
    require(all(native.get(field) is True for field in
                ("measurementCompleted", "rebuildStable", "stableDriveAxes", "turnStable", "turnVerified",
                 "restorationStable", "restored", "fullDepthStable")) and
            native.get("fullDepthRebuildTopOnly") is False, native)
    before = part_digests(native.get("before", []))
    require(all(part_digests(native.get(boundary, [])) == before for boundary in
                ("afterRebuild", "afterTurn", "afterRestoration", "afterFullDepthRebuild")), native)


def clean_public_baseline(baseline):
    before = part_digests(baseline.get("observed", []))
    require(all(row["document"].get("dirty") is False for row in baseline["observed"]), baseline)
    return before


def verify_restoring_rebuild(reply, replay):
    verify_successful_spline_edit(reply, replay, "full-depth-rebuild-returned")
    require(reply.get("unprotected") == [] and all(isinstance(reply.get(field), dict) and
            not any(reply[field].values()) for field in ("created", "removed", "changed"))
            and reply.get("moved") == [] and type(reply.get("nativeRebuildSamples")) is int
            and reply["nativeRebuildSamples"] >= 1, reply)


def qualify_protected_edit(args, report, tool, root, started, assembly, disk_files, prepared):
    assembly_hash = disk_files[assembly.name]["sha256"]
    input_hashes = {name: disk_files[name]["sha256"] for name in NAMES}
    input_manifest = json.dumps(input_hashes, separators=(",", ":"))

    def measure(label, action):
        compute = 480 if action == "measureProtectedAssembly" else 180
        reply = report[label] = normalize_measurement(tool("test_job", what="phaseEFixture", timeoutSeconds=compute,
            deadline=monotonic() + compute + 30, args=dict(action=action, pid=args.pid, started=started, path=str(assembly),
                sha256=assembly_hash, feature=input_manifest)), root)
        return verified_measurement(reply, disk_files)

    def edit(label, snippet, marker, **params):
        reply = report[label] = tool("sw_run_snippet", code=snippet,
            purpose="Qualify protected equation curves in a disposable assembly",
            effects="edits-open-document", targets=[str(assembly)], params=params, deadline=monotonic() + 180,
            requestKey=uuid4().hex, writeContract="agent-v1", recoveryPolicy="agent-managed")
        change = reply.get("changeId", "")
        require(re.fullmatch(r"c_[A-Z0-9]{26}", change), reply)
        replay = report[label + "Durable"] = tool("sw_change", id=change)
        verify_successful_spline_edit(reply, replay, marker)
        return reply

    if args.phase == "edit_rebuild_stable":
        verify_native_rebuild(measure("measurement", "measureProtectedAssembly"))
        # The first native full-depth rebuild may dirty protected components. The
        # public phase uses its own clean fixture so it tests that first rebuild.
        report["requiredCompanion"] = "edit_with_spline_components"
        return

    baseline = measure("beforePublicEdit", "observeProtectedAssembly")
    before = clean_public_baseline(baseline)
    paths = {Path(row["path"]).name: row["name"] for row in prepared["persistedOccurrences"]}
    names = [paths["P.sldprt"], paths["W.sldprt"]]
    require(all(re.fullmatch(r"[A-Za-z0-9_-]+", name) for name in names), names)
    snippet = GEAR_MATE_EDIT.replace("PINION_OCCURRENCE", names[0]).replace("WHEEL_OCCURRENCE", names[1])
    added = edit("addGearMate", snippet, "gear-mate-added")
    mates = added["created"]["mates"]
    require(len(mates) == 1 and not added["created"]["components"] and
            not any(added["removed"].values()) and not added["changed"]["mates"] and
            not added["dirtyComponents"] and not added["unprotected"], added)
    added_mate = mates[0]
    require(added_mate["nativeType"] == 10 and [endpoint["component"] for endpoint in added_mate["endpoints"]] == names
            and not added_mate["error"] and not added_mate["warning"] and not added_mate["suppressed"], added_mate)

    restored = edit("restoringFullDepthRebuild", """
if (!ctx.Document!.ForceRebuild3(false))
    throw new System.IO.IOException("The full-depth assembly rebuild failed.");
ctx.SetResult("full-depth-rebuild-returned");
""", "full-depth-rebuild-returned", expectNoNetChange=True)
    verify_restoring_rebuild(restored, report["restoringFullDepthRebuildDurable"])
    after = measure("afterPublicEdit", "observeProtectedAssembly")
    require(part_digests(after.get("observed", [])) == before, after)
    persisted = [mate for mate in after["mates"] if mate["nativeType"] == 10]
    require(len(persisted) == 1 and all(persisted[0][key] == added_mate[key] for key in
                ("name", "nativeType", "alignment", "definition", "error", "warning", "suppressed"))
            and all(endpoint["portableEntity"] for endpoint in persisted[0]["endpoints"])
            and [(endpoint["component"], endpoint["type"]) for endpoint in persisted[0]["endpoints"]] ==
                [(endpoint["component"], endpoint["type"]) for endpoint in added_mate["endpoints"]], persisted)


def qualify(args, report):
    require(re.fullmatch(r"e3saveset[a-f0-9]{14}", args.instance), "Use the exact fixture instance.")
    local = Path(os.environ["LOCALAPPDATA"])
    require(local.is_absolute() and local.resolve(strict=True) == local,
            "Use the canonical isolated LOCALAPPDATA inherited from the fixture launcher.")
    root = local / ("SwAgentData-" + args.instance)
    require(args.data_root.is_absolute() and args.data_root == root and root.resolve(strict=True) == root,
            "The explicit data root must match the exact isolated fixture instance and inherited profile.")
    expected_folder = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
    require(args.fixture_root == expected_folder and not args.fixture_root.exists() and
            args.fixture_root.parent.resolve(strict=True) == args.fixture_root.parent,
            "The runner requires the exact vacant private fixture folder.")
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
    assembly = args.fixture_root / "U2Drive.sldasm"
    require(not assembly.exists(), "Use a previously absent disposable assembly destination.")
    stack_helpers = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    read_pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    with ExitStack() as stack:
        _, tool = stack_helpers["open_shim"](args, stack, args.instance, monotonic() + 30, client_name="U2 assembly")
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
        require(initial.get("ok") and initial.get("value") == [],
                "Start with no open documents.")
        common = dict(writeContract="agent-v1", recoveryPolicy="agent-managed")
        report["healthBefore"] = tool("sw_query", code="Health()")
        require(report["healthBefore"].get("ok"), report["healthBefore"])
        if args.phase == "edit_with_style_spline_component":
            try:
                qualify_style(args, report, tool, root, sw["started"])
            except Exception:
                try:
                    capture_style_failure(args, report, tool, sw["started"])
                except Exception as diagnostic_error:
                    report["styleFailureDiagnosticError"] = str(diagnostic_error)
                raise
            return
        seeds = report["seedFiles"] = normalize_measurement(tool("test_job", what="phaseEFixture", timeoutSeconds=180,
            deadline=monotonic() + 210, args=dict(action="stageU2AssemblyInputs", pid=args.pid,
                started=sw["started"], path=str(assembly))), root)
        staged = seeds.get("value") or {}
        start_files = staged.get("files", {})
        require(seeds.get("ok") and seeds.get("queueReceipt", {}).get("jobId") and staged.get("verified") is True
                and set(start_files) == set(NAMES), seeds)
        start_hashes = {name: witness["sha256"] for name, witness in start_files.items()}
        ref = create_blank(report, tool, common)
        source = json.dumps(ref)
        destination = json.dumps(str(assembly))
        with ThreadPoolExecutor(max_workers=1) as workers:
            pending = workers.submit(tool, "sw_run_snippet", deadline=monotonic() + 120,
                code=f"Kit.Docs.FirstSaveOwned({source}, SwPath.FromString({destination}));",
                purpose="Save the approved disposable U2 blank assembly", effects="writes-new-files", targets=[ref],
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
            re.fullmatch(r"[0-9a-fA-F]{64}", files[0].get("nativeSha256", "")), saved)
        blank_hash = files[0]["nativeSha256"].casefold()
        preparation = report["preparation"] = tool("test_job", what="phaseEFixture", timeoutSeconds=300,
            deadline=monotonic() + 330, args=dict(action="populateU2Assembly", pid=args.pid,
                started=sw["started"], path=str(assembly), sha256=blank_hash,
                feature=json.dumps({"documentRef": ref, "childSha256": start_hashes,
                    "omitGearMate": args.phase == "edit_with_spline_components"}, separators=(",", ":"))))
        preparation = report["preparation"] = normalize_measurement(preparation, root)
        prepared = preparation.get("value") or {}
        require(preparation.get("ok") and preparation.get("queueReceipt", {}).get("jobId") and
            prepared.get("verified") is True and prepared.get("documentRef") == ref and
            prepared.get("blankSha256", "").casefold() == blank_hash, preparation)
        assembly_file = prepared["assemblyFile"]
        require(assembly_file["sha256"] == prepared["assemblySha256"] and
                assembly_file["sha256"].casefold() != blank_hash, preparation)
        qualify_protected_edit(args, report, tool, root, sw["started"], assembly,
                               {**start_files, assembly.name: assembly_file}, prepared)
        health = report["healthAfter"] = tool("sw_query", code="Health()")
        require(health.get("ok"), health)
        final = report["statusAfter"] = tool("sw_status", detail="full")
        require(final.get("state") == "ready" and final.get("connection") == "attached" and
                final.get("solidWorks") == sw and
                final.get("writeCapabilities", {}).get("workerGeneration") ==
                    status["writeCapabilities"]["workerGeneration"], final)


def verify_rebuild_pair(native_folder, public_folder):
    def read(folder, phase):
        def load(name):
            return json.loads((folder / name).read_text(encoding="utf-8-sig"))

        manifest = load("manifest.json")
        proof = load("assembly-proofs.json")
        source = load("source-sha256.json")
        isolation = load("isolation.json")
        summary = load("proofs-summary.json")
        require(manifest["suite"] == proof["phase"] == phase and proof["passed"] is True and
                manifest["instance"] == proof["instance"] == summary["instance"] == folder.name and
                manifest["revision"] == proof["revision"] == summary["revision"] and
                manifest["cadPid"] == proof["pid"] and str(manifest["cadTicks"]) == proof["ticks"],
                f"{folder} does not bind a successful {phase} receipt to its exact CAD generation.")
        require(isolation["exit"] == 0 and isolation["cadSlotEmptyBefore"] is True and
                isolation["cadSlotEmptyAfter"] is True and isolation["ownedProcessesGone"] is True and
                isolation["inputBefore"] == isolation["inputAfter"],
                f"{folder} did not verify exclusive launch and teardown.")
        steps = summary["stages"]
        require(len(steps) == 1 and steps[0]["driver"] == "e3-u2-assembly.py" and steps[0]["exit"] == 0 and
                steps[0]["sha256"].casefold() == source["tools"]["tools/e3-u2-assembly.py"].casefold(),
                f"{folder} does not verify the sealed acceptance runner.")
        seal = source["tools"]["build-manifest.json"]
        require(re.fullmatch(r"[0-9a-f]{40}", source["commit"]) and
                isinstance(seal, str) and re.fullmatch(r"[0-9a-fA-F]{64}", seal),
                f"{folder} has an invalid candidate build seal.")
        seeds = proof["seedFiles"]["value"]
        require(proof["seedFiles"]["ok"] is True and seeds["verified"] is True and
                set(seeds["files"]) == set(NAMES), f"{folder} has no verified fixture seeds.")
        hashes = {name: file["sha256"].casefold() for name, file in seeds["files"].items()}
        require(all(re.fullmatch(r"[0-9a-f]{64}", digest) for digest in hashes.values()),
                f"{folder} has an invalid seed digest.")
        return proof, (source["commit"], seal.lower(), proof["revision"], hashes)

    native, native_provenance = read(native_folder, "edit_rebuild_stable")
    public, public_provenance = read(public_folder, "edit_with_spline_components")
    require(native["instance"] != public["instance"] and (native["pid"], native["ticks"]) != (public["pid"], public["ticks"])
            and native_provenance == public_provenance, "The rebuild proofs require different CAD generations and identical build, revision and seed hashes.")
    def saved_family(proof):
        return {**proof["seedFiles"]["value"]["files"],
                "U2Drive.sldasm": proof["preparation"]["value"]["assemblyFile"]}

    require(native.get("requiredCompanion") == public["phase"], "The native proof does not identify its public companion.")
    measurement = native.get("measurement", {})
    verify_native_rebuild(verified_measurement(measurement, saved_family(native)))
    public_disk = saved_family(public)
    before = clean_public_baseline(verified_measurement(public.get("beforePublicEdit", {}), public_disk))
    after = verified_measurement(public.get("afterPublicEdit", {}), public_disk)
    require(part_digests(after.get("observed", [])) == before, after)
    restored = public.get("restoringFullDepthRebuild", {})
    verify_restoring_rebuild(restored, public.get("restoringFullDepthRebuildDurable", {}))
    native_job = measurement["queueReceipt"]["jobId"]
    public_change = restored["changeId"]
    commit, seal, revision, hashes = native_provenance
    return {"passed": True, "revision": revision, "commit": commit, "buildManifestSha256": seal,
            "seedSha256": hashes, "measurementInstance": native["instance"], "measurementJobId": native_job,
            "publicEditInstance": public["instance"], "publicRebuildChangeId": public_change}


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    if argv[:1] == ["verify-rebuild-pair"]:
        parser = argparse.ArgumentParser(description="Verify the native measurement and clean public rebuild receipts for one revision.")
        parser.add_argument("native_receipts", type=Path)
        parser.add_argument("public_receipts", type=Path)
        args = parser.parse_args(argv[1:])
        print(json.dumps(verify_rebuild_pair(args.native_receipts, args.public_receipts), indent=2))
        return 0
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--instance", required=True)
    parser.add_argument("--data-root", type=Path, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--ticks", type=int, required=True)
    parser.add_argument("--revision", choices=("32.5.0", "34.0.0"), required=True)
    parser.add_argument("--fixture-root", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--phase", choices=("edit_rebuild_stable", "edit_with_spline_components",
                                            "edit_with_style_spline_component"), default="edit_rebuild_stable")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args(argv)
    report = {"passed": False, "phase": args.phase, "revision": args.revision, "pid": args.pid,
              "ticks": str(args.ticks), "instance": args.instance}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, report)
            report["passed"] = True
            return 0
        except Exception as error:
            report["failure"] = str(error)
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")
            output.flush()
            os.fsync(output.fileno())


if __name__ == "__main__":
    raise SystemExit(main())
