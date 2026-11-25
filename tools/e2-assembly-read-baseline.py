#!/usr/bin/env python3
"""Collect the public MCP reproduction for SPEC/08 H3 on an already-open disposable fixture.

Use a generation-pinned Debug bridge and its installed shim. Supply Windows paths for
the models. Run once per revision. The fixture layout and the additional worker-side
external-reference, occurrence and selection evidence are specified in SPEC/08 H3.
"""

import argparse
from contextlib import ExitStack
import json
import os
from pathlib import Path, PureWindowsPath
from runpy import run_path
from subprocess import check_output
from time import monotonic


def collect(args, evidence):
    open_shim = run_path(str(Path(__file__).with_name("e2-holdoff-probe.py")))["open_shim"]
    with ExitStack() as stack:
        _, tool = open_shim(args, stack, args.instance, monotonic() + 30)

        def attachment(label):
            status = evidence[label] = tool("sw_status")
            sw = status.get("solidWorks") or {}
            if (status.get("state"), status.get("connection"), status.get("pinned"), sw.get("revision"), sw.get("pid")) != (
                    "ready", "attached", True, args.revision, args.pid):
                raise RuntimeError("The bridge is not attached to the requested SolidWorks process and revision.")
            return sw["started"]

        def inventory(label):
            rows = evidence[label] = []
            while True:
                code = f"OpenDocuments().OrderBy(d => d.Title).ThenBy(d => d.Path?.WindowsPath).Skip({len(rows)}).Take(10).ToArray()"
                reply = tool("sw_query", code=code)
                batch = reply.get("value")
                if not reply.get("ok") or reply.get("truncated") or not isinstance(batch, list):
                    raise RuntimeError("Could not record the full open-document inventory.")
                rows.extend(batch)
                if len(batch) < 10:
                    break
            active = [row for row in rows if row["IsActive"] and row["Visible"]]
            if len(active) != 1 or PureWindowsPath(active[0]["Path"] or "") != PureWindowsPath(args.assembly):
                raise RuntimeError("The fixture's top assembly must be visible and active.")
            return sorted(rows, key=lambda row: (row["Path"] or "", row["Title"]))

        started = attachment("beforeStatus")
        before = inventory("beforeDocuments")
        targets = evidence["targets"] = {}
        for role in ("gear", "context", "derived", "assembly", "lightweight"):
            path = getattr(args, role)
            result = targets[role] = {"path": path}
            result["directReferences"] = tool("sw_references", file=path, traverse="direct")
            result["snippet"] = tool(
                "sw_run_snippet", effects="read-only", targets=[path],
                purpose="Record the verified-read preflight and findings for this disposable assembly fixture.",
                code='ctx.SetResult(Kit.Read.FeatureTree(ctx.Params.GetFiles("targets")[0]).Count);')
        if args.worker_probe:
            for role, result in targets.items():
                reply = result["workerProbe"] = tool("test_job", what="assemblyReadBaseline",
                                                     args={"path": result["path"], "pid": args.pid, "started": started},
                                                     timeoutSeconds=90)
                if reply.get("ok") and reply.get("truncated"):
                    path = reply["fullResultPath"]
                    local_path = path if os.name == "nt" else check_output(
                        ["wslpath", "-u", path], text=True, timeout=5).strip()
                    result["fullWorkerProbe"] = json.loads(Path(local_path).read_text(encoding="utf-8"))
                if not reply.get("ok"):
                    raise RuntimeError(f"The worker probe for {role} failed. Check its result and the Debug test instance.")
        if inventory("afterDocuments") != before or attachment("afterStatus") != started:
            raise RuntimeError("Document inventory or SolidWorks process generation changed during the reproduction.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", required=True, type=Path, help="Installed Debug app folder containing SwAgent.Shim.exe")
    parser.add_argument("--instance", required=True, help="Existing isolated bridge instance attached to the fixture")
    parser.add_argument("--pid", required=True, type=int)
    parser.add_argument("--revision", required=True, choices=["32.5.0", "34.0.0"])
    for role in ("assembly", "gear", "context", "derived", "lightweight"):
        parser.add_argument("--" + role, required=True, help=f"Absolute Windows path of the {role} model")
    parser.add_argument("--evidence", required=True, type=Path, help="New JSON evidence file")
    parser.add_argument("--worker-probe", action="store_true",
                        help="Collect raw API evidence from the named Debug bridge with test jobs enabled")
    args = parser.parse_args()
    if args.evidence.suffix.lower() != ".json":
        parser.error("--evidence requires a .json filename")
    evidence = {}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            collect(args, evidence)
        except Exception as error:
            evidence["error"] = str(error)
            raise
        finally:
            json.dump(evidence, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    main()
