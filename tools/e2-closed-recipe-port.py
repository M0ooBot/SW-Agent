#!/usr/bin/env python3
"""Measure installed candidate closed-part package operations against disposable fixtures."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from pathlib import Path, PureWindowsPath
import re
from runpy import run_path
from subprocess import run
from time import monotonic, sleep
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
    parser.add_argument("--instance", help="Previously registered disposable instance for the public open split")
    parser.add_argument("--registered-codex", type=Path)
    parser.add_argument("--registered-profile", type=Path)
    open_control = parser.add_mutually_exclusive_group()
    open_control.add_argument("--interrupt-open-split", action="store_true",
                              help="Inject the scoped failure after the first native publication")
    open_control.add_argument("--prepare-open-split", action="store_true",
                              help="Prepare and measure the exact disposable master for a separate Release worker")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--only-split", action="store_true")
    mode.add_argument("--publish-split", action="store_true")
    mode.add_argument("--interrupt-split", action="store_true")
    mode.add_argument("--open-split-proof", action="store_true")
    mode.add_argument("--open-split-public", action="store_true",
                      help="Exercise publication, withdrawal and inverse using the normal visible confirmation buttons")
    mode.add_argument("--restore-incomplete-split", type=Path)
    args = parser.parse_args()
    if (args.interrupt_open_split or args.prepare_open_split) and not args.open_split_public:
        parser.error("Open split controls require the registered public split mode.")
    if args.open_split_public and (not re.fullmatch(r"e2closedrecipe[0-9a-f]{12}", args.instance or "") or
                                   args.registered_codex is None or args.registered_profile is None):
        parser.error("The public open split needs a registered disposable instance and Windows Codex profile.")
    args.tray = True
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    read_pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    require(args.approval_helper.read_bytes() == (scripts / "approve-dev-write.ps1").read_bytes(),
            "The Windows-side helper differs from the reviewed script.")

    def win_path(path):
        return run(["wslpath", "-w", str(path)], capture_output=True, text=True, check=True).stdout.strip()

    earlier = None
    if args.restore_incomplete_split:
        run_receipt = json.loads(args.restore_incomplete_split.read_text(encoding="utf-8"))
        instance = run_receipt["instance"]
        earlier = run_receipt["Split configurations"]["result"]
        require(re.fullmatch(r"e2closedrecipe[0-9a-f]{12}", instance) and earlier["outcome"] == "verify_incomplete" and
                earlier["undo"] == "backup" and earlier["observed"]["stage"] == "verified" and
                earlier["observed"]["planHash"] == run_receipt["Split configurations"]["invocation"]["planHash"],
                "The supplied trace is not an exact retained disposable split receipt.")
    else:
        instance = args.instance if args.open_split_public else "e2closedrecipe" + uuid4().hex[:12]
    local = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                 "[Environment]::GetFolderPath('LocalApplicationData')"],
                capture_output=True, text=True, check=True).stdout.strip()
    local = Path(run(["wslpath", "-u", local], capture_output=True, text=True, check=True).stdout.strip())
    changes = local / f"SwAgentData-{instance}" / "changes"
    if args.open_split_public:
        args.shim_exe = local / f"SwAgentData-{instance}" / "bin" / "SwAgent.Shim.exe"
    evidence = {"instance": instance}

    try:
        if earlier is None:
            install = run([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--install-knowledge-zip", win_path(args.zip)],
                          capture_output=True, text=True, timeout=50)
            require(install.returncode == 0, install.stderr or install.stdout)
        with ExitStack() as stack:
            options = () if args.open_split_proof or args.open_split_public else ("--test-commands", "--test-approve-writes")
            tool = connect(args, stack, instance=instance, bridge_options=options)
            if args.open_split_public:
                registered = run_path(str(scripts / "e2-registered-client.py"))["registered_tool"]

                def tool(name, *, deadline=None, **parameters):
                    return registered(args.registered_codex, args.registered_profile, args.evidence.parent,
                                      name, parameters, deadline or monotonic() + 95)

                status = evidence["registeredStatus"] = tool("sw_status")
                require(status.get("ok"), status)

            def fixture(action, *, timeout=60, **extra):
                value = tool("test_job", what="closedRecipePortProbe", args={"action": action, **extra}, timeoutSeconds=timeout)
                require(value.get("ok"), value)
                return value["value"]

            def approved(action, destination, name, expect_success=True, **parameters):
                with ThreadPoolExecutor(max_workers=1) as pool:
                    pending = pool.submit(tool, name, deadline=monotonic() + 120, **parameters)
                    try:
                        change = read_pending(changes, pending, name, args.pid)
                        if args.open_split_public:
                            print(f"Ordinary confirmation pending: {action} {change} {destination}", flush=True)
                            result = pending.result(timeout=100)
                            evidence[action] = {"result": result}
                            require(bool(result.get("ok")) == expect_success and result.get("changeId") == change, result)
                            return result
                        call = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", win_path(args.approval_helper),
                                    "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                                    "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                    "-Action", action, "-Destination", destination, "-AsJson"], capture_output=True, text=True, timeout=25)
                        require(call.returncode == 0, call.stderr)
                        invocation = json.loads(call.stdout)
                        result = pending.result(timeout=100)
                        evidence[action] = {"invocation": invocation, "result": result}
                        if expect_success:
                            require(result.get("ok") and invocation["planHash"] == result["planHash"], result)
                        else:
                            require(not result.get("ok") and result.get("changeId") == change, result)
                        return result
                    except Exception:
                        stack.close()
                        raise

            if earlier is not None:
                prior = evidence["priorIncomplete"] = tool("sw_change", id=earlier["changeId"])
                require(prior == earlier, "The current durable receipt differs from the supplied disposable trace.")
                observed = prior["observed"]
                before = evidence["beforeWithdrawal"] = [tool("sw_query", code=f"Configurations({json.dumps(row['destination'])})")
                                                          for row in observed["items"]]
                require(all(result.get("ok") and len(result.get("value", [])) == 1 and
                    result["value"][0].get("Name") == item["configuration"]
                    for result, item in zip(before, observed["items"], strict=True)), "The retained native outputs could not be independently reopened.")
                withdrawn = approved("Withdraw configurations", observed["outputFolder"], "sw_undo_change", changeId=prior["changeId"])
                require([item["original"] for item in withdrawn["items"]] == [item["staged"] for item in observed["items"]],
                        "Withdrawal did not recover the exact prior publication fingerprints.")
                after = evidence["afterWithdrawal"] = [tool("sw_query", code=f"Configurations({json.dumps(row['destination'])})")
                                                         for row in observed["items"]]
                require(all(not result.get("ok") and "does not exist" in result["summary"] for result in after) and
                        tool("sw_query", code="OpenDocuments().Count").get("value") == 0, "The withdrawn outputs or CAD session did not verify.")
                evidence["passed"] = True
                return

            if args.only_split or args.publish_split or args.interrupt_split or args.open_split_proof or args.open_split_public:
                prepared = tool("test_job", what="undoProbe", args=dict(action="prepare", pid=args.pid, fixtureRun=args.fixture_run),
                                timeoutSeconds=60)
                require(prepared.get("ok"), prepared)
                folder = PureWindowsPath(prepared["value"]["folder"])
                baseline = evidence["splitBaseline"] = fixture("prepareSimpleSplit" if args.open_split_public else "prepareSplit",
                                                               fixture=folder.name.removeprefix("phaseD-undo-"))
                body = dict(id="split-configurations", params=dict(masters=[baseline["master"]], outputFolder=baseline["previewFolder"]))
                planned = evidence["dryRun"] = tool("sw_run_script", dryRun=True, **body)
                require(planned.get("dryRun") and planned.get("masterSha256") == baseline["masterState"]["sha256"] and
                        [row["configuration"] for row in planned["outputs"]] == ["Default", "Long"], planned)
                evidence["splitAfterDryRun"] = fixture("measureSplit", token=baseline["token"])
                require(evidence["splitAfterDryRun"] == baseline, "Planning changed the exact source or output directory.")
                if args.open_split_public:
                    if args.interrupt_open_split:
                        require(fixture("armFirstSplitPublication", token=baseline["token"]).get("armed"),
                                "The exact disposable split checkpoint did not arm.")
                    evidence["setup"] = fixture("probeOpenSplit", token=baseline["token"], timeout=60, leaveOpenForPublicSplit=True)
                    require("failure" not in evidence["setup"], evidence["setup"])

                    def sample():
                        return fixture("measurePublishedSplit", token=baseline["token"], expectOpenMaster=True)

                    def close_open_master(expected):
                        print(f"Close the exact archived disposable master without saving: {baseline['master']}", flush=True)
                        close_deadline = monotonic() + 120
                        while monotonic() < close_deadline:
                            docs = tool("sw_query", code="OpenDocuments()")
                            if docs.get("ok") and docs.get("value") == []:
                                break
                            sleep(2)
                        else:
                            raise TimeoutError("The independently verified disposable master was not closed.")
                        evidence["afterClosed"] = fixture("measurePublishedSplit", token=baseline["token"])
                        require(evidence["afterClosed"]["masterState"] == baseline["masterState"] and
                                evidence["afterClosed"]["outputs"] == expected["outputs"] and
                                evidence["afterClosed"]["documentCount"] == 0, evidence["afterClosed"])

                    initial = evidence["beforeOpenSplit"] = sample()
                    require(initial["outputs"] == {} and initial["liveMaster"]["defaultDepth"] == .024 and
                            initial["liveMaster"]["longDepth"] == .037 and initial["liveMaster"]["dirty"], initial)
                    planned = evidence["openDryRun"] = tool("sw_run_script", dryRun=True, **body)
                    require(planned.get("ok") and planned.get("masterOpen") and planned.get("dryRun") and
                            planned["masterSha256"] == baseline["masterState"]["sha256"] and sample() == initial, planned)
                    output = planned["outputFolder"]
                    if args.prepare_open_split:
                        print(f"Prepared the exact disposable master for an isolated Release worker: {baseline['master']}", flush=True)
                        evidence["preparedForRelease"] = True
                        return
                    if args.interrupt_open_split:
                        interrupted = approved("Split configurations", output, "sw_run_script", expect_success=False, **body)
                        recovery = interrupted["recovery"]
                        require(recovery["stage"] == "restored" and [item["stage"] for item in recovery["items"]] ==
                                ["restored", "restored"] and recovery["items"][0]["staged"] and
                                recovery["items"][1]["staged"] is None, recovery)
                        evidence["afterInterruption"] = sample()
                        require(evidence["afterInterruption"] == initial, evidence["afterInterruption"])
                        evidence["afterInterruptionArchives"] = fixture("verifyRetainedSplitArchives", token=baseline["token"],
                                                                        change=interrupted["changeId"])
                        close_open_master(initial)
                        evidence["passed"] = True
                        return
                    published = approved("Split configurations", output, "sw_run_script", **body)
                    live = evidence["published"] = sample()
                    require(live["liveMaster"] == initial["liveMaster"] and
                            {name: state["depthMetres"] for name, state in live["outputs"].items()} ==
                            {"Default": .024, "Long": .037} and
                            [state["disk"] for state in live["outputs"].values()] ==
                            [item["staged"] for item in published["items"]], live)
                    repeat = evidence["refusedOverwrite"] = tool("sw_run_script", **body)
                    require(not repeat.get("ok") and sample() == live, repeat)
                    undone = approved("Withdraw configurations", output, "sw_undo_change", changeId=published["changeId"])
                    withdrawn = evidence["withdrawn"] = sample()
                    require(withdrawn["outputs"] == {} and withdrawn["liveMaster"] == initial["liveMaster"], withdrawn)
                    approved("Restore configurations", output, "sw_undo_change", changeId=undone["changeId"])
                    restored = evidence["inverse"] = sample()
                    require(restored["liveMaster"] == initial["liveMaster"] and
                            {name: (state["depthMetres"], state["disk"]["sha256"]) for name, state in restored["outputs"].items()} ==
                            {name: (state["depthMetres"], state["disk"]["sha256"]) for name, state in live["outputs"].items()}, restored)
                    close_open_master(restored)
                    evidence["passed"] = True
                    return
                if args.open_split_proof:
                    result = evidence["openSplit"] = fixture("probeOpenSplit", token=baseline["token"], timeout=85)
                    require(result.get("verified") and result["depths"] == {"Default": .024, "Long": .037} and
                            result["after"] == baseline, result)
                    require(tool("sw_query", code="OpenDocuments().Count").get("value") == 0,
                            "The private open split left a native fixture open.")
                    evidence["passed"] = True
                    return
                if args.interrupt_split:
                    require(fixture("armFirstSplitPublication", token=baseline["token"]).get("armed"), "The checkpoint did not arm.")
                    interrupted = approved("Split configurations", planned["outputFolder"], "sw_run_script",
                                           expect_success=False, **body)
                    recovery = interrupted["recovery"]
                    require(recovery["stage"] == "restored" and [item["stage"] for item in recovery["items"]] == ["restored", "restored"] and
                            recovery["items"][0]["staged"] and recovery["items"][1]["staged"] is None, recovery)
                    observed = evidence["afterInterruption"] = fixture("measurePublishedSplit", token=baseline["token"])
                    require(observed["outputs"] == {} and observed["siblings"] == [] and observed["documentCount"] == 0, observed)
                    evidence["passed"] = True
                    return
                if args.publish_split:
                    output = planned["outputFolder"]
                    published = approved("Split configurations", output, "sw_run_script", **body)
                    sample = evidence["published"] = fixture("measurePublishedSplit", token=baseline["token"])
                    require({name: state["depthMetres"] for name, state in sample["outputs"].items()} ==
                            {"Default": .020, "Long": .032}, sample)
                    require([state["disk"] for state in sample["outputs"].values()] ==
                            [item["staged"] for item in published["items"]], "The reopened files differ from the publication receipt.")
                    sibling = Path(run(["wslpath", "-u", output], check=True, text=True, capture_output=True).stdout.strip()) / "unrelated.txt"
                    with sibling.open("x", encoding="utf-8") as handle:
                        handle.write("A later unrelated file.\n")
                    undone = approved("Withdraw configurations", output, "sw_undo_change", changeId=published["changeId"])
                    withdrawn = evidence["withdrawn"] = fixture("measurePublishedSplit", token=baseline["token"])
                    require(withdrawn["outputs"] == {} and withdrawn["siblings"] == [sibling.name], withdrawn)
                    approved("Restore configurations", output, "sw_undo_change", changeId=undone["changeId"])
                    restored = evidence["replayed"] = fixture("measurePublishedSplit", token=baseline["token"])
                    require(restored["siblings"] == [sibling.name] and sibling.read_text() == "A later unrelated file.\n" and
                            {name: (state["depthMetres"], state["disk"]["sha256"]) for name, state in restored["outputs"].items()} ==
                            {name: (state["depthMetres"], state["disk"]["sha256"]) for name, state in sample["outputs"].items()},
                            restored)
                    require(tool("sw_query", code="OpenDocuments().Count").get("value") == 0, "A native fixture remained open.")
                    evidence["passed"] = True
                    return
                measured = evidence["privateSplit"] = fixture("probeSplit", token=baseline["token"])
                evidence["splitAfterStage"] = fixture("measureSplit", token=baseline["token"])
                require(evidence["splitAfterStage"] == baseline, "The private stage changed the exact source or output directory.")
                require(measured.get("verified") and measured.get("depthMetres") == {"Default": .020, "Long": .032}, measured)
                evidence["passed"] = True
                return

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

            up = evidence["upgrade"] = approved("Upgrade", path, "sw_run_script", **body)
            evidence["upgrade"] = evidence.pop("Upgrade")
            new = evidence["upgraded"] = fixture("measureUpgrade", fixture=fixture_id)
            require(new["savedVersion"] == old["writerVersion"] and new["sha256"] != old["sha256"],
                    "The installed package did not publish a different file in the current writer version.")
            skipped = evidence["alreadyCurrent"] = tool("sw_run_script", **body)
            require(skipped.get("ok") and skipped.get("skipped") is True and fixture("measureUpgrade", fixture=fixture_id) == new,
                    "The already-current run did not skip without a write.")
            evidence["undo"] = approved("Restore", path, "sw_undo_change", changeId=up["changeId"])
            evidence["undo"] = evidence.pop("Restore")
            restored = evidence["restored"] = fixture("measureUpgrade", fixture=fixture_id)
            require(restored["savedVersion"] == old["savedVersion"] and restored["sha256"] == old["sha256"],
                    "The closed restore did not recover the exact original older bytes.")
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
