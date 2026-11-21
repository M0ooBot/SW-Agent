#!/usr/bin/env python3
"""Verify the opted-in public two-part restore and its fresh inverse."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
from math import isclose
from pathlib import Path
from runpy import run_path
from shutil import copyfile
from subprocess import run
from tempfile import TemporaryDirectory
from time import monotonic, sleep
import tomllib
from uuid import uuid4


BATCH_CODE = ('foreach (var target in ctx.Params.GetFiles("targets")) { Kit.Docs.EditClosedPart(target, '
              'part => { using (Kit.Batch(part)) { Kit.Features.SetDrivingDimension(part, '
              'ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } Kit.Docs.Save(part); }); }')
LIVE_CODE = ('Kit.Docs.EditOpenPart(ctx.Params.GetFiles("targets")[0], part => { using (Kit.Batch(part)) '
             '{ Kit.Features.SetDrivingDimension(part, ctx.Params.GetString("dimension"), ctx.Params.GetNumber("metres")); } });')


def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--instance", help="Exact isolated installed plugin instance")
    parser.add_argument("--codex-exe", type=Path)
    parser.add_argument("--codex-home", type=Path)
    parser.add_argument("--resume", type=Path, help="Resume a completed closed edit from the previous harness evidence")
    parser.add_argument("--native-parent-rehearsal", choices=("success", "compensate"),
                        help="Test the in-place native sequence on a separate mated clean divergent fixture")
    parser.add_argument("--confirm-stopped-recovery", action="store_true",
                        help="Confirm compensation of the exact stopped read-only child and split mate")
    parser.add_argument("--rehearse-forward-inverse", action="store_true",
                        help="Also verify dirty-child replay beneath the already-dirty parent")
    parser.add_argument("--require-native-backups", action="store_true",
                        help="Verify durable live and saved archives of both children and the genuinely dirty parent")
    exercises = parser.add_mutually_exclusive_group()
    exercises.add_argument("--exercise-public-loaded-child", action="store_true",
                           help="Verify loaded-child refusal with the Debug forward gate disabled, or use the Stop recovery exercise")
    exercises.add_argument("--exercise-loaded-forward", action="store_true",
                           help="Reproduce public forward refusal and privately measure the loaded child Batch")
    exercises.add_argument("--exercise-native-parent", action="store_true",
                           help="Wait for native assembly Modify, Save and Undo and verify public would-close refusal")
    exercises.add_argument("--prepare-only", action="store_true",
                           help="Prepare the exact loaded fixture for a later separately attached host trial")
    exercises.add_argument("--exercise-failure", choices=("first-release", "first-replacement"),
                           help="Inject a synchronous checked worker failure and verify full public compensation")
    exercises.add_argument("--exercise-mate", action="store_true",
                           help="Inject one native fixture mate after actual approval and first release")
    exercises.add_argument("--exercise-stop", action="store_true",
                           help="Force the real Stop now handler after the first exact replacement, then confirm recovery")
    exercises.add_argument("--exercise-bridge-restart", action="store_true",
                           help="End and restart the exact installed bridge after the first replacement, then confirm recovery")
    exercises.add_argument("--exercise-release", action="store_true",
                        help="Pause after first component release for the coordinator's tray Release input")
    exercises.add_argument("--exercise-native-metadata", action="store_true",
                           help="Refuse a loaded child with a native document appearance difference")
    exercises.add_argument("--exercise-clean-metadata", action="store_true",
                           help="Refuse actual native clear-flag metadata divergence in a loaded child")
    args = parser.parse_args()
    if args.confirm_stopped_recovery and not args.exercise_public_loaded_child:
        parser.error("The stopped recovery exercise requires the loaded child control.")
    registered = any((args.instance, args.codex_exe, args.codex_home))
    if registered and (not args.instance or not args.codex_exe or not args.codex_exe.is_file() or
                       not args.codex_home or not args.codex_home.is_dir()):
        parser.error("Registered runs require the exact isolated instance, Windows Codex executable, and scratch Codex home.")
    if args.exercise_bridge_restart and not registered:
        parser.error("The full bridge restart control requires the guarded registered installation.")
    if args.native_parent_rehearsal and (not args.exercise_native_parent or args.resume):
        parser.error("The clean-parent rehearsal requires a fresh native parent fixture and a new desktop Undo.")
    if args.rehearse_forward_inverse and not args.exercise_loaded_forward:
        parser.error("The inverse rehearsal requires the loaded forward exercise.")
    args.tray = True
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    earlier = json.loads(args.resume.read_text(encoding="utf-8")) if args.resume else None
    instance = earlier["instance"] if earlier else args.instance or "e2loaded" + uuid4().hex[:12]
    if args.instance and instance != args.instance:
        parser.error("The resumed evidence must come from the exact installed instance.")
    local = run(["cmd.exe", "/d", "/c", "echo %LOCALAPPDATA%"], check=True,
                capture_output=True, text=True).stdout.strip()
    root = Path(run(["wslpath", "-u", local], check=True,
                    capture_output=True, text=True).stdout.strip()) / f"SwAgentData-{instance}"
    evidence = {"instance": instance, "passed": False}
    if registered:
        require(args.app.resolve() == (root.parent / f"SwAgent-{instance}" / "app").resolve(),
                "The registered trial does not identify the installed isolated app directory.")
        args.shim_exe = root / "bin" / "SwAgent.Shim.exe"
        profile = args.codex_home.resolve()
        marketplace = f"sw-agent-codex-{instance}"
        config = tomllib.loads((profile / "config.toml").read_text(encoding="utf-8-sig"))
        require(config.get("plugins") == {f"sw-agent@{marketplace}": {"enabled": True}} and
                not config.get("mcp_servers"), "Use a scratch profile with only its isolated SW-Agent registration.")
        candidates = list((profile / "plugins" / "cache" / marketplace / "sw-agent").glob("*/.mcp.json"))
        require(len(candidates) == 1, "The exact registered SW-Agent launcher is unavailable.")
        registered_servers = json.loads(candidates[0].read_text(encoding="utf-8-sig"))["mcpServers"]
        shim = run(["wslpath", "-w", str(args.shim_exe)], capture_output=True,
                   text=True, check=True).stdout.strip()
        require(len(registered_servers) == 1 and registered_servers.get("swagent", {}).get("command", "").casefold() == shim.casefold()
                and registered_servers["swagent"]["args"] == ["--caller", "windows", "--instance", instance],
                "The registered launcher does not bind the exact isolated instance.")
        registered_tool = run_path(str(scripts / "e2-registered-client.py"))["registered_tool"]
        evidence["publicClient"] = "registered Windows Codex SW-Agent plugin"

        def public_tool(name, *, deadline, **fields):
            return registered_tool(args.codex_exe, args.codex_home, args.evidence.resolve().parent, name, fields, deadline)

    try:
        with ExitStack() as stack:
            local_tools = Path(stack.enter_context(TemporaryDirectory(dir=args.app)))
            helper_copy = local_tools / "approve-dev-write.ps1"
            copyfile(scripts / "approve-dev-write.ps1", helper_copy)
            helper = run(["wslpath", "-w", str(helper_copy)], check=True,
                         capture_output=True, text=True).stdout.strip()
            bridge_options = ("--test-commands", "--test-approve-writes")
            if args.exercise_stop or args.confirm_stopped_recovery:
                stop_copy = local_tools / "invoke-dev-input-control.ps1"
                copyfile(scripts / stop_copy.name, stop_copy)
                stop_helper = run(["wslpath", "-w", str(stop_copy)], check=True,
                                  capture_output=True, text=True).stdout.strip()
            if args.exercise_bridge_restart:
                fault_copy = local_tools / "invoke-dev-bridge-fault.ps1"
                copyfile(scripts / fault_copy.name, fault_copy)
                fault_helper = run(["wslpath", "-w", str(fault_copy)], check=True,
                                   capture_output=True, text=True).stdout.strip()
            if args.exercise_release or args.exercise_stop or args.exercise_bridge_restart or args.confirm_stopped_recovery:
                bridge_options += ("--test-delay-work", "1")
            expected_documents = (4 if args.exercise_native_parent else 3) if earlier else 0
            bridge_stack = stack.enter_context(ExitStack())
            tool = connect(args, bridge_stack, instance=instance, bridge_options=bridge_options, expected_documents=expected_documents)

            public = public_tool if registered else tool

            def fixture(action, **fields):
                result = tool("test_job", what="undoProbe", args=dict(action=action, **fields), timeoutSeconds=90,
                              deadline=monotonic() + 100)
                require(result.get("ok"), f"The test fixture action {action} failed.")
                return result["value"]

            def stop_loaded(future, expected_change):
                point = "child-release"
                limit = monotonic() + 90
                while monotonic() < limit and not future.done():
                    try:
                        status = json.loads((root / "status.json").read_text(encoding="utf-8-sig"))
                    except (OSError, ValueError):
                        sleep(.15)
                        continue
                    active = status.get("writeChange") or {}
                    change = active.get("changeId")
                    if (active.get("stage") == "acting" and change and
                            expected_change == change and
                            any(f"{change}: {point}" in log.read_text(encoding="utf-8", errors="replace")
                                for log in (root / "logs").glob("worker-*.log"))):
                        break
                    sleep(.15)
                else:
                    raise RuntimeError(f"Stopped waiting for the exact loaded {point} acting checkpoint.")
                evidence["beforeLoadedStopStatus"] = status
                stopped = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", stop_helper,
                               "-Action", "Stop", "-Instance", instance, "-BridgePid",
                               str(status["bridge"]["pid"]), "-JobId", status["running"]["id"], "-ChangeId", change,
                               "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks",
                               str(args.utc_start_ticks)], capture_output=True, text=True, timeout=38)
                require(stopped.returncode == 0, f"The exact loaded Stop now control failed: {stopped.stderr}")
                evidence["loadedStop"] = json.loads(stopped.stdout)
                result = future.result(timeout=150)
                evidence["loadedInterrupted"] = result
                record = json.loads((root / "changes" / f"{change}.json").read_text(encoding="utf-8-sig"))
                evidence["loadedInterruptedRecord"] = record
                intent_path = root / "backups" / change / "loaded-child-intent.json"
                require(intent_path.is_file(), "The interrupted operation did not retain the durable loaded-child intent.")
                intent = json.loads(intent_path.read_text(encoding="utf-8-sig"))
                evidence["loadedInterruptedIntent"] = intent
                require(not result.get("ok") and result.get("changeId") == change, "Stop reported the wrong loaded outcome.")
                require(intent["ChangeId"] == change and all(intent[row]["LiveFile"] and intent[row]["SavedFile"]
                        for row in ("Target", "Parent", "Sibling")), "Stop intent omitted separately retained native pairs.")
                observed = tool("test_job", what="undoProbe", args={"action": "measureInterruptedForward",
                    "closedChange": edit["changeId"], "interruptedChange": change, "archiveAndClose": False}, timeoutSeconds=90,
                    deadline=monotonic() + 115)
                evidence["loadedInterruptedRestart"] = observed
                require(observed.get("ok") and observed.get("value", {}).get("OriginalFilesUnchanged"),
                        "The fresh worker did not establish the measured state on the exact fixture.")
                return result

            def action(label, verb, name, **fields):
                nonlocal tool, bridge_stack
                with ThreadPoolExecutor(max_workers=1) as executor:
                    budget = 120 if args.exercise_bridge_restart and label == "restore" else 300
                    result = executor.submit(public, name, deadline=monotonic() + budget, **fields)
                    change = pending(root / "changes", result, name, args.pid)
                    status = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", helper,
                                  "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                                  "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                  "-Action", verb, "-Destination", first, "-AsJson"],
                                 capture_output=True, text=True, timeout=45)
                    require(status.returncode == 0, f"The scoped {verb} review was refused: {status.stderr}")
                    evidence[label + "Approval"] = json.loads(status.stdout)
                    if label == "loadedUndo" and args.confirm_stopped_recovery:
                        return stop_loaded(result, change)
                    if label == "restore" and (args.exercise_release or args.exercise_stop or args.exercise_bridge_restart):
                        point = "first-release" if args.exercise_release else "first-replacement"
                        limit = monotonic() + 150
                        while monotonic() < limit and not result.done():
                            if any(f"{change}: {point}" in log.read_text(encoding="utf-8", errors="replace")
                                   for log in (root / "logs").glob("worker-*.log")):
                                break
                            sleep(.15)
                        else:
                            raise RuntimeError(f"Stopped waiting for the exact {point} checkpoint.")
                        if args.exercise_bridge_restart:
                            status = json.loads((root / "status.json").read_text(encoding="utf-8-sig"))
                            stopped = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", fault_helper,
                                           "-Instance", instance, "-BridgePid", str(status["bridge"]["pid"]),
                                           "-JobId", status["running"]["id"], "-ChangeId", change,
                                           "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks)],
                                          capture_output=True, text=True, timeout=24)
                            require(stopped.returncode == 0, f"The guarded bridge interruption failed: {stopped.stderr}")
                            evidence["bridgeFault"] = json.loads(stopped.stdout)
                            bridge_stack.close()
                            bridge_stack = stack.enter_context(ExitStack())
                            tool = connect(args, bridge_stack, instance=instance,
                                           bridge_options=("--test-commands", "--test-approve-writes"), expected_documents=3)
                            restarted_status = json.loads((root / "status.json").read_text(encoding="utf-8-sig"))
                            require(restarted_status["bridge"]["pid"] != evidence["bridgeFault"]["bridgePid"],
                                    "The original bridge process still owns the isolated profile.")
                            evidence["restartedBridge"] = restarted_status["bridge"]
                        elif args.exercise_stop:
                            status = json.loads((root / "status.json").read_text(encoding="utf-8-sig"))
                            job = status["running"]["id"]
                            evidence["beforeStopStatus"] = {"bridge": status["bridge"], "worker": status.get("worker")}
                            stopped = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", stop_helper,
                                           "-Action", "Stop", "-Instance", instance, "-BridgePid",
                                           str(status["bridge"]["pid"]), "-JobId", job, "-ChangeId", change,
                                           "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks",
                                           str(args.utc_start_ticks)], capture_output=True, text=True, timeout=40)
                            require(stopped.returncode == 0, f"The guarded Stop now control failed: {stopped.stderr}")
                            evidence["stop"] = json.loads(stopped.stdout)
                        else:
                            print(f"First component released for {change}. Use the tray Release input now.", flush=True)
                    if args.exercise_bridge_restart and label == "restore":
                        try:
                            evidence["interruptedClient"] = result.result()
                        except (OSError, RuntimeError, TimeoutError) as error:
                            evidence["interruptedClient"] = str(error)
                        report = public("sw_change", id=change, waitSeconds=3, deadline=monotonic() + 25)
                    else:
                        report = result.result(timeout=240)
                evidence[label] = report
                require(report.get("changeId") == change, "The final report differs from the approved change.")
                return report

            def close_fixture(change_id):
                evidence["cleanup"] = fixture("closePublicBatch", changeId=change_id)
                evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                require(evidence["cleanup"].get("closedOwnedFixtures") and evidence["inventory"].get("value") == [],
                        "The verified parent archive or independently verified empty cleanup is missing.")

            prepare_mode = "public-batch-prepare"
            if args.native_parent_rehearsal or args.exercise_loaded_forward or args.exercise_public_loaded_child:
                prepare_mode = "public-native-mated-parent-prepare"
            elif args.exercise_native_parent:
                prepare_mode = "public-native-parent-prepare"
            prepared = earlier["prepared"] if earlier else fixture("restoreAssemblyComponent", mode=prepare_mode, pid=args.pid)
            evidence["prepared"] = prepared
            require(prepared.get("prepared") and prepared.get("remainingDocuments") == 0, "Fixture preparation failed.")
            first, second = prepared["targetPath"], prepared["followerPath"]
            edit = earlier["edit"] if earlier else action("edit", "Edit", "sw_run_snippet", code=BATCH_CODE, effects="modifies-models",
                          purpose="Save both exact closed disposable parts at 30 mm", targets=[first, second],
                          params={"dimension": "D1@Boss-Extrude1", "metres": .030})
            require(edit.get("outcome") == "ok" and edit.get("undo") == "backup", "The public closed batch did not verify.")
            if args.exercise_public_loaded_child:
                initial = fixture("openPublicLoadedChild", changeId=edit["changeId"])
                evidence["before"] = initial
                params = {"dimension": "D1@Boss-Extrude1", "metres": .022}
                if not args.confirm_stopped_recovery:
                    refusal = public("sw_run_snippet", code=LIVE_CODE, effects="edits-open-document",
                                     purpose="Verify loaded-child refusal with the Debug forward gate disabled", targets=[first], params=params,
                                     deadline=monotonic() + 45)
                    evidence["clearParentRefusal"] = refusal
                    require(not refusal.get("ok") and "no independently verified native restore route" in refusal.get("error", {}).get("message", "") and
                            initial["parentPath"] in refusal.get("error", {}).get("message", ""),
                            "The disabled forward gate should name the clean parent and refuse before its native solve.")
                evidence["dirtyBaseline"] = fixture("markPublicLoadedChildParentDirty")
                require(evidence["dirtyBaseline"]["ParentHasUnsavedPlaneRename"],
                        "The parent must contain a genuine unsaved change before the public edit.")
                if args.confirm_stopped_recovery:
                    result = public("sw_run_snippet", code=LIVE_CODE, effects="edits-open-document",
                                    purpose="Edit the scoped loaded child to 22 mm in memory",
                                    targets=[first], params=params, deadline=monotonic() + 180)
                    evidence["publicLoadedEdit"] = result
                    require(result.get("ok"), "The opted-in loaded edit did not verify.")
                    forward = fixture("observePublicLoadedChild")
                    evidence["forwardIndependentSample"] = forward
                    require(forward["Child"]["Dirty"] and isclose(forward["Child"]["Depth"], .022)
                            and isclose(forward["DiskChild"]["Depth"], .030)
                            and forward["ParentHasUnsavedPlaneRename"]
                            and all(isclose(point[2], .062) for point in forward["Assembly"]["MateEntities"].values()),
                            "The independent sample did not prove the forward state.")
                    undo = action("loadedUndo", "Restore", "sw_undo_change", changeId=result["changeId"])
                    evidence["publicLoadedUndo"] = undo
                    require(undo.get("loadedReleaseSha256") and undo.get("recoveryRequires"), "The exact stopped release proof is missing.")
                    recovered = action("confirmedRecovery", "Restore", "sw_undo_change", changeId=undo["changeId"])
                    evidence["confirmedRecovery"] = recovered
                    require(recovered.get("ok") and recovered.get("outcome") == "recovered"
                            and recovered.get("recoveredReleasedChild") and recovered.get("automaticUndo") is False
                            and not recovered.get("undo") and recovered.get("stoppedClosureProof")
                            and recovered.get("solvedClosureProof"),
                            "The fresh confirmed compensation did not verify or claimed an unsupported inverse.")
                    stale = public("sw_undo_change", changeId=result["changeId"], deadline=monotonic() + 30)
                    evidence["staleOriginalRestore"] = stale
                    require(stale.get("outcome") == "preflight_failed" and not stale.get("ok"),
                            "The original forward record cannot authorize a restore after the parent stamp changes.")
                    stale_record = json.loads((root / "changes" / f"{stale['changeId']}.json").read_text(encoding="utf-8"))
                    require([stage["stage"] for stage in stale_record["stages"]] == ["queued", "preflight", "done"],
                            "The stale original record advanced beyond preflight.")
                    measured = tool("test_job", what="undoProbe", args={"action": "measureInterruptedForward",
                        "closedChange": edit["changeId"], "interruptedChange": undo["changeId"],
                        "recoveryChange": recovered["changeId"], "archiveAndClose": True}, timeoutSeconds=105,
                        deadline=monotonic() + 115)
                    evidence["confirmedRecoveryNative"] = measured
                    sample = measured.get("value", {})
                    require(measured.get("ok") and sample.get("OriginalFilesUnchanged") and not sample.get("ChildReadOnly")
                            and sample.get("Child", {}).get("Dirty") and isclose(sample["Child"]["Depth"], .022)
                            and isclose(sample["SavedChild"]["Depth"], .030) and sample.get("solvedMate")
                            and all(isclose(point[2], .062) for point in sample["Assembly"]["MateEntities"].values())
                            and sample.get("recoveredClosure") and sample.get("cleanup", {}).get("Remaining") == 0,
                            "Independent native observation did not prove exact recovered depth, solved mate and cleanup.")
                    evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                    require(evidence["inventory"].get("value") == [], "The exact recovered fixture did not cleanly close.")
                    evidence["passed"] = True
                    return
                result = public("sw_run_snippet", code=LIVE_CODE, effects="edits-open-document",
                                purpose="Check whether an unproven loaded child edit is safely refused",
                                targets=[first], params=params, deadline=monotonic() + 120)
                evidence["dirtyParentRefusal"] = result
                require(not result.get("ok") and result.get("outcome") == "preflight_failed"
                        and initial["parentPath"] in result.get("error", {}).get("message", "")
                        and "no independently verified native restore route" in result["error"]["message"],
                        "The genuine dirty parent must be named and refused before the loaded child changes.")
                record = json.loads((root / "changes" / f"{result['changeId']}.json").read_text(encoding="utf-8"))
                require([stage["stage"] for stage in record["stages"]] == ["queued", "preflight", "done"],
                        "The refused loaded child edit crossed an act boundary.")
                final = fixture("observePublicLoadedChild")
                evidence["afterRefusal"] = final
                require(all(value == final[key] for key, value in evidence["dirtyBaseline"].items()
                            if key != "IndependentDiskCopy"), "The refused edit changed the live assembly or saved files.")
                evidence["cleanupSample"] = fixture("sealPublicLoadedChildCleanup")
                evidence["cleanup"] = fixture("closeNativeParentUndo")
                evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                require(evidence["inventory"].get("value") == [], "The public fixture did not cleanly close.")
                evidence["passed"] = True
                return

            if args.exercise_loaded_forward:
                initial = fixture("openNativeParentUndo", changeId=edit["changeId"])
                evidence["before"] = initial
                refused = public("sw_run_snippet", code=LIVE_CODE, effects="edits-open-document",
                                 purpose="Check the exact loaded standalone child through the public guard",
                                 targets=[first], params={"dimension": "D1@Boss-Extrude1", "metres": .022},
                                 deadline=monotonic() + 30)
                evidence["publicForwardRefusal"] = refused
                require(not refused.get("ok") and refused.get("outcome") == "preflight_failed"
                        and "independently owned" in refused.get("error", {}).get("message", ""),
                        "The exact live edit did not reach the expected loaded-child ownership refusal.")
                record = json.loads((root / "changes" / f"{refused['changeId']}.json").read_text(encoding="utf-8"))
                evidence["forwardRefusalStages"] = [step["stage"] for step in record["stages"]]
                require(evidence["forwardRefusalStages"] == ["queued", "preflight", "done"],
                        "The public loaded-child refusal advanced beyond preflight.")
                observed = tool("test_job", what="undoProbe", args={"action": "rehearseLoadedForwardInverse" if args.rehearse_forward_inverse
                                                                    else "rehearseLoadedForward"},
                                timeoutSeconds=90, deadline=monotonic() + 100)
                result = observed.get("value") if observed.get("ok") else None
                evidence["forwardRehearsal"] = result or observed
                if not result or result.get("cleanupEligible") or not result.get("afterChildOnly"):
                    cleanup = tool("test_job", what="undoProbe", args={"action": "closeNativeParentUndo"},
                                   timeoutSeconds=90, deadline=monotonic() + 100)
                    evidence["cleanup"] = cleanup
                if evidence.get("cleanup", {}).get("ok"):
                    evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                    require(evidence["inventory"].get("value") == [], "The exact loaded forward test fixture did not close.")
                evidence["passed"] = bool(result and result.get("forwardVerified") and result.get("cleanupEligible")
                                          and evidence.get("cleanup", {}).get("ok")
                                          and (not args.rehearse_forward_inverse or result.get("inverseVerified")))
                return
            if args.exercise_native_parent:
                initial = fixture("openNativeParentUndo", changeId=edit["changeId"])
                evidence["before"] = initial
                require(isclose(initial["liveMetres"], .020, abs_tol=1e-7) and not initial["saveFlag"],
                        "The native Undo fixture must start clean at 20 mm.")
                print(f"Active parent {initial['parentPath']}. Use native Modify for {initial['feature']} and save 25 mm.",
                      flush=True)
                require(input("Enter saved after the native Save: ").strip() == "saved", "The native Save was not signalled.")
                saved = fixture("observeNativeParentSaved")
                evidence["saved"] = saved
                require(isclose(saved["diskMetres"], .025, abs_tol=1e-7), "The independent disk copy did not verify 25 mm.")
                print("Exact 25 mm native save independently verified. Invoke one native Undo now.", flush=True)
                require(input("Enter undone after the single native Undo: ").strip() == "undone", "The native Undo was not signalled.")
                undone = fixture("observeNativeParentUndo")
                evidence["afterUndo"] = undone
                refused = public("sw_undo_change", changeId=edit["changeId"], deadline=monotonic() + 35)
                evidence["publicRefusal"] = refused
                if refused.get("outcome") == "preflight_failed":
                    record = json.loads((root / "changes" / f"{refused['changeId']}.json").read_text(encoding="utf-8"))
                    evidence["refusalStages"] = [step["stage"] for step in record["stages"]]
                    require(evidence["refusalStages"] == ["queued", "preflight", "done"],
                            "The divergent parent reached an unexpected restore boundary.")
                final = fixture("observeNativeParentUndo")
                evidence["afterRefusal"] = final
                require(final == undone and not refused.get("ok"), "The restore did not preserve the exact observed parent state.")
                next_phase = "rehearsal" if args.native_parent_rehearsal else "cleanup"
                require(input(f"Enter {next_phase} once the original UI settings are restored: ").strip() == next_phase,
                        f"The exact fixture {next_phase} was not signalled.")
                if args.native_parent_rehearsal:
                    require(undone["divergentClean"], "The mated parent never reached its clean divergent baseline.")
                    mode = args.native_parent_rehearsal
                    rehearsal = fixture("rehearseCleanParentRestore", mode=mode, changeId=edit["changeId"])
                    evidence["rehearsal"] = rehearsal
                    if rehearsal.get("stage") == "partial":
                        before_parent, after_parent = rehearsal["beforeParent"], rehearsal["afterParent"]
                        evidence["safetyBoundaryObserved"] = (
                            before_parent["diskSha256"] == after_parent["diskSha256"]
                            and bool(rehearsal.get("failureStage"))
                            and [item["destination"] for item in rehearsal["items"]] == [first, second]
                            and all(item["backup"] for item in rehearsal["items"])
                        )
                        if rehearsal.get("retainedCleanupEligible"):
                            evidence["cleanup"] = fixture("closeNativeParentUndo")
                            evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                            require(evidence["inventory"].get("value") == [], "The exact retained fixture did not close.")
                            return
                        print("The clear-parent rehearsal retained both parent archives and the exact partial fixture.",
                              flush=True)
                        return
                    stage = rehearsal.get("stage")
                    expected = "verified" if mode == "success" else "compensated"
                    if stage == "compensated" and (
                        mode == "success" or "Synthetic disposable failure" not in (rehearsal.get("failure") or "")
                    ):
                        evidence["safetyBoundaryObserved"] = True
                        evidence["cleanup"] = fixture("closeNativeParentUndo")
                        evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                        require(evidence["inventory"].get("value") == [], "The compensated test fixture did not close.")
                        return
                    require(stage == expected, "The scoped native clean-parent proof did not verify.")
                    if mode == "success":
                        put_back = fixture("rehearseCleanParentRestore", mode="put-back")
                        evidence["rehearsalPutBack"] = put_back
                        require(put_back.get("stage") == "verified", "The narrow test-only inverse did not verify.")
                evidence["cleanup"] = fixture("closeNativeParentUndo")
                evidence["inventory"] = tool("sw_query", code="OpenDocuments()")
                require(evidence["cleanup"].get("closedOwnedFixtures") and evidence["inventory"].get("value") == [],
                        "The test archives or final inventory did not verify.")
                require(undone["divergentClean"] and
                        initial["parentPath"].casefold() in str(refused.get("error", {}).get("message", "")).casefold(),
                        "This native UI sequence did not establish the required clean divergence and named refusal.")
                evidence["passed"] = True
                return
            before = fixture("samplePublicBatch" if earlier and "before" in earlier else "openPublicBatch",
                             changeId=edit["changeId"])
            evidence["before"] = before
            check_pair(before, .030, .030)
            if args.prepare_only:
                evidence["passed"] = True
                return
            if args.exercise_clean_metadata:
                try:
                    changed = fixture("addClearPublicBatchChildProperty")
                    evidence["clearMetadata"] = changed
                    require(changed["nativeResult"] == 0 and changed["beforeStamp"] == changed["stamp"] and
                            not changed["saveFlag"] and not changed["diskSaveFlag"] and
                            changed["liveProperty"] and changed["diskProperty"] is None and changed["solidMatchesDisk"] and
                            changed["liveStrictContent"] != changed["diskStrictContent"],
                            "The exact COM property did not produce clear-flag metadata-only divergence.")
                    refused = public("sw_undo_change", changeId=edit["changeId"], deadline=monotonic() + 90)
                    evidence["clearMetadataRefusal"] = refused
                    message = refused.get("error", {}).get("message", "")
                    require(not refused.get("ok") and first in message and "does not match either exact approved native state" in message,
                            "The public restore did not name the exact clear divergent child in preflight.")
                    record = json.loads((root / "changes" / f"{refused['changeId']}.json").read_text(encoding="utf-8"))
                    evidence["clearMetadataRefusalStages"] = [stage["stage"] for stage in record["stages"]]
                    require(evidence["clearMetadataRefusalStages"] == ["queued", "preflight", "done"],
                            "The refused metadata change crossed a mutation boundary.")
                    after = fixture("observeClearPublicBatchChildProperty")
                    evidence["clearMetadataAfterRefusal"] = after
                    stable = ("liveProperty", "saveFlag", "stamp", "solidMatchesDisk", "liveStrictContent",
                              "diskStrictContent", "parentDiskSha256", "childDiskSha256", "siblingDiskSha256", "mate")
                    require(all(changed[key] == after[key] for key in stable),
                            "The public refusal changed the exact observed native state.")
                finally:
                    evidence["clearMetadataRemoved"] = fixture("removeClearPublicBatchChildProperty")
                removed = evidence["clearMetadataRemoved"]
                require(removed["nativeResult"] == 0 and removed["liveProperty"] is None and
                        removed["liveStrictContent"] == removed["diskStrictContent"], "The exact metadata control did not cleanly revert.")
            if args.exercise_native_metadata:
                appearance = fixture("changePublicBatchChildAppearance")
                evidence["changedAppearance"] = appearance
                try:
                    require(appearance["legacyEquivalent"] and appearance["strictDifference"] and
                            appearance["diskUnchanged"] and appearance["renderMaterials"] > 0,
                            "The controlled appearance change did not establish the native metadata difference.")
                    changed = fixture("samplePublicBatch")
                    refused = public("sw_undo_change", changeId=edit["changeId"], deadline=monotonic() + 90)
                    evidence["appearanceRefusal"] = refused
                    require(not refused.get("ok") and first in refused.get("error", {}).get("message", "") and
                            "cannot compare render materials" in refused["error"]["message"],
                            "The native metadata difference did not produce the named loaded child preflight refusal.")
                    record = json.loads((root / "changes" / f"{refused['changeId']}.json").read_text(encoding="utf-8"))
                    require([stage["stage"] for stage in record["stages"]] == ["queued", "preflight", "done"],
                            "The refused metadata change crossed a mutation boundary.")
                    require(fixture("samplePublicBatch") == changed,
                            "The named refusal changed the measured loaded assembly or its saved files.")
                finally:
                    reverted = fixture("resetPublicBatchChildAppearance")
                    evidence["revertedAppearance"] = reverted
                    require(reverted["restored"], "The guarded reload did not restore the exact clean child.")
            if args.exercise_mate:
                require(fixture("armPublicBatchMate").get("armed"), "The exact test-only mate trigger was not armed.")
            if args.exercise_failure:
                stage = "Release" if args.exercise_failure == "first-release" else "Replacement"
                require(fixture("armPublicBatchFailureAfter" + stage).get("armed"),
                        "The exact disposable synchronous failure control was not armed.")
            restored = action("restore", "Restore", "sw_undo_change", changeId=edit["changeId"])
            if args.exercise_failure:
                require(restored.get("outcome") == "failed" and restored.get("undo") != "backup",
                        "The synchronous failure did not report verified compensation.")
                observed = restored["observed"]
                if args.require_native_backups:
                    evidence["nativeBackups"] = check_native_backups(root, restored["changeId"], observed, before)
                expected_first = "untouched" if args.exercise_failure == "first-release" else "put_back"
                first_result, second_result = observed["items"]
                require(observed["stage"] == "compensated"
                        and args.exercise_failure in observed["failure"]
                        and not observed["compensationFailure"]
                        and first_result["destination"] == first and second_result["destination"] == second
                        and first_result["diskOutcome"] == expected_first and second_result["diskOutcome"] == "untouched",
                        "The receipt did not verify the expected compensation of both exact files.")
                final = fixture("samplePublicBatch")
                evidence["afterCompensation"] = final
                check_pair(final, .030, .030)
                require(not final["firstReadOnly"] and not final["secondReadOnly"]
                        and all(final[key] == before[key] for key in
                                ("firstDiskSha256", "secondDiskSha256", "parentDiskSha256"))
                        and all(isclose(current, original, abs_tol=1e-7) for current, original in
                                zip(final["assembly"]["FollowerPose"], before["assembly"]["FollowerPose"], strict=True)),
                        "Independent verification did not recover exact disk, live and parent pose baselines.")
                close_fixture(restored["changeId"])
                evidence["passed"] = True
                return
            if args.exercise_mate:
                require(restored.get("outcome") == "partial" and restored.get("undo") != "backup",
                        "The changed parent did not block the restore and immediate retry route.")
                require(any(f"loadedAssembly.injectedMate {restored['changeId']}" in
                            log.read_text(encoding="utf-8", errors="replace") for log in (root / "logs").glob("worker-*.log")),
                        "No native synthetic mate insertion was recorded for the approved fixture.")
                items = restored["observed"]["items"]
                require([item["destination"] for item in items] == [first, second]
                        and all(item["diskOutcome"] == "untouched" for item in items)
                        and restored["observed"]["parentStillMatches"] is False
                        and "parent" in restored["observed"]["failure"].lower(),
                        "The exact disk outcomes or protected-parent reason was missing.")
                final = fixture("samplePublicBatch", changeId=edit["changeId"])
                evidence["afterInterference"] = final
                check_pair(final, .030, .030)
                require(final["injectedMateHealthy"] and final["firstReadOnly"] and not final["secondReadOnly"]
                        and all(final[key] == before[key] for key in
                                ("firstDiskSha256", "secondDiskSha256", "parentDiskSha256")),
                        "The injected mate or exact stopped sibling states were not preserved.")
                close_fixture(restored["changeId"])
                evidence["passed"] = True
                return
            if args.exercise_stop or args.exercise_bridge_restart:
                require(restored.get("outcome") == "partial" and restored.get("undo") == "backup",
                        "The interrupted change did not expose a guarded, separately confirmed retry.")
                if args.exercise_stop:
                    event_key = evidence["stop"]["jobId"]
                    evidence["stopEvents"] = [row for log in (root / "logs").glob("*.log")
                                              for row in log.read_text(encoding="utf-8", errors="replace").splitlines()
                                              if event_key in row and "worker.stopNow" in row]
                    require(evidence["stopEvents"], "The real worker Stop now event is missing.")
                else:
                    require(restored.get("error", {}).get("code") == "bridge_restarted"
                            and [item["destination"] for item in restored["items"]] == [first, second]
                            and all(item["diskOutcome"] == item["liveOutcome"] == "unobserved" and item["backup"]
                                    for item in restored["items"]),
                            "The bridge restart did not report named retained backups and honest unobserved child states.")
                limit = monotonic() + 45
                while monotonic() < limit:
                    status = tool("sw_status", deadline=limit)
                    if (status.get("state") == "ready" and status.get("connection") == "attached"
                            and status.get("solidWorks", {}).get("pid") == args.pid):
                        break
                    sleep(.25)
                else:
                    raise RuntimeError("The pinned process did not reconnect after the real worker stop.")
                evidence["afterStopStatus"] = status
                if args.require_native_backups:
                    directory = root / "backups" / restored["changeId"]
                    intent = json.loads((directory / "in-place-intent.json").read_text(encoding="utf-8-sig"))
                    evidence["interruptedNativeIntent"] = intent
                    parent = intent["parentSavedState"], intent["parentLiveState"]
                    require(intent["changeId"] == restored["changeId"] and parent[0]["Sha256"] == before["parentDiskSha256"] and
                            parent[0]["Identity"] != parent[1]["Identity"] and parent[0]["Sha256"] != parent[1]["Sha256"],
                            "The interrupted intent did not retain both exact parent states.")
                    items = intent["items"]
                    require([row["Path"] for row in items] == [first, second] and all(
                        row["OriginalState"]["Sha256"] == before[key] and row["OriginalState"]["Identity"] != row["LiveState"]["Identity"]
                        for row, key in zip(items, ("firstDiskSha256", "secondDiskSha256"), strict=True)),
                        "The interrupted intent did not retain distinct native live and saved identities.")
                stopped_record = json.loads((root / "changes" / f"{restored['changeId']}.json")
                                            .read_text(encoding="utf-8-sig"))
                approved_first, approved_second = stopped_record["approval"]["plan"]["nativeBatch"]["files"]
                interrupted = fixture("samplePublicBatch", changeId=edit["changeId"])
                evidence["interrupted"] = interrupted
                check_pair(interrupted, .030, .030)
                require(interrupted["firstReadOnly"] and interrupted["secondReadOnly"]
                        and interrupted["firstDiskSha256"] == approved_first["archived"]["sha256"]
                        and before["firstDiskSha256"] == approved_first["current"]["sha256"]
                        and before["secondDiskSha256"] == approved_second["current"]["sha256"]
                        and interrupted["secondDiskSha256"] == before["secondDiskSha256"]
                        and interrupted["parentDiskSha256"] == before["parentDiskSha256"],
                        "The stopped prefix was not exactly first replaced, second untouched, parent preserved.")
                recovered = action("retry", "Restore", "sw_undo_change", changeId=restored["changeId"])
                require(recovered.get("outcome") == "restored" and recovered.get("undo") != "backup"
                        and recovered["changeId"] != restored["changeId"],
                        "The fresh partial retry did not positively verify both children.")
                first_result, second_result = recovered["items"]
                require(first_result["destination"] == first and second_result["destination"] == second
                        and first_result["currentSha256"] == before["firstDiskSha256"]
                        and second_result["currentSha256"] == before["secondDiskSha256"]
                        and first_result["diskOutcome"] == "put_back" and second_result["diskOutcome"] == "untouched",
                        "The confirmed retry receipt does not distinguish the put-back and untouched disk bytes.")
                final = fixture("samplePublicBatch", changeId=edit["changeId"])
                evidence["afterRetry"] = final
                check_pair(final, .030, .030)
                require(not final["firstReadOnly"] and not final["secondReadOnly"]
                        and all(final[key] == before[key] for key in
                                ("firstDiskSha256", "secondDiskSha256", "parentDiskSha256")),
                        "The retry did not recover exact starting disk bytes and writable clean native children.")
                close_fixture(recovered["changeId"])
                evidence["passed"] = True
                return
            require(restored.get("outcome") == "restored" and restored.get("undo") == "backup",
                    "The public loaded assembly restore did not verify.")
            if args.require_native_backups:
                evidence["nativeBackups"] = check_native_backups(root, restored["changeId"], restored, before)
            if args.exercise_release:
                require(any(item.get("kind") == "inputHoldOff" and "released input from the tray" in item.get("detail", "")
                            for item in restored.get("findings", [])), "The loaded restore did not record the actual tray release.")
            after = fixture("samplePublicBatch")
            evidence["afterRestore"] = after
            check_pair(after, .020, .010)
            inverse = action("inverse", "Restore", "sw_undo_change", changeId=restored["changeId"])
            require(inverse.get("outcome") == "restored", "The loaded assembly inverse did not verify.")
            if args.require_native_backups:
                evidence["inverseNativeBackups"] = check_native_backups(root, inverse["changeId"], inverse, after)
            final = fixture("samplePublicBatch")
            evidence["afterInverse"] = final
            check_pair(final, .030, .030)
            require(all(final[key] == before[key] for key in ("firstDiskSha256", "secondDiskSha256", "parentDiskSha256")),
                    "The exact pre-restore disk fingerprints were not recovered.")
            if args.require_native_backups or args.exercise_native_metadata:
                close_fixture(inverse["changeId"])
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


def check_native_backups(root, change, receipt, expected):
    intent = json.loads((root / "backups" / change / "in-place-intent.json").read_text(encoding="utf-8"))
    require(intent["changeId"] == change and intent["planHash"] == receipt["planHash"] and
            intent["parent"] == receipt["parent"], "The retained intent did not match the confirmed restore.")
    saved, live = intent["parentSavedState"], intent["parentLiveState"]
    require(intent["parentSavedCopy"] == receipt["parentSavedBackup"] and
            intent["parentLiveCopy"] == receipt["parentLiveBackup"] and
            saved["Sha256"] == expected["parentDiskSha256"] and saved["Identity"] != live["Identity"] and
            saved["Sha256"] != live["Sha256"], "The dirty parent's distinct native live and saved states were not retained.")
    for item, row, key in zip(intent["items"], receipt["items"], ["firstDiskSha256", "secondDiskSha256"], strict=True):
        require(item["Path"] == row["destination"] and item["OriginalCopy"] == row["backup"] and
                item["LiveCopy"] == row["liveBackup"] and item["OriginalCopy"] != item["LiveCopy"] and
                item["OriginalState"]["Sha256"] == expected[key] and
                item["OriginalState"]["Identity"] != item["LiveState"]["Identity"],
                "A child did not retain independently verified native live and saved states.")
    return intent


def check_pair(pair, first, second):
    require(isclose(pair["firstLive"]["Depth"], first, abs_tol=1e-7)
            and isclose(pair["secondLive"]["Depth"], second, abs_tol=1e-7)
            and not pair["firstLive"]["Dirty"] and not pair["secondLive"]["Dirty"]
            and pair["assembly"]["ParentDirty"] and pair["assembly"]["UnrelatedParentEdit"]
            and pair["assembly"]["MateHealthy"] and pair["assembly"]["AssemblyDiagnostics"] == 0,
            "The exact child pair or protected parent did not verify.")


if __name__ == "__main__":
    main()
