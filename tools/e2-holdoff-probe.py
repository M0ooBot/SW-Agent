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
from uuid import uuid4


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


def connect(args, stack):
    instance = "e2holdoff" + uuid4().hex[:12]
    allow = f"{args.pid}@{args.utc_start_ticks}"
    bridge = Popen(
        [args.app / "SwAgent.Bridge.exe", "--instance", instance,
         "--test-jobs", "--sw-pid", str(args.pid), "--test-allow", allow,
         *([] if args.tray else ["--test-headless"])],
        stdin=PIPE,
    )
    stack.callback(stop, bridge, instance if args.tray else None)
    sleep(1)
    shim = Popen(
        [args.app / "SwAgent.Shim.exe", "--instance", instance, "--caller", "windows"],
        stdin=PIPE, stdout=PIPE, text=True, encoding="utf-8",
    )
    stack.callback(stop, shim)
    output = Queue()

    def read_output():
        try:
            for line in shim.stdout:
                output.put(line)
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
            reply = json.loads(line)
            if reply.get("id") == sequence:
                if "error" in reply:
                    raise RuntimeError(f"Shim {method} failed: {json.dumps(reply['error'])}")
                return reply["result"]

    def tool(name, *, deadline=None, **arguments):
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

    deadline = monotonic() + 15
    rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={},
                           clientInfo=dict(name="E2HoldOffProbe", version="1")), deadline=deadline)
    rpc("notifications/initialized", {}, notification=True, deadline=deadline)
    while monotonic() < deadline:
        status = tool("sw_status", deadline=deadline)
        sw = status.get("solidWorks", {})
        if status.get("connection") == "attached" and sw.get("pid") == args.pid:
            if not sw.get("revision", "").startswith("34."):
                raise RuntimeError("Expected a pinned SolidWorks 2026 process.")
            break
        sleep(0.5)
    else:
        raise RuntimeError(f"The worker did not attach to {allow}.")
    tools = rpc("tools/list", {}, deadline=deadline)["tools"]
    test_job = next((entry for entry in tools if entry["name"] == "test_job"), None)
    if test_job is None or "undoProbe" not in test_job["inputSchema"]["properties"]["what"]["enum"]:
        raise RuntimeError("Use the matching Debug bridge built with EnableHoldOffProbe=true.")
    if tool("sw_query", code="OpenDocuments().Count", deadline=deadline).get("value") != 0:
        raise RuntimeError("The disposable SolidWorks process must have an empty document inventory.")
    return tool


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Opt-in Smoke build output as a WSL path")
    parser.add_argument("pid", type=int, help="Disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int, help="Disposable process generation")
    parser.add_argument("fixture_run", help="Existing spike 02 fixture run ID")
    parser.add_argument("--tray", action="store_true", help="Show the real tray and its Release input notification")
    args = parser.parse_args()
    for filename in ("SwAgent.Bridge.exe", "SwAgent.Shim.exe", "worker/SwAgent.Host.exe"):
        if not (args.app / filename).is_file():
            parser.error(f"Missing build output {filename}")
    stack = ExitStack()
    atexit.register(stack.close)
    try:
        tool = connect(args, stack)
    except (Exception, KeyboardInterrupt):
        stack.close()
        raise

    def fixture(action, **fields):
        if action == "prepare":
            fields = dict(pid=args.pid, fixtureRun=args.fixture_run)
        return tool("test_job", what="undoProbe", args=dict(action=action, **fields), timeoutSeconds=75)

    def measure(path):
        return tool("sw_query", code=f"MassProperties({json.dumps(path)}).VolumeM3")

    def compare_capture(*, avoid_rebuild=True):
        """Run on the open disposable 20 mm part immediately after the hand Undo."""
        action = "captureLiveWithoutRebuild" if avoid_rebuild else "captureLive"
        evidence = {"failures": {}}

        def collect(name, call):
            try:
                payload = call()
                if payload.get("ok") is False or payload.get("value") is None:
                    evidence["failures"][name] = payload
                    return None
                value = payload["value"]
                evidence[name] = value
                return value
            except Exception as error:
                # Later evidence and cleanup can still succeed after an earlier call fails.
                evidence["failures"][name] = f"{type(error).__name__}: {error}"
                return None

        try:
            capture = collect("capture", lambda: fixture(action, fixture="dimension"))
            if capture is not None:
                if capture.get("after") is not None:
                    collect("liveVolumeM3", lambda: measure(capture["after"]["path"]))
                if capture["saved"] and capture["saveErrors"] == 0 and capture["copyExists"]:
                    collect("copyVolumeM3", lambda: measure(capture["copyPath"]))
        finally:
            # Reopen reads the persisted original independently, then closes it without a save.
            collect("disk", lambda: fixture("reopen", fixture="dimension"))
            collect("openDocuments", lambda: tool("sw_query", code="OpenDocuments().Count"))
            print("Capture evidence", json.dumps(evidence), flush=True)
        expected_volume = 0.00011483517687777564
        disk = evidence.get("disk")
        reopened_depth = disk.get("depthMetres") if isinstance(disk, dict) else None
        evidence["fixturePassed"] = (
            not evidence["failures"]
            and capture is not None
            and capture["saved"]
            and capture["saveErrors"] == 0
            and capture["saveWarnings"] == 0
            and capture["copyExists"]
            and capture["sameSourceState"]
            and capture["sameSourceDisk"]
            and isclose(evidence.get("copyVolumeM3", float("nan")), expected_volume, rel_tol=1e-6)
            and isclose(evidence.get("liveVolumeM3", float("nan")), expected_volume, rel_tol=1e-6)
            and isinstance(reopened_depth, (int, float))
            and isclose(reopened_depth, 0.025, abs_tol=1e-8)
            and evidence.get("openDocuments") == 0
        )
        print("Capture preserved this fixture:", evidence["fixturePassed"], flush=True)
        return evidence

    print("Disposable process verified empty. Use the fixture and measure functions interactively.")
