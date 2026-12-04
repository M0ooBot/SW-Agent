#!/usr/bin/env python3
"""Drive the isolated U2 assembly fixture through an existing Windows Debug bridge."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from datetime import datetime, timezone
from hashlib import file_digest
import json
import os
from pathlib import Path
import re
from runpy import run_path
from subprocess import run
from time import monotonic
from uuid import uuid4

TOOLS = Path(__file__).resolve().parent
NAMES = ("Layout.sldprt", "P.sldprt", "W.sldprt")
ACT_MARKER = "u2-public-edit-ran"
CREATE = r"""
var model = ctx.Document!;
var assembly = (AssemblyDoc)model;
var paths = ctx.Params.GetFiles("targets");
string Source(string leaf) => paths.Single(path => String.Equals(System.IO.Path.GetFileName(path), leaf, StringComparison.OrdinalIgnoreCase));
Component2 Add(string leaf, double x) => (Component2)(assembly.AddComponent5(Source(leaf), 0, "", false, "", x, 0, 0)
    ?? throw new InvalidOperationException($"The disposable input {leaf} could not be inserted."));
Feature Pick(Component2 part, string name) => (Feature)(part.FeatureByName(name)
    ?? throw new InvalidOperationException($"The disposable input {part.Name2} has no {name}."));
void Mate(Feature a, Feature b, swMateType_e kind, double numerator = 1, double denominator = 1)
{
    model.ClearSelection2(true);
    if (!a.Select2(false, 1) || !b.Select2(true, 1))
        throw new InvalidOperationException($"Could not select both endpoints of the disposable {kind} mate.");
    var mate = assembly.AddMate5((int)kind, (int)swMateAlign_e.swMateAlignCLOSEST, false,
        0, 0, 0, numerator, denominator, 0, 0, 0, false, false, 0, out int status);
    model.ClearSelection2(true);
    if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
        throw new InvalidOperationException($"SolidWorks did not create the disposable {kind} mate ({status}).");
}
var layout = Add("Layout.sldprt", 0);
var pinion = Add("P.sldprt", 0);
var wheel = Add("W.sldprt", .06);
if (!layout.IsFixed() || pinion.IsFixed() || wheel.IsFixed())
    throw new InvalidOperationException("The fixture requires the layout fixed and both gears free.");
Mate(Pick(pinion, "Gear Axis"), Pick(layout, "S1 Axis"), swMateType_e.swMateCONCENTRIC);
Mate(Pick(wheel, "Gear Axis"), Pick(layout, "S2 Axis"), swMateType_e.swMateCONCENTRIC);
Mate(Pick(pinion, "Front Plane"), Pick(layout, "Front Plane"), swMateType_e.swMateCOINCIDENT);
Mate(Pick(wheel, "Front Plane"), Pick(layout, "Front Plane"), swMateType_e.swMateCOINCIDENT);
Mate(Pick(pinion, "Gear Axis"), Pick(wheel, "Gear Axis"), swMateType_e.swMateGEAR, 20, 60);
if (!model.ForceRebuild3(true) || assembly.GetComponentCount(false) != 3)
    throw new InvalidOperationException("The assembled Session A fixture did not rebuild.");
ctx.SetResult(new { components = 3, gearRatio = "20:60" });
"""


def require(value, detail):
    if not value:
        raise RuntimeError(str(detail))


def sha(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def normalize_measurement(payload, root):
    if not payload.get("truncated"):
        return payload
    queue = payload["queueReceipt"]
    job = queue["jobId"]
    expected = root.resolve(strict=True) / "results" / f"{job}.json"
    supplied = Path(payload["fullResultPath"])
    require(re.fullmatch(r"j_[A-Z0-9]{26}", job) and expected.resolve(strict=True) == expected and
            supplied.resolve(strict=True) == expected, "The whole measurement does not bind its exact worker job.")
    complete = json.loads(expected.read_text(encoding="utf-8-sig"))
    if isinstance(complete, dict) and "ok" in complete:
        require(complete["ok"] == payload["ok"], "The whole measurement differs from its terminal receipt.")
        return {**complete, "queueReceipt": queue}
    return {**payload, "value": complete}


def qualify(args, report):
    require(re.fullmatch(r"e3saveset[a-f0-9]{14}", args.instance), "Use the exact fixture instance.")
    local = Path(os.environ["LOCALAPPDATA"])
    require(local.is_absolute() and local.resolve(strict=True) == local,
            "Use the canonical isolated LOCALAPPDATA inherited from the fixture launcher.")
    root = local / ("SwAgentData-" + args.instance)
    require(args.data_root.is_absolute() and args.data_root == root and root.resolve(strict=True) == root,
            "The explicit data root must match the exact isolated fixture instance and inherited profile.")
    expected_folder = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
    require(args.fixture_root.resolve(strict=True) == expected_folder.resolve(strict=True),
            "The fixture folder must be owned by the exact acceptance instance.")
    status_path = root / "status.json"
    require(status_path.resolve(strict=True) == status_path, "The published bridge status is redirected.")
    published = json.loads(status_path.read_text(encoding="utf-8-sig"))
    bridge_pid = published.get("bridge", {}).get("pid")
    require(type(bridge_pid) is int and bridge_pid > 0 and published.get("solidWorks", {}).get("pid") == args.pid,
            "The isolated data root does not publish the exact ready fixture attachment.")
    bridge_image = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
        f"(Get-Process -Id {bridge_pid} -ErrorAction Stop).Path"], capture_output=True, text=True, timeout=15, check=True)
    require(Path(bridge_image.stdout.strip()).resolve(strict=True) == (args.app / "SwAgent.Bridge.exe").resolve(strict=True),
            "The isolated data root does not belong to the bridge binary in the supplied app.")
    report["dataRoot"] = str(root)
    report["bridgePid"] = bridge_pid
    paths = [args.fixture_root / name for name in NAMES]
    assembly = args.fixture_root / "U2Drive.sldasm"
    require(not assembly.exists(), "Use a previously absent disposable assembly destination.")
    start_hashes = {path.name: sha(path) for path in paths}
    stack_helpers = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    read_pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    with ExitStack() as stack:
        _, tool = stack_helpers["open_shim"](args, stack, args.instance, monotonic() + 30, client_name="U2 assembly")
        status = report["status"] = tool("sw_status", detail="full")
        sw = status.get("solidWorks", {})
        started = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?\+00:00", sw.get("started") or "")
        require(started is not None, "The pinned bridge did not report its UTC start.")
        elapsed = datetime.fromisoformat(started[1]).replace(tzinfo=timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
        ticks = (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + int((started[2] or "").ljust(7, "0"))
        require(status.get("state") == "ready" and status.get("connection") == "attached" and
                sw.get("pid") == args.pid and sw.get("revision") == args.revision and ticks == args.ticks,
                "The installed bridge did not select the authorized fixture generation.")
        initial = tool("sw_query", code="OpenDocuments().ToArray()")
        require(initial.get("ok") and all(not doc["Dirty"] and
                str(doc["Path"]).casefold() in {str(path).casefold() for path in paths} for doc in initial["value"]),
                "The bridge has a pre-existing unrelated or dirty document.")
        common = dict(writeContract="agent-v1", recoveryPolicy="agent-managed")
        report["healthBefore"] = tool("sw_query", code="Health()")
        require(report["healthBefore"].get("ok"), report["healthBefore"])
        made = report["creation"] = tool("sw_run_snippet", code=CREATE, purpose="Build disposable U2 gear-mate assembly",
            newDocument="assembly", effects="edits-open-document", targets=list(map(str, paths)), requestKey=uuid4().hex, **common)
        require(made.get("ok") and made.get("verification", {}).get("bystandersPreserved") and
                made.get("result", {}).get("gearRatio") == "20:60", made)
        ref = made["document"]["documentRef"]
        source = json.dumps(ref)
        destination = json.dumps(str(assembly))
        with ThreadPoolExecutor(max_workers=1) as workers:
            pending = workers.submit(tool, "sw_run_snippet", deadline=monotonic() + 120,
                code=f"Kit.Docs.FirstSaveOwned({source}, SwPath.FromString({destination}));",
                purpose="Save the disposable U2 gear-mate assembly", effects="writes-new-files", targets=[ref],
                outputFolder=str(args.fixture_root), params={"fileNames": [assembly.name]}, requestKey=uuid4().hex, **common)
            change = read_pending(root / "changes", pending, "sw_run_snippet", args.pid)
            record = json.loads((root / "changes" / (change + ".json")).read_text(encoding="utf-8-sig"))
            approval = record["approval"]
            plan = approval["plan"]
            members = plan["evidence"]["saveSet"]["targets"]
            require(plan["route"] == "first-native-save-set" and plan["requiresApproval"] and len(members) == 1 and
                members[0]["document"]["documentRef"] == ref and not members[0]["document"]["path"] and
                members[0]["destination"].casefold() == str(assembly).casefold(), plan)
            invoke = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                str(TOOLS / "approve-dev-write.ps1"), "-Instance", args.instance, "-SolidWorksProcessId", str(args.pid),
                "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", change, "-Action", "Save", "-Destination", str(assembly),
                "-AsJson", "-AllowUnavailableInputDesktop"], capture_output=True, text=True, timeout=45)
            require(invoke.returncode == 0, invoke.stderr)
            approved = report["approval"] = json.loads(invoke.stdout)
            require(approved["planHash"] == approval["planHash"], approved)
            saved = report["firstSave"] = pending.result(timeout=90)
        files = saved.get("files", [])
        require(saved.get("ok") and saved.get("changeId") == change and saved.get("planHash") == approved["planHash"] and
            len(files) == 1 and files[0].get("verified") is True and files[0]["previousDocumentRef"] == ref and
            files[0]["destination"].casefold() == str(assembly).casefold() and
            files[0]["nativeSha256"].casefold() == sha(assembly), saved)
        assembly_hash = sha(assembly)
        if args.phase in ("baseline", "both"):
            refused = report["publicEdit"] = tool("sw_run_snippet", code=f'ctx.SetResult("{ACT_MARKER}");',
                purpose="Reproduce strict protected gear spline refusal", effects="edits-open-document",
                targets=[str(assembly)], params={"expectNoNetChange": True}, requestKey=uuid4().hex, **common)
            change_id = refused.get("changeId", "")
            require(re.fullmatch(r"c_[A-Z0-9]{26}", change_id), refused)
            require(not refused.get("ok") and refused.get("route") == "live-assembly-edit" and
                    refused.get("stage") == "acting" and refused.get("actDispatched") is True and
                    refused.get("requestedWriteCompleted") is False and "result" not in refused and
                    ACT_MARKER not in json.dumps(refused.get("findings", [])) and
                    refused.get("error", {}).get("code") == "query_failed" and
                    "spline segment" in refused["error"]["message"] and "Tooth Space Sketch" in refused["error"]["message"],
                    refused)
            jobs = refused["queueReceipt"]["jobs"]
            require(any(job.get("changeStage") == "preflight" and job.get("workerDispatched") is True for job in jobs)
                    and any(job.get("changeStage") == "acting" and job.get("workerDispatched") is True for job in jobs), jobs)
            durable = report["publicEditDurable"] = tool("sw_change", id=change_id)
            require(all(durable.get(field) == refused.get(field) for field in (
                "changeId", "planHash", "route", "stage", "actDispatched", "requestedWriteCompleted", "error")),
                durable)
            require([row.get("jobId") for row in durable["queueReceipt"]["jobs"]] ==
                    [row.get("jobId") for row in jobs], durable)
        if args.phase in ("measure", "both"):
            measurement = report["measurement"] = tool("test_job", what="phaseEFixture", timeoutSeconds=120,
                deadline=monotonic() + 145,
                args=dict(action="measureProtectedAssembly", pid=args.pid, started=sw["started"], path=str(assembly),
                    sha256=assembly_hash, feature=json.dumps(start_hashes, separators=(",", ":"))))
            measurement = report["measurement"] = normalize_measurement(measurement, root)
            values = measurement.get("value") or {}
            drift = values.get("observedRawDrift") or []
            report["rawRangeChanges"] = list(dict.fromkeys(row["observation"] for row in drift))
            report["stop"] = bool(drift)
            stages = [("afterRebuild", "rebuildStable"), ("afterTurn", "turnStable"),
                      ("afterRestoration", "restorationStable"), ("afterFullDepthRebuild", "fullDepthStable")]
            report["comparisonFailures"] = [stage for stage, stable in stages
                                            if stage in values and values.get(stable) is not True]
            report["measurementErrors"] = values.get("errors", [])
            report["turnVerified"] = values.get("turnVerified")
            report["restored"] = values.get("restored")
            require(measurement.get("ok") and measurement.get("queueReceipt", {}).get("jobId"), measurement)
            require(not report["measurementErrors"] and values.get("diskVerified") is True,
                    report["measurementErrors"] or "The diagnostic did not verify native files and pinned backups.")
            if not report["stop"]:
                require(values.get("measurementCompleted") is True and values.get("turnVerified") is True and
                        values.get("restored") is True and not report["comparisonFailures"],
                        "The fixture did not prove its real gear-mate turn, restoration and full-depth rebuild.")
                report["healthAfter"] = tool("sw_query", code="Health()")
                require(report["healthAfter"].get("ok"), report["healthAfter"])
        require(assembly_hash == sha(assembly) and start_hashes == {path.name: sha(path) for path in paths},
                "The disposable assembly or saved component bytes changed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--instance", required=True)
    parser.add_argument("--data-root", type=Path, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--ticks", type=int, required=True)
    parser.add_argument("--revision", choices=("32.5.0", "34.0.0"), required=True)
    parser.add_argument("--fixture-root", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--phase", choices=("baseline", "measure", "both"), default="both")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    report = {"passed": False, "phase": args.phase, "revision": args.revision, "pid": args.pid}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, report)
            report["passed"] = not report.get("stop", False)
            return 0 if report["passed"] else 10
        except Exception as error:
            report["failure"] = str(error)
            if report.get("stop"):
                return 10
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    raise SystemExit(main())
