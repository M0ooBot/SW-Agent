#!/usr/bin/env python3
"""Qualify a release-shaped Echo package through its installed front end, worker and tray on Windows."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
import json
import os
from pathlib import Path
import re
from runpy import run_path
from subprocess import PIPE, Popen, run
from time import monotonic, sleep

TOOLS = Path(__file__).resolve().parent


def require(ok, reason):
    if not ok:
        raise RuntimeError(str(reason))


def qualify(args, evidence):
    helpers = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    service = run_path(str(TOOLS / "e3-service-grants.py"))
    public = run_path(str(TOOLS / "e3-live-service-proof.py"))
    sid = run(["powershell.exe", "-NoProfile", "-Command", "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
              capture_output=True, text=True, check=True, timeout=10).stdout.strip()
    require(sid.startswith("S-1-"), "Windows user not resolved.")
    pipe = rf"\\.\pipe\SwAgent-{sid}-{args.instance}"
    root = Path(os.environ["LOCALAPPDATA"]) / ("SwAgentData-" + args.instance)
    registry = json.loads((root / "extensions/installed.json").read_bytes())
    packages = registry["extensions"]
    require(len(packages) == 1 and packages[0]["id"] == "echo" and packages[0]["version"] == "1.0.0"
            and packages[0]["digest"] == args.digest and packages[0]["enabled"]
            and not (root / "changes").exists(), "Expected the freshly installed isolated Echo release.")
    publish = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
    publish.mkdir(exist_ok=False)
    destination = publish / "routed-first-save.sldprt"
    marker = root / "echo-initialized.txt"
    revision_gate = root / "extension-data" / "echo" / "native-revision-exit-probe"
    home = root / "extensions/echo/1.0.0"
    library = home / "worker/Echo.Worker.dll"
    manifest = home / "package.json"
    original_library = library.read_bytes()
    original_manifest = manifest.read_bytes()
    require(sha256(original_library).hexdigest() == packages[0]["workerHashes"]["Echo.Worker.dll"],
            "Fixture library differs from the accepted worker hash.")
    with ExitStack() as stack:
        bridges = stack.enter_context(ExitStack())
        def start_bridge():
            bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", args.instance, "--sw-pid", str(args.pid),
                            "--test-allow", f"{args.pid}@{args.ticks}", "--test-commands", "--test-approve-writes"],
                           stdin=PIPE, env=os.environ | {"SW_AGENT_X2_ECHO_MARKER": str(marker),
                                                       "SW_AGENT_X5_ECHO_REVISION_GATE": str(revision_gate) if args.frontend_death else ""} |
                           ({"SW_AGENT_TEST_WRITE_EVIDENCE": "1"} if args.approval_screenshots else {}))
            bridges.callback(helpers["stop"], bridge, args.instance)
            return bridge

        bridge = start_bridge()
        sleep(1)
        rpc, tool = helpers["open_shim"](args, stack, args.instance, monotonic()+25, client_name="Routed Echo acceptance")

        def ready():
            limit = monotonic()+50
            while monotonic() < limit:
                status = tool("sw_status", deadline=limit)
                if status.get("state") == "ready" and status.get("connection") == "attached":
                    sw = status["solidWorks"]
                    current = json.loads((root / "status.json").read_bytes())
                    if current["bridge"]["pid"] == bridge.pid and bridge.poll() is None:
                        require(sw["pid"] == args.pid and sw["revision"] == args.revision, sw)
                        return current["bridge"]
                sleep(.3)
            raise RuntimeError("The test bridge did not attach to the exact disposable revision.")

        def approve(change, action, expected, *extra):
            command = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                       "-File", str(args.helper), "-Instance", args.instance, "-SolidWorksProcessId", str(args.pid),
                       "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", change, "-Action", action,
                       "-Destination", str(expected), "-AsJson", "-AllowUnavailableInputDesktop", *extra]
            response = run(command, capture_output=True, text=True, check=True, timeout=42)
            return json.loads(response.stdout)

        bridge_identity = ready()
        require(tool("sw_query",code="OpenDocuments()").get("value") == [], "Expected an empty disposable instance.")
        require(tool("extension_open",name="echo").get("ok"), "The installed front end could not initialize.")
        created = tool("sw_run_snippet", code="ctx.SetResult(true);", purpose="Create the disposable routed fixture.",
                       effects="edits-open-document", newDocument="part", writeContract="agent-v1", recoveryPolicy="agent-managed")
        evidence["creation"] = created.get("changeId")
        docs = tool("sw_query",code="OpenDocuments()").get("value")
        evidence["initialFixtureInventory"] = docs
        require(created.get("ok") and len(docs) == 1 and not docs[0]["Path"] and docs[0]["Visible"], created)
        title = docs[0]["Title"]
        save = lambda: tool("echo_first_save", title=title, output=str(publish), deadline=monotonic()+120)

        def reconcile():
            if evidence.get("passed"):
                return
            try:
                remaining = evidence["remaining"] = tool("sw_query",code="OpenDocuments()").get("value")
                if len(remaining) == 1 and remaining[0].get("Path") and Path(remaining[0]["Path"]) == destination:
                    evidence["savedFixture"] = str(destination)
                elif len(remaining) == 1 and remaining[0]["Title"] == title and not remaining[0]["Path"]:
                    refs = [item["artifactRef"] for item in created["artifacts"] if item.get("artifactRef")]
                    require(len(refs) == 1, refs)
                    with ThreadPoolExecutor(max_workers=1) as pool:
                        job = pool.submit(tool, "sw_cleanup_change", changeId=created["changeId"], artifactRefs=refs)
                        change = pending(root/"changes",job,"sw_cleanup_change",args.pid)
                        approve(change,"Close",title,"-DocumentKind","part","-PriorChangeId",created["changeId"],"-PriorProof",refs[0])
                        evidence["cleanup"] = job.result(timeout=65).get("ok")
            except Exception as error:
                evidence["cleanupError"] = str(error)

        stack.callback(reconcile)
        amended = json.loads(original_manifest)
        changed = bytearray(original_library)
        changed[-1] ^= 1
        replacement = next(item for item in amended["files"] if item["path"] == "worker/Echo.Worker.dll")
        replacement["sha256"] = sha256(changed).hexdigest()
        try:
            library.write_bytes(changed)
            for rewrite in (False, True):
                if rewrite:
                    manifest.write_text(json.dumps(amended), encoding="utf-8")
                outcome = save()
                evidence["tamperWithRewrittenManifest" if rewrite else "tamper"] = outcome
                require(outcome.get("error", {}).get("code") == "preflight_failed" and outcome.get("actDispatched") is False
                        and not marker.exists() and not destination.exists(), outcome)
        finally:
            library.write_bytes(original_library)
            manifest.write_bytes(original_manifest)
        traffic = []
        snapshots, failures, stop_monitor = service["monitor"](pipe, public, stack, traffic)
        def submit_save():
            result = rpc("tools/call", {"name": "echo_first_save", "arguments": {"title": title, "output": str(publish)}},
                         deadline=monotonic() + 35)
            return json.loads(result["content"][0]["text"])

        with ThreadPoolExecutor(max_workers=1) as pool:
            job = pool.submit(submit_save)
            change = pending(root/"changes",job,"sw_run_snippet",args.pid)
            evidence["changeId"] = change
            row = json.loads((root/"changes"/(change+".json")).read_bytes())
            extension = row["approval"]["extension"]
            require(extension["id"] == "echo" and extension["digest"] == args.digest and extension["entry"] == "firstSave"
                    and not marker.exists() and not destination.exists(), extension)
            limit = monotonic()+10
            while monotonic() < limit:
                status = json.loads((root/"status.json").read_bytes())
                active = next((item for item in status.get("extensionCalls", []) if item.get("changeId") == change
                               and item.get("extension") == "echo" and item.get("tool") == "echo_first_save"), None)
                pending_file = status.get("pendingConfirmation") or {}
                observed = next((event for event in snapshots if active and (state := event.get("state"))
                    and any(call.get("id") == active["id"] and call.get("changeId") == change
                            and call.get("extensionId") == "echo" for call in state.get("extensionCalls") or [])
                    and any(item.get("changeId") == change and (item.get("service") or {}).get("extension") == "echo"
                            for item in state.get("pendingConfirmations") or [])), None)
                if (status["bridge"]["pid"] == bridge.pid and pending_file.get("changeId") == change
                        and (pending_file.get("service") or {}).get("extension") == "echo" and observed):
                    break
                sleep(.15)
            else:
                raise RuntimeError("The file status and monitor did not reflect the active routed job.")
            require(not failures, failures)
            stop_monitor()
            evidence["activeRoute"] = active
            evidence["monitor"] = {"bridgeId": observed["bridgeId"], "sequence": observed["sequence"],
                                   "pendingChangeId": change, "extension": "echo"}
            if args.approval_screenshots:
                response = approve(change, "Save", destination, "-InspectWrite", "-ExpectedBridgeProcessId", str(bridge.pid),
                                   "-ExpectedBridgeExecutable", str((args.app / "SwAgent.Bridge.exe").resolve()))
                evidence["liveApproval"] = run_path(str(TOOLS / "e3-live-approval-evidence.py"))["persist_capture"](
                    args.approval_screenshots, response, change)
                capture = response["capture"]
                require(capture["showActivated"] is False and capture["activatedBetweenShowAndCapture"] is False
                        and capture["foregroundAtCapture"] is not True and capture["foregroundPreservedAtShow"] is not False,
                        "The test review took focus while it was being shown or observed.")
                current = json.loads((root / "changes" / (change + ".json")).read_bytes())
                require(current["stages"][-1]["stage"] == "confirming"
                        and current["approval"]["planHash"] == row["approval"]["planHash"] == capture["planHash"]
                        and not marker.exists() and not destination.exists(), "Inspecting the review changed its state.")
            first = evidence["pendingOwnerReply"] = job.result(timeout=32)
            require(first.get("pending") and first.get("stage") == "confirming" and first.get("changeId") == change
                    and first.get("id") == active["id"] and not destination.exists() and not marker.exists(), first)
            approval = evidence["approval"] = approve(change, "Save", destination)
            plan_hash = row["approval"]["planHash"]
            require(approval["changeId"] == change and approval["planHash"] == plan_hash, approval)
            saved = evidence["saved"] = tool("sw_change", id=first["id"], waitSeconds=5)
            require(saved.get("ok") and saved.get("changeId") == change and saved.get("planHash") == plan_hash
                    and destination.is_file() and marker.exists(), saved)
        evidence["savedFixture"] = str(destination)
        digest = sha256(destination.read_bytes()).hexdigest()
        revision = evidence["revisionRead"] = tool("echo_revision", model=str(destination))
        require(revision.get("ok") and revision.get("value", {}).get("revision") == args.revision
                and revision["value"].get("dependency") == "1.0.0.0", revision)
        owner_history = tool("sw_changes_list")
        revision_rows = [row for values in owner_history["rows"]
                         if (row := dict(zip(owner_history["columns"], values, strict=True))).get("extension")
                         and row["extension"].get("entry") == "revision"]
        require(len(revision_rows) == 1, owner_history)
        read_row = evidence["revisionHistory"] = revision_rows[0]
        require(read_row["id"].startswith("j_") and read_row["outcome"] == "ok"
                and read_row["extension"]["id"] == "echo" and read_row["extension"]["digest"] == args.digest, read_row)
        replay = tool("sw_change", id=read_row["id"])
        require(replay.get("ok") and replay.get("value") == revision["value"]
                and replay.get("jobHash") == revision.get("jobHash") and replay.get("jobHash"), replay)
        _, other = helpers["open_shim"](args, stack, args.instance, monotonic() + 25, client_name="Independent history reader")
        foreign = other("sw_changes_list")
        require(all(values[foreign["columns"].index("id")] != read_row["id"] for values in foreign["rows"]), foreign)
        if args.frontend_death:
            frontend_death = run_path(str(TOOLS / "e3-live-frontend-death.py"))
            frontend_death_evidence = evidence.setdefault("frontendDeathDuringNativeRead", {})
            frontend_death["prove"](root, packages[0], revision_gate, bridge, bridge_identity, rpc, tool, other,
                                   destination, args.revision, frontend_death_evidence)
        helpers["stop"](bridge,args.instance)
        bridge = start_bridge()
        evidence["replacementBridge"] = ready()
        if args.frontend_death:
            frontend_death["verify_native_receipt"](
                tool, other, frontend_death_evidence["actingNativeJob"]["id"],
                frontend_death_evidence["nativeJobComplete"], args.digest,
                frontend_death_evidence.setdefault("ownerReceiptAfterRestart", {}))
        listed = tool("sw_changes_list")
        rows = [dict(zip(listed["columns"], values, strict=True)) for values in listed["rows"]]
        listed_change = next((item for item in rows if item["id"] == change), None)
        expected = {key: extension[key] for key in ("id", "version", "digest", "entry", "development")}
        require(listed_change and listed_change.get("extension") == expected, listed)
        recovered = tool("sw_change",id=change)
        require(recovered.get("ok") and recovered.get("extension") == expected
                and recovered.get("jobHash") == extension["jobHash"] and recovered.get("changeId") == change
                and recovered.get("planHash") == plan_hash, recovered)
        evidence["recoveredExtension"] = expected
        evidence["recoveredJobHash"] = recovered["jobHash"]
        docs = tool("sw_query",code="OpenDocuments()").get("value")
        require(len(docs) == 1 and Path(docs[0]["Path"]) == destination and not docs[0]["Dirty"]
                and sha256(destination.read_bytes()).hexdigest() == digest, docs)
        evidence.update(passed=True, savedSha256=digest)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app",type=Path)
    parser.add_argument("instance")
    parser.add_argument("digest")
    parser.add_argument("pid",type=int)
    parser.add_argument("ticks",type=int)
    parser.add_argument("revision", help="Exact SolidWorks revision expected")
    parser.add_argument("helper",type=Path)
    parser.add_argument("evidence",type=Path)
    parser.add_argument("--approval-screenshots", type=Path)
    parser.add_argument("--frontend-death", action="store_true",
                        help="Prove an already acting native read survives a retired isolated Echo frontend.")
    parser.add_argument("--disposable",action="store_true",required=True)
    args = parser.parse_args()
    require(re.fullmatch("e3routed[0-9a-f]{12}",args.instance) and re.fullmatch("[0-9a-f]{64}",args.digest)
            and args.pid > 0 and args.ticks > 0, "Expected the exact isolated instance, digest and CAD generation.")
    require(args.helper.read_bytes() == (TOOLS/"approve-dev-write.ps1").read_bytes(), "Approval helper mismatch.")
    evidence = dict(instance=args.instance,pid=args.pid,revision=args.revision,passed=False)
    with args.evidence.open("x",encoding="utf-8") as output:
        try:
            qualify(args,evidence)
        except Exception as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence,output,indent=2)


if __name__ == "__main__":
    main()
