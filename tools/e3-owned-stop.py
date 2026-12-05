#!/usr/bin/env python3
"""Exercise owned-document interruption using Windows Python and an empty disposable SolidWorks generation."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime
from hashlib import sha256
import json
import os
import re
from pathlib import Path
from runpy import run_path
from subprocess import PIPE, Popen
from types import SimpleNamespace
from threading import Event
from time import monotonic, sleep
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
CASES = (
    "cleanup_release_input", "cleanup_stop_now", "cleanup_stop_timeout",
    "cleanup_force_stop", "cleanup_force_stop_tray", "cleanup_kill_reported",
    "set_stop_now", "cleanup_stop_native_stage", "stage_hang_killed",
    "cleanup_release_during_backup", "cleanup_preflight_stop", "set_preflight_stop",
)
PREFLIGHT_STOP_CASES = {"cleanup_preflight_stop", "set_preflight_stop"}


SYNTHETIC_KILL_CASES = {
    "cleanup_stop_timeout", "cleanup_force_stop", "cleanup_force_stop_tray", "cleanup_kill_reported",
    "stage_hang_killed",
}

# A single rectangular extrusion using the same native sketch/extrude sequence as MeasurementFixtureJob.Extrude.
SAVE_SET_PART = """
var doc = ctx.Document;
var plane = (Feature)((PartDoc)doc).FeatureByName("Front Plane");
if (plane == null || !plane.Select2(false, 0))
    throw new InvalidOperationException("Could not select Front Plane.");
var sketches = doc.SketchManager;
using (Kit.Batch(doc))
{
    sketches.InsertSketch(true);
    var prior = sketches.AddToDB;
    try
    {
        sketches.AddToDB = true;
        var width = ctx.Params.GetNumber("width");
        if (sketches.CreateCornerRectangle(0, 0, 0, width, 0.02, 0) is not object[] { Length: 4 })
            throw new InvalidOperationException("Could not create the fixture rectangle.");
    }
    finally
    {
        sketches.AddToDB = prior;
        sketches.InsertSketch(true);
    }
    var sketch = (Feature)doc.FeatureByPositionReverse(0);
    if (sketch == null || sketch.GetTypeName2() != "ProfileFeature" || !sketch.Select2(false, 0))
        throw new InvalidOperationException("Could not select the fixture sketch.");
    var extrusion = doc.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.01, 0,
        false, false, false, false, 0, 0, false, false, false, false, false, true, true, 0, 0, false);
    if (extrusion == null)
        throw new InvalidOperationException("Could not extrude the fixture solid.");
    doc.ClearSelection2(true);
}
if (((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false) is not object[] { Length: 1 })
    throw new InvalidOperationException("The rectangular fixture must contain one solid body.");
ctx.SetResult(true);
"""


def await_confirmation(folder, call, tool_name, pid, previous, deadline):
    """Find the new change, allowing the pinned gear preflight's full discovery window."""
    while monotonic() < deadline:
        submitted = call.result() if call.done() else None
        if submitted is not None and not submitted.get("pending"):
            raise RuntimeError(f"The request ended before confirmation: {submitted}")

        matching = []
        for path in folder.glob("c_*.json"):
            if path.stem in previous:
                continue
            try:
                record = json.loads(path.read_text(encoding="utf-8-sig"))
            except (FileNotFoundError, PermissionError, json.JSONDecodeError):
                continue
            if (record["id"] == path.stem and record["tool"] == tool_name and record["instance"]["pid"] == pid and
                    record["stages"][-1]["stage"] == "confirming" and
                    (submitted is None or submitted.get("changeId") in (None, record["id"]))):
                matching.append(record["id"])
        if len(matching) > 1:
            raise RuntimeError("More than one new matching confirmation is pending.")
        if matching:
            return matching[0]
        sleep(min(.15, max(0, deadline - monotonic())))
    raise TimeoutError("The exact approval did not appear within the preflight discovery window.")


def verify_receipt_replay(immediate, replay):
    for field in ("changeId", "outcome", "stage", "planHash", "error", "actDispatched",
                  "workerTerminated", "inputHeldAtKill", "solidWorksExited", "verifiedClosedArtifacts",
                  "cleanupTimings", "ownedArtifactReconciliation", "cleanupInterruptedArtifacts"):
        if immediate.get(field) != replay.get(field):
            raise ValueError(f"Immediate and durable receipts differ at {field}.")


def verify_worker_loss(receipt, artifacts, *, cancellation_requested):
    """Validate both the agent hand-off and the evidence of document survival at kill time."""
    reconciliation = receipt.get("ownedArtifactReconciliation") or {}
    rows = reconciliation.get("ownershipProofLost")
    protected = receipt.get("inputHeldAtKill")
    if (reconciliation.get("inventorySource") != "act" or not isinstance(rows, list) or
            receipt.get("workerTerminated") is not True or receipt.get("solidWorksExited") is not False or
            not isinstance(protected, bool)):
        raise ValueError(f"The worker loss lacks current ownership inventory or termination evidence: {receipt}")
    if cancellation_requested and protected:
        raise ValueError("The receipt relied on an input hold after requesting cooperative cancellation.")
    expected = {(item["artifactRef"], item["changeId"], item["document"]["title"]) for item in artifacts}
    actual = {(row.get("artifactRef"), row.get("changeId"), row.get("title")) for row in rows}
    if len(rows) != len(expected) or actual != expected:
        raise ValueError(f"The ownership reconciliation omits or duplicates a lost artifact: {rows}")
    proof_readable = receipt.get("cleanupTimings", {}).get("act", {}).get("ownershipProofReadable")
    state = "left-open" if protected and proof_readable is not False else "open-state-unconfirmed"
    for row in rows:
        if (row.get("disposition") != state or row.get("lastVerifiedOpen") is not True or
                row.get("agentDisposition") != "left-to-user"):
            raise ValueError(f"The pre-mutation interruption has incorrect open-state or hand-off evidence: {row}")
    return {"inputHeldAtKill": protected, "receiptOpenState": state, "agentDisposition": "left-to-user"}


def verify_preflight_stop(receipt, ledger, marker, artifacts, mode, worker_generation):
    change = ledger["id"]
    queue = ledger["queueJobs"]
    public = receipt["queueReceipt"]["jobs"]
    stages = [row["stage"] for row in ledger["stages"]]
    if (receipt.get("ok") is not False or receipt.get("stage") != "preflight" or
            receipt.get("actDispatched") is not False or receipt.get("changeId") != change or
            receipt.get("error", {}).get("code") != "cancelled" or ledger.get("approval") is not None or
            stages != ["queued", "preflight", "done"] or len(queue) != 1 or len(public) != 1 or
            any(row["changeStage"] != "preflight" or row["jobId"] != marker["jobId"] or
                row["workerDispatched"] is not True for row in (queue[0], public[0]))):
        raise ValueError("The interrupted operation did not terminate at the exact dispatched preflight without approval.")
    reconciliation = receipt.get("ownedArtifactReconciliation")
    if mode == "cooperative":
        if receipt.get("workerTerminated") is True or reconciliation:
            raise ValueError("Cooperative Stop now terminated a worker or lost ownership proof.")
        return
    expected = {(item["artifactRef"], item["changeId"], item["document"]["title"]) for item in artifacts}
    source = "generation" if marker["stage"] == "setup" else "preflight"
    rows = (reconciliation or {}).get("ownershipProofLost", [])
    if (receipt.get("workerTerminated") is not True or receipt.get("solidWorksExited") is not False or
            receipt.get("inputHeldAtKill") is not False or
            (reconciliation or {}).get("inventorySource") != source or len(rows) != len(expected) or
            {(row.get("artifactRef"), row.get("changeId"), row.get("title")) for row in rows} != expected or
            any(row.get("agentDisposition") != "left-to-user" or
                row.get("disposition") != "open-state-unconfirmed" for row in rows)):
        raise ValueError("Hard preflight stop did not reconcile all exact artifacts without claiming later open state.")
    return worker_generation


def verify_hang_marker(marker, cad_pid, cad_start_ticks, worker_pid, change):
    ticks = run_path(str(TOOLS / "e3-gear-spline-save-set.py"))["utc_start_ticks"]
    instance = marker["instance"]
    if (marker["changeId"] != change or marker["workerPid"] != worker_pid or type(instance["pid"]) is not int or
            instance["pid"] != cad_pid or ticks(instance["start"]) != cad_start_ticks):
        raise ValueError("The stage marker does not bind the exact CAD and worker generations.")


def verify_hang_inventory(journals, artifacts):
    expected = {row["artifactRef"]: row for row in artifacts}
    preflight, act = (journals[phase]["ownershipInventory"] for phase in ("preflight", "act"))
    if (len(expected) != len(artifacts) or not preflight["workerGeneration"] or
            preflight["workerGeneration"] != act["workerGeneration"] or
            any(len(inv["artifacts"]) != len(artifacts) or
                {row["artifactRef"]: row for row in inv["artifacts"]} != expected for inv in (preflight, act)) or
            journals["act"]["closedArtifacts"]):
        raise ValueError("The raw hang inventories do not bind the exact unchanged originating artifact tuples.")


def verify_hang_guard(timing, act, durable_act, marker, observed_ms, artifact, captured):
    from math import ceil, isfinite
    rows = timing["guardStages"]
    stage = {key: marker[key] for key in ("stage", "sequence", "allowanceMs", "memberRef")}
    maximum = min(600_000, ceil(16 * captured["milliseconds"] + 30_000))
    # The durable QueueJobReceipt serializer carries the ActiveOwnedStage record's Name property.
    persisted_guard = durable_act.get("hangGuard")
    if persisted_guard is not None and set(persisted_guard) == {"name", "sequence", "allowanceMs", "memberRef"}:
        persisted_guard = {("stage" if key == "name" else key): value for key, value in persisted_guard.items()}
    if not rows or timing["complete"] is not False or timing.get("activeGuardStage") != stage or rows[-1] != stage or (
            marker["jobId"] != act["jobId"] or act["jobId"] != durable_act["jobId"] or
            act.get("hangGuard") != stage or persisted_guard != stage or
            captured["artifact"] != artifact or stage["memberRef"] != artifact["artifactRef"] or
            stage["stage"] != "backup" or stage["allowanceMs"] != maximum or
            any("milliseconds" not in row for row in rows[:-1]) or not isfinite(observed_ms) or
            not maximum - 1500 <= observed_ms <= maximum + 20_000):
        raise ValueError("The timeout did not bind a single acknowledged unfinished backup at its priced stage allowance.")
    return stage


def verify_interrupted_cleanup(receipt, artifact, backup_root, reason, timed_stage, *, controlled, checkpoint_required=True):
    """Check the exact artifact and the recovery copy the worker proved before interruption."""
    rows = receipt.get("cleanupInterruptedArtifacts")
    if not isinstance(rows, list) or len(rows) != 1:
        raise ValueError("The receipt must contain one cleanupInterruptedArtifacts entry.")
    row = rows[0]
    document = artifact["document"]
    if (row["artifactRef"] != artifact["artifactRef"] or row["documentRef"] != document["documentRef"] or
            row["disposition"] != "not-closed" or row["reason"] != reason):
        raise ValueError(f"The interruption receipt does not identify the retained document and reason: {row}")
    checked_stage, last_observed = row.get("stage"), row.get("lastObservedStage")
    if controlled:
        if checked_stage != timed_stage or last_observed is not None:
            raise ValueError(f"The receipt did not name the exact checked pre-close stage: {row}")
    elif checked_stage is None:
        observed_sites = {item["callSite"].removeprefix(artifact["artifactRef"] + ".")
                          for item in receipt["cleanupTimings"]["act"]["entries"]}
        if (not isinstance(last_observed, str) or not last_observed.startswith("beforeClose.") or
                last_observed not in observed_sites):
            raise ValueError(f"The receipt did not identify the last observed pre-close stage: {row}")
    elif not checked_stage.startswith("beforeClose.") or last_observed is not None:
        raise ValueError(f"The receipt did not distinguish a checked stage from observation: {row}")

    live_open_verified = row.get("liveOpenVerified")
    if type(live_open_verified) is not bool or (reason == "input-released" and live_open_verified):
        raise ValueError("The receipt overstates live open proof after releasing input.")

    checkpoint = row.get("checkpoint")
    if not checkpoint_required:
        if checkpoint is not None or receipt.get("verifiedClosedArtifacts") or any(
                finding["kind"] == "cleanupCheckpointVerified" for finding in receipt.get("findings", [])):
            raise ValueError("Release before native checkpoint dispatch claimed a verified backup or closure.")
        return row
    if not isinstance(checkpoint, dict) or checkpoint.get("artifactRef") != artifact["artifactRef"]:
        raise ValueError("The receipt did not name the verified backup for the exact artifact.")
    checkpoint_id = checkpoint["checkpointId"]
    if not re.fullmatch(r"checkpoint-[a-f0-9]{32}", checkpoint_id):
        raise ValueError("The recovery checkpoint ID is invalid.")
    folder = backup_root.resolve() / checkpoint_id
    expected_copy = folder / (checkpoint_id + ".sldprt")
    expected_manifest = folder / "checkpoint.json"
    copy = Path(checkpoint["copyPath"]).resolve()
    manifest = Path(checkpoint["manifestPath"]).resolve()
    if copy != expected_copy or manifest != expected_manifest or not copy.is_file() or not manifest.is_file():
        raise ValueError("The retained checkpoint files do not match the pinned private backup paths.")
    proof = json.loads(manifest.read_text(encoding="utf-8-sig"))
    digest = checkpoint["sha256"]
    if (not re.fullmatch(r"[A-Fa-f0-9]{64}", digest) or proof.get("sha256") != digest or
            proof.get("artifactRef") != artifact["artifactRef"] or proof.get("document") != document or
            proof.get("checkpointId") != checkpoint_id or Path(proof["copyPath"]).resolve() != copy):
        raise ValueError("The recovery digest, document identity, or path differs from its verified manifest.")
    return row


def matches_saved_set_survivor(inventory, expected_path, saved, independently_observed):
    if len(inventory) != 1:
        return False
    [document] = inventory
    native = saved["nativeFile"]
    return (bool(document["Path"]) and document["Path"].casefold() == str(expected_path).casefold()
            and document["Type"] == "Part" and document["Dirty"] is False and document["Visible"] is True
            and document["ActiveConfiguration"] == saved["document"]["configuration"]
            and expected_path.lstat().st_size == native["length"]
            and independently_observed == native
            and saved["nativeSha256"].casefold() == native["sha256"].casefold())


def qualify(args, evidence):
    common = run_path(str(TOOLS / "e3-assembly-save-set.py"))
    powershell, require, read_json = (common[name] for name in ("powershell", "require", "read_json"))
    launch = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    test_command = run_path(str(TOOLS / "e3-service-grants.py"))["test_command"]
    public = run_path(str(TOOLS / "e3-live-service-proof.py"))
    sid = powershell("-Command", "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value")
    pipe = rf"\\.\pipe\SwAgent-{sid}-{evidence['instance']}"
    instance = evidence["instance"]
    manifest = read_json(args.private_manifest) if args.private_manifest else None
    if manifest:
        require(manifest["CadPid"] == args.pid and int(manifest["CadStartTicks"]) == args.utc_start_ticks and
                manifest["CadRevision"] == args.revision and manifest["Instance"] == instance and
                Path(manifest["Shim"]).parent.resolve() == args.app.resolve() and
                manifest["Desktop"].rsplit(chr(92), 1)[-1] != manifest["InputDesktop"], "Wrong private run manifest.")
        root = Path(manifest["DataRoot"])
        require(root.name == f"SwAgentData-{instance}" and root.is_dir(), "Wrong private data root.")
        os.environ.update(USERPROFILE=str(root.parent.parent.parent), LOCALAPPDATA=str(root.parent),
                          APPDATA=str(root.parent.parent / "Roaming"), TEMP=str(Path(manifest["Run"]) / "temp"),
                          TMP=str(Path(manifest["Run"]) / "temp"))
    else:
        root = Path(powershell("-Command", "[Environment]::GetFolderPath('LocalApplicationData')"))
        root /= f"SwAgentData-{instance}"
        require(not root.exists(), f"Acceptance data root already exists: {root}")
    gate_folder = root / "owned-stop-acceptance"
    pin = f"{args.pid}@{args.utc_start_ticks}"
    evidence["dataRoot"] = str(root)
    output = Path(manifest["Run"]) / "stop-acceptance" if manifest else Path(r"C:\SwAgentSpikes") / f"{instance}-output"
    output.mkdir(exist_ok=False)
    evidence["output"] = str(output)

    bridge_environment = os.environ | {"SW_AGENT_TEST_OWNED_STOP": pin}
    if args.case == "stage_hang_killed":
        bridge_environment.pop("SWAGENT_MEASURE_GEAR_CLEANUP", None)
    if args.case in ("cleanup_stop_timeout", "cleanup_force_stop", "cleanup_force_stop_tray"):
        # Keep the independent hard deadline from racing the cooperative wait under test.
        bridge_environment["SWAGENT_MEASURE_GEAR_CLEANUP"] = "1"
    with ExitStack() as stack:
        if manifest:
            bridge = SimpleNamespace(pid=manifest["BridgePid"])
        else:
            bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--sw-pid", str(args.pid),
                            "--test-allow", pin, "--test-commands", "--test-jobs", "--test-approve-writes"],
                           stdin=PIPE, env=bridge_environment)
            stack.callback(launch["stop"], bridge, instance)
        owner_rpc, owner = launch["open_shim"](args, stack, instance, monotonic() + 30, client_name="Owned stop acceptance")
        other_rpc, other = launch["open_shim"](args, stack, instance, monotonic() + 30, client_name="Other artifact owner")
        gear = run_path(str(args.gear_harness)) if args.gear_harness else None

        def ready(limit):
            while monotonic() < limit:
                status = owner("sw_status", deadline=limit)
                if status.get("state") == "ready" and status.get("connection") == "attached":
                    attached = status["solidWorks"]
                    require(attached["pid"] == args.pid and attached["revision"] == args.revision, attached)
                    require(read_json(root / "status.json")["bridge"]["pid"] == bridge.pid, status)
                    return attached
                sleep(.3)
            raise TimeoutError("The bridge did not attach to the pinned SolidWorks generation.")

        def inventory():
            result = owner("sw_query", code="OpenDocuments()")
            require(result.get("ok"), result)
            return result["value"]

        def worker():
            command = (
                f"Get-CimInstance Win32_Process -Filter 'ParentProcessId={bridge.pid}' | "
                "Where-Object Name -eq 'SwAgent.Host.exe' | ForEach-Object { "
                "[PSCustomObject]@{ pid=$_.ProcessId; started=$_.CreationDate.ToUniversalTime().Ticks } | "
                "ConvertTo-Json -Compress }"
            )
            result = powershell("-Command", command)
            require(result, "No worker belongs to the isolated bridge.")
            return json.loads(result)

        def create(tool, rpc, index):
            if gear and args.case != "set_stop_now":
                folder = output / ("gear-" + uuid4().hex[:12])
                folder.mkdir()
                key = "owned-stop-" + uuid4().hex
                if args.fixture == "spur-shifted-original":
                    fixture, variant, expected_teeth = "spur_shifted", "original", 14
                    script, entry, stage_args = gear["PARTS"], "build", ["--stage", "build"]
                else:
                    fixture, variant, expected_teeth = "bevel", "edited", 35
                    script, entry, stage_args = gear["ISOLATED"], "isolated", []
                require(gear["stage"](rpc, folder, instance, fixture, script, ["--request-key", key, *stage_args]) == 0,
                        f"Pinned {expected_teeth}-tooth {fixture} creation failed. See {folder}.")
                stem = folder / f"{fixture}-{key}"
                created = read_json(Path(f"{stem}.{entry}.receipt.json"))["outcome"]
                teeth = gear["verify_created"](stem, fixture, variant, created, args.revision)
                require(teeth == expected_teeth, f"Unexpected tooth count for {fixture}: {teeth}")
                evidence.setdefault("verifiedGearFixtures", []).append(
                    {"folder": str(folder), "fixture": fixture, "variant": variant,
                     "teeth": teeth, "changeId": created["changeId"]})
            else:
                if args.case == "set_stop_now":
                    code, params = SAVE_SET_PART, {"width": .03 + index * .01}
                else:
                    code, params = args.part_code.read_text(encoding="utf-8-sig"), read_json(args.part_params)
                created = tool("sw_run_snippet", purpose="Create an exact disposable owned-stop fixture",
                               targets=[], writeContract="agent-v1", recoveryPolicy="agent-managed",
                               effects="edits-open-document", newDocument="part", code=code, params=params,
                               batch=args.case == "set_stop_now", deadline=monotonic() + 180, requestKey=uuid4().hex)
                if args.case == "set_stop_now":
                    require(created.get("result") is True, f"The fixture did not return one solid: {created}")
            require(created.get("ok"), created)
            [artifact] = created.get("artifacts") or created.get("retainedArtifacts")
            require(artifact["changeId"] == created["changeId"] and not artifact["document"]["path"], created)
            return artifact

        def private_powershell(label, script, *words):
            if not gear:
                return json.loads(powershell("-File", str(script), *words))
            output_file = output / f"{label}-output.json"
            quote = gear["ps_literal"]
            arguments = " ".join(word if word.startswith("-") and word[1:].isalpha() else quote(word)
                                 for word in words)
            statement = f"& {quote(script)} {arguments} | Set-Content -Encoding UTF8 -LiteralPath {quote(output_file)}"
            require(gear["private_powershell"](args.private_manifest, output, label, statement) == 0,
                    f"Private PowerShell failed; see {output / (label + '.err')}.")
            return read_json(output_file)

        def full_result(receipt):
            if "fullResultPath" not in receipt:
                return receipt
            path = Path(receipt["fullResultPath"]).resolve()
            require(path.parent == (root / "results").resolve() and path.suffix == ".json",
                    "The complete receipt is outside the private results directory.")
            return read_json(path)

        def read_native_file(label, path, role, change, digest):
            deadline = monotonic() + 40
            result = owner("test_job", what="phaseEFixture", timeoutSeconds=30, deadline=deadline,
                args=dict(action="readOwnedStopNativeFile", role=role, changeId=change, sha256=digest,
                          pid=args.pid, ticks=str(args.utc_start_ticks), path=str(path)))
            while result.get("pending") and monotonic() < deadline:
                result = owner("sw_change", id=result["id"], waitSeconds=5, deadline=deadline)
            result = full_result(result)
            evidence[label] = result
            value = result.get("value") or {}
            require(result.get("ok") is True and value["path"].casefold() == str(path).casefold(),
                    "The worker could not independently fingerprint the declared native file.")
            return value["fingerprint"]

        def control(action, change):
            return ["-File", str(TOOLS / "invoke-dev-owned-stop.ps1"), "-Action", action, "-Instance", instance,
                    "-BridgePid", str(bridge.pid), "-CadPid", str(args.pid), "-CadStartTicks", str(args.utc_start_ticks),
                    "-ChangeId", change]

        def press(action, change, wait_seconds=260, *, preflight_job=None):
            if args.external_uia and action != "ForceTray":
                _, script, *words = control(action, change)
                return private_powershell(f"{change}-{action}", script, *words, "-WaitForStageSeconds", str(wait_seconds))
            entered = gate_folder / ((preflight_job or change) + ".entered")
            deadline = monotonic() + wait_seconds
            last = None
            while monotonic() < deadline:
                if entered.is_file():
                    status = read_json(root / "status.json")
                    job = (status.get("running") or {}).get("id")
                    if (status["bridge"]["pid"] == bridge.pid and status["solidWorks"]["pid"] == args.pid and job and
                            (preflight_job is None or job == preflight_job) and
                            (status.get("writeChange") or {}).get("changeId") == change):
                        last = test_command(pipe, f"owned-stop-control {action} {change} {job}", public)
                        if last.get("ok"):
                            result = json.loads(last["message"])
                            if action == "Release":
                                # The notification dismisses when the worker acknowledges input release.
                                released = monotonic() + 5
                                while monotonic() < released:
                                    response = test_command(pipe, f"owned-stop-control ReleaseStatus {change} {job}", public)
                                    if response.get("ok"):
                                        return result
                                    sleep(.025)
                                raise RuntimeError("The live hold did not acknowledge Release input.")
                            return result
                        if args.case == "cleanup_stop_native_stage":
                            break
                sleep(.015)
            raise RuntimeError(f"Could not invoke the actual {action} control for {change}: {last}")

        def await_receipt(tool, first, change, limit):
            receipt = first
            while receipt.get("pending") and monotonic() < limit:
                receipt = tool("sw_change", id=change, waitSeconds=5, deadline=limit)
            require(receipt.get("changeId") == change and not receipt.get("pending"), receipt)
            return receipt

        def await_cancel_sent(job_id, limit):
            marker = f"[{bridge.pid}] job.cancelSent {job_id}: cooperative Stop now"
            while monotonic() < limit:
                matches = [line for log in (root / "logs").glob("bridge-*.log")
                           for line in log.read_text(encoding="utf-8-sig").splitlines()
                           if line.partition(" ")[2] == marker]
                if matches:
                    require(len(matches) == 1, matches)
                    return matches[0]
                sleep(.05)
            raise TimeoutError(f"The bridge did not dispatch cooperative cancellation for {job_id}.")

        def await_hang_gate(change, deadline, stop):
            marker = gate_folder / (change + ".stage.json")
            entered = gate_folder / (change + ".entered")
            while monotonic() < deadline and not stop.is_set():
                if marker.is_file() and entered.is_file():
                    stage_marker = read_json(marker)
                    verify_hang_marker(stage_marker, args.pid, args.utc_start_ticks, original_worker["pid"], change)
                    return stage_marker, monotonic()
                sleep(.05)
            raise TimeoutError("The isolated worker did not report its acknowledged hang stage.")

        def execute(label, tool, tool_name, fields, destination, artifact=None, gate=None, action=None):
            started = monotonic()
            limit = started + 740
            changes = root / "changes"
            previous = {path.stem for path in changes.glob("c_*.json")}
            with ThreadPoolExecutor(max_workers=2) as pool:
                call = pool.submit(tool, tool_name, deadline=limit, **fields)
                change = await_confirmation(changes, call, tool_name, args.pid, previous, started + 615)
                evidence[label + "Change"] = change
                release = gate_folder / (change + ".continue")
                if gate:
                    gate_folder.mkdir(exist_ok=True)
                    (gate_folder / (change + ".arm")).write_text("\n".join(gate) + "\n", encoding="ascii")
                input_task = pool.submit(press, action, change) if action else None
                hang_stop = Event()
                hang_task = pool.submit(await_hang_gate, change, limit, hang_stop) if args.case == "stage_hang_killed" and gate else None
                close_args = ["-DocumentKind", "part", "-PriorChangeId", artifact["changeId"],
                              "-PriorProof", artifact["artifactRef"]] if artifact else []
                try:
                    approval = private_powershell(label + "-approval", TOOLS / "approve-dev-write.ps1",
                        "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                        "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                        "-Action", "Close" if artifact else "Save", "-Destination", destination,
                        "-AsJson", "-AllowUnavailableInputDesktop", *close_args)
                    require(approval["bridgePid"] == bridge.pid and approval["changeId"] == change,
                            "The real review was invoked on another bridge or change.")
                    evidence[label + "Approval"] = approval
                    if input_task:
                        pressed = evidence[label + "Input"] = input_task.result(timeout=265)
                        if action == "Release":
                            release.touch()
                        if gate and gate[1] == "simulated-native" and action == "Stop":
                            evidence[label + "CancelSent"] = await_cancel_sent(pressed["jobId"], monotonic() + 8)
                        if args.case in ("cleanup_force_stop", "cleanup_force_stop_tray"):
                            if args.case == "cleanup_force_stop":
                                force = press("ForceNotification", change, wait_seconds=10)
                                require(force["jobId"] == pressed["jobId"], force)
                                evidence[label + "Force"] = force
                            confirmed = press("ConfirmForce", change, wait_seconds=10)
                            require(confirmed["jobId"] == pressed["jobId"], confirmed)
                            evidence[label + "ForceConfirmation"] = confirmed
                    first = call.result(timeout=max(1, limit - monotonic()))
                    result = evidence[label] = full_result(await_receipt(tool, first, change, limit))
                    if hang_task:
                        observed = monotonic()
                        marker, entered = hang_task.result(timeout=2)
                        evidence["hangMarker"] = marker
                        evidence["hangObservedMs"] = (observed - entered) * 1000
                    direct = full_result(tool("sw_change", id=change))
                    verify_receipt_replay(result, direct)
                    if gate:
                        require((gate_folder / (change + ".entered")).is_file(),
                                "The controlled stage never opened.")
                    evidence[label + "Reconciled"] = direct
                    if gate and gate[1] == "observe":
                        finished = gate_folder / (change + ".finished")
                        invoked = datetime.fromisoformat(evidence[label + "Input"]["invokedAt"]).timestamp()
                        if finished.is_file():
                            evidence["nativeTimedStageFinishedAfterInvocation"] = finished.stat().st_mtime > invoked
                    if args.case in ("cleanup_stop_timeout", "cleanup_force_stop", "cleanup_force_stop_tray"):
                        pressed_at = evidence.get(label + "ForceConfirmation", evidence[label + "Input"])["invokedAt"]
                        evidence["secondsToReceipt"] = (
                            datetime.now().astimezone() - datetime.fromisoformat(pressed_at)
                        ).total_seconds()
                    require(not result.get("ok") or result["planHash"] == approval["planHash"], result)
                    return result
                finally:
                    hang_stop.set()
                    if gate:
                        release.touch()

        def stop_preflight(artifacts, save_members):
            mode = args.preflight_stop_mode
            stage = "setup" if mode == "force" else "inspectMember"
            transport = "cooperative" if mode == "cooperative" else "simulated-native"
            is_save = args.case == "set_preflight_stop"
            tool_name = "sw_run_snippet" if is_save else "sw_cleanup_change"
            gate_folder.mkdir(exist_ok=True)
            role = "save-set" if is_save else "cleanup"
            arm = gate_folder / f"preflight-{role}.arm"
            with arm.open("x", encoding="ascii") as stream:
                stream.write(f"r3.{stage}\n{transport}\n")
            if is_save:
                save_root = Path(r"C:\SwAgentSpikes")
                require(save_root.resolve(strict=True) == save_root, "The disposable output root is redirected.")
                target = save_root / f"{instance}-preflight-set-output"
                target.mkdir(exist_ok=False)
                runner = run_path(str(TOOLS / "e3-gear-spline-save-set.py"))
                fields = runner["save_set_request"](target, save_members, ["First.sldprt", "Second.sldprt"])
                fields["requestKey"] = uuid4().hex
            else:
                first = artifacts[0]
                fields = dict(changeId=first["changeId"], artifactRefs=[first["artifactRef"]])
            changes = root / "changes"
            previous = {path.stem for path in changes.glob("c_*.json")}
            prior_generation = owner("sw_status")["writeCapabilities"]["workerGeneration"]
            limit = monotonic() + 180
            marker = change = None
            with ThreadPoolExecutor(max_workers=1) as pool:
                call = pool.submit(owner, tool_name, deadline=limit, **fields)
                try:
                    while monotonic() < limit:
                        if call.done() and not call.result().get("pending"):
                            raise RuntimeError(f"The request ended before the preflight control: {call.result()}")
                        for path in changes.glob("c_*.json"):
                            if path.stem in previous:
                                continue
                            ledger = read_json(path)
                            if ledger["tool"] != tool_name or ledger["instance"]["pid"] != args.pid:
                                continue
                            jobs = [row for row in ledger.get("queueJobs") or [] if row["changeStage"] == "preflight"]
                            if len(jobs) != 1:
                                continue
                            job = jobs[0]["jobId"]
                            marked = gate_folder / (job + ".stage.json")
                            entered = gate_folder / (job + ".entered")
                            if marked.is_file() and entered.is_file():
                                marker, change = read_json(marked), ledger["id"]
                                break
                        if marker is not None:
                            break
                        sleep(.05)
                    require(marker is not None and marker["jobId"] == job and marker["stage"] == stage,
                            "The acknowledged preflight gate did not bind its exact queued worker job.")
                    verify_hang_marker(marker, args.pid, args.utc_start_ticks, original_worker["pid"], None)
                    evidence["preflightStage"] = marker
                    pressed = evidence["preflightStop"] = press("StopTray", change, preflight_job=job)
                    require(pressed["jobId"] == job, pressed)
                    evidence["preflightCancelSent"] = await_cancel_sent(job, monotonic() + 8)
                    if mode == "force":
                        force = evidence["preflightForce"] = press("ForceTray", change, preflight_job=job)
                        confirmed = evidence["preflightForceConfirmation"] = press("ConfirmForce", change, preflight_job=job)
                        require(force["jobId"] == confirmed["jobId"] == job, (force, confirmed))
                    first_result = call.result(timeout=max(1, limit - monotonic()))
                    outcome = evidence["preflightReceipt"] = full_result(await_receipt(owner, first_result, change, limit))
                    replay = evidence["preflightReplay"] = full_result(owner("sw_change", id=change))
                    verify_receipt_replay(outcome, replay)
                    ledger = evidence["preflightLedger"] = read_json(changes / (change + ".json"))
                    inventory_generation = verify_preflight_stop(replay, ledger, marker, artifacts, mode, prior_generation)
                    if inventory_generation:
                        if stage == "setup":
                            digest = sha256(inventory_generation.encode("utf-8")).hexdigest().upper()
                            leaf = digest + "-owned-generation.json"
                        else:
                            leaf = job + "-owned-inventory.json"
                        inventory_raw = evidence["preflightRawInventory"] = read_json(root / "results" / leaf)
                        by_ref = {row["artifactRef"]: row for row in inventory_raw["artifacts"]}
                        require(inventory_raw["workerGeneration"] == inventory_generation and
                                len(by_ref) == len(inventory_raw["artifacts"]) == len(artifacts) and
                                by_ref == {item["artifactRef"]: item for item in artifacts},
                                "The raw preflight fallback inventory did not bind every original ownership tuple.")
                        if stage == "setup":
                            old_cad = inventory_raw["instance"]
                            ticks = run_path(str(TOOLS / "e3-gear-spline-save-set.py"))["utc_start_ticks"]
                            require(old_cad["pid"] == args.pid and ticks(old_cad["start"]) == args.utc_start_ticks,
                                    "The raw fallback inventory did not bind the exact old CAD generation.")
                    seconds = (datetime.now().astimezone() - datetime.fromisoformat(pressed["invokedAt"])).total_seconds()
                    evidence["preflightSecondsAfterStop"] = seconds
                    require(mode != "timeout" or 29 <= seconds <= 50, "Stop now did not wait for its cooperative timeout.")
                    require(mode != "force" or seconds < 30, "Force stop fell through to the cooperative timeout.")
                    require(not is_save or not any(target.iterdir()), "Interrupted read-only preflight published a file.")
                finally:
                    if marker:
                        (gate_folder / (marker["jobId"] + ".continue")).touch()
                    arm.unlink(missing_ok=True)
            if mode == "cooperative":
                require(worker() == original_worker and inventory() == before, "Cooperative Stop changed native inventory.")
                for artifact in artifacts:
                    result = (owner if artifact != artifacts[-1] else other)(
                        "sw_describe_document", target=artifact["document"]["documentRef"])
                    require(result.get("ok") and not result["path"] and result["dirty"],
                            "The original owned document reference stopped resolving.")
                if is_save:
                    paths = [target / name for name in fields["params"]["fileNames"]]
                    retry = execute("preflightApprovedRetry", owner, tool_name,
                                    dict(fields, requestKey=uuid4().hex), str(paths[0]))
                    require(retry.get("ok") and retry["stage"] == "verified",
                            "The original owner could not exercise the retained first-save proofs.")
                    runner["assert_save_set_files"](retry, save_members, paths, len(save_members))
                else:
                    retry = cleanup("preflightApprovedRetry", owner, artifacts[0])
                    require(retry.get("ok") and retry["stage"] == "verified" and
                            [(row["artifactRef"], row["disposition"]) for row in retry["artifacts"]] ==
                            [(artifacts[0]["artifactRef"], "closed")],
                            "The original owner could not exercise retained cleanup proof for the exact part.")
                require(worker() == original_worker, "Successful ownership retry changed worker generation.")
                surviving = other("sw_describe_document", target=artifacts[-1]["document"]["documentRef"])
                require(surviving.get("ok") and not surviving["path"] and surviving["dirty"],
                        "The separate owner bystander was not preserved by the approved retry.")
            else:
                attachment = evidence["attachmentAfter"] = ready(monotonic() + 80)
                restarted = evidence["workerAfter"] = worker()
                require(attachment == evidence["attachment"] and restarted != original_worker,
                        "The worker did not restart against the original disposable CAD.")
                require({(row["Title"], row["Path"], row["Dirty"]) for row in inventory()} ==
                        {(row["Title"], row["Path"], row["Dirty"]) for row in before},
                        "The replacement worker observed an unexpected disposable document inventory.")
                for artifact in artifacts:
                    stale = (owner if artifact != artifacts[-1] else other)(
                        "sw_cleanup_change", changeId=artifact["changeId"], artifactRefs=[artifact["artifactRef"]])
                    require(stale.get("ok") is False and stale.get("actDispatched") is not True and
                            stale.get("stage") == "preflight", "Stale ownership was usable on the replacement worker.")

        def cleanup(label, tool, artifact, gate=None, action=None):
            return execute(label, tool, "sw_cleanup_change",
                           {"changeId": artifact["changeId"], "artifactRefs": [artifact["artifactRef"]]},
                           artifact["document"]["title"], artifact, gate, action)

        evidence["attachment"] = ready(monotonic() + 45)
        if gear:
            desktop = Path(args.gear_harness).parent / "verify-desktop.ps1"
            evidence["desktopProcesses"] = private_powershell(
                "desktop-processes", desktop, "-Manifest", str(args.private_manifest))
        require(inventory() == [], "Start with an empty disposable SolidWorks generation.")
        first = create(owner, owner_rpc, 0)
        second = None
        if args.case in ("cleanup_stop_timeout", "cleanup_force_stop", "cleanup_force_stop_tray",
                         "cleanup_kill_reported", "set_stop_now", "stage_hang_killed"):
            second = create(owner, owner_rpc, 1) if args.case == "set_stop_now" else create(other, other_rpc, 1)
        if args.case in PREFLIGHT_STOP_CASES:
            saved_second = create(owner, owner_rpc, 1) if args.case == "set_preflight_stop" else None
            second = create(other, other_rpc, 2)
        else:
            saved_second = None
        owned = [artifact for artifact in (first, saved_second, second) if artifact is not None]
        evidence["artifacts"] = owned
        before = evidence["inventoryBefore"] = inventory()
        require({doc["Title"] for doc in before} == {item["document"]["title"] for item in owned} and
                all(not doc["Path"] and doc["Visible"] for doc in before), before)
        original_worker = evidence["workerBefore"] = worker()
        require(isinstance(original_worker, dict), "There is no unique worker for the isolated bridge.")

        if args.case in PREFLIGHT_STOP_CASES:
            stop_preflight(owned, [item["document"]["documentRef"] for item in (first, saved_second) if item])
            return

        ref = first["artifactRef"]
        at_close = ref + ".beforeClose.closeArtifact"
        if args.case == "set_stop_now":
            refs = [item["document"]["documentRef"] for item in owned]
            save_root = Path(r"C:\SwAgentSpikes")
            require(save_root.resolve(strict=True) == save_root and save_root.is_dir(),
                    "The disposable native save root is redirected or unavailable.")
            save_output = save_root / f"{instance}-set-output"
            save_output.mkdir(exist_ok=False)
            require(save_output.resolve(strict=True) == save_output,
                    "The disposable native save directory is redirected.")
            evidence["nativeSaveOutput"] = str(save_output)
            paths = [save_output / name for name in ("first.sldprt", "second.sldprt")]
            code = "\n".join(
                f"Kit.Docs.FirstSaveOwned({json.dumps(source)}, SwPath.FromString({json.dumps(str(path))}));"
                for source, path in zip(refs, paths, strict=True)
            )
            result = execute("stoppedSet", owner, "sw_run_snippet", dict(
                purpose="First save the exact disposable owned parts", code=code, effects="writes-new-files",
                writeContract="agent-v1", recoveryPolicy="agent-managed", targets=refs, outputFolder=str(save_output),
                params={"fileNames": [path.name for path in paths]}, requestKey=uuid4().hex),
                str(paths[0]), gate=("betweenSaveSetMembers", "cooperative"), action="Stop")
            rows = result["files"]
            require(result["error"]["code"] == "cancelled" and worker() == original_worker and
                    [row["previousDocumentRef"] for row in rows] == refs and
                    [row["status"] for row in rows] == ["saved", "not-saved"] and rows[0]["verified"] and
                    rows[0]["nativeSha256"].casefold() == rows[0]["nativeFile"]["sha256"].casefold() and
                    read_native_file("savedMemberBeforeCleanup", paths[0], "publication",
                                     result["changeId"], rows[0]["nativeSha256"]) == rows[0]["nativeFile"] and
                    not paths[1].exists(), result)
            closed = cleanup("cleanupRemainingSetMember", owner, second)
            remaining = evidence["inventoryAfterSetCleanup"] = inventory()
            require(closed.get("ok") and matches_saved_set_survivor(remaining, paths[0], rows[0],
                    read_native_file("savedMemberAfterCleanup", paths[0], "publication",
                                     result["changeId"], rows[0]["nativeSha256"])), closed)
            return

        mode, action = {
            "cleanup_release_input": ("cooperative", "Release"),
            "cleanup_release_during_backup": ("cooperative", "Release"),
            "cleanup_stop_now": ("cooperative", "Stop"),
            "cleanup_stop_timeout": ("simulated-native", "Stop"),
            "cleanup_force_stop": ("simulated-native", "Stop"),
            "cleanup_force_stop_tray": ("simulated-native", "ForceTray"),
            "cleanup_kill_reported": ("simulated-native", None),
            "stage_hang_killed": ("simulated-native", None),
            "cleanup_stop_native_stage": ("observe", "Stop"),
        }[args.case]
        def geometry(tool, document):
            document_ref = document["documentRef"]
            target = json.dumps(document_ref)
            code = (f"new {{ featureCount = Read.FeatureTree({target}).Count, "
                    f"min = Read.BoundingBox({target}).MinMetres, max = Read.BoundingBox({target}).MaxMetres }}")
            result = tool("sw_query", code=code, observeDocument=document_ref)
            require(result.get("ok") is True and not result.get("truncated") and
                    all(result["observation"][field] == document[field] for field in
                        ("documentRef", "configuration", "dirty")) and result["value"]["featureCount"] > 0, result)
            return result

        stage = ref + "." + args.real_stage if args.case == "cleanup_stop_native_stage" else at_close
        if args.case == "stage_hang_killed":
            stage = "r3.backup"
        if args.case == "cleanup_release_during_backup":
            stage = ref + ".backup.saveCopy"
        if mode == "simulated-native":
            evidence["geometryBeforeWorkerLoss"] = [geometry(owner, item["document"]) for item in owned]
        outcome = cleanup("interrupted", owner, first, (stage, mode), action)
        require(not outcome.get("ok"), outcome)
        timings = outcome["cleanupTimings"]["act"]
        report_sites = {item["callSite"] for item in timings["entries"]}
        if args.case != "stage_hang_killed":
            require(stage in report_sites or stage in timings.get("inProgress", []), (stage, timings))
        reconciliation = evidence["interruptedReconciled"].get("ownedArtifactReconciliation")
        if mode == "simulated-native":
            change = outcome["changeId"]
            approved = evidence["interruptedApproval"]
            ledger = read_json(root / "changes" / f"{change}.json")
            approval = ledger["approval"]
            [act] = [job for job in outcome["queueReceipt"]["jobs"] if job["changeStage"] == "act"]
            [durable_act] = [job for job in ledger["queueJobs"] if job["changeStage"] == "act"]
            require(approved["changeId"] == change == ledger["id"] == approval["changeId"] and
                    approved["planHash"] == approval["planHash"] and
                    outcome.get("planHash", approval["planHash"]) == approval["planHash"] and
                    act["jobId"] == durable_act["jobId"], (approved, approval, act, durable_act))
            if action is not None:
                require(evidence["interruptedInput"]["jobId"] == act["jobId"], act)
            evidence["workerLossApprovalEvidence"] = {"changeId": change, "planHash": approval["planHash"],
                                                      "jobId": act["jobId"]}
            evidence["workerLossReceiptEvidence"] = verify_worker_loss(
                evidence["interruptedReconciled"], owned, cancellation_requested="interruptedCancelSent" in evidence)
            require(outcome["error"]["code"] == ("timeout" if action is None else "cancelled"), outcome)
            if args.case == "stage_hang_killed":
                origin = full_result(owner("sw_change", id=first["changeId"]))
                origin_capture = origin["artifactCaptureTimings"]["act"]
                require(origin_capture.get("complete") is True, "The watchdog fixture lacked a complete real origin capture.")
                origin_timing = origin_capture["ownedCaptures"][ref]
                guard = run_path(str(TOOLS / "e3-verify-owned-stages.py"))
                evidence["validatedHangGuard"] = verify_hang_guard(
                    timings, act, durable_act, evidence["hangMarker"], evidence["hangObservedMs"], first, origin_timing)
                phases = outcome["cleanupTimings"]
                journals = evidence["hangRawJournals"] = guard["archive_stage_journals"](
                    root, output, ledger["queueJobs"], phases, killed=True)
                verify_hang_inventory(journals, owned)
                require(not outcome.get("verifiedClosedArtifacts"), "The killed backup unexpectedly verified a closure.")
            else:
                require(timings["complete"] is False and stage in timings.get("inProgress", []) and
                        not outcome.get("verifiedClosedArtifacts"), timings)
            if args.case in ("cleanup_stop_timeout", "cleanup_force_stop", "cleanup_force_stop_tray"):
                guard_rows = timings.get("guardStages")
                measured = (guard_rows and all(row.get("allowanceMs") == 600_000 for row in guard_rows)
                            if guard_rows is not None else timings.get("computeDeadlineMs") == 600_000)
                require(measured, "The bridge did not enable the independent hard deadline measurement override.")
            if args.case == "cleanup_stop_timeout":
                require(evidence["secondsToReceipt"] >= 29, "Stop did not wait for the cooperative cancellation window.")
            if args.case in ("cleanup_force_stop", "cleanup_force_stop_tray"):
                require(evidence["secondsToReceipt"] < 15, "Force stop waited for the cooperative cancellation window.")
            attachment = evidence["attachmentAfter"] = ready(monotonic() + 90)
            require(attachment == evidence["attachment"], attachment)
            restarted = evidence["workerAfter"] = worker()
            require(isinstance(restarted, dict) and restarted != original_worker,
                    "The worker generation survived a forced interruption.")
            stable_fields = ("Title", "Path", "Type", "Visible", "Dirty", "ActiveConfiguration")

            def snapshot(rows):
                return sorted(tuple(row[field] for field in stable_fields) for row in rows)

            after = evidence["inventoryAfter"] = inventory()
            require(snapshot(after) == snapshot(before), after)

            # This independently corroborates the isolated fixtures' visible state without
            # turning a title match into cross-worker identity or ownership proof.
            refusals = evidence["staleOwnershipRefusals"] = []
            refreshed = evidence["postRestartDocuments"] = []
            for tool, artifact in zip((owner, other), owned, strict=True):
                document = artifact["document"]
                prior = tool("sw_describe_document", target=document["documentRef"])
                require(prior.get("ok") is False, prior)
                observed = tool("sw_describe_document", target=f'doc:{document["title"]}')
                require(observed.get("ok") is True and observed["documentRef"] != document["documentRef"] and
                        all(observed[field] == document[field] for field in
                            ("title", "path", "type", "visible", "dirty", "configuration")), observed)
                refreshed.append(observed)
                limit = monotonic() + 45
                refused = tool("sw_cleanup_change", changeId=artifact["changeId"],
                               artifactRefs=[artifact["artifactRef"]], deadline=limit)
                if refused.get("pending"):
                    refused = await_receipt(tool, refused, refused.get("changeId") or refused["id"], limit)
                refused = full_result(refused)
                require(refused.get("ok") is False and refused.get("actDispatched") is False and
                        refused["error"]["code"] == "preflight_failed" and
                        "stale or ambiguous ownership evidence" in refused["error"]["message"] and
                        artifact["artifactRef"] in refused["error"]["message"], refused)
                replay = full_result(tool("sw_change", id=refused["changeId"]))
                verify_receipt_replay(refused, replay)
                stale = read_json(root / "changes" / (refused["changeId"] + ".json"))
                require(stale["id"] == refused["changeId"] and stale.get("approval") is None and
                        all(job["changeStage"] != "act" for job in stale["queueJobs"]), stale)
                refusals.append({"artifactRef": artifact["artifactRef"], "originChangeId": artifact["changeId"],
                                 "oldDocumentRefRefusal": prior, "cleanup": refused, "replayedCleanup": replay})
            after_geometry = evidence["geometryAfterWorkerLoss"] = [geometry(owner, doc) for doc in refreshed]
            require([item["value"] for item in after_geometry] ==
                    [item["value"] for item in evidence["geometryBeforeWorkerLoss"]],
                    "The observed feature counts or solid bounds changed across the controlled worker loss.")
            require(snapshot(inventory()) == snapshot(before), "A refused stale cleanup changed the open inventory.")
            require(worker() == restarted, "Stale cleanup changed the new worker generation.")
            return

        if args.case == "cleanup_stop_native_stage":
            if reconciliation and (stage in timings.get("inProgress", []) or evidence.get("nativeTimedStageFinishedAfterInvocation")):
                raise RuntimeError("STOP: the worker was lost after Stop overlapped a normal native-work timing stage. "
                                   "Review the measured stage and cooperative wait before continuing qualification.")
            require(evidence.get("nativeTimedStageFinishedAfterInvocation"), "Inconclusive: Stop did not demonstrably overlap the marked native-work timing stage.")
        require(worker() == original_worker and not reconciliation, outcome)
        current = evidence["inventoryAfter"] = inventory()
        require(current == before, current)
        reason = "input-released" if action == "Release" else "cooperative-stop"
        evidence["validatedInterruption"] = verify_interrupted_cleanup(
            outcome, first, root / "backups" / outcome["changeId"], reason,
            stage.removeprefix(ref + "."), controlled=mode == "cooperative",
            checkpoint_required=args.case != "cleanup_release_during_backup")
        checkpoint = evidence["validatedInterruption"].get("checkpoint")
        if checkpoint:
            native = read_native_file("retainedCheckpointWorkerReadback", checkpoint["copyPath"], "checkpoint",
                                      outcome["changeId"], checkpoint["sha256"])
            require(native["length"] > 0 and native["sha256"].casefold() == checkpoint["sha256"].casefold(),
                    "The checked worker fingerprint did not match the claimed retained checkpoint hash.")
        if action == "Release":
            phase = "backup" if args.case == "cleanup_release_during_backup" else "acting"
            require("input was released" in outcome["error"]["message"].casefold() and
                    outcome["stage"] == phase and outcome["error"]["code"] == "user_busy" and
                    (phase != "backup" or (outcome["actDispatched"] is False and
                                           outcome["requestedWriteCompleted"] is False)), outcome)
        else:
            require(outcome["error"]["code"] == "cancelled", outcome)
        if args.post_release_edit:
            document = first["document"]
            [act] = [job for job in outcome["queueReceipt"]["jobs"] if job["changeStage"] == "act"]
            approved = evidence["interruptedApproval"]
            released = evidence["interruptedInput"]
            ledger = read_json(root / "changes" / (outcome["changeId"] + ".json"))
            require(act["jobId"] == released["jobId"] and ledger["approval"]["planHash"] == approved["planHash"],
                    (act, released, approved, ledger))
            backup = evidence["validatedInterruption"]["checkpoint"]
            fixture_args = dict(cleanupChangeId=outcome["changeId"], originChangeId=first["changeId"],
                                artifactRef=ref, documentRef=document["documentRef"], revision=args.revision,
                                actJobId=act["jobId"], sha256=backup["sha256"])

            def phase_fixture(action):
                limit = monotonic() + 100
                reply = owner("test_job", what="phaseEFixture", args=dict(fixture_args, action=action),
                              timeoutSeconds=90, deadline=limit)
                while reply.get("pending") and monotonic() < limit:
                    reply = owner("sw_change", id=reply["id"], waitSeconds=5, deadline=limit)
                require(reply.get("ok") is True and isinstance(reply.get("value"), dict), reply)
                return reply

            def describe_edited():
                described = owner("sw_describe_document", target=document["documentRef"])
                require(described.get("ok") is True, described)
                return {field: described[field] for field in document}

            edited = evidence["postReleaseEdit"] = phase_fixture("editReleasedBevelFixture")
            proof = edited["value"]
            changed = evidence["editedDocument"] = describe_edited()
            require(proof["before"] == document and proof["after"] == changed and
                    proof["artifactRef"] == ref and proof["checkpointSha256"] == backup["sha256"] and
                    proof["patternBefore"] == 35 and proof["patternAfter"] == 20 and proof["healthy"] and
                    changed["documentRef"] == document["documentRef"] and changed["path"] == "" and changed["dirty"] and
                    worker() == original_worker, (proof, changed))
            edited_inventory = evidence["editedInventory"] = inventory()
            require(edited_inventory == before, edited_inventory)
            health = evidence["editedHealth"] = owner("sw_query", code="Health()")
            require(health.get("ok") and len(health["value"]) == 1 and health["value"][0]["Title"] == document["title"] and
                    health["value"][0]["Problems"] == [], health)
            first_retry = owner("sw_cleanup_change", changeId=first["changeId"], artifactRefs=[ref], deadline=monotonic() + 180)
            retry_id = first_retry.get("changeId") or first_retry.get("id")
            refused = evidence["retryRefused"] = full_result(await_receipt(owner, first_retry, retry_id, monotonic() + 180))
            readback = evidence["retryReconciled"] = full_result(owner("sw_change", id=retry_id))
            for field in ("changeId", "outcome", "stage", "error", "actDispatched", "requestedWriteCompleted",
                          "verifiedClosedArtifacts", "ownedArtifactReconciliation"):
                require(readback.get(field) == refused.get(field), f"Immediate and durable retry differ at {field}.")
            diagnostic = refused["error"]["message"].casefold()
            require(refused.get("ok") is False and refused.get("actDispatched") is False and
                    refused.get("requestedWriteCompleted") is False and
                    refused["error"]["code"] == "preflight_failed" and ref in diagnostic and
                    ("retain" in diagnostic or "left open" in diagnostic) and
                    any(detail in diagnostic for detail in ("state changed", "reported a change", "content mismatch")) and
                    not refused.get("verifiedClosedArtifacts") and inventory() == edited_inventory and
                    worker() == original_worker, refused)
            run_path(str(TOOLS / "e3-gear-spline-save-set.py"))["require_retained_handoff"](
                refused, document["title"], ref)
            retry_ledger = read_json(root / "changes" / (retry_id + ".json"))
            require(retry_ledger["id"] == retry_id and retry_ledger.get("approval") is None and
                    all(row["stage"] not in ("confirming", "acting", "verifying") for row in retry_ledger["stages"]) and
                    all(job["changeStage"] != "act" for job in retry_ledger["queueJobs"]), retry_ledger)
            retained = evidence["editedDocumentAfterRefusal"] = describe_edited()
            observed = evidence["editedProofAfterRefusal"] = phase_fixture("observeReleasedBevelFixture")["value"]
            require(retained == changed == observed["document"] and observed["artifactRef"] == ref and
                    observed["checkpointSha256"] == backup["sha256"] and observed["equation"] == proof["equationAfter"] and
                    observed["patternCount"] == 20 and observed["healthy"] and worker() == original_worker, observed)
        else:
            retry = cleanup("reapprovedRetry", owner, first)
            require(retry.get("ok") and retry["stage"] == "verified" and
                    [row["artifactRef"] for row in retry["artifacts"] if row["disposition"] == "closed"] == [ref] and
                    inventory() == [], retry)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("case", choices=CASES)
    parser.add_argument("app", type=Path, help="Windows path to an installed isolated Debug candidate")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("revision")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--part-code", type=Path, help="Agent-v1 snippet creating the disposable part geometry")
    parser.add_argument("--part-params", type=Path, help="JSON parameters for the fixture snippet")
    parser.add_argument("--fixture", choices=("bevel-edited", "spur-shifted-original"),
                        help="Use the pinned 14-tooth spur for a synthetic worker-loss case")
    parser.add_argument("--gear-harness", type=Path, help="Existing U3b2 pinned Gear Generator harness run.py")
    parser.add_argument("--private-manifest", type=Path,
                        help="Manifest of an unswitched private desktop with its prestarted Debug bridge")
    parser.add_argument("--post-release-edit", action="store_true",
                        help="Edit the released bevel from 35 to 20 teeth and require ordinary cleanup refusal")
    parser.add_argument("--real-stage", default="beforeClose.beforeReferenceInspection.readPartContent",
                        help="Exact artifact-relative cleanup timing stage to observe without pausing it")
    parser.add_argument("--preflight-stop-mode", choices=("cooperative", "timeout", "force"),
                        help="Use one real tray preflight Stop path on a fresh disposable cohort")
    parser.add_argument("--external-uia", action="store_true",
                        help="Invoke WPF controls from the client on the same interactive desktop")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    if os.name != "nt" or args.pid < 1 or args.utc_start_ticks < 1:
        parser.error("Run Windows Python against the exact disposable CAD PID and UTC start ticks.")
    if (args.case in PREFLIGHT_STOP_CASES) != (args.preflight_stop_mode is not None):
        parser.error("Use an explicit preflight Stop mode only for a preflight Stop case.")
    if args.case in PREFLIGHT_STOP_CASES and (not args.private_manifest or args.external_uia):
        parser.error("Preflight Stop requires the sealed private keeper's actual tray menu.")
    if args.post_release_edit and (args.case != "cleanup_release_input" or not args.private_manifest):
        parser.error("The post-release edit requires cleanup_release_input and its private desktop manifest.")
    if args.case in ("cleanup_release_input", "cleanup_release_during_backup", "cleanup_stop_native_stage") and not args.gear_harness:
        parser.error("This case requires the pinned 35-tooth bevel on the private harness.")
    if args.fixture and (not args.gear_harness or args.case == "set_stop_now"):
        parser.error("Select a gear only for gear fixtures on the pinned private harness.")
    if args.fixture == "spur-shifted-original" and args.case not in SYNTHETIC_KILL_CASES:
        parser.error("The shifted spur is only available for synthetic worker-loss cases.")
    if args.case == "set_stop_now" and (args.part_code or args.part_params):
        parser.error("The save-set case provides its own two rectangular solid fixtures.")
    if args.private_manifest and not args.gear_harness:
        parser.error("Supply the existing pinned harness for private launch and approval validation.")
    if args.gear_harness:
        if not args.private_manifest or args.part_code or args.part_params:
            parser.error("Use the pinned gear harness with its private manifest and configured package.")
    elif args.case != "set_stop_now" and (not args.part_code or not args.part_params):
        parser.error("Provide fixture code and parameters for a smoke test, or use the genuine gear harness.")
    instance = json.loads(args.private_manifest.read_text(encoding="utf-8-sig"))["Instance"] if args.private_manifest else (
        "e3ownedstop" + uuid4().hex[:12])
    if not re.fullmatch(r"e3ownedstop[0-9a-f]{12}", instance):
        parser.error("Use a disposable e3ownedstop instance with 12 hexadecimal digits.")
    fixture_kind = "rectangular-solids" if args.case == "set_stop_now" else (
        (args.fixture or "bevel-edited") if args.gear_harness else "smoke")
    evidence = dict(case=args.case, instance=instance, fixtureKind=fixture_kind,
                    cadPid=args.pid,
                    cadStartTicks=args.utc_start_ticks, revision=args.revision, passed=False)
    with args.evidence.open("x", encoding="utf-8") as file:
        try:
            qualify(args, evidence)
            evidence["passed"] = True
        except BaseException as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence, file, indent=2)


if __name__ == "__main__":
    main()
