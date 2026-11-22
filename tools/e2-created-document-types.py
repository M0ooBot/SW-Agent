#!/usr/bin/env python3
"""Exercise the opt-in public creation and both inverses for clean document types."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from pathlib import Path
from runpy import run_path
from subprocess import run
from time import monotonic
from uuid import uuid4


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--approval-helper", type=Path, required=True,
                        help="Windows-side copy of the reviewed approval script as a WSL path")
    args = parser.parse_args()
    args.tray = True
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    read_pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    require(args.approval_helper.read_bytes() == (scripts / "approve-dev-write.ps1").read_bytes(),
            "The Windows-side helper must match the reviewed workspace script.")
    helper = run(["wslpath", "-w", str(args.approval_helper)],
                 capture_output=True, text=True, check=True).stdout.strip()
    local = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                 "[Environment]::GetFolderPath('LocalApplicationData')"],
                capture_output=True, text=True, check=True).stdout.strip()
    root = Path(run(["wslpath", "-u", local], capture_output=True, text=True, check=True).stdout.strip())
    instance = "e2typed" + uuid4().hex[:12]
    changes = root / f"SwAgentData-{instance}" / "changes"
    evidence = {"instance": instance, "types": {}}

    try:
        with ExitStack() as stack:
            tool = connect(args, stack, instance=instance, bridge_options=("--test-commands", "--test-approve-writes"))

            def fixture(action, **extra):
                result = tool("test_job", what="undoProbe", args={"action": action, **extra}, timeoutSeconds=70)
                require(result.get("ok"), f"Fixture failed: {result}")
                return result["value"]

            def sample(kind, receipt, **extra):
                result = tool("test_job", what="createdPartProbe",
                              args=dict(sampleCreatedType=kind, changeId=receipt["changeId"], lease=receipt["lease"], **extra),
                              timeoutSeconds=30)
                require(result.get("ok"), f"The exact created model could not be sampled: {result}")
                return result["value"]

            def read_windows():
                result = tool("sw_query", code="OpenDocuments()")
                require(result.get("ok"), f"Inventory failed: {result}")
                return result["value"]

            def approval(kind, action, title, prior):
                proof = prior["lease"] if action == "Close" else prior["manifestSha256"]
                with ThreadPoolExecutor(max_workers=1) as pool:
                    pending = pool.submit(tool, "sw_undo_change", changeId=prior["changeId"], deadline=monotonic() + 110)
                    try:
                        change = read_pending(changes, pending, "sw_undo_change", args.pid)
                        def invoke(expected_proof):
                            return run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", helper,
                                        "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                                        "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                        "-Action", action, "-Destination", title, "-DocumentKind", kind,
                                        "-PriorChangeId", prior["changeId"], "-PriorProof", expected_proof, "-AsJson"],
                                       capture_output=True, text=True, timeout=25)

                        wrong = ("1" if proof[0] == "0" else "0") + proof[1:]
                        rejected = invoke(wrong)
                        require(rejected.returncode != 0 and not pending.done(),
                                f"Wrong proof did not fail with the intended operation still pending: {rejected.stdout} {rejected.stderr}")
                        diagnostic = " ".join((rejected.stderr + " " + rejected.stdout).split())
                        process = invoke(proof)
                        require(process.returncode == 0,
                                f"Exact {action} confirmation failed: {process.stderr} {process.stdout}; rejected control: {diagnostic}")
                        invoked = json.loads(process.stdout)
                        receipt = pending.result(timeout=90)
                        require(receipt.get("outcome") == "restored" and receipt.get("planHash") == invoked["planHash"],
                                f"{action} did not verify: {receipt}")
                        return {"invoked": invoked, "receipt": receipt,
                                "wrongProofRefused": "receipt does not match" in diagnostic,
                                "wrongProofDiagnostic": diagnostic}
                    except Exception:
                        stack.close()
                        raise

            fixture("prepare", pid=args.pid, fixtureRun=args.fixture_run)
            bystander = fixture("open", fixture="dimension")
            require(not bystander["saveFlag"], "The bystander is unexpectedly dirty.")
            def bystander_state():
                snapshot = fixture("sampleLiveWritePair", fixture="dimension")
                return {name: snapshot[name] for name in ("live", "savedSha256", "savedIdentity", "privateDiskCopySha256")}

            baseline = bystander_state()
            initial_windows = read_windows()
            require(len(initial_windows) == 1 and initial_windows[0]["Path"] == bystander["path"], "The bystander is not the only fixture.")
            bystander_title = initial_windows[0]["Title"]
            evidence["baselineBystander"] = baseline
            for kind in ("assembly", "drawing"):
                states = evidence["types"][kind] = {}
                created = states["created"] = tool("sw_run_snippet", code="ctx.SetResult(ctx.Document is not null);",
                                                   purpose=f"Create the disposable {kind}", effects="edits-open-document",
                                                   targets=[], newDocument=kind)
                require(created.get("outcome") == "ok" and created.get("documentKind") == kind, f"Create failed: {created}")
                original = states["original"] = sample(kind, created)
                require(original["path"] == "" and not original["dirty"], "The created model is not a clean untitled fixture.")
                states["closed"] = approval(kind, "Close", original["title"], created)
                closed = states["closed"]["receipt"]
                states["afterClose"] = read_windows()
                require(len(states["afterClose"]) == 1 and states["afterClose"][0]["Path"] == bystander["path"],
                        "The exact close did not preserve the bystander.")
                states["recovered"] = approval(kind, "Recover", closed["title"], closed)
                recovered = states["recovered"]["receipt"]
                new_sample = states["restoredSample"] = sample(kind, recovered)
                require(new_sample["contentSha256"] == original["contentSha256"] and new_sample["path"] == ""
                        and not new_sample["dirty"] and recovered["lease"] != created["lease"],
                        "The recovered clean window does not match the archived contents and new ownership.")
                for key in (("sheets", "modelViews") if kind == "drawing" else ("configuration", "components")):
                    require(new_sample[key] == original[key], f"The recovered {kind} changed its {key}.")
                states["afterRecover"] = read_windows()
                require({(item["Path"], item["Title"]) for item in states["afterRecover"]}
                        == {(None, new_sample["title"]), (bystander["path"], bystander_title)},
                        "The recovered window inventory did not identify the distinct new fixture.")
                states["dirtyFlagControl"] = sample(kind, recovered, fixtureAction="markDirty")
                require(states["dirtyFlagControl"]["dirty"] and states["dirtyFlagControl"]["contentSha256"] == original["contentSha256"],
                        "The synthetic dirty flag changed the measured content.")
                refusal = states["dirtyUndoRefused"] = tool("sw_undo_change", changeId=recovered["changeId"])
                require(refusal.get("outcome") == "preflight_failed" and sample(kind, recovered) == states["dirtyFlagControl"],
                        "The dirty case failed to retain the exact untitled fixture.")
                states["cleanup"] = sample(kind, recovered, fixtureAction="closeSyntheticDirty",
                                           archiveChangeId=closed["changeId"], archiveSeal=closed["manifestSha256"])
                require(states["cleanup"].get("closed"), "The exact synthetic flag fixture did not close cleanly.")
                states["bystander"] = bystander_state()
                require(states["bystander"] == baseline, "The existing part changed during the round trip.")
            evidence["closeBystander"] = fixture("close", fixture="dimension")
            evidence["finalInventory"] = read_windows()
            require(evidence["finalInventory"] == [], "The disposable trial did not leave an empty inventory.")
            for kind, states in evidence["types"].items():
                require(all(states[step]["wrongProofRefused"] for step in ("closed", "recovered")),
                        f"The {kind} predecessor negative was refused at an unexpected stage.")
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
