"""Probe SW-Agent in a fresh Codex app-server and Claude Code session.

Run with the native Python in each platform. The Claude test uses a local
Anthropic Messages fixture to dispatch sw_status without credentials or billing.
"""

import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
from queue import Queue
import subprocess
from tempfile import TemporaryDirectory
from threading import Thread


def codex_status(command, home, cwd, expected_skill):
    env = os.environ | {"CODEX_HOME": str(home)}
    options = ["-c", 'model_provider="f4_local"', "-c", 'model_providers.f4_local.name="F4 fixture"',
               "-c", 'model_providers.f4_local.base_url="http://127.0.0.1:9"']
    with subprocess.Popen([*command, *options, "app-server", "--listen", "stdio://"], cwd=cwd,
                          env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, encoding="utf-8") as client:
        lines = Queue()

        def read():
            for line in client.stdout:
                lines.put(json.loads(line))
            lines.put(None)

        Thread(target=read, daemon=True).start()
        next_id = 0

        def send(data):
            client.stdin.write(json.dumps(data) + "\n")
            client.stdin.flush()

        def rpc(method, **params):
            nonlocal next_id
            next_id += 1
            send(dict(id=next_id, method=method, params=params))
            while reply := lines.get(timeout=30):
                if reply.get("id") != next_id:
                    continue
                if "error" in reply:
                    raise RuntimeError(f"{method}: {reply['error']}")
                return reply["result"]
            raise RuntimeError(f"Codex exited before {method} returned")

        try:
            rpc("initialize", clientInfo={"name": "sw-agent-setup-test", "version": "1"},
                capabilities={"experimentalApi": True})
            send({"method": "initialized"})
            thread = rpc("thread/start", cwd=str(cwd), ephemeral=True,
                         approvalPolicy="never")["thread"]["id"]
            if expected_skill:
                groups = rpc("skills/list", cwds=[str(cwd)])["data"]
                skill, = [skill for group in groups for skill in group["skills"]
                          if skill["name"] in ("sw-agent", "sw-agent:sw-agent")]
                if expected_skill not in Path(skill["path"]).read_text(encoding="utf-8"):
                    raise RuntimeError(f"Fresh Codex session selected old skill: {skill['path']}")
            servers = rpc("mcpServerStatus/list", threadId=thread, detail="toolsAndAuthOnly")["data"]
            server, = (server["name"] for server in servers if "sw_status" in server["tools"])
            result = rpc("mcpServer/tool/call", threadId=thread, server=server,
                         tool="sw_status", arguments={})
            return json.loads(result["content"][0]["text"])
        finally:
            client.stdin.close()
            try:
                client.wait(timeout=3)
            except subprocess.TimeoutExpired:
                client.kill()


class ClaudeMessages(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        tools = [tool["name"] for tool in request.get("tools", []) if tool["name"].endswith("__sw_status")]
        results = [
            item for message in request.get("messages", [])
            for item in message["content"] if isinstance(item, dict)
            and item.get("type") == "tool_result" and item.get("tool_use_id") == "toolu_sw_agent_status"
        ]
        if results:
            self.server.sw_status = results[-1]["content"]
        for message in request.get("messages", []):
            for item in message["content"]:
                if isinstance(item, dict) and item.get("tool_use_id") == "toolu_sw_agent_skill":
                    self.server.skill_result = item
        if self.server.expected_skill and self.server.expected_skill in json.dumps(request.get("messages")):
            self.server.saw_skill = True
        if self.server.expected_skill and not self.server.requested_skill:
            self.server.requested_skill = True
            block = dict(type="tool_use", id="toolu_sw_agent_skill", name="Skill", input={"skill": "sw-agent:sw-agent"})
        elif tools and not results:
            block = dict(type="tool_use", id="toolu_sw_agent_status", name=tools[0], input={})
        else:
            block = dict(type="text", text="SW-Agent status received.")
        end = "tool_use" if block["type"] == "tool_use" else "end_turn"
        envelope = dict(id="msg_sw_agent_setup", type="message", role="assistant",
                        model=request.get("model", "fixture"), content=[block], stop_reason=end,
                        stop_sequence=None, usage=dict(input_tokens=10, output_tokens=10))
        if request.get("stream"):
            start = envelope | {"content": [], "stop_reason": None}
            initial_block = (block | {"input": {}} if block["type"] == "tool_use"
                             else block | {"text": ""})
            delta = (dict(type="input_json_delta", partial_json=json.dumps(block["input"]))
                     if block["type"] == "tool_use" else dict(type="text_delta", text=block["text"]))
            kinds = [
                ("message_start", dict(message=start)),
                ("content_block_start", dict(index=0, content_block=initial_block)),
                ("content_block_delta", dict(index=0, delta=delta)),
                ("content_block_stop", dict(index=0)),
                ("message_delta", dict(delta=dict(stop_reason=end, stop_sequence=None), usage=dict(output_tokens=10))),
                ("message_stop", {}),
            ]
            body = "".join(f"event: {kind}\ndata: {json.dumps(data | {'type': kind})}\n\n"
                           for kind, data in kinds).encode()
            content_type = "text/event-stream"
        else:
            body = json.dumps(envelope).encode()
            content_type = "application/json"
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def claude_status(command, home, cwd, expected_skill):
    with ThreadingHTTPServer(("127.0.0.1", 0), ClaudeMessages) as fixture:
        fixture.expected_skill = expected_skill
        fixture.requested_skill = fixture.saw_skill = False
        Thread(target=fixture.serve_forever, daemon=True).start()
        env = os.environ | dict(CLAUDE_CONFIG_DIR=str(home),
                                ANTHROPIC_BASE_URL=f"http://127.0.0.1:{fixture.server_port}",
                                ANTHROPIC_AUTH_TOKEN="sw-agent-local-fixture",
                                CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1", ENABLE_TOOL_SEARCH="false")
        for key in ("ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN"):
            env.pop(key, None)
        try:
            completed = subprocess.run([*command, "-p", "--output-format", "json", "--allowedTools",
                                        "mcp__plugin_sw-agent_swagent__sw_status,Skill",
                                        "--", "Call the SW-Agent sw_status tool."],
                                       cwd=cwd, env=env, capture_output=True, text=True,
                                       encoding="utf-8", timeout=60, check=False)
            if not hasattr(fixture, "sw_status"):
                raise RuntimeError(f"No Claude sw_status result ({completed.returncode}): "
                                   f"{completed.stdout}\n{completed.stderr}")
            if expected_skill and not fixture.saw_skill:
                raise RuntimeError(f"The fresh Claude session did not read the expected SW-Agent skill: {getattr(fixture, 'skill_result', None)}")
            blocks = fixture.sw_status
            return json.loads(blocks if isinstance(blocks, str) else blocks[0]["text"])
        finally:
            fixture.shutdown()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--expect-skill")
    parser.add_argument("client", choices=["claude", "codex"])
    parser.add_argument("home", type=Path)
    parser.add_argument("command", nargs="+")
    args = parser.parse_args()
    if not args.home.is_absolute() or not args.home.is_dir():
        raise ValueError("An existing absolute scratch client home is required")
    if "agent-setup" not in args.home.parts or "client-homes" not in args.home.parts:
        raise ValueError("Use the disposable tray test instance client home")
    action = codex_status if args.client == "codex" else claude_status
    with TemporaryDirectory(prefix="swagent-f4-client-", ignore_cleanup_errors=True) as cwd:
        print(json.dumps(action(args.command, args.home, Path(cwd), args.expect_skill)))


if __name__ == "__main__":
    main()
