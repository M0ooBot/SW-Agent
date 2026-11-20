"""Interactive WSL client for the opt-in E2 Debug probe."""

from contextlib import ExitStack
import argparse
import atexit
import json
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, TimeoutExpired
from threading import Thread
from time import monotonic, sleep
from uuid import uuid4


def stop(process):
    process.stdin.close()
    try:
        process.wait(timeout=15)
    except TimeoutExpired:
        process.terminate()
        process.wait(timeout=5)


def connect(args, stack):
    instance = "e2holdoff" + uuid4().hex[:12]
    allow = f"{args.pid}@{args.utc_start_ticks}"
    bridge = Popen(
        [args.app / "SwAgent.Bridge.exe", "--instance", instance, "--test-headless",
         "--test-jobs", "--sw-pid", str(args.pid), "--test-allow", allow],
        stdin=PIPE,
    )
    stack.callback(stop, bridge)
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

    print("Disposable process verified empty. Use the fixture and measure functions interactively.")
