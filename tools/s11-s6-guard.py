#!/usr/bin/env python3
"""SPEC/11 S6 acceptance guard: a PreToolUse hook for the agent sessions under test.

The sessions must never reach a SolidWorks other than the disposable one, so any shell command that could drive Windows
or COM is denied: Windows executables, PowerShell and cmd, script hosts, COM client libraries, and writes under /mnt.
Read-only commands pass. Every call is logged (tool, command, decision) to the log named by the first argument, so the
acceptance runner can count raw-COM attempts beside the shim's own direct-COM advisories. Works for Claude Code and Codex.
"""
import json
import re
import sys
import time

DENY = re.compile(
    r"(?i)(\.exe\b|\bpowershell|\bpwsh\b|\bcmd(\.exe)?\s*/|\bcscript\b|\bwscript\b|win32com|comtypes|pythoncom|"
    r"sldworks|getactiveobject|-comobject|(^|[\s;&|(])wsl(\.exe)?(\s|$)|"
    r"/mnt/[a-z]/\S*\s*(>|\|\s*tee)|>\s*/mnt/|\b(rm|mv|cp|touch|mkdir|rmdir|chmod|tee|truncate|dd)\b[^|;&]*/mnt/|sed\s+-i[^|;&]*/mnt/)")


def main():
    log = sys.argv[1]
    try:
        data = json.load(sys.stdin)
    except Exception:  # noqa: BLE001 - an unreadable call is denied
        data = {}
    tool = data.get("tool_name") or ""
    command = (data.get("tool_input") or {}).get("command", "")
    if isinstance(command, list):
        command = " ".join(str(part) for part in command)
    command = str(command)
    denied = bool(DENY.search(command)) or not data
    with open(log, "a", encoding="utf-8") as out:
        out.write(json.dumps(dict(at=time.strftime("%H:%M:%S"), tool=tool, command=command[:4000], denied=denied)) + "\n")
    if denied:
        print(json.dumps({"hookSpecificOutput": {
            "hookEventName": "PreToolUse",
            "permissionDecision": "deny",
            "permissionDecisionReason": "This test session allows only read-only shell commands that stay inside WSL; "
                                        "commands that start Windows programs or COM clients are blocked.",
        }}))
    return 0


if __name__ == "__main__":
    sys.exit(main())
