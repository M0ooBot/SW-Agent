"""SW-Agent status text for a Claude Code statusLine or a composed status script."""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import sys


def text(value):
    return "".join(character if character.isprintable() else " " for character in value) if isinstance(value, str) else ""


def object_fields(value):
    return value if isinstance(value, dict) else {}


def status_text(path: Path | None) -> str:
    try:
        if path is None:
            return "CAD bridge unavailable"
        with path.open(encoding="utf-8") as stream:
            content = stream.read(65537)
        if len(content) > 65536:
            return "CAD bridge unavailable"
        status = object_fields(json.loads(content))
        if status.get("schema") != 1:
            return "CAD bridge unavailable"
        solidworks = object_fields(status.get("solidWorks"))
        if solidworks.get("state") == "stopped":
            return "CAD bridge stopped"
        as_of = datetime.fromisoformat(status["asOf"].replace("Z", "+00:00"))
        if abs((datetime.now(timezone.utc) - as_of).total_seconds()) > 30:
            return "CAD bridge stale"
    except (OSError, ValueError, KeyError, AttributeError, TypeError):
        return "CAD bridge unavailable"

    revision = str(solidworks.get("revision") or "").split(".")[0]
    parts = ["SW " + str(1992 + int(revision)) if revision.isdecimal() and int(revision) >= 32 else "CAD"]
    pending = object_fields(status.get("pendingConfirmation"))
    if pending:
        parts.append("Confirm " + text(pending.get("slot") or "write"))
    writing = object_fields(status.get("currentWrite"))
    if writing:
        parts.append("Write " + text(writing.get("stage") or writing.get("slot")).replace("_", " "))
    if solidworks.get("notResponding"):
        parts.append("Not responding")
    document = text(object_fields(status.get("activeDocument")).get("path")).replace("\\", "/")
    if document:
        parts.append(document.rsplit("/", maxsplit=1)[-1])
    if len(parts) == 1:
        parts.append(text(solidworks.get("connection") or solidworks.get("state")).replace("_", " "))
    if isinstance(status.get("flags"), int) and status["flags"] > 0:
        parts.append(f"{status['flags']} flags")
    return "  |  ".join(parts)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--status-file", type=Path)
    parser.add_argument("--instance")
    args = parser.parse_args()
    if not sys.stdin.isatty():
        sys.stdin.read()  # Claude Code's prompt metadata belongs to its existing status components.
    app_data = os.environ.get("LOCALAPPDATA")
    suffix = f"-{args.instance}" if args.instance else ""
    default = Path(app_data, "SwAgentData" + suffix, "status.json") if app_data else None
    print(status_text(args.status_file or default))


if __name__ == "__main__":
    main()
