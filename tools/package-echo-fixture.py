#!/usr/bin/env python3
"""Build a release-shaped Echo fixture from compiled Windows binaries."""

import argparse
from hashlib import sha256
import json
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo

FIXTURE = Path(__file__).resolve().parents[1] / "tests/fixtures/extensions/echo"
ARCHIVE = "echo-1.0.0.swext.zip"
FRONTEND = ("SwAgent.Host.exe", "SwAgent.Host.dll", "SwAgent.Host.deps.json", "SwAgent.Host.runtimeconfig.json")


def json_bytes(value):
    return (json.dumps(value, indent=2) + "\n").encode("utf-8")


def package(frontend, worker, output, *, first_save=False):
    manifest = json.loads((FIXTURE / "extension.json").read_bytes())
    manifest["description"] = "Exercise routed calls and authenticated worker jobs."
    manifest["publisher"]["github"] = "fixture-owner"
    manifest["frontend"]["command"] = ["frontend/SwAgent.Host.exe", "--fake-extension", "qualification"]
    definitions = json.loads((FIXTURE / "tools.json").read_bytes())
    entries = {"revision"}
    if first_save:
        entries.add("firstSave")
    else:
        definitions["tools"] = [tool for tool in definitions["tools"] if tool["name"] != "echo_first_save"]
    manifest["worker"]["entries"] = [entry for entry in manifest["worker"]["entries"] if entry["name"] in entries]

    files = {
        "extension.json": json_bytes(manifest),
        "tools.json": json_bytes(definitions),
        "README.md": b"Echo is a disposable extension routing qualification fixture.\n",
        "LICENSE": b"SW-Agent test fixture.\n",
    }
    for name in FRONTEND:
        files[f"frontend/{name}"] = (frontend / name).read_bytes()
    for path in frontend.glob("*.dll"):
        if path.name not in FRONTEND:
            files[f"frontend/{path.name}"] = path.read_bytes()
    for name in ("Echo.Worker.dll", "Echo.Dependency.dll"):
        files[f"worker/{name}"] = (worker / name).read_bytes()
    files["package.json"] = json_bytes({
        "files": [{"path": path, "sha256": sha256(data).hexdigest()} for path, data in sorted(files.items())],
    })
    with ZipFile(output, "x") as archive:
        for path, data in sorted(files.items()):
            archive.writestr(ZipInfo(path), data, compress_type=ZIP_DEFLATED)
    return sha256(output.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("frontend", type=Path, help="FakeWorker Debug net10.0-windows output")
    parser.add_argument("worker", type=Path, help="Echo.Worker Release net10.0 output")
    parser.add_argument("output_directory", type=Path)
    parser.add_argument("--first-save", action="store_true", help="Also include the disposable CAD first-save tool.")
    args = parser.parse_args()
    args.output_directory.mkdir(parents=True, exist_ok=True)
    output = args.output_directory / ARCHIVE
    print(f"{package(args.frontend, args.worker, output, first_save=args.first_save)}  {output}")


if __name__ == "__main__":
    main()