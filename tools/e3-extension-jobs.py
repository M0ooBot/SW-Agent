#!/usr/bin/env python3
"""Exercise worker-library jobs through an isolated Windows bridge, its tray, and installed shim."""

import argparse
from base64 import b64encode
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import json
import os
from pathlib import Path
from runpy import run_path
from secrets import token_hex
from subprocess import PIPE, Popen, run
from time import monotonic, sleep
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
CREATE = dict(code="ctx.SetResult(true);", purpose="Create the disposable approval fixture.",
              effects="edits-open-document", newDocument="part", writeContract="agent-v1",
              recoveryPolicy="agent-managed")


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def problem(outcome, code):
    return outcome.get("error", {}).get("code") == code


def qualify(args, evidence):
    shim_tools = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    public = run_path(str(TOOLS / "e3-live-service-proof.py"))
    service_tools = run_path(str(TOOLS / "e3-service-grants.py"))
    read_pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    instance = evidence["instance"]
    sid = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
               "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
              capture_output=True, text=True, timeout=10, check=True).stdout.strip()
    require(sid.startswith("S-1-"), "Cannot determine Windows user SID.")
    pipe = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    root = Path(os.environ["LOCALAPPDATA"]) / f"SwAgentData-{instance}"
    marker = root / "echo-initialized.txt"
    fixtures = {name: str((args.fixtures / name).resolve()) for name in ("echo", "echo2")}
    for name, folder in fixtures.items():
        require(Path(folder, "extension.json").is_file() and
                Path(folder, "worker", f"{name.title()}.Worker.dll").is_file(),
                f"Fixture {name} does not contain its manifest and library.")
    publish = Path(r"C:\SwAgentSpikes") / (instance + "-output")
    publish.mkdir(parents=True, exist_ok=False)
    # Store Python can redirect writes under LocalAppData. Create the bridge's settings on
    # the native Windows side and refuse any reuse of the disposable instance's directory.
    encoded_settings = b64encode(json.dumps({"developmentExtensions": fixtures}).encode()).decode("ascii")
    quoted_root = str(root).replace("'", "''")
    setup = f"""
    $ErrorActionPreference = 'Stop'
    $root = '{quoted_root}'
    if (Test-Path -LiteralPath $root) {{ throw 'The disposable data root already exists.' }}
    [void][System.IO.Directory]::CreateDirectory($root)
    [System.IO.File]::WriteAllBytes((Join-Path $root 'settings.json'), [Convert]::FromBase64String('{encoded_settings}'))
    """
    run(["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand",
         b64encode(setup.encode("utf-16le")).decode("ascii")], capture_output=True, text=True, timeout=15, check=True)
    if args.knowledge_zip:
        run([args.app / "SwAgent.Bridge.exe", "--instance", instance,
             "--install-knowledge-zip", str(args.knowledge_zip.resolve(strict=True))],
            capture_output=True, text=True, timeout=90, check=True)

    with ExitStack() as stack:
        bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--sw-pid", str(args.pid),
                        "--test-allow", f"{args.pid}@{args.utc_start_ticks}", "--test-commands",
                        "--test-approve-writes"], stdin=PIPE,
                       env=os.environ | {"SW_AGENT_X2_ECHO_MARKER": str(marker)})
        stack.callback(shim_tools["stop"], bridge, instance)
        sleep(1)
        rpc, _ = shim_tools["open_shim"](args, stack, instance, monotonic() + 20, client_name="X2 qualification")

        def mcp(name, **arguments):
            limit = monotonic() + 70
            while monotonic() < limit:
                reply = rpc("tools/call", dict(name=name, arguments=arguments), deadline=limit)
                outcome = json.loads(reply["content"][0]["text"])
                if not outcome.get("pending"):
                    return outcome
                name, arguments = "sw_change", dict(id=outcome["id"], waitSeconds=3)
            raise TimeoutError("The shim did not report a terminal result.")

        def ready():
            limit = monotonic() + 45
            while monotonic() < limit:
                status = mcp("sw_status")
                if status.get("state") == "ready" and status.get("connection") == "attached":
                    sw = status["solidWorks"]
                    require(sw["pid"] == args.pid and sw["revision"] == args.revision,
                            "Attached to an unexpected SolidWorks generation.")
                    return
                sleep(.2)
            raise TimeoutError("Could not attach to the disposable SolidWorks generation.")

        ready()
        require(mcp("sw_query", code="OpenDocuments()").get("value") == [],
                "Start with a disposable SolidWorks generation and no open models.")
        for name in fixtures:
            require(any(e["id"] == name and not e["enabled"] for e in mcp("sw_status", detail="full")["extensions"]),
                    "Developer mode off did not disable the development copy.")
        require(not marker.exists(), "The extension module was initialized before any jobs.")
        require(service_tools["test_command"](pipe, "developer-extensions true", public).get("ok"),
                "Developer extensions could not be enabled.")

        service = stack.enter_context(public["connect_service"](pipe, token_hex(32),
            ("runExtensionJob", "runSnippet"), service_name="echo", version=2))
        service2 = stack.enter_context(public["connect_service"](pipe, token_hex(32),
            ("runExtensionJob",), service_name="echo2", version=2))

        def grant(service_name, effect="read-only"):
            result = mcp("sw_grant_service", service=service_name, effects=effect)
            require(result.get("ok"), "The owner could not mint a service grant.")
            return result["grant"]

        read = grant("echo")
        read2 = grant("echo2")
        write = grant("echo", "edits-open-document")
        save = grant("echo", "writes-new-files")

        def submit(connection, token, operation, data):
            return connection.request("submit", operation=operation, requestKey=uuid4().hex,
                                      input=data, grant=token)

        def finish(connection, receipt, seconds=70):
            require(receipt.get("ok") and receipt.get("id"), f"Service submission refused: {receipt.get('error')}")
            ended, _ = public["poll"](connection, receipt["id"], lambda item: item["state"] == "done",
                                     seconds=seconds, interval=.12)
            return ended["outcome"]

        def request(entry, effect="read-only", extension="echo", job=None, **scope):
            return dict(extension=extension, entry=entry, job=job or {},
                        purpose=f"Exercise the {entry} qualification entry.",
                        summary=["Run the installed fixture's reviewable job."], effects=effect, **scope)

        def extension_call(entry, effect="read-only", token=read, connection=service, extension="echo", **scope):
            return finish(connection, submit(connection, token, "runExtensionJob",
                          request(entry, effect, extension, **scope)))

        def fixture_document():
            docs = mcp("sw_query", code="OpenDocuments()").get("value")
            require(len(docs) == 1 and docs[0]["Visible"] and not docs[0]["Path"],
                    "The fixture must own exactly one visible untitled part.")
            return docs[0]["Title"]

        def cleanup(result):
            items = result.get("artifacts") or result.get("retainedArtifacts") or []
            refs = [item["artifactRef"] for item in items if item.get("artifactRef", "").startswith("artifact:")]
            require(refs, f"No retained part reference: {result}")
            title = fixture_document()
            change = result["changeId"]
            with ThreadPoolExecutor(max_workers=1) as pool:
                close = pool.submit(mcp, "sw_cleanup_change", changeId=change, artifactRefs=[refs[-1]])
                try:
                    cleanup_id = read_pending(root / "changes", close, "sw_cleanup_change", args.pid)
                    checked = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", str(args.approval_helper), "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                         "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", cleanup_id, "-Action", "Close",
                         "-Destination", title, "-DocumentKind", "part", "-PriorChangeId", change,
                         "-PriorProof", refs[-1], "-AsJson", "-AllowUnavailableInputDesktop"],
                        capture_output=True, text=True, timeout=40)
                    require(checked.returncode == 0, f"Fixture cleanup approval failed: {checked.stdout} {checked.stderr}")
                    require(close.result(timeout=70).get("ok"), "The retained fixture could not be cleaned.")
                except BaseException:
                    evidence["cleanup_incomplete"] = {"title": title, "changeId": change, "artifactRef": refs[-1]}
                    stack.close()
                    raise
            require(mcp("sw_query", code="OpenDocuments()").get("value") == [], "Cleanup left a model open.")

        def cleanup_if_retained(result):
            if result.get("artifacts") or result.get("retainedArtifacts"):
                cleanup(result)
            else:
                docs = mcp("sw_query", code="OpenDocuments()").get("value")
                require(docs == [], f"The fixture has no ownership receipt for the remaining inventory: {docs}")

        original = finish(service, submit(service, write, "runSnippet", CREATE))
        try:
            require(original.get("ok"), "Could not create the approval fixture.")
            title = fixture_document()
            requested = request("throw", "writes-new-files", targets=["doc:" + title], outputFolder=str(publish),
                                params={"fileName": "x2-declined.sldprt"}, writeContract="agent-v1",
                                recoveryPolicy="agent-managed")
            receipt = submit(service, save, "runExtensionJob", requested)
            require(receipt.get("ok"), f"First-save preflight submission failed: {receipt}")
            incoming, _ = public["poll"](service, receipt["id"], lambda item: item["state"] in ("confirming", "done"),
                                        seconds=35, interval=.12)
            require(incoming["state"] == "confirming", f"First save did not reach approval: {incoming}")
            require(not marker.exists(), "The module initialized before approval.")
            change = receipt["changeId"]
            record = json.loads((root / "changes" / (change + ".json")).read_text(encoding="utf-8"))
            review = record["approval"]
            destination = publish / "x2-declined.sldprt"
            encode = lambda value: b64encode(value.encode()).decode("ascii")
            response = service_tools["test_command"](
                pipe, f"decline-write {change} {review['nonce']} {review['planHash']} "
                f"{encode('Save')} {encode(str(destination))}", public)
            require(response.get("ok"), f"The tray did not decline the save: {response}")
            require(problem(finish(service, receipt), "not_confirmed") and not marker.exists() and not destination.exists(),
                    "Declining first save ran extension code or produced a file.")
            evidence["declined_without_initializing"] = change
        finally:
            cleanup_if_retained(original)

        part = dict(newDocument="part", writeContract="agent-v1", recoveryPolicy="agent-managed")
        feature = "X2 Coordinate Fixture"
        created = extension_call("coords", "edits-open-document", write, job={"feature": feature}, **part)
        try:
            require(created.get("ok"), f"Extension creation failed: {created}")
            require(marker.is_file(), "The extension module did not initialize at act.")
            target = ["doc:" + fixture_document()]
            one = extension_call("revision", targets=target, job={"feature": feature})
            dependency = Path(fixtures["echo2"], "worker", "Echo.Dependency.dll")
            original_dependency = dependency.read_bytes()
            swapping = submit(service2, read2, "runExtensionJob",
                              request("revision", extension="echo2", targets=target, job={"delayMilliseconds": 6000}))
            require(swapping.get("ok"), f"Lazy-load swap probe was refused: {swapping}")
            until = monotonic() + 15
            while monotonic() < until:
                running = mcp("sw_status")["queue"][0].get("running") or {}
                if running.get("jobId") == swapping["id"] and running.get("stage") == "acting":
                    break
                sleep(.05)
            else:
                raise RuntimeError("The lazy-load swap probe never entered act.")
            try:
                dependency.write_bytes(Path(fixtures["echo"], "worker", "Echo.Dependency.dll").read_bytes())
                swapped = finish(service2, swapping)
                require(problem(swapped, "extension_failed") and "Echo.Dependency" in json.dumps(swapped),
                        f"Replacing the private dependency was not reported safely: {swapped}")
                evidence["swap_refused"] = swapped
            finally:
                dependency.write_bytes(original_dependency)
            two = extension_call("revision", token=read2, connection=service2, extension="echo2", targets=target)
            require(one.get("ok") and two.get("ok"), f"Verified reads failed: {one} / {two}")
            require(one["value"]["revision"] == two["value"]["revision"] == args.revision and
                    one["value"]["dependency"] == "1.0.0.0" and two["value"]["dependency"] == "2.0.0.0",
                    "Isolated libraries returned the wrong revision or dependency identity.")
            require(one["value"]["featureType"] == "CoordSys" and len(one["value"]["transform"]) == 16,
                    "The verified read did not recover the coordinate feature and transform.")
            refused = submit(service, write, "runExtensionJob", request("revision", "edits-open-document", **part))
            require(problem(refused, "invalid_argument") and not refused.get("changeId"),
                    "The entry ceiling admitted a write for the read-only revision entry.")
            thrown = extension_call("throw", targets=target)
            require(problem(thrown, "extension_failed") and extension_call("revision", targets=target).get("ok"),
                    "An ordinary extension exception did not preserve the worker.")
            evidence["coordinate_and_isolation"] = {"change": created["changeId"], "echo": one["value"], "echo2": two["value"]}
            evidence["entry_ceiling"] = True
            evidence["ordinary_throw"] = thrown
            native = extension_call("native", targets=target)
            require(problem(native, "extension_failed") and "sw-agent-test-native" in json.dumps(native),
                    f"The worker did not refuse unmanaged loading: {native}")
            evidence["unmanaged_refused"] = native

            def sample(call):
                started = monotonic()
                require(call().get("ok"), "The timing comparator failed.")
                return round(1000 * (monotonic() - started), 2)

            baseline = lambda: mcp("sw_run_snippet", code="ctx.SetResult(ctx.Sw.RevisionNumber());",
                                   purpose="Measure the cached verified-snippet comparator.",
                                   effects="read-only", targets=target)
            require(baseline().get("ok"), "The cached comparator did not warm up.")
            evidence["round_trip_ms"] = {
                "extension": [sample(lambda: extension_call("revision", targets=target)) for _ in range(3)],
                "cached_snippet": [sample(baseline) for _ in range(3)],
            }

        finally:
            cleanup_if_retained(created)

        failed = extension_call("fail", "edits-open-document", write, **part)
        evidence["structured_failure"] = failed
        try:
            require(problem(failed, "extension_failed") and failed.get("extensionResult", {}).get("reason") == "fixture" and
                    not failed.get("ok") and "verified" not in failed.get("outcome", "").lower(),
                    f"The failed job lost its structured result: {failed}")
        finally:
            cleanup_if_retained(failed)

        if args.crash_tests or args.modal_helper:
            # Worker recycling invalidates an untitled artifact's ownership proof. Save a fresh
            # fixture before these probes so the CAD process can close its single clean document.
            destination = publish / "x2-watchdog.sldprt"
            empty = finish(service, submit(service, write, "runSnippet", CREATE))
            if not empty.get("ok"):
                cleanup_if_retained(empty)
                raise RuntimeError("Could not create the watchdog target.")
            title = fixture_document()
            save_code = run_path(str(TOOLS / "e2-agent-flows.py"))["FIRST_SAVE"]
            try:
                with ThreadPoolExecutor(max_workers=1) as pool:
                    saved = pool.submit(mcp, "sw_run_snippet", code=save_code, effects="writes-new-files",
                        purpose="Save the disposable watchdog target before testing worker replacement.",
                        targets=["doc:" + title], outputFolder=str(publish), params={"fileName": destination.name},
                        writeContract="agent-v1", recoveryPolicy="agent-managed")
                    pending = read_pending(root / "changes", saved, "sw_run_snippet", args.pid)
                    run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", str(args.approval_helper), "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                         "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", pending, "-Action", "Save",
                         "-Destination", str(destination), "-AsJson", "-AllowUnavailableInputDesktop"],
                        capture_output=True, text=True, timeout=40, check=True)
                    require(saved.result(timeout=70).get("ok") and destination.is_file(), "The watchdog target was not saved.")
            except Exception:
                docs = mcp("sw_query", code="OpenDocuments()").get("value")
                if docs and len(docs) == 1 and docs[0].get("Title") == title and not docs[0].get("Path"):
                    cleanup(empty)
                elif docs and len(docs) == 1 and docs[0].get("Path") and Path(docs[0]["Path"]) == destination:
                    evidence["watchdog_fixture"] = str(destination)
                raise
            target = [str(destination)]
            evidence["watchdog_fixture"] = target[0]
        if args.modal_helper:
            modal = run_path(str(TOOLS / "e3-extension-modal.py"))["qualify_modal"]
            modal(args, root, evidence, mcp, ready,
                  lambda: submit(service, read, "runExtensionJob", request("spin", targets=target, timeoutMinutes=1)),
                  lambda receipt, seconds: finish(service, receipt, seconds),
                  lambda: extension_call("revision", targets=target), require, problem)

        if args.crash_tests:
            _, observer = shim_tools["open_shim"](args, stack, instance, monotonic() + 20,
                                                  client_name="X2 independent observer")
            faults_path = root / "extensions" / "faults.json"

            def losses(count):
                until = monotonic() + 50
                while monotonic() < until:
                    state = json.loads(faults_path.read_text(encoding="utf-8")) if faults_path.exists() else {}
                    history = state.get("echo", {})
                    if len(history.get("workerLosses", [])) == count:
                        return history
                    sleep(.1)
                raise RuntimeError("The extension fault was not recorded.")

            def observe(receipt):
                limit = monotonic() + 12
                while monotonic() < limit:
                    status = observer("sw_status", deadline=limit)
                    running = status["queue"][0].get("running") or {}
                    if running.get("jobId") == receipt["id"] and running.get("stage") == "acting":
                        break
                    sleep(.08)
                else:
                    raise RuntimeError("The second shim never observed the target job acting.")
                if args.knowledge_zip:
                    knowledge = observer("db_search", query="sketch", k=1, deadline=limit)
                    require(knowledge.get("ok") and knowledge.get("rows"), "The database search returned no fixture hit.")
                else:
                    knowledge = observer("kit_help", deadline=limit)
                    require(knowledge.get("ok"), "The second shim could not read the Kit reference.")
                return {"jobId": receipt["id"], "stage": running["stage"], "knowledge": knowledge.get("summary"),
                        "databaseHit": knowledge["rows"][0][0] if args.knowledge_zip else None}

            # Windows Error Reporting can finish collecting the crashed worker after the usual polling window.
            overflow_job = submit(service, read, "runExtensionJob", request("overflow", targets=target))
            overflow = finish(service, overflow_job, seconds=240)
            require(problem(overflow, "extension_failed"), f"The stack-overflow watchdog returned {overflow}.")
            require(losses(1).get("disabled") is None, "One worker loss disabled the extension.")
            ready()
            require(extension_call("revision", targets=target).get("ok"), "The worker did not recover from overflow.")
            spin = submit(service, read, "runExtensionJob", request("spin", targets=target, timeoutMinutes=1))
            evidence["second_session_during_spin"] = observe(spin)
            timeout = finish(service, spin, seconds=85)
            require(problem(timeout, "timeout"), f"The spin watchdog returned {timeout}.")
            require(losses(2).get("disabled") is None, "Two worker losses disabled the extension.")
            ready()
            require(extension_call("leak", targets=target).get("ok"), "The escaped-thread probe did not start.")
            disabled = losses(3)
            require(disabled.get("disabled"), "The escaped thread did not cause quarantine.")
            ready()
            refusal = submit(service, read, "runExtensionJob", request("revision", targets=target))
            require(problem(refusal, "extension_disabled"), "The quarantined package could still submit jobs.")
            require(extension_call("revision", token=read2, connection=service2, extension="echo2", targets=target).get("ok"),
                    "Quarantining one extension made other extensions unavailable.")
            evidence["worker_losses"] = {"overflow": overflow, "timeout": timeout, "quarantine": disabled}
        if args.crash_tests or args.modal_helper:
            docs = mcp("sw_query", code="OpenDocuments()").get("value")
            require(len(docs or []) == 1 and Path(docs[0]["Path"]) == destination and not docs[0]["Dirty"],
                    "The watchdog tests changed the saved fixture or document inventory.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("fixtures", type=Path, help="Staged echo and echo2 development folders")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--revision", required=True, choices=("32.5.0", "34.1.1"))
    parser.add_argument("--approval-helper", type=Path, required=True)
    parser.add_argument("--disposable", action="store_true", required=True)
    parser.add_argument("--crash-tests", action="store_true", help="Also exercise three worker losses and quarantine.")
    parser.add_argument("--knowledge-zip", type=Path, help="Install this knowledge package into the isolated bridge and verify a second shim's database search during the spin.")
    parser.add_argument("--modal-helper", type=Path, help="Run three native dialog deadlines using the Windows-built SwAgent.Smoke.exe.")
    args = parser.parse_args()
    if args.modal_helper:
        args.modal_helper = args.modal_helper.resolve(strict=True)
        require(args.modal_helper.is_file(), "The modal helper must be a built SwAgent.Smoke executable.")
    require(args.pid > 0 and args.utc_start_ticks > 0, "The process identity must be positive.")
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The Windows-local approval helper must match the reviewed repository copy.")
    evidence = dict(instance="e3x2" + uuid4().hex[:12], revision=args.revision, pid=args.pid, passed=False)
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, evidence)
            evidence["passed"] = True
        except Exception as error:
            evidence["failureType"] = type(error).__name__
            raise
        finally:
            json.dump(evidence, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    main()
