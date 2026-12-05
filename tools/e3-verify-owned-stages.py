"""Verify durable R3 stage allowance receipts and calculate fixture calibration multiples."""

import argparse
from collections import Counter
from hashlib import sha256
import json
import re
from math import ceil, isfinite
from pathlib import Path

CEILING_MS = 600_000
OVERHEAD_MS = 30_000


def require(ok, error):
    if not ok:
        raise ValueError(error)


def stage_plan(route, phase, members):
    """The checked successful all-part plans used by the native fixtures."""
    wide = {"setup": 1}
    optional = set()
    if route == "save-set":
        if phase == "preflight":
            per_member = ("inspectMember", "inspectAssembly", "inspectDestination")
            wide["writeManifest"] = 1
            optional.update((member, "inspectAssembly") for member in members)
        else:
            per_member = ("capture", "validate", "prepareMember", "checkBeforeSave", "save", "verify")
            wide.update(dict.fromkeys(("recheck", "workspaceSetup", "prepass", "workspaceBeforeAct",
                                       "actingBoundary", "snippet", "verifyingBoundary", "workspaceBeforeRestore",
                                       "restoreAndVerifyArchive", "workspaceAfterRestore", "writeManifest", "failureAudit"), 1))
            wide.update(dict.fromkeys(("workspaceBeforeResolve", "workspaceBeforeSave", "workspaceAfterSave",
                                       "snippetAfterMember"), len(members)))
            optional.add((None, "failureAudit"))
    else:
        if phase == "preflight":
            per_member = ("inspectMember",)
            wide["finishInspection"] = 1
        else:
            per_member = ("recheckMember", "backup", "close")
            wide.update(dict.fromkeys(("recheck", "finishRecheck", "writeManifest", "actingBoundary", "verifyingBoundary"), 1))
    return ({(None, stage): starts for stage, starts in wide.items()} |
            {(member, stage): 1 for member in members for stage in per_member}), optional


def planned_allowance(cost, multiple):
    return CEILING_MS if cost is None else min(CEILING_MS, ceil(multiple * cost + OVERHEAD_MS))


def verify_owned_stages(phases, member_costs, *, route, multiple, measurement=False):
    """Return disjoint elapsed stages in native order, validating the recorded allowances."""
    observed = []
    require(route in {"save-set", "cleanup"}, "Unknown owned route.")
    require(set(phases) == set(member_costs) == {"preflight", "act"}, "Both terminal phases are required.")
    for phase, costs in member_costs.items():
        journal = phases[phase]
        stages = journal.get("guardStages")
        split = "ownershipProofReadable" in journal
        require((journal.get("ownershipProofReadable") is True if split else journal.get("complete") is True) and
                isinstance(stages, list) and stages, f"{phase} lacks trustworthy owned stage evidence.")
        require(costs and all(cost is None or type(cost) in (int, float) and isfinite(cost) and cost >= 0
                              for cost in costs.values()), f"Invalid capture cost in {phase}.")
        scope_cost = sum(costs.values()) if all(value is not None for value in costs.values()) else None
        plan, optional = stage_plan(route, phase, costs)
        def allowance(member):
            cost = scope_cost if member is None else costs[member]
            return CEILING_MS if measurement else planned_allowance(cost, multiple)
        expected_total = sum(allowance(member) * starts for (member, _), starts in plan.items())
        require(journal.get("computeAllowanceTotalMs") == expected_total, f"{phase} planned total allowance differs.")
        seen = Counter()
        for index, row in enumerate(stages, 1):
            member = row.get("memberRef")
            stage = row.get("stage")
            elapsed = row.get("milliseconds")
            compute = row.get("computeMilliseconds") if split else row.get("computeMilliseconds", elapsed)
            allowed = row.get("allowanceMs")
            key = member, stage
            require(row.get("sequence") == index and key in plan and seen[key] < plan[key],
                    f"{phase} stage order or identity differs at {index}.")
            seen[key] += 1
            cost = scope_cost if member is None else costs[member]
            require(type(allowed) is int and allowed == allowance(member) and type(elapsed) in (int, float) and
                    isfinite(elapsed) and type(compute) in (int, float) and isfinite(compute) and
                    0 <= compute <= allowed and (stage == "setup" or compute <= elapsed),
                    f"{phase} {stage} ({member}) elapsed time or allowance did not verify.")
            observed.append({"phase": phase, **row, "captureCostMs": cost})
        expected = Counter({key: starts for key, starts in plan.items() if key not in optional})
        require(seen == expected and stages[0].get("stage") == "setup" and stages[0].get("memberRef") is None,
                f"{phase} stage rows omitted a protected boundary or required repeat.")
    return observed


def minimum_multiple(rows):
    required = 1
    for row in rows:
        elapsed = row.get("computeMilliseconds", row["milliseconds"])
        require(elapsed <= CEILING_MS / 2,
                f"{row['phase']} {row['stage']} measured {elapsed:g} ms. Stop for review before raising the 600-second ceiling.")
        cost = row["captureCostMs"]
        target = 2 * elapsed
        if target <= planned_allowance(cost, required):
            continue
        require(cost != 0, "A stage with zero measured cost already uses over half its allowance.")
        lower = required
        upper = 2_147_483_647
        require(target <= planned_allowance(cost, upper), "No supported stage multiplier provides 50% headroom.")
        while upper - lower > 1:
            middle = (lower + upper) // 2
            if target <= planned_allowance(cost, middle):
                upper = middle
            else:
                lower = middle
        required = upper
    return required


def stage_headroom(rows, *, measurement, multiple):
    required = minimum_multiple(rows)
    slowest = max(rows, key=lambda row: row.get("computeMilliseconds", row["milliseconds"]))
    most_used = max(rows, key=lambda row: row.get("computeMilliseconds", row["milliseconds"]) / row["allowanceMs"])
    utilization = most_used.get("computeMilliseconds", most_used["milliseconds"]) / most_used["allowanceMs"]
    require(measurement or (multiple >= required and utilization <= 0.5),
            f"Normal stage allowance lacks 50% headroom (minimum multiple {required}, peak fraction {utilization:.4f}).")
    return {"minimumMultiple": required, "slowestStage": slowest, "mostUsedStage": most_used,
            "peakAllowanceFraction": utilization}


def archive_checkpoint_receipts(data_root, evidence, change, copy_paths, document_refs, *, artifact_refs=None):
    backup_root = (data_root / "backups" / change).resolve(strict=True)
    receipt_paths = []
    receipts = []
    if artifact_refs is None:
        artifact_refs = [None] * len(document_refs)
    for index, (copy, ref, artifact) in enumerate(zip(copy_paths, document_refs, artifact_refs, strict=True), 1):
        native_copy = Path(copy)
        path = native_copy.parent / "checkpoint.json"
        resolved = path.resolve(strict=True)
        require(resolved.is_relative_to(backup_root) and resolved not in receipt_paths
                and resolved == path, "The native checkpoint manifest is redirected or duplicated.")
        data = path.read_bytes()
        receipt = json.loads(data)
        require(receipt.pop("artifactRef", None) == artifact,
                "The durable checkpoint manifest does not bind the exact originating artifact.")
        require(Path(receipt["copyPath"]) == native_copy and receipt["document"]["documentRef"] == ref
                and re.fullmatch("[a-fA-F0-9]{64}", receipt["sha256"])
                and re.fullmatch("[a-fA-F0-9]{64}", receipt["liveContentSha256"])
                and receipt["verifiedChecks"], "The worker's verified checkpoint does not bind the approved native member.")
        destination = evidence / f"owned-checkpoint-{index}.json"
        with destination.open("xb") as target:
            target.write(data)
        receipt_paths.append(resolved)
        receipts.append(receipt)
    return receipts


def settings_from_origins(targets, origins):
    result = {"preflight": {}, "act": {}}
    for i, target in enumerate(targets, 1):
        origin = target["originatingChangeId"]
        artifact = target["artifactRef"]
        owner = origins[origin]
        capture_phase = owner.get("artifactCaptureTimings", {}).get("act", {})
        ownership = capture_phase.get("ownedCaptures", {}) if capture_phase.get("complete") is True else {}
        require(owner.get("ok") is True and owner["changeId"] == origin and
                any(row["artifactRef"] == artifact and row["changeId"] == origin and
                    row["document"]["documentRef"] == target["document"]["documentRef"] for row in owner["artifacts"]),
                "The saved member does not bind its exact originating artifact.")
        captured = ownership.get(artifact)
        if captured is not None:
            require(captured["artifact"]["changeId"] == origin and captured["artifact"]["artifactRef"] == artifact
                    and captured["artifact"]["document"]["documentRef"] == target["document"]["documentRef"],
                    "The observed capture belongs to a different originating artifact.")
        cost = captured["milliseconds"] if captured is not None else None
        result["preflight"][f"target:{i}"] = cost
        result["act"][target["document"]["documentRef"]] = cost
    return result


def complete_lines(data, *, allow_torn_tail=False):
    lines = data.splitlines(keepends=True)
    torn = bool(lines and not lines[-1].endswith(b"\n"))
    require(lines and len(data) <= 8 * 1024 * 1024 and (allow_torn_tail or not torn),
            "The raw journal is oversized or has a partial row.")
    return (lines[:-1] if torn else lines), torn


def replay_raw_stages(data, *, allow_torn_tail=False):
    """Reconstruct paired stage samples from the worker's unmodified JSON Lines."""
    lines, torn = complete_lines(data, allow_torn_tail=allow_torn_tail)
    require(lines, "The raw stage journal has no durable header.")
    header = json.loads(lines[0])
    split = "guardStageLimit" in header
    require(set(header) == ({"computeAllowanceTotalMs", "guardStageLimit"} if split else {"computeAllowanceTotalMs"}) and
            type(header["computeAllowanceTotalMs"]) is int and header["computeAllowanceTotalMs"] > 0 and
            (not split or type(header["guardStageLimit"]) is int and header["guardStageLimit"] > 0),
            "The raw journal does not carry a staged allowance plan.")
    stages = []
    complete = False
    for line in lines[1:]:
        row = json.loads(line)
        require(not complete, "Raw journal rows followed its terminal marker.")
        if "guardStageStart" in row:
            sequence = row["guardStageStart"]
            require(sequence == len(stages) + 1 and (not stages or "milliseconds" in stages[-1]),
                    "Raw stage starts overlap or have a sequence gap.")
            stage = {"sequence": sequence, "stage": row["stage"]}
            if "memberRef" in row:
                stage["memberRef"] = row["memberRef"]
            stages.append(stage)
        elif "guardStageAllowance" in row:
            require(stages and row["guardStageAllowance"] == stages[-1]["sequence"] and "allowanceMs" not in stages[-1],
                    "Raw stage allowance does not bind its unique start.")
            stages[-1]["allowanceMs"] = row["allowanceMs"]
        elif "guardStageEnd" in row:
            require(stages and row["guardStageEnd"] == stages[-1]["sequence"] and
                    "allowanceMs" in stages[-1] and "milliseconds" not in stages[-1],
                    "Raw stage completion does not bind its acknowledged start.")
            stages[-1]["milliseconds"] = row["milliseconds"]
            if "computeMilliseconds" in row:
                stages[-1]["computeMilliseconds"] = row["computeMilliseconds"]
        elif split:
            raise ValueError("Unexpected row in the dedicated raw guard stream.")
        elif "complete" in row:
            require(row["complete"] is True, "The raw stage journal has an invalid terminal marker.")
            complete = True
    if split:
        require(len(stages) <= header["guardStageLimit"], "The dedicated guard stream exceeded its plan bound.")
        return {**header, "guardStages": stages} | ({"tornTail": True} if torn else {})
    return {**header, "complete": complete, "guardStages": stages} | ({"tornTail": True} if torn else {})


def replay_owned_proof(data, *, allow_torn_tail=False):
    lines, torn = complete_lines(data, allow_torn_tail=allow_torn_tail)
    require(lines, "The raw ownership proof has no durable header.")
    header = json.loads(lines[0])
    require(set(header) == {"proofRowLimit"} and type(header["proofRowLimit"]) is int and
            0 < header["proofRowLimit"] and len(lines) - 1 <= header["proofRowLimit"],
            "The raw ownership proof has an invalid row bound.")
    events = [json.loads(line) for line in lines[1:]]
    expected = {"verifiedClosedArtifactRef", "mutatingOwnedDocument", "savedOwnedDocument", "cleanupInterrupted"}
    require(all(isinstance(row, dict) and len(row) == 1 and row.keys() <= expected for row in events),
            "The raw ownership proof contains an unknown row.")
    return header["proofRowLimit"], events, torn


def archive_stage_journals(data_root, evidence, queue_jobs, phases, *, killed=False):
    result = {}
    for phase in ("preflight", "act"):
        bind = [row for row in queue_jobs if row["changeStage"] == phase]
        require(len(bind) == 1 and bind[0]["workerDispatched"] is True and
                re.fullmatch(r"j_[A-Z0-9]{26}", bind[0]["jobId"]), f"Missing exact {phase} worker job.")
        job = bind[0]["jobId"]
        directory = data_root / "results"
        record = phases[phase]
        files = {}
        def copy_stream(kind, suffix):
            path = directory / f"{job}-{suffix}.json"
            require(path.resolve(strict=True) == path, "The raw timing or ownership journal is redirected.")
            data = path.read_bytes()
            destination = evidence / f"{phase}-{path.name}"
            with destination.open("xb") as target:
                target.write(data)
            files[kind] = {"sha256": sha256(data).hexdigest(), "path": destination.name}
            return data

        interrupted = killed and phase == "act"
        diagnostics = copy_stream("diagnostics", "cleanup-timings")
        diagnostic_lines, diagnostic_torn = complete_lines(diagnostics, allow_torn_tail=interrupted)
        if "ownershipProofReadable" in record:
            guard = replay_raw_stages(copy_stream("guard", "owned-guard"), allow_torn_tail=interrupted)
            proof_limit, events, proof_torn = replay_owned_proof(copy_stream("proof", "owned-proof"),
                                                                allow_torn_tail=interrupted)
            inventory = json.loads(copy_stream("inventory", "owned-inventory"))
            require(record["ownershipProofReadable"] is (not proof_torn) and isinstance(inventory["artifacts"], list) and
                    inventory.get("workerGeneration"), "The raw ownership scope was not present and readable.")
            require(guard["guardStageLimit"] * 3 == proof_limit, "Guard and ownership proof bounds differ.")
            for key, raw_key in (("mutatingOwnedDocuments", "mutatingOwnedDocument"),
                                 ("savedOwnedDocuments", "savedOwnedDocument")):
                require(record.get(key, []) == [row[raw_key] for row in events if raw_key in row],
                        f"Raw ownership events differ from public {key}.")
            require(json.loads(diagnostic_lines[0])["computeAllowanceTotalMs"] == guard["computeAllowanceTotalMs"] and
                    bool(diagnostic_lines and json.loads(diagnostic_lines[-1]).get("complete")) == record["complete"],
                    "Guard and optional diagnostic plan allowances or completion differ.")
            replayed = {key: guard[key] for key in ("computeAllowanceTotalMs", "guardStages")}
            result[phase] = {"guardStageLimit": guard["guardStageLimit"],
                             "tornStreams": [name for name, torn in (("diagnostics", diagnostic_torn),
                                                                    ("guard", guard.get("tornTail")),
                                                                    ("proof", proof_torn)) if torn],
                             "ownershipInventory": inventory,
                             "closedArtifacts": [row["verifiedClosedArtifactRef"] for row in events
                                                 if "verifiedClosedArtifactRef" in row]}
        else:
            replayed = replay_raw_stages(diagnostics, allow_torn_tail=interrupted)
            result[phase] = {"tornStreams": ["diagnostics"] if replayed.pop("tornTail", False) else []}
        require(replayed == {key: record[key] for key in replayed},
                f"Raw {phase} journal and public timing receipt differ.")
        result[phase].update(jobId=job, files=files, workerRunMs=bind[0]["workerRunMs"], outcome=bind[0]["outcome"])
    require(result["preflight"]["jobId"] != result["act"]["jobId"], "The raw phase jobs must be distinct.")
    return result


def archive(path):
    source = path.read_bytes()
    return json.loads(source), sha256(source).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence", type=Path, nargs="+", required=True)
    parser.add_argument("--multiple", type=int, required=True)
    parser.add_argument("--measurement", action="store_true")
    args = parser.parse_args()
    require(args.multiple > 0, "The normal stage multiplier must be positive.")
    results = []
    for path in args.evidence:
        record, digest = archive(path)
        rows = verify_owned_stages(record["timings"], record["captureCosts"], route=record["route"],
                                   multiple=args.multiple, measurement=args.measurement)
        results.append({"path": str(path), "sha256": digest, "rows": rows})
    print(json.dumps({"measurements": results, "minimumMultiple": minimum_multiple(
        row for result in results for row in result["rows"])}, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
