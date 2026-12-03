"""JSON-RPC client for the X6 shim qualification driver."""

import json
from queue import Empty, Queue
from subprocess import PIPE, Popen, TimeoutExpired
from threading import Thread
from time import monotonic

CHANGE = "notifications/tools/list_changed"


def finish(process):
    process.stdin.close()
    try:
        process.wait(timeout=8)
    except TimeoutExpired:
        process.kill()
        process.wait(timeout=8)


class Client:
    def __init__(self, stack, exe, shim_args, directory, label):
        self.sequence = 0
        self.changes = 0
        self.queue = Queue()
        self.wire = stack.enter_context((directory / f"{label}.jsonl").open("x", encoding="utf-8"))
        errors = stack.enter_context((directory / f"{label}.stderr.txt").open("x", encoding="utf-8"))
        self.process = Popen(
            [exe, *shim_args],
            stdin=PIPE,
            stdout=PIPE,
            stderr=errors,
            text=True,
            encoding="utf-8",
        )
        stack.callback(finish, self.process)

        def drain():
            for line in self.process.stdout:
                self.queue.put(json.loads(line))
            self.queue.put(None)

        Thread(target=drain, daemon=True).start()
        self.rpc(
            "initialize",
            {
                "protocolVersion": "2025-11-25",
                "capabilities": {},
                "clientInfo": {"name": f"x6-wire-{label}", "version": "1"},
            },
        )
        self.write({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def log(self, direction, message):
        self.wire.write(json.dumps({"direction": direction, "message": message}) + "\n")
        self.wire.flush()

    def write(self, message):
        self.log("toShim", message)
        self.process.stdin.write(json.dumps(message) + "\n")
        self.process.stdin.flush()

    def read(self, seconds):
        response = self.queue.get(timeout=seconds)
        if response is None:
            raise RuntimeError("Shim exited")
        self.log("fromShim", response)
        if response.get("method") == CHANGE:
            self.changes += 1
        return response

    def rpc(self, method, params=None):
        self.sequence += 1
        self.write({"jsonrpc": "2.0", "id": self.sequence, "method": method, "params": params or {}})
        deadline = monotonic() + 15
        notices = []
        while (remaining := deadline - monotonic()) > 0:
            message = self.read(remaining)
            if message.get("id") != self.sequence:
                notices.append(message)
                continue
            if "error" in message:
                raise RuntimeError(message["error"])
            return message["result"], notices
        raise TimeoutError(method)

    def names(self):
        data, _ = self.rpc("tools/list")
        return {tool["name"] for tool in data["tools"]}

    def call(self, tool_name, **args):
        result, notices = self.rpc("tools/call", {"name": tool_name, "arguments": args})
        return (
            json.loads(result["content"][0]["text"]),
            result.get("isError", False),
            notices,
        )

    def silence(self, duration):
        deadline = monotonic() + duration
        while (remaining := deadline - monotonic()) > 0:
            try:
                message = self.read(remaining)
            except Empty:
                return
            assert message.get("method") != CHANGE, message
