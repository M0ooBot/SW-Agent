"""Bind staged R3 launchers to a reviewed Windows build manifest."""

from hashlib import sha256
import json
from pathlib import PurePosixPath
import re


DEBUG_SMOKE = "src/SwAgent.Smoke/bin/Debug/net10.0-windows/win-x64"


def verify_build_seal(candidate, commit, manifest_sha256):
    manifest = candidate / "build-manifest.json"
    raw = manifest.read_bytes()
    if not re.fullmatch("[a-fA-F0-9]{64}", manifest_sha256) or sha256(raw).digest() != bytes.fromhex(manifest_sha256):
        raise ValueError("The Windows build manifest did not match the independently supplied SHA-256.")
    content = json.loads(raw)
    if content["commit"] != commit or not isinstance(content["files"], dict):
        raise ValueError("The Windows build manifest identity did not match the reviewed commit.")

    smoke = candidate / DEBUG_SMOKE
    hashes = {}
    for relative, digest in content["files"].items():
        path = PurePosixPath(relative)
        if (path.is_absolute() or path.as_posix() != relative or ".." in path.parts
                or ":" in relative or "\\" in relative or not re.fullmatch("[a-f0-9]{64}", digest)):
            raise ValueError(f"Invalid sealed build entry: {relative}")
        actual = smoke / relative
        if actual.resolve(strict=True) != actual or sha256(actual.read_bytes()).hexdigest() != digest:
            raise ValueError(f"Windows build file differs from the sealed build: {relative}")
        hashes[f"{DEBUG_SMOKE}/{relative}"] = digest

    expected_binaries = {name.casefold() for name in hashes if name.lower().endswith((".dll", ".exe"))}
    actual_binaries = {
        path.relative_to(candidate).as_posix().casefold()
        for path in smoke.rglob("*") if path.is_file() and path.suffix.lower() in (".dll", ".exe")
    }
    required = {f"{DEBUG_SMOKE}/{name}".casefold() for name in (
        "SwAgent.Smoke.exe", "SwAgent.Bridge.exe", "SwAgent.Host.exe",
    )}
    if expected_binaries != actual_binaries or not required <= expected_binaries:
        raise ValueError("The manifest does not cover the exact Windows executable and DLL inventory.")
    return {"build-manifest.json": manifest_sha256, **hashes}
