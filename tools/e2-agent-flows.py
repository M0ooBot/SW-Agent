#!/usr/bin/env python3
"""Run SPEC/06 issue #5 or #6 through the Debug MCP client from WSL.

Use an isolated, generation-pinned SolidWorks session and a matching Debug Smoke
build with EnableHoldOffProbe=true. Run each #5 case separately. The bystander
case requires a normally launched SolidWorks frame without the /b switch and
leaves its visible scratch part open. The loft case leaves the dirty reference
open and the verified native and STEP outputs on disk. Coordinates are exercised by
e2-agent-coordinate.py. Open CASCADE is required for independent STEP evidence.
The overwrite case replaces its first verified export, restores those exact bytes
from the backup and then removes the output. --agent-v1 submits the closed STEP
cases with writeContract agent-v1 and recoveryPolicy agent-managed.
"""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
import json
import re
from math import isclose, isfinite
from pathlib import Path
from runpy import run_path
from subprocess import PIPE, Popen, run
import sys
from time import monotonic, sleep
from uuid import uuid4


SCRIPTS = Path(__file__).resolve().parent
POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive"]
FEATURE = "SD7037 guided loft"
EXPORT = 'Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
AP214_EXPORT = 'Kit.Prefs.With(swUserPreferenceIntegerValue_e.swStepAP, 214, () => { ' + EXPORT + ' });'
FIRST_SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Document.GetTitle(), Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));'
ORIGINAL_CREATION = "ctx.SetResult(Kit.Read.OpenDocuments());"
FORCED_FAILURE = 'throw new InvalidOperationException("SPEC/06 intentional post-creation failure");'
LOFT = r'''
var part = ctx.Document ?? throw new InvalidOperationException("Expected created part.");
var curves = ctx.Params.GetFiles("curves");
var names = new List<string>();
foreach (var file in curves) {
    if (!part.InsertCurveFile(file)) throw new InvalidOperationException("Curve import failed: " + file);
    var curve = (Feature)part.Extension.GetLastFeatureAdded();
    curve.Name = Path.GetFileNameWithoutExtension(file);
    names.Add(curve.Name);
}
part.ForceRebuild3(false);
var guides = names.Skip(9);
var ordered = names.Take(9).Concat(guides.Where(n => n.EndsWith("_le")))
    .Concat(guides.Where(n => n.Contains("_upper_")))
    .Concat(guides.Where(n => n.EndsWith("_te")))
    .Concat(guides.Where(n => n.Contains("_lower_")).Reverse()).ToArray();
Feature loft = null;
foreach (bool tangency in new[] { false, true }) {
    part.ClearSelection2(true);
    for (int i = 0; i < ordered.Length; i++) {
        if (!part.Extension.SelectByID2(ordered[i], "REFERENCECURVES", 0, 0, 0, i != 0, i < 9 ? 1 : 2, null, 0))
            throw new InvalidOperationException("Curve selection failed: " + ordered[i]);
    }
    var selection = (SelectionMgr)part.SelectionManager;
    if (selection.GetSelectedObjectCount2(1) != 9 || selection.GetSelectedObjectCount2(2) != 34)
        throw new InvalidOperationException("Unexpected SolidWorks selections.");
    loft = (Feature)part.FeatureManager.InsertProtrusionBlend2(false, tangency, false, 1.0, 0, 0,
        1.0, 1.0, false, false, false, 0.0, 0.0, 0, false, false, true, 0);
    if (loft != null) break;
}
part.ClearSelection2(true);
if (loft == null) throw new InvalidOperationException("SolidWorks declined the solid loft.");
loft.Name = ctx.Params.GetString("feature");
ctx.SetResult(new { feature = loft.Name, type = loft.GetTypeName2(), curves = names.Count });
'''


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def command(argv, timeout=15):
    result = run(argv, text=True, capture_output=True, timeout=timeout)
    require(result.returncode == 0, result.stderr.strip() or result.stdout.strip())
    return result.stdout.strip()


def windows(path):
    return command(["wslpath", "-w", str(path.resolve())])


def digest(path):
    with path.open("rb") as stream:
        return sha256(stream.read()).hexdigest()


def step_geometry(path):
    from OCP.Bnd import Bnd_Box
    from OCP.BRepBndLib import BRepBndLib
    from OCP.BRepGProp import BRepGProp
    from OCP.GProp import GProp_GProps
    from OCP.TopAbs import TopAbs_SHELL, TopAbs_SOLID
    from OCP.TopExp import TopExp_Explorer

    shape = run_path(str(SCRIPTS / "e3-planar-step-mapping.py"))["read_step"](path)
    solid = TopExp_Explorer(shape, TopAbs_SOLID)
    require(solid.More(), "The STEP has no solid.")
    solid.Next()
    require(not solid.More() and not TopExp_Explorer(shape, TopAbs_SHELL, TopAbs_SOLID).More(),
            "Expected a single STEP solid with no separate shells.")
    properties, box = GProp_GProps(), Bnd_Box()
    integration_error = BRepGProp.VolumeProperties_s(shape, properties, 1e-8, True, False)
    BRepBndLib.AddOptimal_s(shape, box)
    volume = properties.Mass() * 1e-9
    # CornerMin/CornerMax exist in every OCP release; Bnd_Box.Get() returns a struct pybind cannot convert in OCP 7.8.
    low, high = box.CornerMin(), box.CornerMax()
    bounds = [coordinate * 1e-3 for coordinate in (low.X(), low.Y(), low.Z(), high.X(), high.Y(), high.Z())]
    require(isfinite(volume) and volume > 0 and all(isfinite(x) for x in bounds), "Invalid STEP geometry.")
    return dict(solidCount=1, sheetCount=0, volumeM3=volume, boundsM=bounds, integrationError=integration_error)


def ordered_curves(folder):
    sidecar = folder / "SD7037-Baseline.airfoils.json"
    rows = json.loads(sidecar.read_bytes())["wings"][0]["curves"]
    sections = [row for row in rows if row["role"] == "section"]
    guides = [row for row in rows if row["role"] != "section"]
    require(len(sections) == 9 and len(guides) == 34, "Expected exactly 9 sections and 34 guides.")
    # Traverse the airfoil perimeter from LE, over the upper side, and back from TE.
    perimeter = ([row for row in guides if Path(row["file"]).stem.endswith("_le")]
                 + [row for row in guides if "_upper_" in Path(row["file"]).stem]
                 + [row for row in guides if Path(row["file"]).stem.endswith("_te")]
                 + [row for row in reversed(guides) if "_lower_" in Path(row["file"]).stem])
    names = [row["file"] for row in sections + perimeter]
    require(len(names) == len(set(names)) == 43, "The SD7037 perimeter includes missing or duplicate files.")
    curve_root = (folder / "curves").resolve(strict=True)
    paths = [(curve_root / name).resolve(strict=True) for name in names]
    for row, path in zip(sections + perimeter, paths, strict=True):
        require(path.parent == curve_root and digest(path) == row["sha256"].lower(), f"Wrong source curve: {path}")
    return [(curve_root / row["file"]).resolve(strict=True) for row in sections + guides]


def run_case(args, evidence):
    if args.case != "approval-drift":
        command([args.ocp_python or sys.executable, "-c", "from OCP import BRepGProp, STEPControl"])
    launch = run_path(str(SCRIPTS / "e2-holdoff-probe.py"))
    read_pending = run_path(str(SCRIPTS / "e2-dev-write-approval.py"))["read_pending"]
    instance = "e2flows" + uuid4().hex[:12]
    evidence["instance"] = instance
    local = command([*POWERSHELL, "-Command", "[Environment]::GetFolderPath('LocalApplicationData')"])
    changes = Path(command(["wslpath", "-u", local])) / f"SwAgentData-{instance}" / "changes"
    helper = windows(args.approval_helper)
    output = args.output / instance
    output.mkdir(parents=True)
    evidence["output"] = str(output)

    def record(label, value):
        evidence[label] = value
        return value

    def start_bridge(stack, endpoint, label):
        bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", endpoint, "--test-jobs",
                        "--sw-pid", str(args.pid), "--test-allow", f"{args.pid}@{args.utc_start_ticks}",
                        "--test-commands", "--test-approve-writes"], stdin=PIPE)
        stack.callback(launch["stop"], bridge, endpoint)
        sleep(1)
        deadline = monotonic() + 30
        _, tool = launch["open_shim"](args, stack, endpoint, deadline)
        while monotonic() < deadline:
            status = record(label, tool("sw_status", deadline=deadline))
            sw = status.get("solidWorks", {})
            if status.get("state") == "ready" and status.get("connection") == "attached" and sw.get("pid") == args.pid:
                break
            sleep(.5)
        else:
            raise RuntimeError("The worker did not attach to the pinned SolidWorks generation.")
        require(sw["revision"] == args.revision, f"Expected {args.revision}; attached to {sw['revision']}.")
        return tool, sw

    with ExitStack() as stack:
        tool, sw = start_bridge(stack, instance, "status")

        def fixture(label, action, path, **fields):
            result = record(label, tool("test_job", what="phaseEFixture", args=dict(
                action=action, path=path, pid=args.pid, started=sw["started"], **fields), timeoutSeconds=90))
            require(result.get("ok"), f"{label} failed: {result}")
            return result["value"]

        def inventory(label):
            result = record(label, tool("sw_query", code="OpenDocuments()"))
            require(result.get("ok"), f"Could not read inventory: {result}")
            return result["value"]

        def approve(label, action, destination, name="sw_run_snippet", *, proof=None, scoped=True,
                    before_click=None, **arguments):
            with ThreadPoolExecutor(max_workers=1) as pool:
                operation = pool.submit(tool, name, deadline=monotonic() + 180, **arguments)
                try:
                    change = read_pending(changes, operation, name, args.pid)
                    argv = [*POWERSHELL, "-File", helper, "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                            "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change, "-Action", action,
                            "-Destination", destination, "-AsJson"]
                    if args.allow_unavailable_input_desktop:
                        argv.append("-AllowUnavailableInputDesktop")
                    if proof:
                        argv.extend(["-DocumentKind", "part", "-PriorChangeId", proof[0], "-PriorProof", proof[1]])
                    if before_click:
                        record_path = changes / (change + ".json")
                        pending = json.loads(record_path.read_text(encoding="utf-8"))
                        plan_hash = pending["approval"]["planHash"]
                        record(label + "PendingReview", dict(changeId=change, planHash=plan_hash,
                                                            stages=pending["stages"]))
                        before_click()
                    try:
                        approval = record(label + "Approval", json.loads(command(argv, timeout=45)))
                    except RuntimeError as error:
                        if not before_click:
                            raise
                        record(label + "ApprovalError", str(error))
                        result = record(label, operation.result(timeout=10))
                        finished = json.loads(record_path.read_text(encoding="utf-8"))
                        stages = record(label + "FinalStages", finished["stages"])
                        require(not any(step["stage"] == "acting" for step in stages), stages)
                        require("not in confirmation for the requested SolidWorks generation" in str(error)
                                or "No write confirmation is pending" in str(error), str(error))
                        require(result.get("changeId") == change and result.get("planHash") == plan_hash, result)
                        return result
                    result = record(label, operation.result(timeout=145))
                    if before_click:
                        finished = json.loads(record_path.read_text(encoding="utf-8"))
                        stages = record(label + "FinalStages", finished["stages"])
                        require(not any(step["stage"] == "acting" for step in stages), stages)
                        require(approval.get("changeId") == change and approval.get("planHash") == plan_hash,
                                f"{label} helper did not confirm the original pending review: {approval}")
                    require(result.get("changeId") == change and (not scoped or result.get("planHash") == approval["planHash"]),
                            f"{label} result did not match the approval: {result}")
                    return result
                except BaseException as error:
                    try:
                        if operation.done() and not operation.cancelled() and operation.exception() is None:
                            record(label, operation.result())
                        stack.close()
                    except Exception as shutdown_error:
                        error.add_note(f"Stopping the disposable bridge also failed: {shutdown_error}")
                    raise

        if args.case == "guided-loft":
            guided_loft(args, tool, fixture, inventory, approve, output, record)
        elif args.case == "approval-drift":
            def second_bridge():
                endpoint = instance + "-other"
                record("externalInstance", endpoint)
                external, attached = start_bridge(stack, endpoint, "externalStatus")
                require(attached == sw, "The external client attached to a different SolidWorks instance.")
                return external

            approval_drift(args, tool, fixture, inventory, approve, output, record, second_bridge)
        else:
            closed_step(args, fixture, inventory, approve, output, record)


def file_request(code, purpose, source, destination):
    return dict(code=code, purpose=purpose, effects="writes-new-files", targets=[source],
                outputFolder=windows(destination.parent), params=dict(fileName=destination.name))


def agent_request(**arguments):
    return dict(writeContract="agent-v1", recoveryPolicy="agent-managed", requestKey=uuid4().hex, **arguments)


def require_success(result):
    require(result.get("ok") and result.get("outcome") == "success" and result.get("actDispatched") is True, result)


def approval_drift(args, tool, fixture, inventory, approve, output, record, second_bridge):
    coordinate = run_path(str(SCRIPTS / "e2-agent-coordinate.py"))
    code = coordinate["CODE"] + '\nctx.SetResult(new { name = feature.Name, type = feature.GetTypeName2() });'
    initial = inventory("initialInventory")
    bystander = None
    if args.bystander:
        bystander = windows(args.bystander)
        require(len(initial) == 1 and initial[0]["Path"].casefold() == bystander.casefold(),
                "Expected exactly the explicitly named disposable coordinate fixture.")
        baseline = fixture("bystanderBefore", "inspectCoordinate", bystander, feature=coordinate["FEATURE"])
        require(baseline.get("featureType") == "CoordSys", "The bystander must be a verified coordinate fixture.")
    else:
        require(not initial, "Start empty or supply the path of the sole disposable coordinate fixture.")

    created = record("createdStudy", tool("sw_run_snippet", **agent_request(
        code=code, effects="edits-open-document", newDocument="part", params=dict(feature="Approval baseline"),
        purpose="Prepare the disposable untitled approval-drift study.")))
    require_success(created)
    subject = created["document"]
    ref = subject["documentRef"]
    before = fixture("studyBeforeApproval", "sampleOpen", ref)
    require(not subject["path"] and subject["dirty"] and subject["visible"], subject)
    destination = output / "Approval-drift.SLDPRT"
    request = file_request(FIRST_SAVE, "First-save the reviewed disposable study.", ref, destination)
    missing = record("missingMandatoryBaseline", tool("sw_run_snippet", **agent_request(
        activeConfiguration="Unavailable-" + uuid4().hex, **request)))
    diagnosis = missing.get("diagnostic", {})
    require(not missing.get("ok") and missing.get("actDispatched") is False
            and diagnosis.get("approvalCouldProceed") is False
            and "configuration is not currently active" in diagnosis.get("failingPrerequisite", "") and diagnosis.get("nextStep")
            and not destination.exists(), missing)
    require(fixture("studyAfterMissingBaseline", "sampleOpen", ref) == before, "The refused write changed the study.")

    external = second_bridge()
    changed = None

    def edit_during_review():
        nonlocal changed
        title = "doc:" + subject["title"]
        described = record("externalTarget", external("sw_describe_document", target=title))
        other = described.get("value") or described
        require(described.get("ok") and all(other.get(key) == subject[key]
                                             for key in ("path", "title", "configuration", "dirty", "visible")), described)
        feature = "Coordinate added during Save review"
        edit = record("externalCoordinate", external("sw_run_snippet", **agent_request(
            code=code, effects="edits-open-document", targets=[other["documentRef"]], params=dict(feature=feature),
            purpose="Add a distinct coordinate system to the exact disposable study during pending Save review.")))
        require_success(edit)
        require(edit["result"] == dict(name=feature, type="CoordSys"), edit)
        changed = edit["document"]

    refused = approve("staleSave", "Save", windows(destination), before_click=edit_during_review,
                      **agent_request(**request))
    after = fixture("studyAfterStaleSave", "sampleOpen", ref)
    bystander_after = (fixture("bystanderAfter", "inspectCoordinate", bystander, feature=coordinate["FEATURE"])
                       if bystander else None)
    output_entries = record("outputAfterStaleSave", sorted(path.name for path in output.iterdir()))
    diagnosis = refused.get("diagnostic", {})
    require(not refused.get("ok") and refused.get("actDispatched") is False
            and refused.get("requestedWriteCompleted") is False and refused.get("recoveryGuarantee") == "no-act"
            and diagnosis.get("kind") == "scope-drift" and diagnosis.get("revision") == args.revision
            and diagnosis.get("attemptedRoute") == "first-native-save"
            and diagnosis.get("affectedScope") == [ref]
            and diagnosis.get("approvalCouldProceed") is False and diagnosis.get("nextStep")
            and not output_entries, f"The product did not verify a stale-scope refusal: {refused}")
    require(changed is not None and after["document"]["documentRef"] == ref
            and after["document"]["stamp"] != before["document"]["stamp"]
            and after["document"]["title"] == changed["title"] and not after["document"]["path"]
            and after["document"]["dirty"] and after["featureCount"] > before["featureCount"], after)
    if bystander:
        require(bystander_after == baseline, "The disposable coordinate bystander changed.")


def measure_step(args, path):
    if args.ocp_python:
        windows_python = args.ocp_python.lower().endswith(".exe")
        paths = [windows(item) if windows_python else str(item) for item in (Path(__file__), path)]
        return json.loads(command([args.ocp_python, paths[0], "--measure-step", paths[1]], timeout=120))
    return step_geometry(path)


def closed_step(args, fixture, inventory, approve, output, record):
    source = windows(args.source)
    bystander = None
    require(not inventory("initialInventory"), "Start the #5 case with an empty dedicated session.")
    if args.bystander:
        bystander_source = windows(args.bystander)
        require(source.casefold() != bystander_source.casefold(), "Use an unrelated bystander source.")
        opened = fixture("openedBystander", "openBystander", bystander_source)
        bystander = opened["copyPath"]
        baseline = fixture("bystanderBefore", "inspectCoordinate", bystander, feature="SPEC/06 observation only")
        require(baseline["document"]["visible"] and not baseline["document"]["dirty"], "Expected a clean saved bystander.")
    initial = inventory("exportBaselineInventory")
    require(len(initial) == int(bystander is not None), "Unexpected open document before closed export.")
    destination = output / "Sample.step"
    export_code = AP214_EXPORT if args.case == "closed-step-ap214" else EXPORT

    def export(label, action):
        request = file_request(export_code, "Export the closed standalone acceptance part.", source, destination)
        if args.agent_v1:
            result = approve(label, "Export", windows(destination), **agent_request(**request))
            require_success(result)
            require(result.get("route") == "export" and result.get("recoveryGuarantee") == "backup-restore", result)
            return result
        result = approve(label, action, windows(destination), scoped=False, **request)
        require(result.get("ok") and result.get("outcome") == "ok" and result.get("stage") == "verified", result)
        verified, state = result["verification"], result["sourceState"]
        backup = result["sourceBackup"]
        require(verified["sourceObservation"] == "continuous" and verified["sessionPreserved"]
                and state["identity"] != backup["identity"] and state["sha256"] == backup["sha256"]
                and state["length"] == backup["length"], "Source identity or backup observation is missing.")
        require(verified["stepHashMatched"] and digest(destination) == result["staged"]["sha256"].lower(),
                "Published STEP hash mismatch.")
        return result

    def check_step(label):
        if args.case == "closed-step-ap214":
            with destination.open("rb") as stream:
                header = stream.read(65536).partition(b"ENDSEC;")[0]
            schema = re.search(rb"FILE_SCHEMA\s*\(\s*\(\s*'([^']+)'\s*\)\s*\)\s*;", header)
            require(schema and re.fullmatch(rb"AUTOMOTIVE_DESIGN(?:\s+\{[^}]+\})?", schema[1]),
                    "The exported STEP does not declare the AP214 automotive design schema.")
            record("fileSchema", schema[1].decode("ascii"))
        step_hash = record(label + "Sha256", digest(destination))
        step = record(label + "Geometry", measure_step(args, destination))
        if args.expected_volume_m3 is not None:
            require(isclose(step["volumeM3"], args.expected_volume_m3, rel_tol=args.relative_volume_tolerance),
                    "The STEP volume does not match the expected fixture volume.")
        return step_hash

    exported = export("export", "Create")
    step_hash = check_step("step")
    if args.case == "closed-step-overwrite":
        # Replace the verified output, restore its exact bytes from the backup, then remove it.
        replaced = export("replace", "Replace")
        require(replaced["originalBackup"]["sha256"].lower() == step_hash, "The replacement did not back up the first STEP.")
        replacement_hash = check_step("replacementStep")
        require(replacement_hash != step_hash, "The replacement STEP is byte-identical to the first export.")
        reverted = approve("undoReplace", "Restore", windows(destination), "sw_undo_change", scoped=False,
                           changeId=replaced["changeId"])
        require(reverted.get("ok") and reverted.get("outcome") == "restored" and not reverted.get("removesDestination")
                and digest(destination) == step_hash, reverted)
    restored = approve("undo", "Remove", windows(destination), "sw_undo_change", scoped=False,
                       changeId=exported["changeId"])
    require(restored.get("ok") and restored.get("outcome") == "restored" and not destination.exists(), restored)
    if not args.agent_v1:
        require(restored.get("removesDestination") and restored["originalBackup"]["sha256"].lower() == step_hash, restored)
    require(initial == inventory("finalInventory"), "The open document inventory changed.")
    if bystander:
        after = fixture("bystanderAfter", "inspectCoordinate", bystander, feature="SPEC/06 observation only")
        require(baseline == after, "The bystander identity, saved bytes, or geometry changed.")


def guided_loft(args, tool, fixture, inventory, approve, output, record):
    curves = ordered_curves(args.wing_fixture.resolve())
    curve_paths = record("curveInputs", [windows(path) for path in curves])
    initial = inventory("initialInventory")
    if args.reference_target:
        require(len(initial) == 1, "Expected the supplied reference as the only open document.")
        reference = fixture("selectedReference", "sampleOpen", args.reference_target)
    else:
        require(not initial, "Start empty to import the disposable reference, or name the open reference explicitly.")
        reference = fixture("importedReference", "importReference", windows(args.wing_fixture / "SD7037-Baseline.step"))
    document = reference["document"]
    require(document["dirty"] and document["visible"], "Expected a visible imported reference with unsaved work.")
    ref = document["documentRef"]
    baseline = fixture("referenceBefore", "sampleOpen", ref)
    initial = inventory("referenceBaselineInventory")

    def preserved(label):
        require(fixture(label, "sampleOpen", ref) == baseline, "The imported reference's identity or unsaved work changed.")

    create = dict(purpose="Create a disposable isolated study beside the original reference.",
                  effects="edits-open-document", newDocument="part")
    original = record("originalCreationAdmission", tool("sw_run_snippet", code=ORIGINAL_CREATION, **create))
    diagnostic = original.get("diagnostic", {})
    reason = diagnostic.get("failingPrerequisite", "")
    next_step = diagnostic.get("nextStep", "")
    require(not original.get("ok") and original.get("error", {}).get("code") == "preflight_failed"
            and original.get("actDispatched") is False and diagnostic.get("approvalCouldProceed") is False
            and diagnostic.get("revision") == args.revision
            and diagnostic.get("attemptedRoute") == "isolated-part-creation"
            and all(field in reason for field in ("agent-v1", "agent-managed", "sw_cleanup_change"))
            and all(field in next_step for field in ("agent-v1", "agent-managed")), original)
    require(initial == inventory("inventoryAfterOriginalReproduction"), "Legacy reproduction created an unexpected document.")
    capability = record("creationCapability", tool("sw_status")["writeCapabilities"]["isolatedPartCreation"])
    require(capability["state"] == "conditional" and capability["approvalPolicy"] == "none"
            and capability["recoveryGuarantee"] == "retain-artifacts"
            and "agent-v1" in capability["acceptedContracts"]
            and "agent-managed" in capability["agentV1RecoveryPolicies"], capability)

    resubmitted = record("resubmittedCreation", tool("sw_run_snippet", **agent_request(code=ORIGINAL_CREATION, **create)))
    require_success(resubmitted)
    require(resubmitted.get("recoveryGuarantee") == "retain-artifacts" and len(resubmitted["artifacts"]) == 1, resubmitted)
    study = resubmitted["document"]
    artifact = resubmitted["artifacts"][0]["artifactRef"]
    prior = resubmitted["changeId"]
    cleaned = approve("resubmittedCreationCleanup", "Close", study["title"], "sw_cleanup_change",
                      proof=(prior, artifact), changeId=prior, artifactRefs=[artifact])
    require_success(cleaned)
    require(initial == inventory("inventoryAfterResubmittedCreationCleanup"), cleaned)
    preserved("referenceAfterResubmittedCreationCleanup")

    declined = record("unavailableReversal", tool("sw_run_snippet", code=ORIGINAL_CREATION,
        writeContract="agent-v1", recoveryPolicy="verified-only", requestKey=uuid4().hex, **create))
    diagnostic = declined.get("diagnostic", {})
    require(not declined.get("ok") and declined.get("actDispatched") is False
            and diagnostic.get("revision") == args.revision and diagnostic.get("approvalCouldProceed") is False
            and diagnostic.get("attemptedRoute") == "isolated-part-creation"
            and "agent-managed" in diagnostic.get("failingPrerequisite", "") and diagnostic.get("nextStep"), declined)

    failed = record("forcedFailure", tool("sw_run_snippet", **agent_request(code=FORCED_FAILURE, **create)))
    require(not failed.get("ok") and failed.get("actDispatched") is True and failed.get("outcome") == "partial"
            and "SPEC/06 intentional post-creation failure" in json.dumps(failed.get("error")), failed)
    retained = {item["artifactRef"] for item in failed["retainedArtifacts"] if item["artifactRef"].startswith("artifact:")}
    require(len(retained) == 1, f"Expected exactly one owned retained study: {failed}")
    artifact = retained.pop()
    before_keys = {(entry["Path"], entry["Title"]) for entry in initial}
    surviving = [entry for entry in inventory("inventoryAfterFailure")
                 if (entry["Path"], entry["Title"]) not in before_keys]
    require(len(surviving) == 1 and not surviving[0]["Path"] and surviving[0]["Visible"], surviving)
    preserved("referenceAfterFailure")
    prior = failed["changeId"]
    cleaned = approve("cleanup", "Close", surviving[0]["Title"], "sw_cleanup_change", proof=(prior, artifact),
                      changeId=prior, artifactRefs=[artifact])
    require_success(cleaned)
    closed = cleaned["artifacts"]
    require(len(closed) == 1 and closed[0]["artifactRef"] == artifact and closed[0]["disposition"] == "closed"
            and closed[0]["document"]["title"] == surviving[0]["Title"] and not closed[0]["document"]["path"]
            and cleaned["checkpoint"]["copyPath"] and cleaned["checkpoint"]["sha256"], cleaned)
    require(initial == inventory("inventoryAfterCleanup") and not list(output.iterdir()),
            "Cleanup did not restore the reference-only inventory and empty output scope.")
    preserved("referenceAfterCleanup")

    created = record("createdLoft", tool("sw_run_snippet", deadline=monotonic() + 360, **agent_request(
        code=LOFT, params=dict(curves=curve_paths, feature=FEATURE), **create)))
    require_success(created)
    require(created["result"] == dict(feature=FEATURE, type="Blend", curves=43), created)
    study = created["document"]["documentRef"]
    live = fixture("studyBeforeSave", "sampleOpen", study)
    require(live["solidCount"] == 1 and live["sheetCount"] == 0 and live["volumeM3"] > 0, live)
    native = output / f"Wing-{output.name}.SLDPRT"
    native_win = windows(native)
    saved = approve("firstSave", "Save", native_win, **agent_request(**file_request(
        FIRST_SAVE, "Save the isolated SD7037 study as a native part.", study, native)))
    require_success(saved)
    require(saved["previousDocumentRef"] == study and saved["document"]["documentRef"] == saved["documentRef"]
            and saved["nativePath"].casefold() == native_win.casefold() and not saved["document"]["dirty"], saved)

    step = output / "step" / "Wing.step"
    step.parent.mkdir()
    export = approve("exportStudy", "Export", windows(step), **agent_request(**file_request(
        EXPORT, "Export the saved SD7037 native study as a separate STEP file.", native_win, step)))
    require_success(export)
    require(export["sourceState"]["sha256"] == saved["nativeSha256"] and export["verification"]["sourcePreserved"], export)
    closed_study = fixture("closedSavedStudy", "closeSavedStudy", native_win, sha256=saved["nativeSha256"])
    require(closed_study["closed"] == saved["documentRef"] and closed_study["diskSha256"] == saved["nativeSha256"], closed_study)
    reopened = fixture("reopenedNativeStudy", "inspectLoft", native_win, feature=FEATURE)
    require(reopened["feature"] == FEATURE and reopened["featureType"] == "Blend" and reopened["featureDataAvailable"]
            and reopened["diskSha256"] == saved["nativeSha256"], reopened)
    step_geometry_sample = record("reopenedStepGeometry", measure_step(args, step))
    require(record("studyStepSha256", digest(step)) == export["staged"]["sha256"].lower(), "Exported study STEP hash mismatch.")
    record("geometryTolerance", dict(relativeVolume=args.relative_volume_tolerance, absoluteBoundsM=args.bounds_tolerance_m))
    for geometry in (live, step_geometry_sample):
        require(geometry["solidCount"] == reopened["solidCount"] == 1 and geometry["sheetCount"] == reopened["sheetCount"] == 0
                and isclose(geometry["volumeM3"], reopened["volumeM3"], rel_tol=args.relative_volume_tolerance)
                and all(isclose(a, b, rel_tol=0, abs_tol=args.bounds_tolerance_m)
                        for a, b in zip(geometry["boundsM"], reopened["boundsM"], strict=True)),
                f"Live/native/STEP geometry differs outside the recorded tolerances: {geometry}, {reopened}")
    require(initial == inventory("finalInventory"), "The final inventory did not match the imported reference baseline.")
    preserved("referenceAfter")


def main():
    if len(sys.argv) == 3 and sys.argv[1] == "--measure-step":
        print(json.dumps(step_geometry(Path(sys.argv[2]))))
        return

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("case", choices=("closed-step", "closed-step-ap214", "closed-step-bystander", "closed-step-overwrite",
                                         "guided-loft", "approval-drift"))
    parser.add_argument("app", type=Path, help="Matching Debug Smoke bin directory as a WSL path")
    parser.add_argument("--shim-exe", type=Path, default=argparse.SUPPRESS,
                        help="Separate compatible Windows shim executable as a WSL path")
    parser.add_argument("pid", type=int, help="Licensed SolidWorks process ID")
    parser.add_argument("utc_start_ticks", type=int, help="Pinned process UTC start ticks")
    parser.add_argument("output", type=Path, help="Local NTFS output root as a WSL path. Each case gets a new subdirectory.")
    parser.add_argument("evidence", type=Path, help="New JSON evidence path")
    parser.add_argument("--revision", help="Exact SolidWorks revision, default 32.5.0 for STEP or 34.0.0 for loft")
    parser.add_argument("--source", type=Path, help="Closed standalone native export source as a WSL path")
    parser.add_argument("--bystander", type=Path,
                        help="Saved input for closed-step-bystander, or the sole open disposable coordinate fixture for approval-drift")
    parser.add_argument("--wing-fixture", type=Path, help="SD7037 folder containing original STEP, sidecar, and curves/")
    parser.add_argument("--reference-target", help="Exact already-open reference path, doc:title or documentRef")
    parser.add_argument("--agent-v1", action="store_true",
                        help="Submit closed STEP cases with writeContract agent-v1 and recoveryPolicy agent-managed")
    parser.add_argument("--ocp-python", help="Alternate Python with cadquery-ocp, as a WSL executable path. Accepts Windows python.exe.")
    parser.add_argument("--expected-volume-m3", type=float, help="Optional independent source volume for the closed STEP fixture")
    parser.add_argument("--relative-volume-tolerance", type=float, default=.005)
    parser.add_argument("--bounds-tolerance-m", type=float, default=.00025)
    parser.add_argument("--approval-helper", type=Path, default=SCRIPTS / "approve-dev-write.ps1",
                        help="Windows-local copy as a WSL path when UNC scripts are blocked")
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true",
                        help="Use the development approval helper's verified noninteractive fallback")
    args = parser.parse_args()
    if args.case == "guided-loft":
        if not args.wing_fixture or args.source or args.bystander or args.expected_volume_m3 is not None:
            parser.error("guided-loft requires --wing-fixture and uses --reference-target only for an existing import.")
        args.revision = args.revision or "34.0.0"
    elif args.case == "approval-drift":
        if args.source or args.wing_fixture or args.reference_target or args.expected_volume_m3 is not None:
            parser.error("approval-drift starts empty or with an explicitly named open --bystander coordinate fixture.")
        args.revision = args.revision or "34.0.0"
    else:
        if not args.source or bool(args.bystander) != (args.case == "closed-step-bystander") or args.wing_fixture or args.reference_target:
            parser.error("Closed STEP cases require --source. Supply --bystander only in closed-step-bystander.")
        args.revision = args.revision or "32.5.0"
    if args.agent_v1 and not args.case.startswith("closed-step"):
        parser.error("--agent-v1 applies only to the closed STEP cases.")
    numbers = [args.relative_volume_tolerance, args.bounds_tolerance_m]
    if args.expected_volume_m3 is not None:
        numbers.append(args.expected_volume_m3)
    if args.pid <= 0 or args.utc_start_ticks <= 0 or any(not isfinite(n) or n <= 0 for n in numbers):
        parser.error("Process identifiers, tolerances, and expected volume must be positive and finite.")

    evidence = dict(passed=False, case=args.case, pid=args.pid, utcStartTicks=args.utc_start_ticks, revision=args.revision)
    args.evidence.parent.mkdir(parents=True, exist_ok=True)
    with args.evidence.open("x", encoding="utf-8") as stream:
        try:
            run_case(args, evidence)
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
