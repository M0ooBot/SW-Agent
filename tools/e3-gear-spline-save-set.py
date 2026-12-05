"""Replay the owned spline save-set baseline and measure disposable non-copy saves.

Run on Windows against a private Debug bridge restricted to one SolidWorks generation.
Uses the pinned Gear Generator M2 development bundle, with no shared install.
"""
import argparse
from base64 import b64encode
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, redirect_stdout
from copy import copy
from dataclasses import replace
from datetime import datetime, timezone
from hashlib import sha256
import json
from math import isclose, isfinite
import os
from pathlib import Path
import re
from runpy import run_path
from secrets import token_hex
from stat import FILE_ATTRIBUTE_REPARSE_POINT, S_ISDIR, S_ISREG
from subprocess import run
import sys
from time import monotonic, sleep

TOOLS = Path(__file__).resolve().parent
DEFAULT_SAVE_STAGE_MULTIPLE = 20
FIRST_SAVE = "first-native-save-set"
SPLINE_REFUSAL = "includes a spline segment whose live geometry cannot be verified"
ACT_REFUSALS = ("set_refuse_act", "set_refuse_dimension", "set_refuse_relation", "set_refuse_substituted")
GEAR_DRIFT_CASES = ("set_refuse_act", "set_partial_reported")
EQUATION_SKETCH = "U2 Acceptance Equation"
SAVE_SET_CONTROLS = {
    "set_release_input": ("pause-release", ("Release",)),
    "set_stop_now": ("pause-stop", ("Stop",)),
    "set_worker_killed": ("pause-force", ("Stop", "ForceNotification", "ConfirmForce")),
}
STOP_CASES = tuple(SAVE_SET_CONTROLS)
R3_SAVE_CASES = ("calibrate_set_bevel_pair", "calibrate_set_spline_parts", "r3_set_bevel_pair")
R3_BEVEL_CASES = ("calibrate_set_bevel_pair", "r3_set_bevel_pair")
R3_CLEANUP_CASES = ("calibrate_cleanup_many_heavy", "cleanup_many_heavy")
R3_STAGE_WAIT_SECONDS = 1_800
REVIEW_CASES = ("set_preflight_decline", "set_preflight_expiry")
PROOF_CASES = ("set_assembly_only", "set_spline_parts", "set_symmetric_body", "set_bevel_pair", "set_partial_reported",
               *R3_SAVE_CASES, *R3_CLEANUP_CASES, *ACT_REFUSALS, *STOP_CASES, *REVIEW_CASES)
PREFLIGHT_CASES = ("set_refuse_two_bodies", "set_refuse_style_spline", "set_refuse_3d_spline")
EQUATION_FIXTURE = """
var doc = ctx.Document!;
if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("The default part template has no Front Plane.");
var manager = doc.SketchManager;
manager.InsertSketch(true);
var sketch = manager.ActiveSketch;
if (sketch is null || manager.CreateEquationSpline2("0.01*t", "0.01*t*t", "", "0", "1", false,
        0, 0, 0, true, true) is null)
    throw new InvalidOperationException("Could not create the isolated fixture equation.");
var feature = (Feature)sketch;
feature.Name = "U2 Acceptance Equation";
manager.InsertSketch(true);
doc.ClearSelection2(true);
ctx.SetResult(new { sketch = feature.Name });
"""
TWO_BODIES_FIXTURE = """
var doc = ctx.Document!;
if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("The default part template has no Front Plane.");
var manager = doc.SketchManager;
manager.InsertSketch(true);
if (manager.CreateCircleByRadius(-.025, 0, 0, .005) is null ||
    manager.CreateCircleByRadius(.025, 0, 0, .005) is null)
    throw new InvalidOperationException("Could not draw the two disjoint circles.");
manager.InsertSketch(true);
if (!doc.Extension.SelectByID2("Sketch1", "SKETCH", 0, 0, 0, false, 0, null, 0) ||
    doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, .01, 0,
        false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false) is null)
    throw new InvalidOperationException("Could not extrude the two disjoint circles.");
doc.ClearSelection2(true);
if (((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false) is not object[] { Length: 2 })
    throw new InvalidOperationException("The fixture must have exactly two solid bodies.");
"""
DIMENSION_FIXTURE = """
var doc = ctx.Document!;
if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("The default part template has no Front Plane.");
var manager = doc.SketchManager;
manager.InsertSketch(true);
var sketch = manager.ActiveSketch;
if (sketch is null || manager.CreateCircleByRadius(0, 0, 0, .005) is null)
    throw new InvalidOperationException("Could not draw the isolated fixture circle.");
((Feature)sketch).Name = "U2 Acceptance Depth Sketch";
manager.InsertSketch(true);
if (!doc.Extension.SelectByID2("U2 Acceptance Depth Sketch", "SKETCH", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("Could not select the isolated fixture sketch.");
var boss = doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, .01, 0,
    false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);
if (boss is null)
    throw new InvalidOperationException("Could not extrude the isolated fixture circle.");
boss.Name = "U2 Acceptance Boss";
doc.ClearSelection2(true);
"""
RELATION_FIXTURE = """
var doc = ctx.Document!;
if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("The default part template has no Front Plane.");
var manager = doc.SketchManager;
manager.InsertSketch(true);
var sketch = manager.ActiveSketch;
manager.AddToDB = true;
SketchSegment? line;
try { line = manager.CreateLine(.01, .015, 0, .035, .015, 0); }
finally { manager.AddToDB = false; }
if (sketch is null || line is null || !line.Select4(false, null))
    throw new InvalidOperationException("Could not select the isolated fixture line.");
doc.SketchAddConstraints("sgHORIZONTAL");
if (sketch.RelationManager.GetRelations((int)swSketchRelationFilterType_e.swAll)
    is not object[] { Length: 1 } relations || relations[0] is not SketchRelation { Suppressed: false })
    throw new InvalidOperationException("The fixture must carry exactly one active relation.");
((Feature)sketch).Name = "U2 Acceptance Relation";
manager.InsertSketch(true);
doc.ClearSelection2(true);
"""
STYLE_SPLINE_FIXTURE = """
var doc = ctx.Document!;
if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("The default part template has no Front Plane.");
var manager = doc.SketchManager;
manager.InsertSketch(true);
var sketch = manager.ActiveSketch;
// The SOLIDWORKS API's Get Style Spline Curve Type example appends this
// sentinel triple to the planar control polygon to request a degree-7 B-spline.
var points = new double[] { -.06, .005, 0, -.05, .018, 0, -.04, .009, 0,
    -.025, .02, 0, -.005, -.01, 0, .015, -.004, 0, .027, .006, 0,
    .04, .012, 0, .052, -.006, 0, .063, -.01, 0, -999999999, -999999999, -999999969 };
if (sketch is null || sketch.Is3D() || manager.CreateSpline2(points, true) is not SketchSpline spline ||
    !spline.IsStyleSpline)
    throw new InvalidOperationException("Could not create the isolated 2D style spline.");
((Feature)sketch).Name = "U2 Acceptance Style Spline";
manager.InsertSketch(true);
doc.ClearSelection2(true);
"""
SPLINE_3D_FIXTURE = """
var doc = ctx.Document!;
var manager = doc.SketchManager;
manager.Insert3DSketch(true);
var sketch = manager.ActiveSketch;
var points = new double[] { 0, 0, 0, .01, .02, .03, .03, .01, .02, .04, .03, .01 };
if (sketch is null || !sketch.Is3D() || manager.CreateSpline(points) is null)
    throw new InvalidOperationException("Could not create the isolated 3D spline.");
((Feature)sketch).Name = "U2 Acceptance 3D Spline";
manager.Insert3DSketch(true);
doc.ClearSelection2(true);
"""


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write(path, value):
    with path.open("x", encoding="utf-8") as output:
        json.dump(value, output, indent=2)


def normalize_result(payload):
    if payload.get("truncated"):
        complete = read(Path(payload["fullResultPath"]))
        if isinstance(complete, dict) and "ok" in complete:
            # The bridge attaches queue provenance after writing its full-report spill.
            if "queueReceipt" not in complete and "queueReceipt" in payload:
                return {**complete, "queueReceipt": payload["queueReceipt"]}
            return complete
        return {**payload, "value": complete}
    return payload


def compare_noncopy(value, expected_ref):
    """Compare only captured endpoints that identify the same live curve and parameter source."""
    before, after = value.get("before"), value.get("after")
    if not isinstance(before, dict) or not isinstance(after, dict):
        return {"issues": ["inconclusive capture: missing live document state"]}
    if (before.get("documentRef"), after.get("documentRef")) != (expected_ref, expected_ref):
        return {"issues": ["live document identity changed"]}
    configuration = before.get("configuration")
    if not configuration or not after.get("configuration"):
        return {"issues": ["inconclusive capture: missing active configuration"]}
    if configuration != after["configuration"]:
        return {"issues": ["active configuration changed"]}

    def index(rows):
        if not isinstance(rows, list) or not rows:
            return None
        result = {}
        for row in rows:
            if not isinstance(row, dict):
                return None
            sketch, source = row.get("sketch"), row.get("range")
            feature, segment0, segment1, start, end = (
                row.get(field) for field in ("featureId", "segmentId0", "segmentId1", "startBits", "endBits"))
            if not isinstance(sketch, str) or not sketch or source not in ("equation", "native") or any(
                    type(number) is not int for number in (feature, segment0, segment1, start, end)):
                return None
            identity = (sketch, feature, segment0, segment1, source)
            if identity in result:
                return None
            result[identity] = row
        return result

    before_ranges = index(value.get("beforeRanges"))
    after_ranges = index(value.get("afterRanges"))
    if before_ranges is None or after_ranges is None:
        return {"issues": ["inconclusive capture: missing, malformed or duplicate curve ranges"]}

    missing = before_ranges.keys() - after_ranges.keys()
    extra = after_ranges.keys() - before_ranges.keys()
    changed = []
    for identity in sorted(before_ranges.keys() & after_ranges.keys()):
        prior, current = before_ranges[identity], after_ranges[identity]
        if (prior["startBits"], prior["endBits"]) != (current["startBits"], current["endBits"]):
            changed.append({"before": prior, "after": current})
    issues = []
    if changed:
        issues.append("same-curve endpoint movement")
    if missing or extra:
        issues.append("curve identities changed")
    before_content, after_content = value.get("beforeContent"), value.get("afterContent")
    if not isinstance(before_content, str) or not before_content or not isinstance(after_content, str) or not after_content:
        issues.append("inconclusive capture: missing Exact content")
    elif before_content != after_content and not changed and not missing and not extra:
        issues.append("Exact content changed with unchanged raw endpoints")
    return {"issues": issues, "missingCurves": [before_ranges[key] for key in sorted(missing)],
            "extraCurves": [after_ranges[key] for key in sorted(extra)], "endpointChanges": changed}


def direct_native_metadata(path, kind):
    try:
        metadata = path.lstat()
    except FileNotFoundError:
        return None
    require(not getattr(metadata, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT and
            kind(metadata.st_mode), f"The native output path is redirected or has the wrong type: {path}")
    return metadata


def assert_save_set_files(outcome, refs, paths, saved_count, *, prior_paths=()):
    require(direct_native_metadata(paths[0].parent, S_ISDIR) is not None,
            "The exact native output directory is missing.")
    rows = outcome["files"]
    require([row["previousDocumentRef"] for row in rows] == refs and
            [row["destination"].casefold() for row in rows] == [str(path).casefold() for path in paths],
            "The receipt did not account for every ordered fixture member.")
    for index, (row, path) in enumerate(zip(rows, paths, strict=True)):
        saved = index < saved_count
        metadata = direct_native_metadata(path, S_ISREG)
        require(row["status"] == ("saved" if saved else "not-saved") and (metadata is not None) == saved,
                f"The receipt and output disagree for {path}.")
        if not saved:
            require(row.get("verified") is not True and row.get("nativeSha256") is None and row.get("nativeFile") is None,
                    f"An unpublished member claimed native save evidence for {path}.")
        if saved:
            native = row["nativeFile"]
            require(row.get("verified") is True and
                    re.fullmatch(r"[a-fA-F0-9]{64}", row["nativeSha256"]) and
                    row["nativeSha256"].casefold() == native["sha256"].casefold() and
                    native["length"] == metadata.st_size > 0 and
                    set(native["identity"]) == {"volume", "low", "high"} and
                    all(type(value) is int and value >= 0 for value in native["identity"].values()) and
                    row["document"]["documentRef"] == refs[index] and
                    row["document"]["path"].casefold() == str(path).casefold() and
                    type(row["rebasedCurves"]) is int and row["rebasedCurves"] >= 0 and row["timings"] and
                    all(entry["milliseconds"] >= 0 and entry["callSite"] for entry in row["timings"]),
                    f"The checked native artifact and timing receipt disagree for {path}.")
    require(all(path.parent == paths[0].parent and direct_native_metadata(path, S_ISREG) is not None
                for path in prior_paths), "An approved saved child path changed or redirected.")
    allowed = {name.casefold() for path in (*paths[:saved_count], *prior_paths)
               for name in (path.name, "~$" + path.name)}
    require(all(path.is_file() and path.name.casefold() in allowed for path in paths[0].parent.iterdir()),
            "The output folder contains an unexpected entry.")


def save_set_request(folder, refs, names):
    paths = [str(folder / leaf) for leaf in names]
    code = "\n".join(
        f"Kit.Docs.FirstSaveOwned({json.dumps(ref)}, SwPath.FromString({json.dumps(path)}));"
        for ref, path in zip(refs, paths, strict=True))
    return dict(purpose="U2 acceptance: save exact owned fixture parts", effects="writes-new-files",
                targets=refs, outputFolder=str(folder), params={"fileNames": names, "overwrite": False},
                writeContract="agent-v1", recoveryPolicy="agent-managed", code=code)


def read_origin_cleanup_proof(args, client, target, label):
    origin = target["originatingChangeId"]
    artifact = target["artifactRef"]
    ref = target["document"]["documentRef"]
    receipt = normalize_result(client("sw_change", id=origin, waitSeconds=0))
    write(args.evidence / f"{label}-origin-receipt.json", receipt)
    proofs = [row for row in receipt.get("findings", ()) if row.get("path") == artifact and
              row.get("kind") in ("artifactCleanupProofRecorded", "artifactCleanupUnproven")]
    originals = [row for row in receipt.get("artifacts", ()) if row.get("artifactRef") == artifact]
    require(receipt.get("ok") and receipt["changeId"] == origin and len(originals) == 1 and
            originals[0]["document"]["documentRef"] == ref and proofs and
            proofs[-1]["kind"] == "artifactCleanupProofRecorded",
            "The originating change did not prove ownership and record cleanup evidence for this exact artifact.")


def require_retained_handoff(receipt, title, artifact_ref, *, sketch=None, field=None):
    prefix = f"'{title}' ({artifact_ref}) was left open for you to save or close."
    rows = receipt.get("retainedArtifacts") or []
    if rows:
        matches = [row["reason"] for row in rows if row["artifactRef"] == artifact_ref and row["title"] == title]
        require(len(matches) == 1, "The cleanup receipt did not retain the exact changed native artifact.")
        diagnostic = matches[0]
    else:
        diagnostic = receipt.get("error", {}).get("message", "")
    require(prefix in diagnostic and (sketch is None or f"Sketch '{sketch}'" in diagnostic) and
            (field is None or field in diagnostic),
            "The changed artifact did not carry its exact native sketch, field and user handoff.")
    return diagnostic


def check_mutation_cleanup(args, client, prepared, saved_count, changed_index=None, excluded=(), *, real_gear=False):
    pending_probe = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    closed = []
    for index, item in enumerate(prepared):
        if index < saved_count or index in excluded:
            continue
        write_stage(args, "fixture-cleanup", targetIndex=index, intentionallyChanged=index == changed_index)
        ref = item["document"]["documentRef"]
        origin = item["originatingChangeId"]
        artifact = item["artifactRef"]
        read_origin_cleanup_proof(args, client, item, f"cleanup-{index + 1}")
        wait = OWNED_PHASE_WAIT_SECONDS if index == changed_index else 2 * OWNED_PHASE_WAIT_SECONDS + 40
        operation = dict(changeId=origin, artifactRefs=[artifact], deadline=monotonic() + wait)
        if index == changed_index:
            result = normalize_result(client("sw_cleanup_change", **operation))
            write(args.evidence / f"cleanup-{index + 1}-changed-retained.json", result)
            replay = normalize_result(client("sw_change", id=result["changeId"], waitSeconds=0))
            assert_receipt_replay(result, replay)
            write(args.evidence / f"cleanup-{index + 1}-replay.json", replay)
            terminal = read(args.data_root / "changes" / (result["changeId"] + ".json"))
            write(args.evidence / f"cleanup-{index + 1}-terminal-ledger.json", terminal)
            assert_preflight_refusal(replay, terminal, "sw_cleanup_change")
            if real_gear:
                require_retained_handoff(result, item["document"]["title"], artifact,
                                         sketch=EQUATION_SKETCH, field="equation text differs")
            detail = result.get("error", {}).get("message", "")
            require((item["document"]["title"] in detail or ref in detail or artifact in detail) and
                    any(text in detail.lower() for text in ("change notice", "reported a change", "live state changed", "mismatch", "differs")),
                    "Ordinary cleanup did not refuse the changed fixture's proof at preflight.")
            still_open = client("sw_describe_document", target=ref)
            require(still_open.get("ok") and still_open["documentRef"] == ref and still_open["dirty"] and
                    still_open["path"] == "", "The changed fixture was not retained as unsaved work.")
            continue
        with ThreadPoolExecutor(max_workers=1) as pool:
            worker = pool.submit(client, "sw_cleanup_change", **operation)
            change = pending_probe(args.data_root / "changes", worker, "sw_cleanup_change", args.pid, timeout=OWNED_PHASE_WAIT_SECONDS)
            command = ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(TOOLS / "approve-dev-write.ps1"),
                       "-Instance", args.instance, "-SolidWorksProcessId", str(args.pid),
                       "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", change, "-Action", "Close",
                       "-Destination", item["document"]["title"], "-DocumentKind", "part",
                       "-PriorChangeId", origin, "-PriorProof", artifact, "-AsJson", "-AllowUnavailableInputDesktop"]
            answer = run(command, capture_output=True, encoding="utf-8", timeout=40, check=True)
            approved = json.loads(answer.stdout)
            result = normalize_result(worker.result(timeout=OWNED_PHASE_WAIT_SECONDS))
        write(args.evidence / f"cleanup-{index + 1}-approval.json", approved)
        write(args.evidence / f"cleanup-{index + 1}-receipt.json", result)
        replay = normalize_result(client("sw_change", id=change, waitSeconds=0))
        assert_receipt_replay(result, replay)
        require(replay["artifacts"] == result["artifacts"],
                "The exact closed artifact did not survive public cleanup receipt replay.")
        write(args.evidence / f"cleanup-{index + 1}-replay.json", replay)
        write(args.evidence / f"cleanup-{index + 1}-terminal-ledger.json",
              read(args.data_root / "changes" / (change + ".json")))
        require(result.get("ok") and result.get("outcome") == "success" and result["changeId"] == change and
                result["planHash"] == approved["planHash"] and
                [row["artifactRef"] for row in result["artifacts"]] == [artifact] and
                result["artifacts"][0]["disposition"] == "closed",
                "Approved cleanup did not close the unchanged owned artifact.")
        closed.append(index)
    return closed


def reopened_boolean_proof(file):
    prefix = "reopenedPart.geometry."
    calls = {row["callSite"][len(prefix):] for row in file["timings"] if row["callSite"].startswith(prefix)}
    return ({"storedMinusCurrent", "currentMinusStored"} <= calls and
            bool({"storedIntersectCurrent", "storedIntersectCurrentWithTopology"} & calls))


def standalone_symmetry_evidence(file):
    geometry = file["reopenedCoincidence"]
    outcome = geometry["classification"]
    matrix = geometry.get("transform")
    prefix = "reopenedPart.geometry."
    calls = {row["callSite"][len(prefix):] for row in file["timings"] if row["callSite"].startswith(prefix)}
    if outcome == "NotCoincident":
        require(matrix is None, "The unavailable native transform must have no matrix.")
        positives = {"storedIntersectCurrentWithTopology", "currentIntersectStoredWithTopology"}
    else:
        identity_rotation = (1, 0, 0, 0, 1, 0, 0, 0, 1)
        require(outcome == "OtherTransform" and isinstance(matrix, list) and len(matrix) == 16 and
                all(type(value) in (float, int) and isfinite(value) for value in matrix) and
                any(abs(actual - expected) > 1e-12 for actual, expected in zip(matrix[:9], identity_rotation, strict=True)),
                "The reopened symmetric native geometry did not report a finite rotated transform.")
        positives = {"storedIntersectCurrent"}
    require(positives | {"storedMinusCurrent", "currentMinusStored"} <= calls,
            "The checked save lacked the reopened native Boolean proof for the observed classification.")
    return {"nativeCoincidence": geometry, "reopenedBooleanProofObserved": True}


def read_member_inventory(client, refs, paths, saved_count, removed=(), *, saved_children=()):
    described = []
    for index, target in enumerate(refs):
        doc = normalize_result(client("sw_describe_document", target=target))
        if index in removed:
            require(doc.get("ok") is False, f"The closed fixture {target} still resolves.")
            continue
        require(doc.get("ok") and doc["documentRef"] == target and
                doc["path"].casefold() == (paths[index].casefold() if index < saved_count else "") and
                doc["dirty"] == (index >= saved_count), f"Unexpected live state for fixture {target}.")
        described.append(doc)
    for child in saved_children:
        saved = child["document"]
        target = saved["documentRef"]
        doc = normalize_result(client("sw_describe_document", target=target))
        require(doc.get("ok") and doc["documentRef"] == target and
                doc["path"].casefold() == child["destination"].casefold() and doc["dirty"] is False and
                all(doc[key] == saved[key] for key in ("title", "type", "configuration", "visible")),
                f"Unexpected live state for previously saved assembly child {target}.")
        described.append(doc)
    inventory = normalize_result(client("sw_query", code="OpenDocuments()"))
    require(inventory.get("ok"), "Could not read the complete disposable document inventory.")
    expected = sorted((doc["title"], doc["path"].casefold(), doc["dirty"]) for doc in described)
    actual = sorted((doc["Title"], (doc["Path"] or "").casefold(), doc["Dirty"]) for doc in inventory["value"])
    require(actual == expected, "The live inventory differs from the exact remaining fixtures.")
    return {"inventory": inventory, "documents": described}


def assert_bevel_timings(outcome, terminal):
    phases = outcome["artifactCaptureTimings"]
    queues = {row["changeStage"]: row for row in terminal["queueJobs"]}
    required = {"readBaselineContent", "captureBaselineGeometry", "captureCheckpoint",
                "validateCheckpoint", "readValidationContent", "beforeSaveAs.readContent",
                "saveAs", "verifyReopenedCopy", "reopenedPart.readReopenedContent", "afterSaveAs.readContent"}
    for file in outcome["files"]:
        observed = {row["callSite"] for row in file["timings"]}
        require(required <= observed, f"Missing native proof timings for {file['destination']}: {required - observed}")
    for phase in ("preflight", "act"):
        journal = phases[phase]
        budget = journal["computeDeadlineMs"]
        require(type(budget) is int and budget > 0 and journal["entries"] and journal.get("complete") is True,
                f"The worker did not record an actual {phase} compute deadline and timings.")
        require(queues[phase]["jobId"] and queues[phase]["workerDispatched"] is True,
                f"The ledger did not bind a dispatched {phase} worker job.")
    for file in outcome["files"]:
        ref = file["previousDocumentRef"]
        prefix = ref + "."
        expected = {"preflight": {"inspectPart", "readContent", "bodyCount", "captureGeometry"}, "act": required}
        for phase, stages in expected.items():
            calls = {entry["callSite"][len(prefix):] for entry in phases[phase]["entries"]
                     if entry["callSite"].startswith(prefix)}
            require(stages <= calls, f"The {phase} journal omitted {ref} timings for {stages - calls}.")
    return {"queues": {name: queues[name] for name in ("preflight", "act")}, "timings": phases}


def fixture_bridge_command(args, command, *, retry=False):
    if not hasattr(args, "fixture_pipe"):
        sid = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                   "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
                  capture_output=True, encoding="utf-8", timeout=15, check=True).stdout.strip()
        require(re.fullmatch(r"S-1-[0-9-]+", sid), "Could not bind the private Debug bridge pipe to the Windows user.")
        args.fixture_pipe = rf"\\.\pipe\SwAgent-{sid}-{args.instance}"
        args.fixture_public = run_path(str(TOOLS / "e3-live-service-proof.py"))
        args.fixture_bridge_test = run_path(str(TOOLS / "e3-service-grants.py"))["test_command"]
    result = args.fixture_bridge_test(args.fixture_pipe, command, args.fixture_public)
    if not retry:
        require(result.get("ok"), "The exact private Debug bridge declined the fixture control: " + str(result.get("error")))
    return result


def decline_pending(args, change, approval, path):
    action, destination = (b64encode(s.encode()).decode("ascii") for s in ("Save", path))
    return fixture_bridge_command(args, f"decline-write {change} {approval['nonce']} {approval['planHash']} "
                                   f"{action} {destination}")


def fixed_save_set_attachment(args, status):
    pid, ticks, revision, generation = status_identity(status)
    require((pid, ticks, revision) == (args.pid, args.ticks, args.revision),
            "The disposable SolidWorks generation changed.")
    proof = json.loads(fixture_bridge_command(args, f"save-set-attachment {generation}")["message"])
    current = read(args.data_root / "status.json")
    worker = proof["worker"]
    require(proof["bridgePid"] == current["bridge"]["pid"] and proof["cadPid"] == args.pid and
            int(proof["cadStartTicks"]) == args.ticks and proof["workerGeneration"] == generation and
            type(worker["pid"]) is int and worker["pid"] > 0 and int(worker["startTicks"]) > 0 and
            Path(worker["image"]).resolve() == (args.app / "worker" / "SwAgent.Host.exe").resolve(),
            "The private bridge did not prove its fixed startup generation and current worker.")
    return proof


def control_save_set(args, change, entered, approved, proof_case, until):
    original = args.fixed_attachment
    require(approved["bridgePid"] == original["bridgePid"],
            "The approval did not come from the exact disposable bridge.")
    ledger_path = args.data_root / "changes" / (change + ".json")
    while monotonic() < until:
        ledger = read(ledger_path)
        if ledger["stages"][-1]["stage"] == "done":
            raise RuntimeError("The set completed before reaching the authorized stop point.")
        jobs = [row["jobId"] for row in ledger.get("queueJobs", ()) if row["changeStage"] == "act"]
        if entered.is_file() and len(jobs) == 1:
            break
        sleep(.05)
    else:
        raise TimeoutError("The approved act did not reach the between-members control point.")
    actions = SAVE_SET_CONTROLS[proof_case][1]
    for action in actions:
        command = f"save-set-control {action} {change} {jobs[0]} {original['workerGeneration']}"
        deadline = min(until, monotonic() + 12)
        while True:
            reply = fixture_bridge_command(args, command, retry=True)
            if reply.get("ok"):
                break
            if monotonic() >= deadline:
                raise RuntimeError(f"The actual WPF {action} control could not be verified: {reply.get('error')}")
            sleep(.1)
        evidence = json.loads(reply["message"])
        require(evidence["jobId"] == jobs[0] and evidence["changeId"] == change and evidence["action"] == action and
                evidence["bridgePid"] == approved["bridgePid"],
                "The actual WPF control changed the approved job or action.")
        worker = evidence["worker"]
        require(worker == original["worker"], "The tray control switched worker generations.")
        write(args.evidence / f"save-set-control-{action}.json", evidence)
    return original["worker"]


def assert_cooperative_save_stop(outcome, target):
    require(outcome.get("ok") is False and outcome.get("outcome") == "partial" and
            outcome.get("requestedWriteCompleted") is False and outcome.get("workerTerminated") is not True and
            outcome.get("error", {}).get("code") == "cancelled" and outcome.get("stopReason") == "cancelled" and
            outcome.get("stoppedAt") == dict(documentRef=target, stage="beforeSaveAs"),
            "The WPF Stop now did not cooperatively stop the exact unsaved member.")


def sample_owned_fixture(args, client, status, ref):
    result = normalize_result(client("test_job", what="phaseEFixture", timeoutSeconds=30,
        args=dict(action="sampleOpen", pid=args.pid, started=status["solidWorks"]["started"], path=ref)))
    require(result.get("ok"), "The disposable live geometry read failed.")
    sample = result["value"]
    doc = sample["document"]
    require(doc["documentRef"] == ref and doc["dirty"] is True and doc["path"] == "" and
            sample.get("solidCount") == 1 and sample.get("sheetCount") == 0 and
            sample.get("volumeM3", 0) > 0 and len(sample.get("boundsM", ())) == 6,
            "The disposable loss control did not retain its dirty, untitled solid geometry.")
    return sample


def retained_geometry_matches(before, after):
    observed = ("solidCount", "sheetCount", "featureCount")
    return (all(before[key] == after[key] for key in observed) and
            isclose(before["volumeM3"], after["volumeM3"], rel_tol=1e-10, abs_tol=1e-18) and
            all(isclose(a, b, rel_tol=1e-10, abs_tol=1e-10) for a, b in
                zip(before["boundsM"], after["boundsM"], strict=True)))


def replacement_worker_proof(args, bridge_pid, original):
    result = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(TOOLS / "save-set-process-proof.ps1"),
                  "-Instance", args.instance, "-BridgePid", str(bridge_pid), "-OriginalWorkerPid", str(original["pid"]),
                  "-OriginalWorkerStartTicks", str(original["startTicks"])],
                 capture_output=True, encoding="utf-8", timeout=20, check=True)
    proof = json.loads(result.stdout)
    require(proof["bridge"]["pid"] == bridge_pid and proof["originalExited"] is True and
            proof["original"] == {key: original[key] for key in ("pid", "startTicks")} and
            int(proof["replacement"]["startTicks"]) > int(original["startTicks"]),
            "The original worker exit and replacement generation did not verify.")
    return proof


def verify_lost_owner(args, client, app, folder, approved_status, target, absent_path, original_worker, original_geometry,
                      approval_decision):
    # The old worker's model tokens are obsolete. Require a healthy replacement attached to
    # the same disposable CAD process before using the fresh live title to prove ownership loss.
    until = monotonic() + 75
    while monotonic() < until:
        status = client("sw_status", deadline=monotonic() + 8)
        if (status.get("state"), status.get("connection")) == ("ready", "attached"):
            break
        sleep(.25)
    else:
        raise TimeoutError("The replacement worker never attached for the ownership-loss readback.")
    before = approved_status["solidWorks"]
    after = status["solidWorks"]
    require(all(before[key] == after[key] for key in ("pid", "started", "revision")) and
            status.get("health", {}).get("state") in ("ok", "warning") and not status.get("notResponding") and
            not status.get("dialog") and not status.get("userDialog"), "The fixed private CAD generation changed or is unhealthy.")
    require(status["writeCapabilities"]["workerGeneration"] != approved_status["writeCapabilities"]["workerGeneration"],
            "The bridge did not change worker generation after force stop.")
    process_proof = replacement_worker_proof(args, approval_decision["bridgePid"], original_worker)
    attachment = fixed_save_set_attachment(args, status)
    require(attachment["bridgePid"] == approval_decision["bridgePid"] and
            attachment["worker"] == process_proof["replacement"],
            "The replacement worker does not match the same private startup restriction.")
    write(args.evidence / "save-set-replacement-attachment.json", attachment)
    write(args.evidence / "save-set-worker-process-proof.json", process_proof)
    old = target["document"]
    current = normalize_result(client("sw_describe_document", target="doc:" + old["title"]))
    require(current.get("ok") and current["title"] == old["title"] and current["path"] == "" and
            current["dirty"] and current["documentRef"] != old["documentRef"],
            "The exact untitled fixture was not retained under the replacement worker.")
    current_geometry = sample_owned_fixture(args, client, status, current["documentRef"])
    write(args.evidence / "save-set-worker-geometry-after.json", current_geometry)
    require(retained_geometry_matches(original_geometry, current_geometry),
            "The retained fixture geometry changed across the worker loss.")
    read_origin_cleanup_proof(args, client, target, "worker-loss-cleanup")
    save = save_set_request(folder, [current["documentRef"]], [Path(absent_path).name])
    save_refusal = normalize_result(client("sw_run_snippet", **save, requestKey=app["new_request_key"](),
                                           deadline=monotonic() + OWNED_PHASE_WAIT_SECONDS))
    cleanup_refusal = normalize_result(client("sw_cleanup_change", changeId=target["originatingChangeId"],
                                              artifactRefs=[target["artifactRef"]], deadline=monotonic() + OWNED_PHASE_WAIT_SECONDS))
    write(args.evidence / "save-set-worker-loss-readback.json",
          {"retained": current, "firstSave": save_refusal, "cleanup": cleanup_refusal})
    for result, expected in ((save_refusal, "not an open untitled artifact of this owner session"),
                             (cleanup_refusal, "stale or ambiguous ownership evidence")):
        record = read(args.data_root / "changes" / (result["changeId"] + ".json"))
        require(result.get("ok") is False and result.get("stage") == "preflight" and
                not result.get("actDispatched") and expected in result.get("error", {}).get("message", "") and
                all(row["stage"] != "confirming" for row in record["stages"]),
                "The replacement worker did not refuse the ordinary route on ownership grounds.")


# U3b allows up to ten minutes of compute independently for each owned phase.
# Native opens on this route count against that phase. The driver allows bounded time
# for observing the terminal receipt after the bridge processes it.
OWNED_COMPUTE_SECONDS = 600
REVIEW_EXPIRY_SECONDS = 600
OBSERVATION_MARGIN_SECONDS = 90
OWNED_PHASE_WAIT_SECONDS = OWNED_COMPUTE_SECONDS + OBSERVATION_MARGIN_SECONDS


def staged_timeout_seconds(mode):
    setup_and_readback = 3 * OWNED_PHASE_WAIT_SECONDS + 180
    if mode in (*R3_SAVE_CASES, "set_bevel_pair"):
        return setup_and_readback + 2 * R3_STAGE_WAIT_SECONDS + 40
    if mode in R3_CLEANUP_CASES:
        return setup_and_readback + 2 * R3_STAGE_WAIT_SECONDS + 2 * OWNED_PHASE_WAIT_SECONDS + 40
    if mode in REVIEW_CASES:
        return setup_and_readback + OWNED_PHASE_WAIT_SECONDS + REVIEW_EXPIRY_SECONDS + OBSERVATION_MARGIN_SECONDS
    if mode in PREFLIGHT_CASES:
        return setup_and_readback + OWNED_PHASE_WAIT_SECONDS
    members = 2 if mode == "set_bevel_pair" else 1 if mode == "set_symmetric_body" else 3
    cleanup_count = (1 if mode in ("set_release_input", "set_refuse_substituted") else
                     2 if mode in ACT_REFUSALS else 0)
    cleanup_wait = cleanup_count * (2 * OWNED_PHASE_WAIT_SECONDS + 40)
    refusal_wait = OWNED_PHASE_WAIT_SECONDS * (2 if mode == "set_worker_killed" else
                                              1 if mode in (*ACT_REFUSALS, "set_partial_reported") else 0)
    return setup_and_readback + OWNED_PHASE_WAIT_SECONDS + 40 + OWNED_PHASE_WAIT_SECONDS + cleanup_wait + refusal_wait


def write_stage(args, stage, **details):
    current = args.evidence / "active-stage.json"
    temporary = current.with_suffix(".tmp")
    with temporary.open("w", encoding="utf-8") as stream:
        json.dump(dict(stage=stage, observedUtc=datetime.now(timezone.utc).isoformat(), **details), stream)
        stream.flush()
        os.fsync(stream.fileno())
    temporary.replace(current)


def utc_start_ticks(value):
    stamp = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(Z|[+-]\d\d:\d\d)", value or "")
    require(stamp is not None, "No exact SolidWorks process start was reported.")
    time = datetime.fromisoformat(stamp[1] + stamp[3].replace("Z", "+00:00")).astimezone(timezone.utc)
    elapsed = time - datetime(1, 1, 1, tzinfo=timezone.utc)
    return (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + int((stamp[2] or "").ljust(7, "0"))


def status_identity(status):
    instance = status.get("solidWorks") or {}
    worker = (status.get("writeCapabilities") or {}).get("workerGeneration")
    require(type(instance.get("pid")) is int and instance["pid"] > 0 and instance.get("started") and
            instance.get("revision") and isinstance(worker, str) and worker,
            "The service did not report an exact SolidWorks and worker generation.")
    return instance["pid"], utc_start_ticks(instance["started"]), instance["revision"], worker


def await_save_set_review(transport, initial, root, status, status_reader, deadline):
    current = initial
    change = None
    expected = status_identity(status)
    while True:
        remaining = deadline - monotonic()
        if remaining <= 0:
            raise TimeoutError(f"Save-set preflight observation ended for {initial.job_id} (change {change}).")
        require(current.job_id == initial.job_id, "The service changed the submitted save-set job ID.")
        if change is None and current.change_id:
            change = current.change_id
            require(re.fullmatch(r"c_[A-Z0-9]{26}", change), "The service returned an invalid save-set change ID.")
        require(change is None or current.change_id == change, "The service changed the submitted save-set change ID.")
        if not current.pending:
            raise RuntimeError(f"The submitted save set ended before review: {current.error_code}: {current.error_message}")
        observed = status_reader(deadline=min(deadline, monotonic() + 8))
        require(status_identity(observed) == expected, "The pinned SolidWorks or worker generation changed during preflight.")
        if change:
            path = root / "changes" / (change + ".json")
            if path.is_file():
                record = read(path)
                require(record["id"] == change and record["tool"] == "sw_run_snippet" and
                        (record["instance"]["pid"], utc_start_ticks(record["instance"]["started"])) == expected[:2],
                        "The change ledger did not describe the submitted save set and exact SolidWorks generation.")
                if record["stages"][-1]["stage"] == "confirming" and monotonic() < deadline:
                    return change, record
        remaining = deadline - monotonic()
        if remaining > 0:
            sleep(min(.25, remaining))
            if monotonic() < deadline:
                current = transport.poll(initial.job_id)


def assert_receipt_replay(direct, replay):
    keys = ("ok", "changeId", "route", "stage", "outcome", "planHash", "error", "actDispatched",
            "requestedWriteCompleted", "recoveryGuarantee", "stoppedAt", "difference", "stopReason", "files")
    require(direct.get("changeId") and all(direct.get(key) == replay.get(key) for key in keys),
            "The direct terminal result and public sw_change replay disagree.")


def assert_approved_save_set_boundary(receipt, terminal, approval, prepass_refusal):
    change = receipt["changeId"]
    require(change == terminal["id"] == approval["changeId"] and
            receipt["planHash"] == approval["planHash"] and terminal["approval"] == approval and
            terminal["tool"] == "sw_run_snippet" and receipt["route"] == FIRST_SAVE,
            "The terminal ledger did not bind the exact approved save set.")

    def job_evidence(rows):
        return [(row["changeStage"], row["jobId"], row["workerDispatched"], row["outcome"]) for row in rows]

    jobs = job_evidence(terminal["queueJobs"])
    require(jobs == job_evidence(receipt["queueReceipt"]["jobs"]) and len(jobs) == 2 and
            [row[0] for row in jobs] == ["preflight", "act"] and len({row[1] for row in jobs}) == 2 and
            all(re.fullmatch(r"j_[A-Z0-9]{26}", row[1]) and row[2] is True for row in jobs) and
            jobs[0][3] == "succeeded" and receipt["queueReceipt"]["changeId"] == change,
            "The approved preflight and act-worker jobs did not match the public queue evidence.")
    stages = [row["stage"] for row in terminal["stages"]]
    if prepass_refusal:
        require(stages == ["queued", "preflight", "confirming", "backup", "done"] and
                jobs[1][3] == "set_refused" and receipt.get("ok") is False and
                receipt.get("stage") == "backup" and receipt.get("outcome") == "failed" and
                receipt.get("error", {}).get("code") == "set_refused" and receipt.get("stopReason") == "set-refused" and
                receipt.get("actDispatched") is False and receipt.get("requestedWriteCompleted") is False and
                receipt.get("recoveryGuarantee") == "no-act",
                "The approved pre-pass did not refuse before dispatching the user snippet.")
        require(all(row.get("status") == "not-saved" for row in receipt["files"]),
                "The pre-pass refusal reported a publication.")
    else:
        require(stages[:5] == ["queued", "preflight", "confirming", "backup", "acting"] and
                stages[-1] == "done" and receipt.get("actDispatched") is True,
                "The terminal receipt did not prove that the approved user snippet started.")


def assert_preflight_refusal(receipt, terminal, tool):
    require(receipt.get("ok") is False and receipt.get("stage") == "preflight" and
            receipt.get("actDispatched") is not True and receipt.get("changeId") == terminal["id"] and
            terminal["tool"] == tool and terminal.get("approval") is None and
            [row["stage"] for row in terminal["stages"]] == ["queued", "preflight", "done"],
            "The refusal was not a preflight-only change.")
    jobs = terminal["queueJobs"]
    replay_jobs = receipt["queueReceipt"]["jobs"]
    require(len(jobs) == len(replay_jobs) == 1 and jobs[0]["jobId"] == replay_jobs[0]["jobId"] and
            jobs[0]["changeStage"] == replay_jobs[0]["changeStage"] == "preflight" and
            jobs[0]["workerDispatched"] is replay_jobs[0]["workerDispatched"] is True and
            jobs[0]["outcome"] == replay_jobs[0]["outcome"] and jobs[0]["outcome"] != "succeeded",
            "The preflight refusal did not match the exact dispatched inspection job.")


def assert_mutation_refusal(receipt, progress, expected_doc, stage, mutation):
    ref = expected_doc["documentRef"]
    require(progress["changeId"] == receipt["changeId"] and progress["planHash"] == receipt["planHash"] and
            progress["files"] == receipt["files"] and progress["stopReason"] == receipt.get("stopReason"),
            "Durable save-set progress does not agree with the public receipt.")
    require(progress["stoppedAt"] == dict(documentRef=ref, stage=stage),
            "Durable progress did not identify the exact changed member and stage.")
    if stage == "beforeSaveAs":
        require(receipt.get("stoppedAt") == progress["stoppedAt"] and
                receipt.get("difference") == progress["difference"],
                "The partial public receipt must give the exact stopped member, stage and difference.")
    stopped = receipt.get("stoppedAt") or {}
    require(stopped.get("stage", stage) == stage and stopped.get("documentRef", ref) == ref,
            "The public stoppedAt contradicted the exact changed member or stage.")
    detail = progress["difference"]
    error_text = receipt.get("error", {}).get("message", "")
    expected_member = f"Save-set member {ref} ('{expected_doc['title']}')"
    public_detail = receipt.get("difference")
    require((public_detail is None or public_detail == detail) and
            (expected_member in error_text or expected_member in (public_detail or "")),
            "The terminal refusal did not name the exact changed member and title.")
    diagnostic = {
        "substitute": ("title",),
        "dimension": ("dimensions", "value differs"),
        "equation": (EQUATION_SKETCH, "equation text"),
        "gear-equation": (EQUATION_SKETCH, "equation text"),
    }
    if mutation == "relation":
        relation_difference = (
            rf"The live document '{re.escape(expected_doc['title'])}' does not match the observed live feature, "
            r"sketch and body evidence: "
            r"(?:live state changed \(stamp [0-9]+ to [0-9]+, dirty (?:True|False) to (?:True|False)\); )?"
            r"content mismatch: sketch geometry and relations: Sketch 'U2 Acceptance Relation', "
            r"sketch row [1-9][0-9]* \(position [0-9]+\) "
            r"\(relation \(horizontal\)\): relation suppression differs\."
        )
        require(re.fullmatch(relation_difference, detail) and error_text == f"{expected_member}: {detail}",
                "The terminal and durable receipts did not prove the expected member difference.")
        return
    diagnostic = diagnostic[mutation]
    require(all(value in detail for value in diagnostic) and
            all(value in (public_detail or error_text) for value in diagnostic),
            "The terminal and durable receipts did not prove the expected member difference.")


def pinned_spur_with_equation_probe(job):
    # Keep the original native tooth sketch and its equation-linked ranges. The
    # disposable auxiliary sketch changes text without driving any gear feature.
    operations = job["plan"]["ops"]
    require(job["plan"]["kind"] == "spur" and operations[-1] == {"op": "Rebuild"},
            "The pinned spur plan changed before adding the isolated probe.")
    operations[-1:-1] = [
        {"op": "OpenSketch", "id": "r2_retention_equation", "plane": 1},
        {"op": "EquationCurve", "id": "r2_retention_probe", "x": "10*t", "y": "10*t*t", "t1": "0", "t2": "1",
         "start": [0, 0], "end": [10, 10]},
        {"op": "CloseSketch", "id": "r2_retention_equation", "name": EQUATION_SKETCH},
    ]
    return json.dumps(job, ensure_ascii=True)


def observe_drift_gear(args, client, status, ref, moment):
    response = normalize_result(client("test_job", what="phaseEFixture", timeoutSeconds=60, deadline=monotonic() + 80,
        args=dict(action="observeSaveSetGearDrift", pid=args.pid, started=status["solidWorks"]["started"], path=ref)))
    write(args.evidence / f"retained-gear-{moment}.json", response)
    value = response.get("value") or {}
    require(response.get("ok") is True and value["document"]["documentRef"] == ref and value["document"]["path"] == "" and
            value["document"]["dirty"] is True and value["toothCount"] == 25 and value["bodyCount"] == 1 and
            value["sketch"] == EQUATION_SKETCH and len(value["segmentId"]) == 2,
            "The change did not retain the same unsaved native gear and probe sketch.")
    return value


def require_retained_gear(before, after):
    require(before["equation"]["x"] == "10*t" and after["equation"]["x"] == "t*10" and
            {key: value for key, value in before["equation"].items() if key != "x"} ==
            {key: value for key, value in after["equation"].items() if key != "x"} and
            all(before[key] == after[key] for key in ("bodyCount", "toothCount", "sketch", "featureId", "segmentId")) and
            all(before["document"][key] == after["document"][key] for key in
                ("documentRef", "title", "path", "configuration", "type", "visible", "dirty")),
            "The deliberate drift did not retain the exact gear and isolate its changed equation expression.")


def assert_worker_save_progress(progress, outcome):
    keys = ("previousDocumentRef", "destination", "nativeFile", "checkpointCopy", "verified")
    require(progress["changeId"] == outcome["changeId"] and progress["planHash"] == outcome["planHash"] and
            len(progress["files"]) == len(outcome["files"]) and all(
                all(observed[key] == published[key] for key in keys)
                for observed, published in zip(progress["files"], outcome["files"], strict=True)),
            "The publication identity and checkpoint did not match durable worker progress.")


def verify_assembly_only_plan(plan, prepared, child_files):
    evidence = plan["evidence"]
    observed = evidence["assemblyComponents"]
    occurrences = evidence["assemblySnapshot"]["components"]
    expected = {
        row["destination"].casefold(): row["nativeFile"] for row in child_files
    }
    require(len(prepared) == 1 and prepared[0]["document"]["type"] == 2 and prepared[0].get("partEvidence") is None
            and len(expected) == len(observed) == 2 and
            {item["sourcePath"].casefold(): item["disk"] for item in observed} == expected and
            all(item.get("setDocumentRef") is None and
                item["destination"].casefold() == item["sourcePath"].casefold() for item in observed) and
            len(occurrences) == 2 and {item["path"].casefold() for item in occurrences} == set(expected),
            "Assembly-only approval did not bind both already saved child identities without resaving them.")


def first_save(args, driver, client, app, status, folder, refs, names, expected_refusal, proof_case=None,
               *, child_files=()):
    paths = [str(folder / leaf) for leaf in names]
    request = save_set_request(folder, refs, names)
    key = app["new_request_key"]()
    drift_index = 1 if proof_case == "set_refuse_act" else 2
    drift = (observe_drift_gear(args, client, status, refs[drift_index], "before")
             if proof_case in GEAR_DRIFT_CASES else None)
    if proof_case == "set_worker_killed":
        status = client("sw_status")
        require(status["solidWorks"]["pid"] == args.pid and
                status["health"]["state"] == "ok", "The worker-loss fixture requires an exact healthy pinned instance.")
        origin_geometry = sample_owned_fixture(args, client, status, refs[2])
        write(args.evidence / "save-set-worker-geometry-before.json", origin_geometry)

    exact = client("sw_status")
    require(status_identity(exact)[:3] == status_identity(status)[:3],
            "The SolidWorks identity changed before submitting the save set.")
    status = exact
    phase_wait = R3_STAGE_WAIT_SECONDS if proof_case in (*R3_SAVE_CASES, "set_bevel_pair") else OWNED_PHASE_WAIT_SECONDS
    preflight_deadline = monotonic() + (phase_wait if proof_case else 30)
    write_stage(args, "save-set-preflight", fixtureTransportWaitSeconds=phase_wait if proof_case else 30)
    initial = driver.transport.submit_operation("runSnippet", request, request_key=key)
    driver.log("first-save", event="initial", receipt=app["receipt_of"](initial))
    root = Path(args.data_root)
    change, ledger = await_save_set_review(driver.transport, initial, root, status,
                                           lambda **options: client("sw_status", **options), preflight_deadline)
    write_stage(args, "save-set-review", jobId=initial.job_id, changeId=change, reviewExpirySeconds=REVIEW_EXPIRY_SECONDS)
    approval = ledger["approval"]
    plan = approval["plan"]
    prepared = plan["evidence"]["saveSet"]["targets"]
    require(plan["route"] == FIRST_SAVE and plan["requiresApproval"] and
            [item["destination"].casefold() for item in prepared] == [path.casefold() for path in paths] and
            [item["document"]["documentRef"] for item in prepared] == refs,
            "The WPF plan did not bind all ordered fixture paths and document references.")
    marker = entered = None
    assembly_only = proof_case == "set_assembly_only"
    if assembly_only:
        verify_assembly_only_plan(plan, prepared, child_files)
        write(args.evidence / "save-set-pending-plan.json", approval)
    if proof_case and not assembly_only:
        require(all(item["partEvidence"]["bodyCount"] in (0, 1) and
                    re.fullmatch(r"[0-9a-f]{64}", item["partEvidence"]["contentSha256"])
                    for item in prepared), "Approval did not bind the ordered content hashes and body counts.")
        write(args.evidence / "save-set-pending-plan.json", approval)
        transient = root / "save-set-preflight" / change / "part-content.json"
        require(transient.is_file(), "Pending review has no private preflight content.")
        content = read(transient)
        require(all(sha256(content[ref].encode("utf-8")).hexdigest() ==
                    item["partEvidence"]["contentSha256"] for ref, item in zip(refs, prepared, strict=True)),
                "Stored preflight content did not match the plan's bound digests.")
        if proof_case in (*ACT_REFUSALS, *STOP_CASES, "set_partial_reported"):
            stage, changed_index = ("prepass", 1) if proof_case in ACT_REFUSALS else ("beforeSaveAs", 2)
            mutation = {"set_refuse_dimension": "dimension", "set_refuse_relation": "relation",
                        "set_refuse_substituted": "substitute", "set_release_input": "pause-release",
                        "set_stop_now": "pause-stop", "set_worker_killed": "pause-force"}.get(proof_case,
                            "gear-equation" if proof_case in GEAR_DRIFT_CASES else "equation")
            arm = root / "save-set-acceptance"
            arm.mkdir(exist_ok=True)
            marker = arm / (change + ".json")
            entered = arm / (change + ".entered")
            data = dict(mode=stage, mutation=mutation, planHash=approval["planHash"], nonce=approval["nonce"], pid=args.pid,
                        started=status["solidWorks"]["started"], documentRef=refs[changed_index])
            write(args.evidence / "save-set-mutation-arm.json", data)
            write(marker, data)
    command = ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(TOOLS / "approve-dev-write.ps1"),
               "-Instance", args.instance, "-SolidWorksProcessId", str(status["solidWorks"]["pid"]),
               "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", change, "-Action", "Save",
               "-Destination", paths[0], "-AsJson", "-AllowUnavailableInputDesktop"]
    try:
        if proof_case in REVIEW_CASES:
            if proof_case == "set_preflight_decline":
                write(args.evidence / "save-set-decline.json", decline_pending(args, change, approval, paths[0]))
            review_wait = REVIEW_EXPIRY_SECONDS + OBSERVATION_MARGIN_SECONDS if proof_case == "set_preflight_expiry" else 75
            answer = driver.transport.settle(initial.job_id, wait_seconds=review_wait)
        else:
            approved = run(command, capture_output=True, encoding="utf-8", timeout=40, check=True)
            decision = json.loads(approved.stdout)
            write(args.evidence / "save-set-approval.json", decision)
            require(decision["planHash"] == approval["planHash"], "The confirmation changed the save-set plan.")
            act_deadline = monotonic() + (phase_wait if proof_case else 260)
            write_stage(args, "save-set-act", jobId=initial.job_id, changeId=change,
                        fixtureTransportWaitSeconds=phase_wait if proof_case else 260)
            if proof_case in STOP_CASES:
                original_worker = control_save_set(args, change, entered, decision, proof_case, act_deadline)
            answer = driver.transport.settle(initial.job_id, wait_seconds=max(0, act_deadline - monotonic()))
        if marker:
            require(not marker.exists(), "The guarded mutation point did not consume the approval-bound marker.")
    finally:
        if marker:
            marker.unlink(missing_ok=True)
            entered.unlink(missing_ok=True)
    write_stage(args, "save-set-readback", jobId=initial.job_id, changeId=change)
    outcome = normalize_result(client("sw_change", id=change, waitSeconds=0))
    terminal = read(root / "changes" / (change + ".json"))
    write(args.evidence / "save-set-owner-receipt.json", outcome)
    if proof_case:
        direct = answer.outcome_full if answer.truncated and isinstance(answer.outcome_full, dict) else answer.outcome
        write(args.evidence / "save-set-direct-receipt.json", direct)
        write(args.evidence / "save-set-terminal-ledger.json", terminal)
        assert_receipt_replay(direct or {}, outcome)
    require(answer.change_id == change and sum(row["stage"] == "confirming" for row in terminal["stages"]) == 1,
            "The fixture did not report the approved change and one review.")
    if proof_case in REVIEW_CASES:
        ended = "was declined" if proof_case == "set_preflight_decline" else "confirmation expired"
        require(outcome.get("ok") is False and not outcome.get("actDispatched") and
                outcome.get("error", {}).get("code") == "not_confirmed" and
                ended in outcome["error"]["message"] and not transient.parent.exists() and not any(folder.iterdir()),
                "The unapproved review did not end with its exact reason, no output and no private preflight content.")
        write(args.evidence / "save-set-inventory.json", read_member_inventory(client, refs, paths, 0))
        return outcome
    if proof_case:
        assert_approved_save_set_boundary(outcome, terminal, approval, proof_case in ACT_REFUSALS)
        require(assembly_only or not transient.exists(), "Terminal change retained temporary preflight content.")
        if proof_case == "set_partial_reported":
            require(outcome.get("ok") is False and outcome.get("stage") == "acting" and
                    outcome.get("outcome") == "partial" and outcome.get("requestedWriteCompleted") is False,
                    "The post-prepass edit did not report a dispatched, partial save.")
        if proof_case in (*ACT_REFUSALS, "set_partial_reported"):
            progress = read(root / "backups" / change / "agent-first-save-set.json")
            write(args.evidence / "save-set-durable-progress.json", progress)
            assert_mutation_refusal(outcome, progress, prepared[changed_index]["document"], stage, mutation)
        count = 0 if proof_case in ACT_REFUSALS else 2 if proof_case in (*STOP_CASES, "set_partial_reported") else len(refs)
        prior_paths = tuple(Path(row["destination"]) for row in child_files)
        assert_save_set_files(outcome, refs, list(map(Path, paths)), count, prior_paths=prior_paths)
        if assembly_only:
            progress = read(root / "backups" / change / "agent-first-save-set.json")
            assert_worker_save_progress(progress, outcome)
            write(args.evidence / "save-set-durable-progress.json", progress)
            guard = run_path(str(TOOLS / "e3-verify-owned-stages.py"))
            guard["archive_checkpoint_receipts"](
                root, args.evidence, change, [outcome["files"][0]["checkpointCopy"]], refs)
        staged_bevel = proof_case == "set_bevel_pair" and "guardStages" in outcome["artifactCaptureTimings"]["act"]
        if proof_case == "set_bevel_pair" and not staged_bevel:
            write(args.evidence / "bevel-deadline-proof.json", assert_bevel_timings(outcome, terminal))
        staged_save = proof_case in R3_SAVE_CASES or staged_bevel
        if staged_save:
            guard = run_path(str(TOOLS / "e3-verify-owned-stages.py"))
            origins = {}
            for index, target in enumerate(prepared, 1):
                origin = target["originatingChangeId"]
                if origin not in origins:
                    origins[origin] = normalize_result(client("sw_change", id=origin, waitSeconds=0))
                    write(args.evidence / f"owned-origin-{index}.json", origins[origin])
            costs = guard["settings_from_origins"](prepared, origins)
            measured = proof_case.startswith("calibrate_")
            require((os.environ.get("SWAGENT_MEASURE_GEAR_CLEANUP") == "1") is measured,
                    "The launcher measurement setting did not match its explicit acceptance mode.")
            progress = read(root / "backups" / change / "agent-first-save-set.json")
            write(args.evidence / "save-set-durable-progress.json", progress)
            assert_worker_save_progress(progress, outcome)
            timings = outcome["artifactCaptureTimings"]
            for phase in ("preflight", "act"):
                bind = [row for row in terminal["queueJobs"] if row["changeStage"] == phase]
                require(len(bind) == 1 and bind[0]["workerDispatched"] is True and
                        bind[0]["outcome"] == "succeeded",
                        f"Missing successful terminal {phase} job binding.")
            raw = guard["archive_stage_journals"](root, args.evidence, terminal["queueJobs"], timings)
            rows = guard["verify_owned_stages"](timings, costs, route="save-set", multiple=args.save_stage_multiple,
                                                  measurement=measured)
            evidence = {"revision": args.revision, "changeId": change, "mode": proof_case, "route": "save-set",
                        "measurementOverride": measured, "builtSaveMultiple": args.save_stage_multiple,
                        "captureCosts": costs, "timings": timings, "stageRows": rows, "journals": raw}
            write(args.evidence / "owned-stage-proof.json", evidence)
            guard["archive_checkpoint_receipts"](
                root, args.evidence, change, [row["checkpointCopy"] for row in outcome["files"]], refs)
        if proof_case == "set_worker_killed":
            lost = outcome["ownedArtifactReconciliation"]["ownershipProofLost"]
            require(outcome.get("outcome") == "partial" and outcome.get("requestedWriteCompleted") is False and
                    outcome.get("workerTerminated") is True and outcome.get("solidWorksExited") is not True and
                    outcome.get("stoppedAt") == dict(documentRef=refs[2], stage="beforeSaveAs") and
                    [(row["artifactRef"], row["changeId"]) for row in lost] ==
                    [(prepared[2]["artifactRef"], prepared[2]["originatingChangeId"])],
                    "The reconciled receipt did not report the exact partial set and lost unsaved owner.")
            verify_lost_owner(args, client, app, folder, status, prepared[2], paths[2], original_worker, origin_geometry, decision)
            assert_save_set_files(outcome, refs, list(map(Path, paths)), count)
            return outcome
        if proof_case == "set_stop_now":
            assert_cooperative_save_stop(outcome, refs[2])
            attachment = fixed_save_set_attachment(args, client("sw_status"))
            require(attachment == args.fixed_attachment, "Stop now changed the disposable worker generation.")
            write(args.evidence / "save-set-stop-attachment.json", attachment)
        if proof_case == "set_release_input":
            require(outcome.get("outcome") == "partial" and outcome.get("requestedWriteCompleted") is False and
                    outcome.get("error", {}).get("code") == "user_busy" and
                    outcome.get("stoppedAt") == dict(documentRef=refs[2], stage="beforeSaveAs") and
                    outcome.get("stopReason") == "input-released",
                    "The receipt did not attest that real input release stopped the set between members.")
            attachment = fixed_save_set_attachment(args, client("sw_status"))
            require(attachment == args.fixed_attachment, "Release input changed the private bridge or worker generation.")
            write(args.evidence / "save-set-release-attachment.json", attachment)
        inventory = read_member_inventory(client, refs, paths, count, saved_children=child_files)
        write(args.evidence / "save-set-inventory.json", inventory)
        if staged_save:
            write(args.evidence / "owned-stage-headroom.json", guard["stage_headroom"](
                rows, measurement=measured, multiple=args.save_stage_multiple))
        if proof_case == "set_symmetric_body":
            write(args.evidence / "symmetric-body-proof.json", standalone_symmetry_evidence(outcome["files"][0]))
        if count < len(refs):
            if proof_case == "set_refuse_substituted":
                original, decoy = inventory["documents"][1:]
                require(original["title"] == "U2 Displaced " + prepared[1]["document"]["title"] and
                        decoy["title"] == prepared[1]["document"]["title"],
                        "The approved title did not resolve to the distinct disposable decoy.")
            changed = changed_index if proof_case not in (*STOP_CASES, "set_refuse_substituted") else None
            excluded = (1, 2) if proof_case == "set_refuse_substituted" else ()
            removed = check_mutation_cleanup(args, client, prepared, count, changed, excluded, real_gear=drift is not None)
            require(removed == [index for index in range(count, len(refs)) if index != changed and index not in excluded],
                    "The cleanup did not account for every unaffected unsaved member.")
            write(args.evidence / "save-set-post-cleanup-inventory.json",
                  read_member_inventory(client, refs, paths, count, removed))
            assert_save_set_files(outcome, refs, list(map(Path, paths)), count)
            if drift is not None:
                after = observe_drift_gear(args, client, status, refs[drift_index], "after")
                require_retained_gear(drift, after)
            if proof_case == "set_stop_now":
                attachment = fixed_save_set_attachment(args, client("sw_status"))
                require(attachment == args.fixed_attachment, "Cleanup after Stop now changed the disposable worker generation.")
                write(args.evidence / "save-set-post-stop-cleanup-attachment.json", attachment)
            return outcome
    rows = outcome["files"]
    require([row["previousDocumentRef"] for row in rows] == refs and
            [row["destination"].casefold() for row in rows] == [path.casefold() for path in paths],
            "The receipt did not account for every ordered target.")
    expected = ["saved", "not-saved", "not-saved"] if expected_refusal else ["saved"] * len(refs)
    require([row["status"] for row in rows] == expected, "Unexpected save dispositions.")
    for row, path in zip(rows, paths, strict=True):
        saved = row["status"] == "saved"
        require(Path(path).is_file() == saved and (not saved or row.get("verified") is True),
                f"The filesystem and verification disagree for {path}.")
    if expected_refusal:
        require(outcome.get("stage") == "acting" and outcome.get("outcome") == "partial" and
                outcome.get("requestedWriteCompleted") is False and
                outcome.get("error", {}).get("code") == "query_failed" and
                SPLINE_REFUSAL in outcome["error"]["message"], "The set did not reproduce the #22 spline refusal.")
    else:
        require(outcome.get("ok") is True and outcome.get("stage") == "verified" and
                outcome.get("outcome") == "success" and outcome.get("requestedWriteCompleted") is not False,
                "The ordinary fixture save did not verify.")
    return outcome


def qualify_assembly_only(args, driver, client, app, status, folder, parts):
    fixture = copy(args)
    fixture.evidence = args.evidence / "part-save"
    fixture.evidence.mkdir()
    write_stage(args, "assembly-input-save")
    part_receipt = first_save(fixture, driver, client, app, status, folder, parts,
                              ["Layout.sldprt", "Spur.sldprt"], False, proof_case="set_spline_parts")
    require(part_receipt.get("ok") is True and part_receipt["outcome"] == "success",
            "The already saved assembly inputs did not verify.")
    children = part_receipt["files"]
    paths = [row["destination"] for row in children]
    code = "\n".join(
        f"if (((AssemblyDoc)ctx.Document).AddComponent5({json.dumps(path)}, 0, \"\", false, \"\", {i * .04}, 0, 0) is null) "
        "throw new InvalidOperationException(\"The saved fixture child could not be inserted.\");"
        for i, path in enumerate(paths)
    )
    write_stage(args, "assembly-creation")
    created = normalize_result(client("sw_run_snippet", code=code,
        purpose="Build one disposable assembly over the saved fixture parts", effects="edits-open-document",
        newDocument="assembly", targets=paths, writeContract="agent-v1", recoveryPolicy="agent-managed",
        requestKey=app["new_request_key"](), deadline=monotonic() + OWNED_PHASE_WAIT_SECONDS))
    write(args.evidence / "assembly-creation.json", created)
    require(created.get("ok") is True and created["document"]["type"] == 2 and
            created["document"]["path"] == "" and created["document"]["dirty"] is True,
            "The public assembly creation did not produce the exact untitled fixture.")
    assembly_ref = created["document"]["documentRef"]
    saved = first_save(args, driver, client, app, status, folder, [assembly_ref],
                       ["Gearbox.sldasm"], False, proof_case="set_assembly_only", child_files=children)
    require(saved.get("ok") is True and saved["outcome"] == "success" and saved["stage"] == "verified" and
            saved["changeId"] != part_receipt["changeId"], "The assembly did not complete its own approved first save.")
    destination = saved["files"][0]
    write_stage(args, "assembly-independent-reopen")
    reopened = normalize_result(client("test_job", what="phaseEFixture", timeoutSeconds=150,
        deadline=monotonic() + 180, args=dict(action="reopenSavedAssembly", pid=args.pid,
            started=status["solidWorks"]["started"], path=destination["destination"], sha256=destination["nativeSha256"],
            feature=json.dumps({Path(row["destination"]).name: row["nativeSha256"] for row in children}))))
    write(args.evidence / "assembly-independent-native-reopen.json", reopened)
    result = reopened.get("value") or {}
    require(reopened.get("ok") is True and result.get("startedWithEmptyInventory") is True and
            {path.casefold() for path in result["resolvedChildPaths"]} == {path.casefold() for path in paths} and
            result["assemblySha256"].casefold() == destination["nativeSha256"].casefold() and
            client("sw_query", code="OpenDocuments()")["value"] == [],
            "The verified saved assembly did not independently reopen with both original children and clean teardown.")


def qualify(args):
    sys.path.insert(0, str(args.gear / "probe" / "csharp"))
    app = run_path(str(args.gear / "probe" / "csharp" / "m2_session_a.py"))
    shim = run_path(str(TOOLS / "e2-holdoff-probe.py"))["open_shim"]
    fixture_folder = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
    args.evidence.mkdir(exist_ok=False)
    fixture_folder.mkdir(exist_ok=False)
    write_stage(args, "fixture-setup", mode=args.mode)
    report = {"mode": args.mode, "instance": args.instance, "output": str(fixture_folder), "passed": False,
              "diagnosticSaves": []}
    try:
        with ExitStack() as stack:
            stream = stack.enter_context((args.evidence / "shim.log").open("x", encoding="utf-8"))
            stack.enter_context(redirect_stdout(stream))
            rpc, client = shim(args, stack, args.instance, monotonic() + 45, client_name="U2 save-set fixture owner")
            status = client("sw_status")
            solidworks = status["solidWorks"]
            revision = solidworks["revision"]
            ticks = utc_start_ticks(solidworks["started"])
            require(status.get("state") == "ready" and status.get("connection") == "attached" and
                    solidworks["pid"] == args.pid and revision == args.revision and ticks == args.ticks,
                    "The shim did not attach to the exact disposable revision, PID and generation.")
            if args.mode in STOP_CASES:
                require(status.get("health", {}).get("state") == "ok", "The private attachment is unhealthy.")
                args.fixed_attachment = fixed_save_set_attachment(args, status)
                write(args.evidence / "save-set-initial-attachment.json", args.fixed_attachment)
            creation = status["writeCapabilities"]["isolatedPartCreation"]
            require(creation.get("batch") is True and "swInputDimValOnCreate" in creation.get("preferences", []),
                    "The installed bridge does not grant the gear worker's required scopes.")
            if args.mode != "measure":
                capability = status["writeCapabilities"]["firstSaveSet"]
                require(capability.get("state") == "conditional" and capability.get("approvalPolicy") == "tray-confirmation"
                        and capability.get("qualification", {}).get("revision") == revision
                        and capability["qualification"]["state"] in {"verified", "unverified-revision"},
                        "The installed bridge did not advertise a reviewable first-save set on this revision.")
            inv = client("sw_query", code="OpenDocuments()")
            require(inv.get("ok") and inv.get("value") == [], "The fixture needs an empty private CAD generation.")
            write(args.evidence / "initial-status.json", status)
            service = app["service"]
            transport = stack.enter_context(service.ServiceTransport(instance=args.instance, service_name="gear-generator",
                owner_token=token_hex(32), operations=app["OPERATIONS"]))
            # Keep the private setup grant valid across three full fixture builds. The save-set
            # tray approval and its own expiry are independent of this service admission grant.
            grant_minutes = 40 if args.mode in (*PROOF_CASES, *PREFLIGHT_CASES) else 20
            result = rpc("tools/call", {"name": "sw_grant_service",
                         "arguments": {"service": "gear-generator", "effects": "modifies-models", "minutes": grant_minutes}},
                         deadline=monotonic() + 30)
            grant = json.loads(result["content"][0]["text"])
            require(grant.get("ok") and re.fullmatch("[0-9a-fA-F]{64}", grant.get("grant", "")),
                    "The owning shim could not grant the already connected fixture service.")
            transport.set_grant(grant["grant"])
            stream_job = stack.enter_context((args.evidence / "service.jsonl").open("x", encoding="utf-8"))
            fixture_wait = OWNED_PHASE_WAIT_SECONDS if args.mode in (*PROOF_CASES, *PREFLIGHT_CASES) else 240
            driver = app["Run"](transport, stream_job, fixture_wait, revision)
            live_state = app["live_state"].LiveState()
            box, gears = app["fixture"]()
            pq = run_path(str(args.gear / "probe" / "csharp" / "parts_qualification.py"))

            def layout():
                plan = app["ap"].layout_part_plan(box.spec)
                layout_tools = app["live_assembly"]
                geometry = layout_tools.layout_geometry(plan)
                return driver.part(live_state, "Layout", layout_tools.layout_job(plan, app["new_request_key"]()),
                                   verify=lambda built, expect: layout_tools.layout_problems(built, expect, geometry))

            def gear(label, fixture):
                pinned = pq["load_fixture"](fixture)
                job = pq["job_for"](pinned, app["new_request_key"]())
                return driver.part(live_state, label, json.dumps(job, ensure_ascii=True))

            def retention_gear():
                source = pq["job_for"](pq["load_fixture"]("spur_involute"), app["new_request_key"]())
                job = pinned_spur_with_equation_probe(source)
                write(args.evidence / "retained-gear-native-plan.json", json.loads(job))
                return driver.part(live_state, "Changed gear", job)

            def create_fixture(code, label):
                receipt = normalize_result(client("sw_run_snippet", code=code,
                    purpose=f"Create the disposable {label} fixture",
                    effects="edits-open-document", newDocument="part",
                    writeContract="agent-v1", recoveryPolicy="agent-managed",
                    requestKey=app["new_request_key"](), deadline=monotonic() + fixture_wait))
                write(args.evidence / f"{label}-creation.json", receipt)
                require(receipt.get("ok") and receipt["document"]["path"] == "" and receipt["document"]["dirty"],
                        f"The public creation route did not return the unsaved {label} fixture.")
                return receipt["document"]["documentRef"]

            def diagnostic(label, ref):
                path = fixture_folder / (label + ".sldprt")
                wire = client("test_job", what="phaseEFixture", timeoutSeconds=150, deadline=monotonic() + 180,
                              args=dict(action="measureOwnedSplineSave", pid=args.pid,
                                        started=status["solidWorks"]["started"], path=str(path), feature=ref))
                if wire.get("truncated"):
                    write(args.evidence / (label + "-noncopy-inline.json"), wire)
                result = normalize_result(wire)
                write(args.evidence / (label + "-noncopy.json"), result)
                value = result.get("value") or {}
                audit_errors = value.get("auditErrors", [])
                if (result.get("error") or {}).get("message"):
                    audit_errors = [*audit_errors, result["error"]["message"]]
                comparison = compare_noncopy(value, ref)
                report["diagnosticSaves"].append(dict(label=label, documentRef=ref, destination=str(path),
                    sha256=value.get("sha256"), contentUnchanged=value.get("contentUnchanged"),
                    rawRangesUnchanged=value.get("rawRangesUnchanged"), difference=value.get("difference"),
                    saveAttempted=value.get("saveAttempted"), auditPassed=value.get("auditPassed"),
                    auditErrors=audit_errors, comparison=comparison))
                if comparison["issues"]:
                    details = ", ".join(comparison["issues"])
                    if value.get("difference"):
                        details += f" ({value['difference']})"
                    context = " / ".join(audit_errors)
                    raise RuntimeError(f"{label}: {details} after attempted non-copy SaveAs."
                                       + (f" Audit also failed: {context}." if context else ""))
                require(result.get("ok") and value.get("passed") is True and value.get("auditPassed") is True and
                        value.get("contentUnchanged") is True and value.get("rawRangesUnchanged") is True and
                        value.get("beforeRanges") and value.get("afterRanges") and path.is_file(),
                        f"{label} diagnostic did not verify. {' '.join(audit_errors)}")

            if args.mode == "baseline":
                refs = [layout(), gear("Spur", "spur_involute"), gear("Helical", "helical")]
                names = ["Layout.sldprt", "Spur.sldprt", "Helical.sldprt"]
                first_save(args, driver, client, app, status, fixture_folder, refs, names, expected_refusal=True)
            elif args.mode in R3_CLEANUP_CASES:
                fixture = run_path(str(TOOLS / "e3-r3-heavy-cleanup.py"))
                fixture["qualify_heavy_cleanup"](args, driver, client, app, pq, live_state, fixture_folder, status)
            elif args.mode == "set_assembly_only":
                qualify_assembly_only(args, driver, client, app, status, fixture_folder,
                                      [layout(), gear("Spur", "spur_involute")])
            elif args.mode in PROOF_CASES:
                if args.mode in ("set_spline_parts", "calibrate_set_spline_parts"):
                    refs = [layout(), gear("Spur", "spur_involute"), gear("Helical", "helical")]
                    names = ["Layout.sldprt", "Spur.sldprt", "Helical.sldprt"]
                elif args.mode == "set_symmetric_body":
                    refs = [gear("Symmetric", "spur_involute")]
                    names = ["Symmetric-25.sldprt"]
                elif args.mode == "set_bevel_pair" or args.mode in R3_BEVEL_CASES:
                    nominal = pq["load_fixture"]("bevel").spec
                    designs = [replace(nominal, teeth="20", mate_teeth="35"),
                               replace(nominal, teeth="35", mate_teeth="20")]
                    refs = [driver.part(live_state, f"Bevel {spec.teeth}",
                                        app["parts"].part_build_job(spec, app["new_request_key"]()))
                            for spec in designs]
                    names = ["Bevel-20.sldprt", "Bevel-35.sldprt"]
                elif args.mode == "set_refuse_act":
                    refs = [layout(), retention_gear(), gear("Helical", "helical")]
                    names = ["Layout.sldprt", "ChangedGear.sldprt", "Helical.sldprt"]
                elif args.mode == "set_partial_reported":
                    refs = [layout(), gear("Spur", "spur_involute"), retention_gear()]
                    names = ["Layout.sldprt", "Spur.sldprt", "ChangedGear.sldprt"]
                elif args.mode in ACT_REFUSALS:
                    code, label = {"set_refuse_dimension": (DIMENSION_FIXTURE, "dimension"),
                                   "set_refuse_relation": (RELATION_FIXTURE, "relation"),
                                   "set_refuse_substituted": (EQUATION_FIXTURE, "substitution")}[args.mode]
                    refs = [layout(), create_fixture(code, label), gear("Helical", "helical")]
                    names = ["Layout.sldprt", "Changed.sldprt", "Helical.sldprt"]
                elif args.mode in STOP_CASES:
                    refs = [layout(), gear("Spur", "spur_involute"), create_fixture(DIMENSION_FIXTURE, "retained-solid")]
                    names = ["Layout.sldprt", "Spur.sldprt", "Retained.sldprt"]
                elif args.mode in REVIEW_CASES:
                    refs = [layout()]
                    names = ["Layout.sldprt"]
                else:
                    refs = [layout(), gear("Spur", "spur_involute"), create_fixture(EQUATION_FIXTURE, "equation")]
                    names = ["Layout.sldprt", "Spur.sldprt", "Equation.sldprt"]
                first_save(args, driver, client, app, status, fixture_folder, refs, names,
                           expected_refusal=False, proof_case=args.mode)
            elif args.mode in PREFLIGHT_CASES:
                code, label, diagnostic = {
                    "set_refuse_two_bodies": (TWO_BODIES_FIXTURE, "two-bodies",
                                             ("native geometry proof requires one solid body, which must be visible, and no sheet bodies",
                                              "(found 2 solid, 2 visible, 0 sheet).")),
                    "set_refuse_style_spline": (STYLE_SPLINE_FIXTURE, "style-spline",
                                               ("U2 Acceptance Style Spline", "not an Equation Driven Curve")),
                    "set_refuse_3d_spline": (SPLINE_3D_FIXTURE, "spline-3d",
                                            ("U2 Acceptance 3D Spline", "3D spline")),
                }[args.mode]
                refs = [layout(), create_fixture(code, label)]
                request = save_set_request(fixture_folder, refs, ["Layout.sldprt", "Rejected.sldprt"])
                result = normalize_result(client("sw_run_snippet", **request, requestKey=app["new_request_key"](),
                                                 deadline=monotonic() + OWNED_PHASE_WAIT_SECONDS))
                write(args.evidence / "save-set-preflight-refusal.json", result)
                ledger = read(args.data_root / "changes" / (result["changeId"] + ".json"))
                replay = normalize_result(client("sw_change", id=result["changeId"], waitSeconds=0))
                write(args.evidence / "save-set-preflight-refusal-replay.json", replay)
                write(args.evidence / "save-set-terminal-ledger.json", ledger)
                assert_receipt_replay(result, replay)
                assert_preflight_refusal(replay, ledger, "sw_run_snippet")
                message = replay.get("error", {}).get("message", "")
                require(all(value in message for value in (refs[1], *diagnostic)) and not any(fixture_folder.iterdir()),
                        "Preflight did not name the refused fixture before any review or output.")
                paths = [str(fixture_folder / leaf) for leaf in request["params"]["fileNames"]]
                write(args.evidence / "save-set-inventory.json", read_member_inventory(client, refs, paths, 0))
            elif args.mode == "measure":
                for label, fixture in (("Spur", "spur_involute"), ("Helical", "helical")):
                    diagnostic(label, gear(label, fixture))
            else:
                first_save(args, driver, client, app, status, fixture_folder, [layout()], ["Layout.sldprt"],
                           expected_refusal=False)
                for label, design in gears.items():
                    job = app["parts"].part_build_job(app["tools"].gear_spec(design), app["new_request_key"]())
                    diagnostic(label, driver.part(live_state, label, job))
            report["inventory"] = client("sw_query", code="OpenDocuments()")
            report["health"] = client("sw_query", code="Health()")
            require(report["inventory"].get("ok") and report["health"].get("ok") and
                    all(not row["Problems"] for row in report["health"]["value"]), "Final fixture health failed.")
            report["passed"] = True
            write_stage(args, "complete", mode=args.mode)
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        write(args.evidence / "summary.json", report)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("baseline", "measure", "assembly-inputs", *PROOF_CASES, *PREFLIGHT_CASES), required=True)
    parser.add_argument("--app", type=Path, required=True, help="The private Windows app bin containing the production shim")
    parser.add_argument("--instance", required=True, help="An isolated e3saveset instance with fourteen hex digits")
    parser.add_argument("--data-root", type=Path, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--ticks", type=int, required=True, help="Exact launcher UTC start ticks")
    parser.add_argument("--revision", choices=("32.5.0", "34.0.0"), required=True)
    parser.add_argument("--gear", type=Path, required=True, help="The exact LF archive of Gear Generator 8a2558d")
    parser.add_argument("--evidence", type=Path, required=True, help="New directory under the private cohort")
    parser.add_argument("--save-stage-multiple", type=int, default=DEFAULT_SAVE_STAGE_MULTIPLE,
                        help="Expect the built stage policy's save-set multiplier in normal R3 mode.")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    require(os.name == "nt" and args.pid > 0 and args.ticks > 0 and
            re.fullmatch(r"e3saveset[0-9a-f]{14}", args.instance) and
            args.data_root.name == "SwAgentData-" + args.instance and
            args.app.is_absolute() and args.evidence.is_absolute() and args.data_root.is_absolute(),
            "An exact, isolated Windows save-set fixture is required.")
    qualify(args)
