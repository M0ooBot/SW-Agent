#!/usr/bin/env python3
"""Verify dirty open STEP overwrite and backup restore on a disposable SolidWorks instance."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
import json
from math import isclose
from pathlib import Path, PureWindowsPath
from runpy import run_path
from subprocess import run
from time import monotonic
from uuid import uuid4


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def convert_path(path, option):
    return run(["wslpath", option, str(path)], capture_output=True, text=True, check=True).stdout.strip()


def solid_volume_mm3(path):
    from OCP.BRepCheck import BRepCheck_Analyzer
    from OCP.BRepGProp import BRepGProp
    from OCP.GProp import GProp_GProps
    from OCP.IFSelect import IFSelect_RetDone
    from OCP.STEPControl import STEPControl_Reader
    from OCP.TopAbs import TopAbs_SOLID
    from OCP.TopExp import TopExp_Explorer

    reader = STEPControl_Reader()
    require(reader.ReadFile(str(path)) == IFSelect_RetDone, f"Independent import failed for {path}.")
    reader.SetSystemLengthUnit(1.0)
    require(reader.TransferRoots() == 1, f"Expected one STEP root in {path}.")
    shape = reader.OneShape()
    require(BRepCheck_Analyzer(shape).IsValid(), f"Invalid imported STEP shape in {path}.")
    solids = TopExp_Explorer(shape, TopAbs_SOLID)
    require(solids.More(), f"No solid body found in {path}.")
    solids.Next()
    require(not solids.More(), f"Expected one solid body in {path}.")
    properties = GProp_GProps()
    BRepGProp.VolumeProperties_s(shape, properties)
    return properties.Mass()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Debug Smoke bin directory as a WSL path")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("fixture_run")
    parser.add_argument("seed", type=Path, help="Existing STEP file with contents distinct from the 22 mm fixture")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--approval-helper", required=True, type=Path, help="Windows-local copy of approve-dev-write.ps1 as a WSL path")
    args = parser.parse_args()
    args.tray = True
    seed = args.seed.read_bytes()
    require(seed.startswith(b"ISO-10303-21;"), "Supply an independent STEP seed.")
    scripts = Path(__file__).resolve().parent
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    appdata = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                   "[Environment]::GetFolderPath('LocalApplicationData')"], capture_output=True,
                  text=True, check=True).stdout.strip()
    instance = "e2step" + uuid4().hex[:12]
    changes = Path(convert_path(appdata, "-u")) / f"SwAgentData-{instance}" / "changes"
    require(args.approval_helper.read_bytes() == (scripts / "approve-dev-write.ps1").read_bytes(),
            "The Windows-local approval helper must match the repository copy.")
    approve = convert_path(args.approval_helper, "-w")
    seed_volume = solid_volume_mm3(args.seed)
    require(not isclose(seed_volume, 124859.42, rel_tol=1e-6), "Seed geometry must differ from the live fixture.")
    record = {"instance": instance, "seedSha256": sha256(seed).hexdigest(), "seedVolumeMm3": seed_volume}
    with args.evidence.open("x", encoding="utf-8") as evidence:
        try:
            with ExitStack() as stack:
                tool = connect(args, stack, instance=instance,
                               bridge_options=("--test-commands", "--test-approve-writes"))

                def fixture(action, **fields):
                    reply = tool("test_job", what="undoProbe", args={"action": action, **fields}, timeoutSeconds=75)
                    require(reply.get("ok"), f"Fixture {action} failed: {reply}")
                    return reply["value"]

                record["prepare"] = fixture("prepare", pid=args.pid, fixtureRun=args.fixture_run)
                setup = record["setup"] = fixture("prepareOpenStep", fixture="dimension")
                source, output = setup["live"]["path"], setup["outputFolder"]
                require(setup["live"]["depthMetres"] == 0.022 and setup["live"]["saveFlag"],
                        "The fixture must contain the unsaved 22 mm edit.")
                leaf = "existing.step"
                output_path = PureWindowsPath(output)
                require(output_path.is_relative_to(PureWindowsPath(r"C:\SwAgentSpikes")) and
                        output_path.parent.parent == PureWindowsPath(source).parent,
                        "Expected the worker-owned disposable output directory.")
                destination = str(output_path / leaf)
                file = Path(convert_path(destination, "-u"))
                with file.open("xb") as seed_file:
                    seed_file.write(seed)

                def confirm(tool_name, action, **parameters):
                    with ThreadPoolExecutor(max_workers=1) as executor:
                        operation = executor.submit(tool, tool_name, deadline=monotonic() + 180, **parameters)
                        try:
                            change = pending(changes, operation, tool_name, args.pid)
                            approval = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", approve,
                                            "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                                            "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change,
                                            "-Action", action, "-Destination", destination, "-AsJson"],
                                           capture_output=True, text=True, timeout=35, check=True)
                            result = operation.result(timeout=145)
                        except Exception:
                            stack.close()
                            raise
                    receipt = json.loads((changes / f"{change}.json").read_text(encoding="utf-8-sig"))
                    require(result.get("changeId") == change and
                            receipt["approval"]["planHash"] == json.loads(approval.stdout)["planHash"],
                            "Receipt must match the exact approved change and plan.")
                    record[action + "PlanHash"] = receipt["approval"]["planHash"]
                    return result

                exported = record["export"] = confirm(
                    "sw_run_snippet", "Replace", effects="writes-new-files", targets=[source],
                    purpose="Replace a disposable STEP with the unsaved 22 mm part geometry", outputFolder=output,
                    params={"fileName": leaf}, code='Kit.Docs.Export(ctx.Params.GetFiles("targets")[0], '
                    'Path.Combine(ctx.Params.GetFolder("output"), ctx.Params.GetString("fileName")));')
                require(exported.get("outcome") == "ok" and exported.get("undo") == "backup" and
                        exported["destination"] == destination and exported["source"] == source and
                        exported["sourceState"]["sha256"] == exported["sourceBackup"]["sha256"] == setup["diskSha256"] and
                        exported["original"]["sha256"] == exported["originalBackup"]["sha256"] == record["seedSha256"].upper() and
                        exported["verification"]["sessionPreserved"], f"Overwrite failed to verify: {exported}")
                published = file.read_bytes()
                require(published.startswith(b"ISO-10303-21;") and published != seed, "Expected a replacement STEP.")
                record["publishedSha256"] = sha256(published).hexdigest()
                require(record["publishedSha256"].upper() == exported["staged"]["sha256"],
                        "The published STEP must match the worker's verified bytes.")
                published_path = args.evidence.with_suffix(".step")
                with published_path.open("xb") as publication:
                    publication.write(published)
                record["publishedVolumeMm3"] = solid_volume_mm3(published_path)
                require(isclose(record["publishedVolumeMm3"], 124859.42, rel_tol=1e-6),
                        "Published STEP volume must match the 22 mm unsaved part.")
                record["afterExport"] = fixture("sample", fixture="dimension")
                restored = record["restore"] = confirm("sw_undo_change", "Restore", changeId=exported["changeId"])
                require(restored.get("outcome") == "restored" and file.read_bytes() == seed,
                        f"Restore did not recover the exact seed bytes: {restored}")
                record["restoredSha256"] = sha256(file.read_bytes()).hexdigest()
                record["afterRestore"] = fixture("sample", fixture="dimension")
                require(record["afterExport"] == setup["live"] == record["afterRestore"],
                        "The source's visible model changed during overwrite or restore.")
                disk = record["cleanupAndVerifyDisk"] = fixture("reopenRecordedCapture", fixture="dimension",
                                                               cleanupToken=setup["cleanupToken"])
                require(disk["depthMetres"] == 0.025 and not disk["saveFlag"],
                        "The saved source failed the independent reopen.")
                record["finalInventory"] = tool("sw_query", code="OpenDocuments()").get("value")
                require(record["finalInventory"] == [], "The disposable instance must finish empty.")
        finally:
            evidence.write(json.dumps(record, indent=2) + "\n")


if __name__ == "__main__":
    main()
