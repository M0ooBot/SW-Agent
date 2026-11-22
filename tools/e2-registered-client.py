"""Call one tool through a registered scratch Windows Codex app-server."""

import json
import os
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, TimeoutExpired, run
from tempfile import TemporaryDirectory
from threading import Thread
from time import monotonic


def registered_tool(codex, profile, workspace, name, arguments, deadline):
    def windows_path(path):
        return run(["wslpath", "-w", str(path)], capture_output=True, text=True, check=True).stdout.strip()

    env = os.environ.copy()
    env["CODEX_HOME"] = windows_path(profile)
    env["WSLENV"] = ":".join(value for value in (env.get("WSLENV"), "CODEX_HOME") if value)
    with TemporaryDirectory(dir=workspace) as scratch, (Path(scratch) / "codex.log").open("w+") as log:
        process = Popen([codex, "app-server", "--listen", "stdio://"], env=env, cwd=scratch,
                        stdin=PIPE, stdout=PIPE, stderr=log, text=True, encoding="utf-8")
        output = Queue()
        request_id = 0

        def read():
            try:
                for line in process.stdout:
                    output.put(line)
            finally:
                output.put(None)

        Thread(target=read, name="registered-tool-output", daemon=True).start()

        def send(message):
            process.stdin.write(json.dumps(message) + "\n")
            process.stdin.flush()

        def rpc(method, params):
            nonlocal request_id
            request_id += 1
            send(dict(id=request_id, method=method, params=params))
            while monotonic() < deadline:
                try:
                    line = output.get(timeout=max(0, deadline - monotonic()))
                except Empty:
                    break
                if line is None:
                    raise RuntimeError(f"Registered Codex exited during {method}.")
                reply = json.loads(line)
                if reply.get("id") == request_id:
                    if "error" in reply:
                        raise RuntimeError(f"Registered Codex {method} failed: {reply['error']}")
                    return reply["result"]
            raise TimeoutError(f"Registered Codex timed out during {method}.")

        try:
            rpc("initialize", {"clientInfo": {"name": "E2RegisteredWrite", "version": "1"},
                               "capabilities": {"experimentalApi": True}})
            send({"method": "initialized"})
            thread = rpc("thread/start", {"cwd": windows_path(scratch), "ephemeral": True,
                                          "approvalPolicy": "never"})["thread"]["id"]
            servers = rpc("mcpServerStatus/list", {"threadId": thread, "detail": "toolsAndAuthOnly"})["data"]
            matching = [server for server in servers if server["name"] == "swagent" and name in server["tools"]]
            if len(matching) != 1:
                raise RuntimeError(f"The registered scratch plugin did not expose {name}.")
            while monotonic() < deadline:
                result = rpc("mcpServer/tool/call", {"threadId": thread, "server": matching[0]["name"],
                                                     "tool": name, "arguments": arguments})
                payload = json.loads(result["content"][0]["text"])
                if not payload.get("pending"):
                    return payload
                name, arguments = "sw_change", {"id": payload["id"], "waitSeconds": 3}
            raise TimeoutError("The registered public write did not finish.")
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=10)
            except TimeoutExpired:
                process.kill()
                process.wait(timeout=5)
