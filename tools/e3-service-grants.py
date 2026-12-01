#!/usr/bin/env python3
"""Exercise service grants through an isolated Windows bridge, its real tray, and two installed shims."""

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
from threading import Event, Thread
from time import monotonic, sleep
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
OPERATIONS = ("runQuery", "runSnippet", "describeDocument", "cleanupChange")
CREATE = dict(code="ctx.SetResult(true);", purpose="Create an isolated part for the service grant probe.",
              effects="edits-open-document", newDocument="part", writeContract="agent-v1",
              recoveryPolicy="agent-managed")
QUERY = dict(code="OpenDocuments()")
SAVE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));'
READ = dict(code="ctx.SetResult(true);", purpose="Read without a session grant.", effects="read-only")


def require(condition, description):
    if not condition:
        raise RuntimeError(description)


def error(reply, code, text=None):
    issue = reply.get("error", {})
    return issue.get("code") == code and (text is None or text in issue.get("message", ""))


def open_pipe(pipe_name, role, public):
    win32pipe = public["win32pipe"]
    win32file = public["win32file"]
    win32con = public["win32con"]
    win32pipe.WaitNamedPipe(pipe_name, 5000)
    handle = win32file.CreateFile(pipe_name, win32con.GENERIC_READ | win32con.GENERIC_WRITE,
                                  0, None, win32con.OPEN_EXISTING, 0, None)
    connection = public["Service"](handle)
    try:
        hello = dict(role=role, protocol=2, client="x1-acceptance", sessionId=str(uuid4()))
        connection.write(json.dumps(hello).encode() + b"\n")
        require(read_line(connection).get("ok"), f"The isolated bridge refused the {role} role.")
        return connection
    except BaseException:
        handle.Close()
        raise


def read_line(connection):
    deadline = monotonic() + 10
    data = bytearray()
    while not data.endswith(b"\n") and len(data) < 4096:
        data.extend(connection.read(1, deadline))
    return json.loads(data)


def test_command(pipe_name, command, public):
    connection = open_pipe(pipe_name, "test", public)
    try:
        connection.write(command.encode() + b"\n")
        return read_line(connection)
    finally:
        connection.pipe.Close()


def monitor(pipe, public, stack, traffic):
    connection = open_pipe(pipe, "monitor", public)
    closed = Event()
    snapshots = []
    failures = []

    def read():
        data = bytearray()
        while not closed.is_set():
            try:
                _, available, _ = public["win32pipe"].PeekNamedPipe(connection.pipe, 0)
                if not available:
                    closed.wait(.03)
                    continue
                _, chunk = public["win32file"].ReadFile(connection.pipe, min(available, 65_536))
                data.extend(chunk)
                while (end := data.find(b"\n")) >= 0:
                    snapshots.append(json.loads(data[:end]))
                    del data[:end + 1]
            except Exception as error:
                failures.append(type(error).__name__)
                break

    thread = Thread(target=read, daemon=True)
    thread.start()

    def stop():
        if closed.is_set():
            return
        closed.set()
        thread.join(timeout=3)
        connection.pipe.Close()

    stack.callback(stop)
    traffic.append(snapshots)
    return snapshots, failures, stop


def qualify(args, evidence):
    shim_tools = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    public = run_path(str(TOOLS / "e3-live-service-proof.py"))
    pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    instance = evidence["instance"]
    sid = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
               "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
              capture_output=True, text=True, timeout=10, check=True).stdout.strip()
    require(sid.startswith("S-1-"), "The Windows user SID could not be determined.")
    pipe = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    root = Path(os.environ["LOCALAPPDATA"]) / f"SwAgentData-{instance}"
    tokens = []
    traffic = []

    def mcp(rpc, name, **arguments):
        deadline = monotonic() + 65
        while monotonic() < deadline:
            answer = rpc("tools/call", dict(name=name, arguments=arguments), deadline=deadline)
            result = json.loads(answer["content"][0]["text"])
            if name != "sw_grant_service":
                traffic.append(answer)
            if not result.get("pending"):
                return result
            name, arguments = "sw_change", dict(id=result["id"], waitSeconds=3)
        raise TimeoutError("The shim did not receive a terminal result.")

    def acquire(rpc, effects=None, minutes=None):
        fields = {} if effects is None else {"effects": effects}
        if minutes is not None:
            fields["minutes"] = minutes
        minted = mcp(rpc, "sw_grant_service", service="sim", **fields)
        token = minted.get("grant")
        require(minted.get("ok") and isinstance(token, str) and len(token) == 64,
                "The service did not receive a valid grant.")
        tokens.append(token)
        return token

    def submit(service, operation, body, *, key=None, grant=None):
        fields = {} if grant is None else {"grant": grant, "initiatingSessionId": "ignored-probe-display"}
        receipt = service.request("submit", operation=operation, requestKey=key or uuid4().hex, input=body, **fields)
        traffic.append(receipt)
        return receipt

    def wait_receipt(service, receipt, states, seconds):
        require(receipt.get("ok") and receipt.get("id"), "The expected service job was refused.")
        deadline = monotonic() + seconds
        while monotonic() < deadline:
            polled = service.request("poll", jobId=receipt["id"])
            traffic.append(polled)
            require(polled.get("ok") and polled.get("id") == receipt["id"], "The service could not poll its own job.")
            if polled["state"] in states:
                return polled
            sleep(.1)
        raise TimeoutError(f"The service job did not reach its expected stage {states}.")

    def finish(service, receipt, *, seconds=75):
        return wait_receipt(service, receipt, ("done",), seconds)["outcome"]

    def names(rpc):
        reply = rpc("tools/list", {}, deadline=monotonic() + 10)
        traffic.append(reply)
        return [tool["name"] for tool in reply["tools"]]

    def validate_no_tokens():
        for artifact in traffic:
            body = json.dumps(artifact)
            require(all(token not in body for token in tokens), "A grant escaped in pipe traffic.")
        for relative in ("jobs", "client-jobs", "changes", "logs", "results", "status.json"):
            location = root / relative
            files = location.rglob("*") if location.is_dir() else [location]
            for path in files:
                if path.is_file():
                    data = path.read_bytes()
                    require(all(token.encode() not in data for token in tokens),
                            f"A grant was persisted in {path.relative_to(root)}.")

    try:
        with ExitStack() as stack:
            def start_bridge():
                process = Popen([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--sw-pid", str(args.pid),
                                 "--test-allow", f"{args.pid}@{args.utc_start_ticks}", "--test-commands",
                                 "--test-approve-writes", "--test-sleep-job"], stdin=PIPE)
                stack.callback(shim_tools["stop"], process, instance)
                return process

            bridge = start_bridge()
            sleep(1)
            notifications = []
            other_notifications = []
            owner_process = []
            other_process = []
            owner, _ = shim_tools["open_shim"](args, stack, instance, monotonic() + 20,
                                               client_name="X1 owning shim", notifications=notifications, started=owner_process.append)
            other, _ = shim_tools["open_shim"](args, stack, instance, monotonic() + 20,
                                               client_name="X1 other shim", notifications=other_notifications, started=other_process.append)
            traffic.extend((notifications, other_notifications))
            def ready(rpc):
                deadline = monotonic() + 45
                while monotonic() < deadline:
                    status = mcp(rpc, "sw_status")
                    sw = status.get("solidWorks", {})
                    if status.get("state") == "ready" and status.get("connection") == "attached":
                        require(sw.get("pid") == args.pid and sw.get("revision") == args.revision,
                                "The bridge attached to an unexpected SolidWorks process.")
                        return
                    sleep(.3)
                raise TimeoutError("The worker did not attach to the disposable SolidWorks process.")

            ready(owner)
            monitor_events, monitor_failures, stop_monitor = monitor(pipe, public, stack, traffic)
            require(mcp(owner, "sw_query", **QUERY).get("value") == [], "The disposable process must be empty.")
            service_token = token_hex(32)
            service = stack.enter_context(public["connect_service"](pipe, service_token, OPERATIONS, version=2))
            wrong_owner = stack.enter_context(public["connect_service"](pipe, token_hex(32), OPERATIONS, version=2))
            wrong_service = stack.enter_context(public["connect_service"](pipe, token_hex(32), OPERATIONS,
                                                                          service_name="other", version=2))

            require("sw_grant_service" not in names(owner) and "sw_grant_service" not in names(other),
                    "The disabled grant tool was listed.")
            require(error(mcp(owner, "sw_grant_service", service="sim"), "not_found"),
                    "The disabled grant tool was callable.")
            counts = [sum(event.get("method") == "notifications/tools/list_changed" for event in events)
                      for events in (notifications, other_notifications)]
            settings = test_command(pipe, "developer-extensions true", public)
            require(settings.get("ok"), "The Developer extensions tray handler did not enable the switch.")
            require("sw_grant_service" in names(owner) and "sw_grant_service" in names(other),
                    "The enabled grant tool was absent.")
            require(all(sum(event.get("method") == "notifications/tools/list_changed" for event in events) > previous
                        for events, previous in zip((notifications, other_notifications), counts)),
                    "A bridge-originated list change did not reach both shims.")
            evidence["grant_tool_hidden"] = True

            plain = submit(service, "runQuery", QUERY)
            require(not plain.get("sessionLabel") and finish(service, plain).get("value") == [],
                    "A grantless query failed or acquired a session owner.")
            before = list((root / "changes").glob("c_*.json"))
            require(error(submit(service, "runSnippet", CREATE), "invalid_argument", "requires a service grant"),
                    "A grantless creation was not refused before admission.")
            require(list((root / "changes").glob("c_*.json")) == before, "Grantless creation wrote a change record.")
            evidence["read_without_grant"] = True

            long_grant = acquire(owner, minutes=1)
            read_grant = acquire(owner)
            holder, _ = shim_tools["open_shim"](args, stack, instance, monotonic() + 20, client_name="X1 queue fixture")
            with ThreadPoolExecutor(max_workers=1) as pool:
                busy = pool.submit(mcp, holder, "test_sleep", seconds=4)
                deadline = monotonic() + 6
                while monotonic() < deadline and not busy.done():
                    running = mcp(owner, "sw_status").get("queue", [{}])[0].get("running") or {}
                    if running.get("tool") == "test_sleep":
                        break
                    sleep(.03)
                else:
                    raise RuntimeError("The query queue fixture did not run.")
                receipt = submit(service, "runQuery", QUERY, grant=read_grant)
                for rpc, yours in ((owner, True), (other, False)):
                    queue = mcp(rpc, "sw_status")["queue"][0]
                    matches = [entry for entry in queue["waiting"] if entry["jobId"] == receipt["id"]]
                    require(len(matches) == 1 and matches[0]["yours"] is yours,
                            "The queue did not attribute the delegated query to its owner.")
                require(busy.result().get("ok"), "The queue fixture did not finish.")
            require(receipt.get("client") == "sim" and receipt.get("sessionClient") == "X1 owning shim"
                    and receipt.get("sessionLabel", "").startswith("s-"), "The service receipt lost attribution.")
            require(finish(service, receipt).get("value") == mcp(owner, "sw_query", **QUERY).get("value"),
                    "The delegated and MCP queries disagree.")
            evidence["query_for_session"] = True
            require(error(submit(service, "runSnippet", CREATE, grant=read_grant), "invalid_argument", "effect ceiling"),
                    "A read-only grant could create a part.")
            require(error(submit(wrong_service, "runQuery", QUERY, grant=read_grant), "invalid_argument", "another service"),
                    "Another service could use the grant.")
            require(error(submit(wrong_owner, "runQuery", QUERY, grant=read_grant), "invalid_argument", "another service owner"),
                    "Another owner with the same service name could use the grant.")
            evidence["ceiling_and_first_presenter"] = True
            injected_owner = token_hex(32)
            injected_connection = stack.enter_context(public["connect_service"](
                pipe, injected_owner, OPERATIONS, service_name="inject-fixture", version=2))
            injected = test_command(pipe, f"inject-service-grant {receipt['sessionLabel']} inject-fixture", public)
            require(injected.get("ok"), "The fixture could not mint a connection-bound grant.")
            injected_grant = injected["message"]
            tokens.append(injected_grant)
            copied = stack.enter_context(public["connect_service"](
                pipe, injected_owner, OPERATIONS, service_name="inject-fixture", version=2))
            require(error(submit(copied, "runQuery", QUERY, grant=injected_grant), "invalid_argument", "another service connection"),
                    "A copied injected grant worked on another connection with the same owner token.")
            require(finish(injected_connection, submit(injected_connection, "runQuery", QUERY,
                                                        grant=injected_grant)).get("ok"),
                    "The bound connection could not submit with its injected grant.")
            evidence["injected_connection"] = True

            write_grant = acquire(owner, "edits-open-document")
            created = finish(service, submit(service, "runSnippet", CREATE, grant=write_grant))
            require(created.get("ok") and created.get("changeId"), "The delegated creation failed.")
            change = created["changeId"]
            evidence["creation"] = change
            require(change in json.dumps(mcp(owner, "sw_changes_list")), "The owner cannot list its change.")
            require(error(mcp(other, "sw_cancel", id=change), "not_owner"), "The other shim could cancel the change.")
            artifacts = created.get("artifacts") or created.get("retainedArtifacts") or []
            refs = [item["artifactRef"] for item in artifacts if item.get("artifactRef", "").startswith("artifact:")]
            documents = mcp(owner, "sw_query", **QUERY).get("value")
            require(len(refs) == len(documents) == 1 and not documents[0]["Path"] and documents[0]["Visible"],
                    "The probe cannot safely identify its retained untitled part.")
            snippet = submit(service, "runSnippet", {**READ, "targets": ["doc:" + documents[0]["Title"]]})
            require(not snippet.get("sessionLabel") and finish(service, snippet).get("value") is True,
                    "The grantless read snippet failed or acquired a session owner.")
            active_fixture = (change, refs[0], documents[0]["Title"])
            pending_confirmation = None

            def cleanup_retained():
                nonlocal active_fixture
                if active_fixture is None or bridge.poll() is not None:
                    return
                change_id, artifact, title = active_fixture
                with ThreadPoolExecutor(max_workers=1) as pool:
                    close = pool.submit(mcp, owner, "sw_cleanup_change", changeId=change_id, artifactRefs=[artifact])
                    cleanup = pending(root / "changes", close, "sw_cleanup_change", args.pid)
                    run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", str(args.approval_helper), "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                         "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", cleanup, "-Action", "Close",
                         "-Destination", title, "-DocumentKind", "part", "-PriorChangeId", change_id,
                         "-PriorProof", artifact, "-AsJson", "-AllowUnavailableInputDesktop"],
                        capture_output=True, text=True, timeout=35, check=True)
                    require(close.result(timeout=65).get("ok"), "The owner could not clean its retained part.")
                require(mcp(owner, "sw_query", **QUERY).get("value") == [], "Cleanup left an unexpected model open.")
                active_fixture = None
                return {"change": change_id, "cleanup": cleanup}

            def cleanup_after_failure():
                try:
                    if pending_confirmation is not None and bridge.poll() is None:
                        connection, receipt = pending_confirmation
                        traffic.append(connection.request("cancel", jobId=receipt["id"]))
                        finish(connection, receipt)
                    cleanup_retained()
                except Exception as failure:
                    evidence["cleanupFailure"] = type(failure).__name__

            stack.callback(cleanup_after_failure)

            output_folder = Path(r"C:\SwAgentSpikes\runs") / instance
            output_folder.mkdir(parents=True, exist_ok=False)
            leaf = "delegated-first-save.sldprt"
            destination = output_folder / leaf
            write_files_grant = acquire(owner, "writes-new-files")
            save_input = dict(code=SAVE, purpose="Review a first save for the isolated X1 retained part.",
                              effects="writes-new-files", targets=["doc:" + documents[0]["Title"]],
                              outputFolder=str(output_folder), params={"fileName": leaf},
                              writeContract="agent-v1", recoveryPolicy="agent-managed")

            def wait_confirmation(connection, submitted):
                require(submitted.get("ok") and submitted.get("changeId"), "First save was not admitted.")
                receipt = wait_receipt(connection, submitted, ("confirming", "done"), 30)
                require(receipt["state"] == "confirming", "First save did not reach the confirmation window.")
                return submitted["changeId"]

            first = submit(service, "runSnippet", save_input, grant=write_files_grant)
            if first.get("ok"):
                pending_confirmation = service, first
            first_id = wait_confirmation(service, first)
            record = json.loads((root / "changes" / (first_id + ".json")).read_text(encoding="utf-8"))
            approval = record["approval"]
            encode = lambda value: b64encode(value.encode()).decode("ascii")
            review = test_command(pipe, f"decline-write {first_id} {approval['nonce']} {approval['planHash']} "
                                  f"{encode('Save')} {encode(str(destination))}", public)
            traffic.append(review)
            owner_line = review.get("message", "")
            require(review.get("ok") and "sim for X1 owning shim" in owner_line and "s-" in owner_line
                    and record["owner"]["sessionId"] not in owner_line, "The real confirmation owner line was wrong.")
            service_decline = finish(service, first)
            owner_decline = mcp(owner, "sw_change", id=first_id)
            pending_confirmation = None
            require(error(service_decline, "not_confirmed") and error(owner_decline, "not_confirmed")
                    and not destination.exists(), "The tray decline was not reported to both owners.")
            evidence["dialog_names_both"] = owner_line

            departed_grant = acquire(other, "writes-new-files")
            departed = submit(service, "runSnippet", save_input, grant=departed_grant)
            if departed.get("ok"):
                pending_confirmation = service, departed
            departed_id = wait_confirmation(service, departed)
            other_process[0].terminate()
            other_process[0].wait(timeout=10)
            gone = finish(service, departed, seconds=80)
            pending_confirmation = None
            require(error(gone, "cancelled") and not destination.exists(), "The vanished session did not cancel its dialog.")
            require(error(submit(service, "runQuery", QUERY, grant=departed_grant), "invalid_argument", "revoked")
                    and not mcp(owner, "sw_status").get("writeChange"),
                    "The vanished session grant still worked or held the write slot.")
            require(json.loads((root / "changes" / (departed_id + ".json")).read_text(encoding="utf-8"))["owner"]["client"]
                    == "X1 other shim", "The admitted change lost its original owner.")
            evidence["session_gone"] = departed_id
            expiry_wait = monotonic() + 5
            while not error(submit(service, "runQuery", QUERY, grant=long_grant), "invalid_argument", "expired"):
                require(monotonic() < expiry_wait, "The one-minute grant did not expire.")
                sleep(.25)
            evidence["expired"] = True

            windows_shim = (args.app / "SwAgent.Shim.exe").resolve()
            shim_path = f"/mnt/{windows_shim.drive[0].lower()}/" + "/".join(windows_shim.parts[1:])
            wsl, _ = shim_tools["open_shim"](args, stack, instance, monotonic() + 20,
                                              caller=("wsl", "--distro", "Ubuntu", "--automount", "/mnt/"),
                                              client_name="X1 Ubuntu shim",
                                              shim_command=["wsl.exe", "-d", "Ubuntu", "--", shim_path])
            wsl_grant = acquire(wsl)
            large = submit(service, "runQuery", {"code": "Enumerable.Range(0, 17000).ToArray()"}, grant=wsl_grant)
            from_service = finish(service, large)
            from_wsl = mcp(wsl, "sw_change", id=large["id"])
            windows_path, wsl_path = from_service.get("fullResultPath"), from_wsl.get("fullResultPath")
            require(large.get("sessionClient") == "X1 Ubuntu shim" and windows_path and wsl_path
                    and windows_path[:3].lower() == "c:\\" and wsl_path.startswith("/mnt/c/")
                    and Path(windows_path).name == wsl_path.rsplit("/", 1)[1],
                    "The grant's Windows service and Ubuntu owner did not get the same spill in their path styles.")
            evidence["wsl_session"] = {"windows": windows_path, "wsl": wsl_path}

            evidence["create_for_session"] = cleanup_retained()
            restart_creation = finish(service, submit(service, "runSnippet", CREATE, grant=write_grant))
            restart_artifacts = restart_creation.get("artifacts") or restart_creation.get("retainedArtifacts") or []
            restart_refs = [item["artifactRef"] for item in restart_artifacts
                            if item.get("artifactRef", "").startswith("artifact:")]
            restart_documents = mcp(owner, "sw_query", **QUERY).get("value")
            require(restart_creation.get("ok") and len(restart_refs) == len(restart_documents) == 1
                    and not restart_documents[0]["Path"], "The probe could not identify the restart fixture.")
            restart_title = restart_documents[0]["Title"]
            active_fixture = (restart_creation["changeId"], restart_refs[0], restart_title)
            restart_input = {**save_input, "targets": ["doc:" + restart_title]}
            key = uuid4().hex
            old_grant = acquire(owner, "writes-new-files")
            interrupted = submit(service, "runSnippet", restart_input, key=key, grant=old_grant)
            if interrupted.get("ok"):
                pending_confirmation = service, interrupted
            interrupted_id = wait_confirmation(service, interrupted)
            stopped = monotonic()
            while not any(call.get("jobId") == interrupted["id"] and
                          call.get("sessionLabel") == interrupted["sessionLabel"]
                          for event in monitor_events if (call := event.get("call")) is not None):
                require(monotonic() - stopped < 5, "The monitor lost the service job's session label.")
                sleep(.05)
            require(not monitor_failures, "The monitor disconnected before the restart.")
            stop_monitor()
            bridge.terminate()
            bridge.wait(timeout=10)
            pending_confirmation = None
            # Untitled artifact ownership is worker-local. The disposable CAD process
            # owns fixture disposal once the old worker has been stopped.
            active_fixture = None
            evidence["restart_fixture"] = restart_title
            require(not destination.exists(), "The interrupted, unconfirmed save wrote to disk.")
            bridge = start_bridge()
            stack.callback(cleanup_after_failure)
            ready(owner)
            restarted_events, restarted_failures, _ = monitor(pipe, public, stack, traffic)
            service = stack.enter_context(public["connect_service"](pipe, service_token, OPERATIONS, version=2))
            fresh_grant = acquire(owner, "writes-new-files")
            for candidate in (old_grant, fresh_grant, None):
                replay = submit(service, "runSnippet", restart_input, key=key, grant=candidate)
                require(replay.get("id") == interrupted["id"] and replay.get("changeId") == interrupted_id,
                        "Restart replay did not return the recorded change and job.")
            changed = {**restart_input, "purpose": "Different input under the same request key."}
            require(error(submit(service, "runSnippet", changed, key=key, grant=old_grant),
                          "invalid_argument", "different input"), "Changed input reused a recorded request key.")
            another = stack.enter_context(public["connect_service"](pipe, token_hex(32), OPERATIONS, version=2))
            require(error(submit(another, "runSnippet", restart_input, key=key, grant=old_grant),
                          "invalid_argument", "Grants do not outlive the bridge"),
                    "A foreign owner could retrieve the interrupted job with its request key.")
            require(error(submit(service, "runQuery", QUERY, grant=old_grant), "invalid_argument",
                          "Grants do not outlive the bridge"), "The restarted bridge accepted a grant it never minted.")
            require(interrupted_id in json.dumps(mcp(owner, "sw_changes_list")),
                    "The resumed session could not find the interrupted change in history.")
            restart_record = json.loads((root / "changes" / (interrupted_id + ".json")).read_text(encoding="utf-8"))
            dispatches = public["dispatches"](root)
            preflights = [job for job in restart_record.get("queueJobs", []) if job.get("changeStage") == "preflight"]
            require(len(preflights) == 1 and sum(preflights[0]["jobId"] in dispatch for dispatch in dispatches) == 1,
                    "The original preflight was dispatched more than once or could not be counted.")
            evidence["restart"] = {"job": interrupted["id"], "change": interrupted_id,
                                   "preflightJob": preflights[0]["jobId"]}
            remaining = mcp(owner, "sw_query", **QUERY).get("value")
            require(len(remaining) == 1 and remaining[0]["Title"] == restart_title
                    and remaining[0]["Type"] == "Part" and remaining[0]["Path"] is None
                    and not remaining[0]["Dirty"] and remaining[0]["Visible"] and not destination.exists(),
                    "The interrupted save left unexpected SolidWorks or disk state.")
            evidence["restart_fixture"] = remaining[0]

            require(restarted_events and not restarted_failures, "The post-restart monitor stream did not stay connected.")
            evidence["monitor_events"] = len(monitor_events) + len(restarted_events)
    finally:
        validate_no_tokens()
        evidence["no_grant_text"] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Windows-local probe-enabled app directory")
    parser.add_argument("pid", type=int, help="Disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int, help="Exact SolidWorks generation")
    parser.add_argument("evidence", type=Path, help="New JSON report path")
    parser.add_argument("--revision", required=True, choices=("32.5.0", "34.1.1"))
    parser.add_argument("--approval-helper", type=Path, required=True)
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    require(args.pid > 0 and args.utc_start_ticks > 0, "The process identity must be positive.")
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The Windows-local approval helper must match the reviewed repository copy.")
    evidence = dict(instance="e3grants" + uuid4().hex[:12], revision=args.revision, pid=args.pid, passed=False)
    args.app = args.app.resolve()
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
