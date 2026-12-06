"""Interactive WSL client for the opt-in E2 Debug probe."""

from contextlib import ExitStack
import argparse
import atexit
import json
from math import isclose
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, CalledProcessError, Popen, TimeoutExpired, run
from threading import Thread
from time import monotonic, sleep
from uuid import UUID, uuid4


def capture_fixture_passed(evidence):
    """Check the strict capture measurements for a clean divergent fixture."""
    capture = evidence.get("capture") or {}
    disk = evidence.get("disk") or {}

    def matches(value, expected, *, rel_tol=0, abs_tol=0):
        return (isinstance(value, (int, float))
                and isclose(value, expected, rel_tol=rel_tol, abs_tol=abs_tol))

    return (
        not evidence.get("failures")
        and capture.get("saved") is True
        and capture.get("saveErrors") == 0
        and capture.get("saveWarnings") == 0
        and capture.get("copyExists") is True
        and capture.get("sameSourceState") is True
        and capture.get("sameSourceDisk") is True
        and matches(evidence.get("copyVolumeM3"), 0.00011483517687777564, rel_tol=1e-6)
        and matches(evidence.get("liveVolumeM3"), 0.00011483517687777564, rel_tol=1e-6)
        and matches(disk.get("depthMetres"), 0.025, abs_tol=1e-8)
        and matches(evidence.get("diskVolumeM3"), 0.00013989579662823846, rel_tol=1e-6)
        and evidence.get("openDocuments") == 0
    )


def generated_capture_passed(evidence):
    capture = evidence.get("capture") or {}
    saved = capture.get("afterRecordedSave") or {}
    undone = capture.get("afterRecordedUndo") or {}
    before = capture.get("before") or {}
    stamp = saved.get("updateStamp")
    return (
        capture.get("fixtureOrigin") == "recorded-api-undo"
        and capture.get("openedByInvocation") is True
        and capture.get("stage") == "capture-collected"
        and not capture.get("recordedUndoError")
        and saved.get("saveFlag") is False
        and undone.get("saveFlag") is False
        and saved.get("depthMetres") == 0.025
        and undone.get("depthMetres") == 0.020
        and saved.get("configuration") == undone.get("configuration") == "Default"
        and type(stamp) is int and stamp == undone.get("updateStamp")
        and undone == before
        and capture_fixture_passed(evidence)
    )


def capture_reopen_request(capture, *, generated, private_rebuild=False):
    if private_rebuild:
        capture = capture or {}
        rebuilt = capture.get("privateRebuild") or {}
        if (not generated and (capture.get("fixtureOrigin") != "hand-undo"
                               or capture.get("stage") != "capture-collected"
                               or rebuilt.get("passed") is not True
                               or rebuilt.get("stage") != "private-rebuild-verified")):
            return None
        token = capture.get("cleanupToken")
        return ("reopenRecordedCapture", {"fixture": "dimension", "cleanupToken": token}) if token else None
    if not generated:
        return "reopen", {"fixture": "dimension"}
    if capture and capture.get("openedByInvocation") is True and capture.get("cleanupToken"):
        return "reopenRecordedCapture", {"fixture": "dimension", "cleanupToken": capture["cleanupToken"]}
    return None


def private_rebuild_passed(evidence):
    """Classify only the fixture-specific warning/rebuild control."""
    capture = evidence.get("capture") or {}
    rebuilt = capture.get("privateRebuild") or {}
    disk = evidence.get("disk") or {}
    before = capture.get("before") or {}
    origin = evidence.get("fixtureOrigin")
    saved = capture.get("afterRecordedSave") or {}
    undo_witness = (
        origin == "hand-undo"
        or (origin == "recorded-api-undo" and capture.get("openedByInvocation") is True
            and capture.get("afterRecordedUndo") == before
            and saved.get("depthMetres") == 0.025 and saved.get("saveFlag") is False
            and saved.get("updateStamp") == before.get("updateStamp"))
    )
    return (
        undo_witness
        and capture.get("fixtureOrigin") == origin
        and not evidence.get("failures")
        and not capture.get("recordedUndoError")
        and capture.get("stage") == "capture-collected"
        and capture.get("saved") is True
        and capture.get("saveErrors") == 0
        and capture.get("saveWarnings") == 2
        and capture.get("sameSourceState") is True
        and capture.get("sameSourceDisk") is True
        and rebuilt.get("passed") is True
        and rebuilt.get("stage") == "private-rebuild-verified"
        and rebuilt.get("sourceDiskUnchanged") is True
        and disk.get("diskFingerprintPreserved") is True
        and before.get("path") == disk.get("path")
        and before.get("depthMetres") == 0.020
        and disk.get("depthMetres") == 0.025
        and before.get("saveFlag") is disk.get("saveFlag") is False
        and before.get("configuration") == disk.get("configuration") == "Default"
        and type(before.get("updateStamp")) is int
        and before["updateStamp"] == disk.get("updateStamp")
        and before == rebuilt.get("sourceAfterPrivateWork")
        and evidence.get("openDocuments") == 0
    )


def stop(process, tray_instance=None):
    process.stdin.close()
    if tray_instance and process.poll() is None:
        try:
            run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                 "$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; "
                 f"$quit = [Threading.EventWaitHandle]::OpenExisting('Local\\SwAgent.Bridge.Quit.' + $sid + '-{tray_instance}'); "
                 "try { [void]$quit.Set() } finally { $quit.Dispose() }"], timeout=5, check=True)
        except (TimeoutExpired, OSError, CalledProcessError) as error:
            print(f"Could not signal the disposable bridge's quit event ({error}).", flush=True)
    try:
        process.wait(timeout=15)
    except TimeoutExpired:
        process.terminate()
        process.wait(timeout=5)


def open_shim(args, stack, instance, deadline, *, submission_only=False, caller=("windows",),
              client_name="E2HoldOffProbe", notifications=None, started=None, shim_command=None):
    shim = Popen(
        [*(shim_command or [getattr(args, "shim_exe", args.app / "SwAgent.Shim.exe")]),
         "--instance", instance, "--caller", *caller],
        stdin=PIPE, stdout=PIPE, text=True, encoding="utf-8",
    )
    stack.callback(stop, shim)
    if started is not None:
        started(shim)
    output = Queue()

    def read_output():
        try:
            for line in shim.stdout:
                message = json.loads(line)
                if notifications is not None and "id" not in message:
                    notifications.append(message)
                output.put(message)
                if submission_only and message.get("id") == 1:
                    # After the initialize response, leave all output unread.
                    return
        finally:
            output.put(None)

    Thread(target=read_output, name="shim-output", daemon=True).start()
    sequence = 0

    def rpc(method, params, *, notification=False, deadline):
        nonlocal sequence
        sequence += 1
        message = dict(jsonrpc="2.0", method=method, params=params)
        if not notification:
            message["id"] = sequence
        shim.stdin.write(json.dumps(message) + "\n")
        shim.stdin.flush()
        if notification:
            return None
        if submission_only and method != "initialize":
            return sequence
        while True:
            remaining = deadline - monotonic()
            if remaining <= 0:
                raise TimeoutError(f"Shim timed out while awaiting {method}.")
            try:
                line = output.get(timeout=remaining)
            except Empty as ex:
                raise TimeoutError(f"Shim timed out while awaiting {method}.") from ex
            if line is None:
                raise RuntimeError(f"Shim exited while awaiting {method}.")
            reply = line
            if reply.get("id") == sequence:
                if "error" in reply:
                    raise RuntimeError(f"Shim {method} failed: {json.dumps(reply['error'])}")
                return reply["result"]

    def tool(name, /, *, deadline=None, **arguments):
        if deadline is None:
            deadline = monotonic() + 95
        while monotonic() < deadline:
            result = rpc("tools/call", dict(name=name, arguments=arguments), deadline=deadline)
            payload = json.loads(result["content"][0]["text"])
            if not payload.get("pending"):
                print(instance, name, json.dumps(payload), flush=True)
                return payload
            name, arguments = "sw_change", {"id": payload["id"], "waitSeconds": 3}
            sleep(0.25)
        raise TimeoutError(f"Bridge did not complete {name} before the client deadline.")

    rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={},
                           clientInfo=dict(name=client_name, version="1")), deadline=deadline)
    rpc("notifications/initialized", {}, notification=True, deadline=deadline)
    return rpc, tool


def connect(args, stack, *, instance=None, expected_documents=0, bridge_options=(), bridge_started=None, majors=("34",)):
    instance = instance or "e2holdoff" + uuid4().hex[:12]
    allow = f"{args.pid}@{args.utc_start_ticks}"
    bridge = Popen(
        [args.app / "SwAgent.Bridge.exe", "--instance", instance,
         "--test-jobs", "--sw-pid", str(args.pid), "--test-allow", allow,
         *bridge_options,
         *([] if args.tray else ["--test-headless"])],
        stdin=PIPE,
    )
    stack.callback(stop, bridge, instance if args.tray else None)
    if bridge_started is not None:
        bridge_started(bridge)
    sleep(1)
    deadline = monotonic() + 15
    rpc, tool = open_shim(args, stack, instance, deadline)
    while monotonic() < deadline:
        status = tool("sw_status", deadline=deadline)
        sw = status.get("solidWorks", {})
        if status.get("state") == "ready" and status.get("connection") == "attached" and sw.get("pid") == args.pid:
            if sw.get("revision", "").split(".")[0] not in majors:
                raise RuntimeError(f"Expected a pinned SolidWorks process with revision major {' or '.join(majors)}.")
            break
        sleep(0.5)
    else:
        raise RuntimeError(f"The worker did not attach to {allow}.")
    tools = rpc("tools/list", {}, deadline=deadline)["tools"]
    test_job = next((entry for entry in tools if entry["name"] == "test_job"), None)
    if test_job is None or "undoProbe" not in test_job["inputSchema"]["properties"]["what"]["enum"]:
        raise RuntimeError("Use the matching Debug bridge built with EnableHoldOffProbe=true.")
    bystander = getattr(args, "known_bystander", None)
    if bystander:
        initial = tool("sw_query", code="OpenDocuments()", deadline=deadline).get("value") or []
        fixtures = getattr(args, "first_save_test_windows", ())
        expected_paths = {bystander.casefold(), *(rf"C:\SwAgentSpikes\first-save-{fixture}\first-save-{fixture}.SLDPRT".casefold()
                                                 for fixture in fixtures)}
        existing = [item for item in initial if (item["Path"] or "").casefold() == bystander.casefold()]
        if (len(initial) != len(expected_paths)
                or {(item["Path"] or "").casefold() for item in initial} != expected_paths or len(existing) != 1
                or not existing[0]["Visible"] or not existing[0]["Dirty"]):
            raise RuntimeError("The disposable generation does not contain exactly the expected dirty bystander.")
        if not tool("test_job", what="createdPartProbe", args={"knownBystander": bystander},
                    timeoutSeconds=30, deadline=deadline).get("ok"):
            raise RuntimeError("The expected dirty 22 mm bystander did not pass its read-only check.")
    elif tool("sw_query", code="OpenDocuments().Count", deadline=deadline).get("value") != expected_documents:
        raise RuntimeError(f"The disposable SolidWorks process must have exactly {expected_documents} open documents.")
    return tool


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Opt-in Smoke build output as a WSL path")
    parser.add_argument("pid", type=int, help="Disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int, help="Disposable process generation")
    parser.add_argument("fixture_run", help="Existing spike 02 fixture run ID")
    parser.add_argument("--tray", action="store_true", help="Show the real tray and its Release input notification")
    parser.add_argument("--known-bystander-fixture", type=lambda value: UUID(value).hex,
                        help="Fixture ID for the single dirty 22 mm bystander in the public creation trial")
    parser.add_argument("--first-save-test-windows", type=lambda value: UUID(value).hex, nargs="*", default=(),
                        help="Expected additional private first-save diagnostic windows")
    parser.add_argument("--retained-type-fixtures", action="store_true",
                        help="Expect only the two retained clean native type witness windows")
    parser.add_argument("--qualify-default-templates", choices=("part", "assembly", "drawing"), nargs="+",
                        help="Measure exact configured templates in the empty disposable session")
    parser.add_argument("--rehearse-template-sized-drawing", action="store_true",
                        help="Use the independently measured drawing paper size for creation and native recovery")
    args = parser.parse_args()
    args.known_bystander = (
        rf"C:\SwAgentSpikes\fixtures\phaseD-undo-{args.known_bystander_fixture}\dimension.SLDPRT"
        if args.known_bystander_fixture else None)
    for filename in ("SwAgent.Bridge.exe", "SwAgent.Shim.exe", "worker/SwAgent.Host.exe"):
        if not (args.app / filename).is_file():
            parser.error(f"Missing build output {filename}")
    stack = ExitStack()
    atexit.register(stack.close)
    try:
        tool = connect(args, stack, expected_documents=2 if args.retained_type_fixtures else 0)
    except (Exception, KeyboardInterrupt):
        stack.close()
        raise

    if args.qualify_default_templates or args.rehearse_template_sized_drawing:
        try:
            kinds = args.qualify_default_templates or ["drawing"]
            for kind in kinds:
                exact_paper = kind == "drawing" and args.rehearse_template_sized_drawing
                result = tool("test_job", what="createdPartProbe",
                              args={"newDocumentType": kind, "qualifyTemplate": True, "exactDrawingPaper": exact_paper},
                              timeoutSeconds=65)
                print(json.dumps({"kind": kind, "qualification": result}, ensure_ascii=False), flush=True)
                inventory = tool("sw_query", code="OpenDocuments()")
                if not result.get("ok") or inventory.get("value") != []:
                    raise RuntimeError(f"The {kind} qualification did not complete with an empty session: {inventory}")
                if exact_paper:
                    sample = result["value"]
                    states = [sample.get(stage + "MassLength") for stage in ("beforeCopy", "afterCopy", "nativeCopy", "rehearsal")]
                    if not sample.get("matchesIndependentRead") or not sample.get("nativeRecoveryVerified") or (
                            states[0] is None or any(state != states[0] for state in states)):
                        raise RuntimeError("The exact drawing paper size, mass and section length property, or recovery did not verify.")
        finally:
            stack.close()
        raise SystemExit(0)

    def fixture(action, **fields):
        if action == "prepare":
            fields = dict(pid=args.pid, fixtureRun=args.fixture_run)
        return tool("test_job", what="undoProbe", args=dict(action=action, **fields), timeoutSeconds=75)

    def measure(path):
        return tool("sw_query", code=f"MassProperties({json.dumps(path)}).VolumeM3")

    def collect_capture(action, *, fixture_origin, result_key, private_rebuild=False):
        evidence = {"fixtureOrigin": fixture_origin, "failures": {}}
        generated = fixture_origin == "recorded-api-undo"

        def collect(name, call, *, diagnostic=False):
            failure_key = "diagnosticFailures" if diagnostic else "failures"
            try:
                payload = call()
                if payload.get("ok") is False or payload.get("value") is None:
                    evidence.setdefault(failure_key, {})[name] = payload
                    return None
                value = payload["value"]
                evidence[name] = value
                return value
            except Exception as error:
                # Later evidence and cleanup can still succeed after an earlier call fails.
                evidence.setdefault(failure_key, {})[name] = f"{type(error).__name__}: {error}"
                return None

        capture = None
        try:
            capture = collect("capture", lambda: fixture(action, fixture="dimension"))
            if capture is not None and not private_rebuild:
                if generated and capture.get("privateDiskCopyPath"):
                    collect("privateDiskVolumeM3", lambda: measure(capture["privateDiskCopyPath"]), diagnostic=True)
                if capture.get("after") is not None:
                    if generated:
                        collect("beforeLiveVolumeRead", lambda: fixture("sample", fixture="dimension"), diagnostic=True)
                    collect("liveVolumeM3", lambda: measure(capture["after"]["path"]))
                    if generated:
                        collect("afterLiveVolumeRead", lambda: fixture("sample", fixture="dimension"), diagnostic=True)
                if capture.get("saved") and capture.get("saveErrors") == 0 and capture.get("copyExists"):
                    collect("copyVolumeM3", lambda: measure(capture["copyPath"]))
        finally:
            # Reopen reads the persisted original independently, then closes it without a save.
            request = capture_reopen_request(capture, generated=generated, private_rebuild=private_rebuild)
            if request:
                reopen_action, fields = request
                disk = collect("disk", lambda: fixture(reopen_action, **fields))
                if disk is not None and not private_rebuild:
                    collect("diskVolumeM3", lambda: measure(disk["path"]))
            collect("openDocuments", lambda: tool("sw_query", code="OpenDocuments().Count"))
            classifier = private_rebuild_passed if private_rebuild else (
                generated_capture_passed if generated else capture_fixture_passed
            )
            evidence[result_key] = classifier(evidence)
            print("Capture evidence", json.dumps(evidence), flush=True)
        print("Capture preserved this fixture:", evidence[result_key], flush=True)
        return evidence

    def compare_capture(*, avoid_rebuild=True):
        """Run on the open disposable 20 mm part immediately after the hand Undo."""
        action = "captureLiveWithoutRebuild" if avoid_rebuild else "captureLive"
        return collect_capture(action, fixture_origin="hand-undo", result_key="fixturePassed")

    def recorded_undo_capture_control(*, avoid_rebuild=True):
        """Open the prepared fixture and run the recorded edit, save, Undo and capture on the worker."""
        action = "captureRecordedUndoWithoutRebuild" if avoid_rebuild else "captureRecordedUndo"
        return collect_capture(action, fixture_origin="recorded-api-undo", result_key="generatedControlPassed")

    def rebuild_undo_capture(*, recorded=True):
        """Validate and rebuild only a private clone of the warning-bearing 20 mm capture."""
        action = "rebuildRecordedUndoCapture" if recorded else "rebuildHandUndoCapture"
        origin = "recorded-api-undo" if recorded else "hand-undo"
        return collect_capture(action, fixture_origin=origin, result_key="privateRebuildPassed", private_rebuild=True)

    def restore_round_trip_control():
        """Run the generated standalone control on a fresh, closed prepared fixture."""
        return fixture("restoreRoundTripControl", fixture="dimension")

    def export_open_step_control():
        """Export the standalone control's unsaved 22 mm geometry through the opt-in worker."""
        return tool("test_job", what="closedStepProbe", args={"liveStandalone": True}, timeoutSeconds=75)

    def created_part_control(*, cleanup_token=None):
        """Run the untitled part control or close its retained disposable fixtures."""
        fields = dict(pid=args.pid, utcStartTicks=args.utc_start_ticks)
        if cleanup_token is not None:
            fields["cleanupToken"] = cleanup_token
        return tool("test_job", what="createdPartProbe", args=fields, timeoutSeconds=75)

    def create_public_part():
        """Run the public targetless snippet with the opt-in untitled capability."""
        return tool("sw_run_snippet", code="ctx.SetResult(ctx.Document is not null);",
                    purpose="Create a visible untitled test part", effects="edits-open-document",
                    newDocument="part")

    def created_part_fixture(receipt, action="sample"):
        """Edit or inspect only the exact live part in a public creation or recovery receipt."""
        return tool("test_job", what="createdPartProbe", args=dict(
            fixture=action, changeId=receipt["changeId"], lease=receipt["lease"]), timeoutSeconds=75)

    def known_bystander():
        """Measure the pre-existing bystander without activating, editing or closing it."""
        if not args.known_bystander:
            raise RuntimeError("No pre-existing bystander was specified.")
        return tool("test_job", what="createdPartProbe", args={"knownBystander": args.known_bystander}, timeoutSeconds=30)

    def visible_document_type_probe(kind):
        """Check the public refusal and measure a private stock template window."""
        if kind not in {"assembly", "drawing"}:
            raise ValueError("Choose assembly or drawing.")
        public = tool("sw_run_snippet", code="ctx.SetResult(ctx.Document is not null);",
                      purpose=f"Create a visible disposable {kind}", effects="edits-open-document",
                      newDocument=kind, targets=[])
        if public.get("ok"):
            raise RuntimeError("Public creation unexpectedly ran. Retain the window for inspection.")
        evidence = tool("test_job", what="createdPartProbe", args={"newDocumentType": kind}, timeoutSeconds=45)
        return {"public": public, "native": evidence}

    def native_document_type_probe(kind, *, qualify_template=False):
        """Measure private recovery rehearsal or independently read the configured template first."""
        if kind not in {"assembly", "drawing"}:
            raise ValueError("Choose assembly or drawing.")
        return tool("test_job", what="createdPartProbe",
                    args=dict(newDocumentType=kind, nativeRecovery=not qualify_template, qualifyTemplate=qualify_template),
                    timeoutSeconds=65)

    def first_save_gate_refusal(receipt, output_folder):
        """Reproduce the current first-save refusal through the installed tool."""
        return tool("sw_run_snippet", code='ctx.SetResult(ctx.Params.GetString("fileName"));',
                    purpose="First save of the disposable untitled part", effects="writes-new-files",
                    targets=["doc:" + receipt["title"]], outputFolder=output_folder,
                    params={"fileName": "first-save.sldprt"})

    def first_save_probe(receipt, mode="reserved"):
        """Probe a private reservation or vacant output using only the exact newly created part."""
        return tool("test_job", what="createdPartProbe", args=dict(
            firstSave=mode, changeId=receipt["changeId"], lease=receipt["lease"]), timeoutSeconds=75)

    def first_save_part(title, output_folder, file_name):
        """Request the exact public candidate operation and wait for the real confirmation."""
        return tool("sw_run_snippet",
                    code='Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));',
                    purpose="Bind the exact disposable live part to its first saved path",
                    effects="writes-new-files", targets=["doc:" + title], outputFolder=output_folder,
                    params={"fileName": file_name})

    def first_save_public_fixture(receipt, action="sample"):
        """Read the exact receipt-owned model or add its controlled later sketch."""
        return tool("test_job", what="createdPartProbe", args=dict(
            firstSavePublicFixture=action, changeId=receipt["changeId"], lease=receipt["lease"]), timeoutSeconds=75)

    def close_first_save_fixture(folder, disk_fingerprint, live_fingerprint, *, dirty=False):
        """Close only the specifically approved, privately backed up diagnostic window."""
        return tool("test_job", what="createdPartProbe", args=dict(
            firstSaveCleanup=folder, diskSha256=disk_fingerprint, liveSha256=live_fingerprint,
            dirty=dirty), timeoutSeconds=75)

    def restore_rebuilt_capture_control():
        """Run the standalone restore control from the last verified private rebuild."""
        return fixture("restoreRebuiltCaptureControl", fixture="dimension")

    print("Disposable process inventory verified. Use the fixture and measure functions interactively.")
