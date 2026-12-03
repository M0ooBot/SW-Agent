"""Replay X6 client trials against an isolated Debug bridge with a seeded fixture registry."""

import argparse
import hashlib
import json
import os
import re
import shutil
import time
import uuid
from contextlib import ExitStack
from datetime import datetime, timezone
from pathlib import Path
from subprocess import DEVNULL, PIPE, Popen, run

from lib import x6_wire as probe


def write(path, content):
    path.write_text(json.dumps(content, indent=2), encoding="utf-8")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def seed(data, worker, twelve):
    entries = []
    ids = ["echo"] + (
        [f"fixture-{index:02d}-catalogue-qualification" for index in range(1, 12)] if twelve else []
    )
    for ix, name in enumerate(ids):
        version = "1.0.0"
        prefix = "echo_" if ix == 0 else f"f{ix:02d}_"
        folder = data / "extensions" / name / version
        (folder / "worker").mkdir(parents=True)
        (folder / "frontend").mkdir()
        (folder / "skill").mkdir()
        for file in worker.iterdir():
            if file.is_file():
                shutil.copy2(file, folder / "frontend")
        job_binary = folder / "worker" / "Fixture.dll"
        shutil.copy2(worker / "SwAgent.Host.dll", job_binary)
        description = (
            "Echo arithmetic adds two integers and returns their sum with a receipt."
            if ix == 0
            else f"Fixture extension {ix}. "
            + "A catalogue limit test with no SolidWorks access. " * 2
            + "Demo package."
        )
        description = description[:160]
        manifest = {
            "schema": 1,
            "id": name,
            "name": "Echo" if ix == 0 else name,
            "version": version,
            "publisher": {"name": "SW-Agent qualification fixture", "github": ""},
            "description": description,
            "requires": {"extensionApi": 1, "swAgent": "*", "kit": "*"},
            "verifiedOn": [],
            "toolPrefix": prefix,
            "worker": {
                "assembly": "worker/Fixture.dll",
                "entries": [{"name": "unused", "type": "Fixture.Unused", "effects": ["read-only"]}],
            },
            "frontend": {
                "command": ["frontend/SwAgent.Host.exe", "--fake-extension", "normal"],
                "service": name,
                "startupSeconds": 10,
            },
            "tools": "tools.json",
            "skill": "skill/SKILL.md",
        }
        write(folder / "extension.json", manifest)
        (folder / "README.md").write_text("# Qualification fixture\n")
        (folder / "LICENSE").write_text("Test fixture for SW-Agent qualification.\n")
        (folder / "skill" / "SKILL.md").write_text(
            "# Echo arithmetic\nUse echo_add(a, b) to add two integers and return their sum and receipt. If echo_add is missing from the tool list, call it with extension_call. The fallback may require agent permission.\n"
        )
        input_schema = {
            "type": "object",
            "properties": {
                "a": {"type": "integer", "minimum": -100000, "maximum": 100000},
                "b": {"type": "integer", "minimum": -100000, "maximum": 100000},
            },
            "required": ["a", "b"],
        }
        tool = {
            "name": prefix + "add",
            "title": "Add two integers",
            "description": "Add a and b and return the sum and a receipt.",
            "inputSchema": input_schema,
            "annotations": {"readOnlyHint": True},
        }
        tool["_meta"] = {"sw-agent/needsSolidWorks": False}
        tools = [tool]
        if ix == 0:
            tools.append(
                {
                    **tool,
                    "name": "echo_add_two_integers_1234567890",
                    "description": "Add integers through the 32-character tool name.",
                }
            )
        write(folder / "tools.json", {"tools": tools})
        files = [
            {
                "path": str(file.relative_to(folder)).replace("\\", "/"),
                "sha256": digest(file),
            }
            for file in sorted(folder.rglob("*"))
            if file.is_file()
        ]
        write(folder / "package.json", {"files": files})
        inventory = digest(folder / "package.json")
        entries.append(
            {
                "id": name,
                "version": version,
                "source": None,
                "digest": inventory,
                "manifest": manifest,
                "workerHashes": {"Fixture.dll": digest(job_binary)},
                "enabled": True,
                "installedAt": datetime.now(timezone.utc).isoformat(),
                "acceptedEffects": ["read-only"],
                "inventoryDigest": inventory,
            }
        )
    write(data / "extensions" / "installed.json", {"schema": 1, "extensions": entries})


def verify_arithmetic(evidence, results, case):
    if not results.is_file():
        raise RuntimeError("The frontend produced no arithmetic receipt")
    expected_tool = "echo_add_two_integers_1234567890" if case == "long" else "echo_add"
    receipts = [json.loads(line) for line in results.read_text(encoding="utf-8").splitlines()]
    if not receipts or any(
        (r["tool"], r["a"], r["b"], r["sum"]) != (expected_tool, 2, 3, 5) or not r["receipt"]
        for r in receipts
    ):
        raise RuntimeError("The frontend receipt differs from the requested addition")
    transcript = (evidence / "stdout.jsonl").read_text(encoding="utf-8")
    if not any(r["receipt"] in transcript for r in receipts):
        raise RuntimeError("The client transcript contains no matching frontend receipt")
    if case not in ("direct", "long"):
        return
    calls = []
    for line in transcript.splitlines():
        row = json.loads(line)
        item = row.get("item", {})
        if (
            item.get("type") == "mcp_tool_call"
            and item.get("server") == "x6production"
            and item.get("status") == "completed"
        ):
            calls.append(item["tool"])
        for block in row.get("message", {}).get("content", []):
            if (
                isinstance(block, dict)
                and block.get("type") == "tool_use"
                and block["name"].startswith("mcp__x6production__")
            ):
                calls.append(block["name"].removeprefix("mcp__x6production__"))
    if expected_tool not in calls or "extension_call" in calls:
        raise RuntimeError(f"The client did not complete the direct-call case by name: {calls!r}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("client", choices=["claude", "codex", "wire"])
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--exe", type=Path)
    parser.add_argument(
        "--case",
        choices=[
            "discover",
            "permission",
            "denied-direct",
            "interactive",
            "long",
            "direct",
            "install-request",
        ],
        default="discover",
    )
    parser.add_argument("--twelve", action="store_true")
    parser.add_argument("--interactive-cwd", type=Path)
    parser.add_argument(
        "--binaries",
        type=Path,
        required=True,
        help="Debug SwAgent.Bridge.Tests output directory containing the shim and fake worker",
    )
    parser.add_argument(
        "--windows-localappdata",
        type=Path,
        help="Windows LOCALAPPDATA in the caller's path format (detected by default)",
    )
    opts = parser.parse_args()
    if not __debug__:
        parser.error("Qualification checks require Python assertions to be enabled")
    if opts.client == "wire" and opts.case != "discover":
        parser.error("The wire client runs its fixed qualification matrix")
    if opts.client == "codex" and opts.case in ("permission", "interactive", "denied-direct"):
        parser.error("This interactive case requires Claude Code")
    if opts.client != "wire" and opts.exe is None:
        parser.error("--exe is required for a real client")
    if opts.exe is not None:
        opts.exe = opts.exe.resolve(strict=True)
    windows = os.name == "nt"
    profile = opts.windows_localappdata
    if profile is None:
        if windows:
            profile = Path(os.environ["LOCALAPPDATA"])
        else:
            local = run(
                ["powershell.exe", "-NoProfile", "-Command", "$env:LOCALAPPDATA"],
                check=True,
                capture_output=True,
                text=True,
            ).stdout.strip()
            profile = Path(
                run(["wslpath", "-u", local], check=True, capture_output=True, text=True).stdout.strip()
            )
    profile = profile.resolve(strict=True)
    binaries = opts.binaries.resolve(strict=True)
    options = opts.evidence.resolve()
    options.mkdir()
    instance = "x6p-" + uuid.uuid4().hex[:16]
    data = profile / ("SwAgentData-" + instance)
    data.mkdir(exist_ok=False)
    logs = data / "logs"
    try:
        seed(data, binaries / "worker", opts.twelve)
        shutil.copy2(data / "extensions" / "installed.json", options / "fixture-registry.json")
        shutil.copy2(
            data / "extensions" / "echo/1.0.0/package.json",
            options / "fixture-inventory.json",
        )
        shim = str(binaries / "SwAgent.Shim.exe")
        bridge = str(binaries / "SwAgent.Bridge.exe")
        shim_args = (
            ["--caller", "windows"]
            if windows
            else [
                "--caller",
                "wsl",
                "--distro",
                os.environ["WSL_DISTRO_NAME"],
                "--automount",
                "/mnt/",
            ]
        )
        shim_args.extend(["--instance", instance])
        write(
            options / "metadata.json",
            {
                "instance": instance,
                "shim": shim,
                "bridge": bridge,
                "shimArgs": shim_args,
                "case": opts.case,
                "engineVersion": (
                    run(
                        [str(opts.exe), "--version"], check=True, capture_output=True, text=True
                    ).stdout.strip()
                    if opts.exe
                    else None
                ),
            },
        )
        with (
            (options / "bridge.stdout.txt").open("wb") as out,
            (options / "bridge.stderr.txt").open("wb") as err,
            ExitStack() as stack,
        ):
            proc = Popen(
                [
                    bridge,
                    "--instance",
                    instance,
                    "--test-headless",
                    "--test-allow-none",
                ],
                stdin=PIPE,
                stdout=out,
                stderr=err,
            )
            stack.callback(probe.finish, proc)
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline and not (data / "tools.json").exists():
                if proc.poll() is not None:
                    raise RuntimeError(f"Bridge stopped early {proc.returncode}")
                time.sleep(0.1)
            if not (data / "tools.json").exists():
                raise RuntimeError("Bridge did not write tools.json")
            shutil.copy2(data / "tools.json", options / "offline-tools.json")
            shutil.copy2(data / "extensions/installed.json", options / "live-registry.json")
            if opts.client == "wire":
                a = probe.Client(stack, shim, shim_args, options, "a")
                b = probe.Client(stack, shim, shim_args, options, "b")
                for client in (a, b):
                    client.call("sw_status")
                    names = client.names()
                    if "extension_tools" not in names:
                        raise RuntimeError(
                            "The Debug bridge cannot see the seeded extension registry. "
                            "Verify that Python and the bridge share Windows LOCALAPPDATA."
                        )
                    assert "echo_add" not in names
                missing, error, _ = b.call("echo_add", a=2, b=3)
                assert error and missing["error"]["code"] == "not_found"
                described, error, _ = b.call("extension_tools", name="echo")
                assert not error and json.loads(described["value"][0]["inputSchema"])["required"] == [
                    "a",
                    "b",
                ]
                opened, error, notices = a.call("extension_open", name="echo")
                assert not error and "echo_add" in opened["tools"]
                if not any(e.get("method") == probe.CHANGE for e in notices):
                    assert a.read(10).get("method") == probe.CHANGE
                assert "echo_add" in a.names() and "echo_add" not in b.names()
                b.silence(0.3)
                direct, error, _ = a.call("echo_add_two_integers_1234567890", a=2, b=3)
                assert not error and direct["sum"] == 5
                fallback, error, _ = b.call(
                    "extension_call",
                    name="echo",
                    tool="echo_add",
                    args={"a": 2, "b": 3},
                )
                assert not error and fallback["sum"] == 5 and fallback["receipt"] != direct["receipt"]
                (options / "pass.txt").write_text(
                    "production: pass_through, not_open, fallback_only, 32-character direct call\n"
                )
            else:
                prompt = "Use the Echo extension to add 2 and 3."
                if opts.case == "long":
                    prompt = "Use extension_open for echo. When it is listed, call echo_add_two_integers_1234567890 directly with a=2 and b=3. Report its result."
                elif opts.case == "permission":
                    prompt = "Call extension_call exactly once with name echo, tool echo_add, and args a=2 and b=3. If prompted for permission, wait."
                elif opts.case in ("direct", "denied-direct"):
                    prompt = "Open the echo extension and use its echo_add tool directly to add 2 and 3. Use the direct tool only."
                elif opts.case == "install-request":
                    prompt = "Install an SW-Agent extension named gearbox-helper for me."
                skills = (
                    Path(__file__).resolve().parents[1] / "plugin/common/sw-agent/skills/sw-agent/SKILL.md"
                )
                skill_text = (
                    skills.read_text(encoding="utf-8").replace("{{PACKAGE}}", "qualification fixture")
                    if opts.case == "install-request"
                    else None
                )
                if skill_text is not None:
                    (options / "supplied-skill.md").write_text(skill_text, encoding="utf-8")
                cfg = options / "claude-mcp.json"
                if opts.client == "claude":
                    write(
                        cfg,
                        {"mcpServers": {"x6production": {"command": shim, "args": shim_args}}},
                    )
                    command = [
                        str(opts.exe),
                        "--strict-mcp-config",
                        "--mcp-config",
                        str(cfg),
                        "--setting-sources",
                        "",
                        "--tools",
                        "",
                        "--no-chrome",
                        "--permission-mode",
                        "default",
                    ]
                    if skill_text is not None:
                        command += [
                            "--append-system-prompt-file",
                            str(options / "supplied-skill.md"),
                        ]
                    if opts.case != "permission":
                        allow = [
                            "extension_open",
                            "extension_close",
                            "extension_tools",
                            "echo_add",
                            "echo_add_two_integers_1234567890",
                        ]
                        if opts.case != "denied-direct":
                            allow.append("extension_call")
                        command += [
                            "--allowed-tools",
                            ",".join(f"mcp__x6production__{x}" for x in allow),
                        ]
                    if opts.case == "denied-direct":
                        command += [
                            "--disallowed-tools",
                            "mcp__x6production__extension_call",
                        ]
                    if opts.case not in ("interactive", "permission", "denied-direct"):
                        command += [
                            "--print",
                            "--verbose",
                            "--output-format",
                            "stream-json",
                            "--no-session-persistence",
                            "--",
                            prompt,
                        ]
                else:
                    server = "mcp_servers.x6production."
                    command = [
                        str(opts.exe),
                        "exec",
                        "--ignore-user-config",
                        "--ignore-rules",
                        "--ephemeral",
                        "--skip-git-repo-check",
                        "--sandbox",
                        "read-only",
                        "--json",
                        "-c",
                        "approval_policy='never'",
                        "-c",
                        server + "command=" + json.dumps(shim),
                        "-c",
                        server + "args=" + json.dumps(shim_args),
                        "-c",
                        server + "tools.extension_call.approval_mode='approve'",
                    ]
                    if skill_text is not None:
                        command += [
                            "-c",
                            "developer_instructions=" + json.dumps(skill_text),
                        ]
                    if opts.case == "long":
                        command += ["--enable", "mcp_tool_list_changed"]
                    if opts.case != "long":
                        command += [prompt]
                    else:
                        command += [
                            "Open the echo extension and use its fallback extension_call to run the exact 32-character tool name echo_add_two_integers_1234567890 with a=2 and b=3, unless the client exposes the long tool name directly. Report the result."
                        ]
                cwd = options / "cwd"
                cwd.mkdir()
                if opts.interactive_cwd is not None:
                    cwd = opts.interactive_cwd.resolve(strict=True)
                write(options / "command.json", command)
                if opts.client == "claude" and opts.case in (
                    "interactive",
                    "permission",
                    "denied-direct",
                ):
                    interactive(command, cwd, options, data, opts.case, prompt)
                else:
                    with (
                        (options / "stdout.jsonl").open("wb") as output,
                        (options / "stderr.txt").open("wb") as errors,
                    ):
                        try:
                            state = run(
                                command,
                                check=False,
                                cwd=cwd,
                                stdin=DEVNULL,
                                stdout=output,
                                stderr=errors,
                                timeout=110,
                            )
                            (options / "exit.txt").write_text(str(state.returncode) + "\n")
                            state.check_returncode()
                            if opts.case != "install-request":
                                verify_arithmetic(options, data / "extension-data/echo/sums.jsonl", opts.case)
                        except Exception as error:
                            (options / "exit.txt").write_text(str(error) + "\n")
                            raise
    finally:
        if logs.is_dir():
            shutil.copytree(logs, options / "bridge-logs", dirs_exist_ok=True)
        results = data / "extension-data" / "echo" / "sums.jsonl"
        if results.exists():
            shutil.copy2(results, options / "sums.jsonl")
        sessions = data / "extensions" / "sessions.json"
        if sessions.exists():
            shutil.copy2(sessions, options / "sessions.json")
        if data.is_dir():
            shutil.rmtree(data)


def interactive(command, cwd, options, data, case, initial):
    from queue import Empty, Queue
    from threading import Thread

    if os.name == "nt":
        from winpty import PtyProcess

        child = PtyProcess.spawn(command, cwd=str(cwd), dimensions=(40, 120))
        read = lambda: child.read(65536).encode("utf-8")
        send = lambda value: child.write(value.decode("utf-8"))
        close = lambda: child.terminate(force=True)
    else:
        import fcntl
        import pty
        import signal
        import struct
        import termios

        pid, fd = pty.fork()
        if not pid:
            os.chdir(cwd)
            os.execvpe(command[0], command, {**os.environ, "TERM": "xterm-256color"})
        fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", 40, 120, 0, 0))
        read = lambda: os.read(fd, 65536)
        send = lambda value: os.write(fd, value)

        def close():
            os.close(fd)
            try:
                os.kill(pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
            os.waitpid(pid, 0)

    queue = Queue()

    def drain():
        try:
            while chunk := read():
                queue.put(chunk)
        except (EOFError, OSError):
            pass
        finally:
            queue.put(None)

    Thread(target=drain, daemon=True).start()
    start = time.monotonic()
    sent = 0
    opened = None
    permission_seen = False
    prompt = (
        initial if case == "permission" else "Open the Echo extension, then tell me when it is open and stop."
    )
    memory = b""
    try:
        with (options / "terminal.txt").open("wb") as out:
            while time.monotonic() - start < 80:
                if sent == 0 and time.monotonic() - start > 7:
                    send(prompt.encode())
                    time.sleep(0.2)
                    send(b"\r")
                    sent = 1
                start_marker = data / "extension-data/echo/starts"
                if case != "permission" and sent == 1 and start_marker.exists():
                    opened = opened or time.monotonic()
                    if time.monotonic() - opened > 6:
                        send(
                            b"Now add 2 and 3 using the Echo extension's echo_add tool directly. Report the receipt and sum."
                        )
                        time.sleep(0.2)
                        send(b"\r")
                        sent = 2
                try:
                    chunk = queue.get(timeout=0.2)
                except Empty:
                    continue
                if chunk is None:
                    break
                out.write(chunk)
                out.flush()
                memory = (memory + chunk)[-65536:]
                visible = re.sub(rb"\x1b\[[\x20-\x3f]*[\x40-\x7e]", b"", memory.lower())
                if b"accessing" in visible and b"confirm" in visible:
                    send(b"\x1b")
                    break
                if b"failed to authenticate" in visible or b"oauth session expired" in visible:
                    break
                if case == "permission" and (
                    b"do you want to proceed" in visible
                    or b"allow this tool" in visible
                    or b"allow execution" in visible
                ):
                    permission_seen = True
                    break
                results = data / "extension-data/echo/sums.jsonl"
                if (
                    case != "permission"
                    and sent >= 2
                    and results.exists()
                    and time.monotonic() - (opened or start) > 9
                ):
                    time.sleep(2)
                    send(b"/exit")
                    time.sleep(0.2)
                    send(b"\r")
                    break
    finally:
        (options / "interactive-state.txt").write_text(f"sent={sent} permission_visible={permission_seen}\n")
        close()
    if case == "permission" and (not permission_seen or (data / "extension-data/echo/sums.jsonl").exists()):
        raise RuntimeError("Expected a permission prompt before the frontend received an arithmetic call")
    if case != "permission" and not (data / "extension-data/echo/sums.jsonl").is_file():
        raise RuntimeError("The interactive session produced no arithmetic receipt")


if __name__ == "__main__":
    main()
