"""Exercise SPEC/10 cleanup_budget_retry in the private U3b Gear Generator harness.

Use --prepare with the pinned U3b.2 harness and a fresh sibling evidence area.
Launch the copy with its normal launch.ps1 arguments, using a Debug package
built with EnableHoldOffProbe=true. Run its run.py against the resulting private
manifest with the same Gear Generator fixture arguments as the ordinary run.
The launcher sets the private arm-file path and the runner manages its contents.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import re
import shutil
from time import monotonic


STAGE = "readReopenedContent"
ARM_FILE = "cleanup-budget-arm.txt"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def verify_retirement(detail):
    require(detail["checkpoints"] == [] and detail["unverifiedCheckpoints"] == []
            and detail["incompleteCheckpoint"] is None and detail["retirementFailure"] is None,
            "The budget refusal left a checkpoint or reported uncertain retirement.")


def verify_checkpoint_digest(closed):
    # The worker rehashes its pinned copy and compares it to the approved receipt
    # digest before close. Success makes that check authoritative for these bytes.
    artifact = closed["artifacts"][0]["artifactRef"]
    checkpoint = closed["checkpoint"]
    timing = closed["cleanupTimings"]["act"]
    prefix = f"{artifact}.beforeClose."
    calls = [entry["callSite"] for entry in timing["entries"]]
    validate, verified = prefix + "validateCheckpointBytes", prefix + "verifyClosed"
    require(closed["ok"] and closed["stage"] == "verified"
            and re.fullmatch(r"[0-9a-fA-F]{64}", checkpoint["sha256"])
            and timing["complete"] and validate in calls and verified in calls
            and calls.index(validate) < calls.index(verified),
            "The successful retry lacks the worker's checkpoint digest recheck before verified closure.")
    return checkpoint["sha256"]


def run_retry(*, harness, manifest, manifest_path, out, tool, inventory, document, origin, artifact_ref):
    """Run immediately after the private harness has independently verified creation."""
    save, load = harness["save"], harness["load"]
    data = Path(manifest["DataRoot"]).resolve()
    run = Path(manifest["Run"]).resolve()
    require(out.resolve().parent == run and re.fullmatch(r"u3[0-9a-f]{8}", run.name)
            and manifest["Instance"] == run.name and manifest.get("CleanupBudgetArm") == str(run / ARM_FILE)
            and data == run / "p" / "AppData" / "Local" / f"SwAgentData-{run.name}",
            "Missing exact private fixture and arm-file setup.")
    arm = run / ARM_FILE
    ref, title = document["documentRef"], document["title"]
    require(re.fullmatch(r"artifact:[0-9a-f]{32}", artifact_ref)
            and re.fullmatch(r"document:[0-9a-f]{32}", ref)
            and re.fullmatch(r"c_[A-Z0-9]{26}", origin)
            and document["path"] == "" and document["type"] == 1,
            "Expected one owned untitled part.")
    pid, ticks = manifest["CadPid"], manifest["CadStartTicks"]
    require(not arm.exists(), "Budget stop is already armed.")

    def attachment(label):
        status = tool("sw_status", deadline=monotonic() + 15)
        save(out / f"{label}-status.json", status)
        sw = status["solidWorks"]
        write = status["writeCapabilities"]
        generation = write["workerGeneration"]
        require(status["state"] == "ready" and status["connection"] == "attached"
                and sw["pid"] == pid and sw["revision"] == manifest["CadRevision"]
                and write["instance"]["pid"] == pid and generation,
                "Private CAD or worker is unavailable.")
        return write["instance"], generation

    def source(label):
        # Read the live part using the same observed FeatureTree query as the production harness.
        result = tool("sw_query", code=f'Read.FeatureTree("{ref}").Count', observeDocument=ref)
        save(out / f"{label}-source.json", result)
        observation = result["observation"]
        require(result["ok"] and all(observation[key] == document[key]
                for key in ("documentRef", "configuration", "stamp", "dirty"))
                and observation["stateToken"].startswith("state:"),
                "Live source did not match the creation receipt.")
        return observation, result["value"]

    def replay(identity, label, folder):
        receipt = tool("sw_change", id=identity)
        save(folder / f"{label}-replay.json", receipt)
        return harness["archive_full"](receipt, data, folder, f"{label}-replay-full.json")

    def proofs(receipt):
        return receipt.get("artifacts") or receipt.get("retainedArtifacts") or []

    def attempt(label):
        evidence = out / label
        evidence.mkdir()
        started = monotonic()
        with ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(tool, "sw_cleanup_change", changeId=origin, artifactRefs=[artifact_ref],
                                  deadline=started + 1350)
            change = harness["await_confirmation"](data / "changes", pending, pid, evidence)
            confirming = load(evidence / "confirmation-ledger.json")
            approval = confirming["approval"]
            plan = approval["plan"]
            scope = {"instance": plan["instance"], "priorChangeId": origin, "artifactRefs": [artifact_ref]}
            require(change != origin and approval["changeId"] == change and approval["nonce"]
                    and plan["request"] == scope and confirming["request"]["scope"] == scope
                    and confirming["instance"] == initial_attachment[0]
                    and plan["artifact"] == {"artifactRef": artifact_ref, "changeId": origin, "document": document}
                    and not plan.get("additionalArtifacts") and not plan.get("retainedArtifacts")
                    and plan["route"] == "owned-untitled-part-close" and plan["requiresApproval"],
                    "Confirmation did not cover exactly the intended part and original proof.")
            ps = harness["ps_literal"]
            approval_script = harness["TOOLS"] / "approve-dev-write.ps1"
            approval_path = evidence / "approval.json"
            statement = (
                f"& {ps(approval_script)} -Instance {ps(manifest['Instance'])} -SolidWorksProcessId {pid}"
                f" -SolidWorksStartTicks {ps(ticks)} -ChangeId {ps(change)} -Action Close"
                f" -Destination {ps(title)} -DocumentKind part -PriorChangeId {ps(origin)}"
                f" -PriorProof {ps(artifact_ref)} -AllowUnavailableInputDesktop -AsJson"
                f" | Set-Content -Encoding UTF8 -LiteralPath {ps(approval_path)}"
            )
            approval_rc = harness["private_powershell"](manifest_path, evidence, "approval", statement)
            result = pending.result(timeout=670)
        save(evidence / "cleanup.json", result)
        save(evidence / "elapsed.json", {"requestSeconds": monotonic() - started})
        result = harness["archive_full"](result, data, evidence, "cleanup-full.json")
        shutil.copyfile(data / "changes" / f"{change}.json", evidence / "cleanup-ledger.json")
        ledger = load(evidence / "cleanup-ledger.json")
        durable = replay(change, "cleanup", evidence)
        accepted = load(approval_path) if approval_rc == 0 else {}
        require(accepted.get("changeId") == change and accepted.get("action") == "Close"
                and accepted.get("destination") == title and accepted.get("bridgePid") == manifest["BridgePid"]
                and accepted.get("planHash") == approval["planHash"]
                and result["changeId"] == change and ledger["id"] == change
                and ledger["stages"][:3] == confirming["stages"]
                and any(item["stage"] == "backup" for item in ledger["stages"])
                and ledger["stages"][-1]["stage"] == "done" and durable == result,
                "Approval, durable cleanup history and the direct receipt did not agree.")
        return change, approval, result, ledger

    initial_attachment = attachment("pre-stop")
    before_inventory = inventory()
    save(out / "pre-stop-inventory.json", before_inventory)
    require(len(before_inventory) == 1 and before_inventory[0]["Title"] == title
            and not before_inventory[0]["Path"], "The private fixture inventory changed.")
    before = source("pre-stop")
    before_origin = replay(origin, "creation-before", out)
    require(before_origin["ok"] and proofs(before_origin) ==
            [{"artifactRef": artifact_ref, "changeId": origin, "document": document}],
            "Original ownership proof is missing.")
    arm_text = f"{artifact_ref}\n{ref}\n{STAGE}\n"
    with arm.open("x", encoding="utf-8") as handle:
        handle.write(arm_text)
    try:
        save(out / "arm.json", {"path": str(arm), "artifactRef": artifact_ref, "documentRef": ref, "stage": STAGE})
        stopped_id, stopped_approval, stopped, stopped_ledger = attempt("budget-stop")
    finally:
        arm.unlink(missing_ok=True)
    findings = [item for item in stopped.get("findings", []) if item["kind"] == "cleanupBudgetStop"]
    require(stopped["ok"] is False and stopped.get("actDispatched") is False and len(findings) == 1
            and findings[0]["path"] == artifact_ref
            and not any(stage["stage"] in ("acting", "verifying") for stage in stopped_ledger["stages"]),
            "The first cleanup did not report a pre-close budget stop for the exact artifact.")
    detail = json.loads(findings[0]["detail"])
    message = stopped["error"]["message"]
    require(detail["stage"] == STAGE and detail["documentRef"] == ref
            and detail["remainingMilliseconds"] > 0
            and abs(detail["estimatedMilliseconds"] - detail["remainingMilliseconds"] - 1) < 0.001
            and "not closed" in message and STAGE in message,
            "The budget refusal omitted the exact stage or estimate.")
    verify_retirement(detail)
    timing = stopped["cleanupTimings"]["act"]
    prefix = f"{artifact_ref}.backup."
    calls = {entry["callSite"] for entry in timing["entries"]}
    require(timing["complete"] and {prefix + step for step in (
        "saveCopy", "hiddenCopy.reopen", "compareCopy." + STAGE, "hiddenCopy.closeHiddenCopy"
    )} <= calls, "The timing journal did not prove that the checkpoint copy was saved, reopened and unwound.")
    stopped_backup = data / "backups" / stopped_id
    save(out / "stopped-backup.json", {"path": str(stopped_backup), "exists": stopped_backup.exists()})
    require(not stopped_backup.exists(), "The refused attempt left a partial checkpoint.")
    after_inventory = inventory()
    save(out / "post-stop-inventory.json", after_inventory)
    after_source = source("post-stop")
    after_origin = replay(origin, "creation-after-stop", out)
    require(initial_attachment == attachment("post-stop") and before_inventory == after_inventory
            and before == after_source and before_origin == after_origin,
            "The budget stop changed the worker, inventory, source, or original ownership proof.")

    require(not arm.exists(), "Retry requires the arm file to be absent.")
    closed_id, closed_approval, closed, _ = attempt("unarmed-retry")
    require(closed_id != stopped_id and closed_approval["nonce"] != stopped_approval["nonce"]
            and closed_approval["planHash"] != stopped_approval["planHash"],
            "Retry did not get a new change identity and fresh confirmation.")
    checkpoint = closed.get("checkpoint") or {}
    require(closed["ok"] and closed["outcome"] == "success" and closed["stage"] == "verified"
            and closed["actDispatched"] is True and closed["planHash"] == closed_approval["planHash"]
            and closed["route"] == "owned-untitled-part-close"
            and closed["artifacts"] == [{"artifactRef": artifact_ref, "document": document, "disposition": "closed"}]
            and closed["checkpoints"] == [checkpoint] and checkpoint["document"] == document,
            "Retry did not verify closure and recovery of the exact approved part.")
    verified_digest = verify_checkpoint_digest(closed)
    backup = (data / "backups" / closed_id).resolve()
    copy = Path(checkpoint["copyPath"]).resolve()
    require(copy.parent.parent == backup and copy.is_file() and (copy.parent / "checkpoint.json").is_file()
            and (backup / "cleanup.json").is_file() and not stopped_backup.exists(),
            "Successful retry did not keep its checked copy and manifests in its own backup directory.")
    checkpoint_manifest = load(copy.parent / "checkpoint.json")
    cleanup_manifest = load(backup / "cleanup.json")
    save(out / "retry-checkpoint-manifest.json", checkpoint_manifest)
    save(out / "retry-cleanup-manifest.json", cleanup_manifest)
    require(checkpoint_manifest == (checkpoint | {"artifactRef": artifact_ref})
            and cleanup_manifest["changeId"] == closed_id
            and cleanup_manifest["checkpoint"] == checkpoint and cleanup_manifest["plan"] == closed_approval["plan"],
            "Successful retry manifests disagree with the approved plan or receipt.")
    remaining = inventory()
    save(out / "retry-inventory.json", remaining)
    require(not remaining and initial_attachment == attachment("post-retry"),
            "Retry left a document open or recycled the private worker or SolidWorks process.")
    save(out / "cleanup-budget-retry-verdict.json", {
        "ok": True, "stage": STAGE, "origin": origin, "artifactRef": artifact_ref,
        "documentRef": ref, "stoppedChangeId": stopped_id, "closedChangeId": closed_id,
        "workerGeneration": initial_attachment[1], "solidWorksInstance": initial_attachment[0],
        "workerVerifiedCheckpointSha256": verified_digest,
    })


def prepare(source, destination):
    """Make an opt-in copy of the pinned private harness without changing the ordinary run."""
    require(source.resolve().parent.parent == destination.resolve().parent.parent,
            "Stage the retry harness at the same directory depth as the ordinary harness.")
    source_text = (source / "run.py").read_text(encoding="utf-8-sig")
    start = "            started = monotonic()\n"
    end = "        stem = out / (fixture + \"-\" + key)"
    require(source_text.count(start) == source_text.count(end) == 1,
            "Unexpected private cleanup driver layout.")
    first, last = source_text.index(start), source_text.index(end)
    require(first < last, "Unexpected private cleanup driver ordering.")
    source_text = source_text[:first] + """            retry = run_path(str(ROOT / "e3-cleanup-budget-retry.py"))["run_retry"]
            retry(harness=globals(), manifest=manifest, manifest_path=manifest_path, out=out,
                  tool=tool, inventory=inventory, document=receipt["document"], origin=original,
                  artifact_ref=refs[0])
""" + source_text[last:]
    launch = (source / "launch.ps1").read_text(encoding="utf-8-sig")
    anchor = '        $cadCommand='
    require(launch.count(anchor) == 1 and launch.count("            Measure=$false") == 1,
            "Unexpected private launch driver layout.")
    launch = launch.replace(anchor, f'        $env:SWAGENT_TEST_CLEANUP_BUDGET_ARM_FILE=Join-Path $run "{ARM_FILE}"\n' + anchor)
    launch = launch.replace("            Measure=$false", """            Measure=$false
            CleanupBudgetArm=$env:SWAGENT_TEST_CLEANUP_BUDGET_ARM_FILE""")
    destination.mkdir(parents=True)
    (destination / "run.py").write_text(source_text, encoding="utf-8")
    (destination / "launch.ps1").write_text(launch, encoding="utf-8")
    for item in ("private-child.ps1", "verify-desktop.ps1"):
        shutil.copyfile(source / item, destination / item)
    shutil.copyfile(__file__, destination / Path(__file__).name)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--prepare", nargs=2, metavar=("ORDINARY_HARNESS", "RETRY_HARNESS"), type=Path)
    mode.add_argument("--verify-receipts", nargs=2, metavar=("STOPPED_RECEIPT", "CLOSED_RECEIPT"), type=Path,
                      help="Verify checkpoint retirement and the worker digest evidence from a retained run.")
    args = parser.parse_args()
    if args.prepare:
        prepare(*args.prepare)
    else:
        stopped, closed = (json.loads(path.read_text(encoding="utf-8-sig")) for path in args.verify_receipts)
        findings = [item for item in stopped["findings"] if item["kind"] == "cleanupBudgetStop"]
        require(stopped["ok"] is False and len(findings) == 1, "Expected one budget refusal finding.")
        verify_retirement(json.loads(findings[0]["detail"]))
        print(f"Checkpoint retirement and pre-close digest recheck verified ({verify_checkpoint_digest(closed)}).")
