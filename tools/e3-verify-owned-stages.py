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


def verify_owned_stages(phases, member_costs, *, route, multiple, measurement=False):
    """Return disjoint elapsed stages in native order, validating the recorded allowances."""
    observed = []
    require(route in {"save-set", "cleanup"}, "Unknown owned route.")
    require(set(phases) == set(member_costs) == {"preflight", "act"}, "Both terminal phases are required.")
    for phase, costs in member_costs.items():
        journal = phases[phase]
        stages = journal.get("guardStages")
        require(journal.get("complete") is True and isinstance(stages, list) and stages,
                f"{phase} lacks complete owned stage evidence.")
        require(costs and all(cost is None or type(cost) in (int, float) and isfinite(cost) and cost >= 0
                              for cost in costs.values()), f"Invalid capture cost in {phase}.")
        scope_cost = sum(costs.values()) if all(value is not None for value in costs.values()) else None
        plan, optional = stage_plan(route, phase, costs)
        def allowance(member):
            cost = scope_cost if member is None else costs[member]
            return CEILING_MS if measurement or cost is None else min(CEILING_MS, ceil(multiple * cost + OVERHEAD_MS))
        expected_total = sum(allowance(member) * starts for (member, _), starts in plan.items())
        require(journal.get("computeAllowanceTotalMs") == expected_total, f"{phase} planned total allowance differs.")
        seen = Counter()
        for index, row in enumerate(stages, 1):
            member = row.get("memberRef")
            stage = row.get("stage")
            elapsed = row.get("milliseconds")
            compute = row.get("computeMilliseconds", elapsed)
            allowed = row.get("allowanceMs")
            key = member, stage
            require(row.get("sequence") == index and key in plan and seen[key] < plan[key],
                    f"{phase} stage order or identity differs at {index}.")
            seen[key] += 1
            cost = scope_cost if member is None else costs[member]
            require(type(allowed) is int and allowed == allowance(member) and type(elapsed) in (int, float) and
                    isfinite(elapsed) and type(compute) in (int, float) and isfinite(compute) and
                    0 <= compute <= min(elapsed, allowed),
                    f"{phase} {stage} ({member}) elapsed time or allowance did not verify.")
            observed.append({"phase": phase, **row, "captureCostMs": cost})
        # Some successful builds use fewer than every provisioned repeat, but cover each applicable boundary.
        require(set(plan) - optional <= set(seen) and stages[0].get("stage") == "setup" and
                stages[0].get("memberRef") is None, f"{phase} stage rows omitted a protected boundary.")
    return observed


def minimum_multiple(rows):
    required = 1
    for row in rows:
        elapsed = row.get("computeMilliseconds", row["milliseconds"])
        require(elapsed <= CEILING_MS / 2,
                f"{row['phase']} {row['stage']} measured {elapsed:g} ms. Stop for review before raising the 600-second ceiling.")
        cost = row["captureCostMs"]
        if cost == 0:
            require(2 * elapsed <= OVERHEAD_MS, "A stage with zero measured cost already uses over half its allowance.")
        elif cost is not None:
            required = max(required, ceil((2 * elapsed - OVERHEAD_MS) / cost))
    return required


def settings_from_origins(targets, origins):
    result = {"preflight": {}, "act": {}}
    for i, target in enumerate(targets, 1):
        origin = target["originatingChangeId"]
        artifact = target["artifactRef"]
        ownership = origins[origin]["artifactCaptureTimings"]["act"]["ownedCaptures"]
        captured = ownership[artifact]
        require(captured["artifact"]["changeId"] == origin and captured["artifact"]["artifactRef"] == artifact
                and captured["artifact"]["document"]["documentRef"] == target["document"]["documentRef"],
                "The saved member lacks its exact originating capture cost.")
        cost = captured["milliseconds"]
        result["preflight"][f"target:{i}"] = cost
        result["act"][target["document"]["documentRef"]] = cost
    return result


def replay_raw_stages(data):
    """Reconstruct paired stage samples from the worker's unmodified JSON Lines."""
    lines = data.splitlines(keepends=True)
    require(lines and len(data) <= 8 * 1024 * 1024 and all(line.endswith(b"\n") for line in lines),
            "The raw stage journal is oversized or has a partial row.")
    header = json.loads(lines[0])
    require(set(header) == {"computeAllowanceTotalMs"} and type(header["computeAllowanceTotalMs"]) is int,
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
        elif "complete" in row:
            require(row["complete"] is True, "The raw stage journal has an invalid terminal marker.")
            complete = True
    return {**header, "complete": complete, "guardStages": stages}


def archive_stage_journals(data_root, evidence, queue_jobs, phases):
    raw = {}
    for phase in ("preflight", "act"):
        bind = [row for row in queue_jobs if row["changeStage"] == phase]
        require(len(bind) == 1 and bind[0]["workerDispatched"] is True and
                re.fullmatch(r"j_[A-Z0-9]{26}", bind[0]["jobId"]), f"Missing exact {phase} worker job.")
        job = bind[0]["jobId"]
        path = data_root / "results" / f"{job}-cleanup-timings.json"
        require(path.resolve(strict=True) == path, "The raw timing journal is redirected.")
        data = path.read_bytes()
        replayed = replay_raw_stages(data)
        require(replayed == {key: phases[phase][key] for key in replayed},
                f"Raw {phase} journal and public timing receipt differ.")
        destination = evidence / f"{phase}-{path.name}"
        with destination.open("xb") as target:
            target.write(data)
        raw[phase] = {"jobId": job, "sha256": sha256(data).hexdigest(), "path": destination.name,
                      "workerRunMs": bind[0]["workerRunMs"], "outcome": bind[0]["outcome"]}
    return raw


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
