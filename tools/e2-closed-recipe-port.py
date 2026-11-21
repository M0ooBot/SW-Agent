#!/usr/bin/env python3
"""Measure the installed Debug package upgrade against a disposable older native part."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from pathlib import Path, PureWindowsPath
from runpy import run_path
from subprocess import run
from time import monotonic
from uuid import uuid4


def require(condition, evidence):
    if not condition:
        raise RuntimeError(evidence)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run")
    parser.add_argument("zip", type=Path)
    parser.add_argument("approval_helper", type=Path)
    parser.add_argument("evidence", type=Path)
    args = parser.parse_args()
    args.tray = True
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    read_pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    require(args.approval_helper.read_bytes() == (scripts / "approve-dev-write.ps1").read_bytes(),
            "The Windows-side helper differs from the reviewed script.")

    def win_path(path):
        return run(["wslpath", "-w", str(path)], capture_output=True, text=True, check=True).stdout.strip()

    instance = "e2closedrecipe" + uuid4().hex[:12]
    local = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                 "[Environment]::GetFolderPath('LocalApplicationData')"],
                capture_output=True, text=True, check=True).stdout.strip()
    local = Path(run(["wslpath", "-u", local], capture_output=True, text=True, check=True).stdout.strip())
    changes = local / f"SwAgentData-{instance}" / "changes"
    evidence = {"instance": instance}

    try:
        install = run([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--install-knowledge-zip", win_path(args.zip)],
                      capture_output=True, text=True, timeout=50)
        require(install.returncode == 0, install.stderr or install.stdout)
        with ExitStack() as stack:
            tool = connect(args, stack, instance=instance, bridge_options=("--test-commands", "--test-approve-writes"))

            def fixture(action, **extra):
                value = tool("test_job", what="closedRecipePortProbe", args={"action": action, **extra}, timeoutSeconds=60)
                require(value.get("ok"), value)
                return value["value"]

            old = evidence["original"] = fixture("prepareUpgrade")
            path = old["path"]
            fixture_id = PureWindowsPath(path).parent.name.removeprefix("phaseE-recipe-")
            body = {"id": "upgrade-file-version", "params": {"targets": [path]}}
            multiple = evidence["multipleTargetsRefused"] = tool("sw_run_script", id=body["id"], params={"targets": [path, path]})
            require(not multiple.get("ok") and "exactly one closed standalone part" in multiple.get("summary", ""), multiple)
            plan = evidence["dryRun"] = tool("sw_run_script", dryRun=True, **body)
            require(plan.get("ok") and plan.get("dryRun") is True and plan.get("skipped") is False,
                    f"The older closed part did not produce a dry-run plan: {plan}")
            require(fixture("measureUpgrade", fixture=fixture_id) == old, "Dry run changed the fixture.")

            def approved(action, name, **parameters):
                with ThreadPoolExecutor(max_workers=1) as pool:
                    pending = pool.submit(tool, name, deadline=monotonic() + 120, **parameters)
                    try:
                        change = read_pending(changes, pending, name, args.pid)
                        call = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", win_path(args.approval_helper),
                                    "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                                    "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                    "-Action", action, "-Destination", path, "-AsJson"], capture_output=True, text=True, timeout=25)
                        require(call.returncode == 0, call.stderr)
                        invocation = json.loads(call.stdout)
                        result = pending.result(timeout=100)
                        require(result.get("ok") and invocation["planHash"] == result["planHash"], result)
                        return {"invocation": invocation, "result": result}
                    except Exception:
                        stack.close()
                        raise

            up = evidence["upgrade"] = approved("Upgrade", "sw_run_script", **body)
            new = evidence["upgraded"] = fixture("measureUpgrade", fixture=fixture_id)
            require(new["savedVersion"] == old["writerVersion"] and new["sha256"] != old["sha256"],
                    "The installed package did not publish a different file in the current writer version.")
            skipped = evidence["alreadyCurrent"] = tool("sw_run_script", **body)
            require(skipped.get("ok") and skipped.get("skipped") is True and fixture("measureUpgrade", fixture=fixture_id) == new,
                    "The already-current run did not skip without a write.")
            evidence["undo"] = approved("Restore", "sw_undo_change", changeId=up["result"]["changeId"])
            restored = evidence["restored"] = fixture("measureUpgrade", fixture=fixture_id)
            require(restored["savedVersion"] == old["savedVersion"] and restored["sha256"] == old["sha256"],
                    "The closed restore did not recover the exact original older bytes.")
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
