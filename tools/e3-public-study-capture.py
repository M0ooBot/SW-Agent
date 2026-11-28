"""Exercise public service capture against a real disposable Windows assembly."""

import argparse
from contextlib import ExitStack
from hashlib import sha256
import json
from math import isclose
import os
import re
import subprocess
import sys
from tempfile import TemporaryDirectory
from pathlib import Path
from runpy import run_path
from secrets import token_hex
from time import monotonic, sleep
from uuid import uuid4

import win32api
import win32con
import win32security


TOOLS = Path(__file__).resolve().parent
service_api = run_path(str(TOOLS / "e3-live-service-proof.py"))
connect = run_path(str(TOOLS / "e2-holdoff-probe.py"))["connect"]
require = service_api["require"]


def exercise(args, evidence):
    instance = "e3capture" + uuid4().hex[:12]
    study = "study-" + uuid4().hex
    destination = Path(r"C:\SwAgentSpikes\fixtures") / ("capture-" + uuid4().hex)
    require(destination.parent.is_dir() and not destination.exists(), "Expected a fresh disposable run destination.")
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The local approval helper must match the repository copy.")
    token = win32security.OpenProcessToken(win32api.GetCurrentProcess(), win32con.TOKEN_QUERY)
    try:
        sid = win32security.ConvertSidToStringSid(win32security.GetTokenInformation(token, win32security.TokenUser)[0])
    finally:
        token.Close()
    name = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    owner = token_hex(32)
    evidence.update(instance=instance, studyId=study, destination=str(destination))

    with ExitStack() as stack:
        switches = ["--test-commands", "--test-approve-writes"]
        if args.study_executable:
            switches.extend(("--test-study-executable", str(args.study_executable)))
        tool = connect(args, stack, instance=instance, bridge_options=switches)
        prepared = tool("test_job", what="undoProbe", args=dict(action="captureStudyFixture", pid=args.pid,
                        takeover=False, retain=True), timeoutSeconds=110, deadline=monotonic() + 130)
        require(prepared.get("ok"), f"Could not prepare the disposable assembly: {prepared}")
        fixture = evidence["fixture"] = prepared["value"]

        def release():
            released = tool("test_job", what="undoProbe", args=dict(action="releaseStudyFixture",
                            manifest=fixture["manifest"], captureSha256=fixture["captureSha256"]), timeoutSeconds=50)
            evidence["release"] = released
            require(released.get("ok") and released["value"]["remainingDocuments"] == 0,
                    f"Could not release the exact disposable assembly: {released}")

        stack.callback(release)
        require(fixture["originalsPreserved"] and fixture["remainingDocuments"] == 3 and
                fixture["savedChildDepthMetres"] == .020 and fixture["liveChildDepthMetres"] == .030,
                "The disposable source does not match the measured 20/30 mm assembly.")
        witness = destination.with_name(destination.name + "-witness")

        def observe_sources():
            inspection = tool("test_job", what="undoProbe", args=dict(action="inspectStudyCaptureCandidate",
                              source=fixture["parentPath"], runFolder=str(witness)), timeoutSeconds=60)
            require(inspection.get("ok") and inspection["value"].get("eligible") and not witness.exists(),
                    f"Could not independently inspect the live assembly and its saved inputs: {inspection}")
            return inspection["value"]["plan"]

        original = evidence["originalBefore"] = observe_sources()
        request = dict(operation="captureStudy", requestKey="capture", initiatingSessionId=str(uuid4()), studyId=study,
                       input=dict(source=fixture["parentPath"], runFolder=str(destination)))
        if args.study_executable:
            request["input"]["authorizeVariants"] = True
        with service_api["connect_service"](name, owner, ("captureStudy",)) as client:
            ack = evidence["submission"] = client.request("submit", **request)
            require(ack.get("ok") and ack.get("changeId") and ack.get("studyId") == study, f"Capture admission failed: {ack}")
        with service_api["connect_service"](name, owner, ("captureStudy",)) as client:
            retry = client.request("submit", **request)
            require(retry.get("id") == ack["id"] and retry.get("changeId") == ack["changeId"],
                    f"A retry changed the job or change ID: {retry}")
            waiting, _ = service_api["poll"](client, ack["id"], lambda receipt: receipt["state"] == "confirming", seconds=75)
            require(not destination.exists(), "Capture created its destination before confirmation.")
            evidence["waiting"] = waiting
            evidence["approval"] = service_api["approved_button"](args, instance, ack["changeId"], "Capture study copy", destination)
            done, observations = service_api["poll"](client, ack["id"], lambda receipt: receipt["state"] == "done", seconds=150)
            evidence.update(completed=done, observations=observations)
            outcome = done["outcome"]
            require(outcome.get("ok"), f"The approved capture failed: {outcome}")
            require(outcome["changeId"] == ack["changeId"] and outcome["serviceJobId"] == ack["id"] and
                    outcome["studyId"] == study and outcome["client"] == "sim" and
                    outcome["initiatingSession"] == "s-" + sha256(request["initiatingSessionId"].encode("utf-8")).hexdigest()[:12] and
                    "initiatingSessionId" not in outcome and
                    outcome["planHash"].lower() == evidence["approval"]["planHash"].lower(),
                    "The capture outcome does not match the approved service request.")
            manifest = Path(outcome["manifest"])
            require(manifest == destination / "capture.json" and Path(outcome["runFolder"]) == destination,
                    "The published manifest is outside the approved run.")
            contents = manifest.read_bytes()
            require(sha256(contents).hexdigest() == outcome["captureSha256"].lower(), "Published capture fingerprint mismatch.")
            receipt = evidence["manifest"] = json.loads(contents)
            require(receipt["verified"] and receipt["originalsPreserved"] and receipt["capturePublished"] and
                    receipt["changeId"] == ack["changeId"] and receipt["serviceJobId"] == ack["id"] and
                    receipt["studyId"] == study and receipt["planHash"] == outcome["planHash"],
                    "The final manifest does not identify this verified capture.")
            require(receipt["sourcePid"] == args.pid and int(receipt["sourceStartUtcTicks"]) == args.utc_start_ticks and
                    receipt["clientId"] == outcome["client"] and
                    receipt["initiatingSessionId"] == request["initiatingSessionId"] and
                    receipt["authorizeVariants"] == request["input"].get("authorizeVariants", False) and
                    receipt["mateSha256"] == original["mateSha256"],
                    "The final manifest does not identify the observed source generation and solved mate.")
            source_hashes = {Path(item["path"]): item["liveSha256"] for item in original["inputs"]}
            require(source_hashes == {Path(item["path"]): item["liveSha256"] for item in receipt["originalInputs"]},
                    "The capture does not identify the independently observed live source geometry.")
        with service_api["connect_service"](name, owner, ("captureStudy",)) as client:
            replay = client.request("submit", **request)
            require(replay.get("id") == ack["id"] and replay.get("outcome") == outcome,
                    "The completed capture was not retrievable after reconnect.")
        require(observe_sources() == original, "The live geometry, saved inputs, or solved mate changed during public capture.")

        if args.study_executable:
            variant(args, evidence, tool, name, owner, Path(os.environ["LOCALAPPDATA"]) / ("SwAgentData-" + instance))
            after = observe_sources()
            require([row["saved"] for row in after["inputs"]] == [row["saved"] for row in original["inputs"]],
                    "A saved original changed during the variant.")
            evidence["originalAfterVariant"] = after
        else:
            validate_capture_files(receipt, outcome, destination, fixture)


def validate_capture_files(receipt, outcome, destination, fixture):
    verification = outcome["verification"]
    require(receipt["verified"] and receipt["originalsPreserved"] and receipt["capturePublished"] and
            all(verification[key] for key in ("originalsPreserved", "nativeContentsMatched", "referenceClosureVerified")),
            "The capture did not verify native contents, reference closure, and original preservation.")
    copies = [Path(item["path"]) for item in receipt["capturedFiles"]]
    require(len(copies) == len(set(copies)) == 3 and
            all(path.parent == destination and path.is_file() for path in copies) and
            Path(receipt["assembly"]) == copies[0] and
            {Path(item) for item in receipt["remappedReferences"]} == set(copies[1:]) and
            set(outcome["capturedPartLeaves"]) == {path.name for path in copies[1:]},
            "The final manifest does not identify one closed native assembly graph.")
    parts = receipt["nativeParts"]
    require(len(parts) == 2 and {Path(part["capturedPath"]) for part in parts} == set(copies[1:]) and
            {Path(part["source"]): part["liveDimensionMetres"] for part in parts} ==
            {Path(fixture["targetPath"]): .030, Path(fixture["followerPath"]): .010},
            "The capture does not identify the measured 30 mm target and 10 mm follower.")


def validate_user_read(read, original):
    require(read.get("slot") == "user" and read["outcome"].get("ok"), f"Interactive user read failed: {read}")
    documents = read["outcome"]["value"]
    expected = {Path(original[key]) for key in ("parentPath", "targetPath", "followerPath")}
    require(len(documents) == len(expected) and {Path(row["Path"]) for row in documents} == expected and
            [Path(row["Path"]) for row in documents if row["Visible"] and row["IsActive"]] == [Path(original["parentPath"])],
            "The user-slot read did not identify the original live assembly and both parts.")


def variant(args, evidence, tool, pipe, owner, data_root):
    capture = evidence["completed"]
    original = evidence["fixture"]
    capture_manifest = evidence["manifest"]
    validate_capture_files(capture_manifest, capture["outcome"], Path(capture["outcome"]["runFolder"]), original)
    target, = [part for part in capture_manifest["nativeParts"] if Path(part["source"]) == Path(original["targetPath"])]
    payload = dict(captureJobId=capture["id"], captureSha256=capture["outcome"]["captureSha256"],
                   partLeaf=Path(target["capturedPath"]).name, dimensionMetres=.034,
                   datum=dict(planeId="qualification-plane", datumId="firewall-centre",
                              profile="offset-firewall-box-v1", originMm=[20, 10, 0]),
                   requiredRegions=["base-cap-near", "base-cap-far", "base-side-left", "base-side-right"])
    request = dict(operation="rebuildStudyVariant", requestKey="variant-34", input=payload,
                   studyId=capture["studyId"], initiatingSessionId=capture["initiatingSessionId"])
    report = evidence["variant"] = dict(request=request)
    capture_outcome = capture["outcome"]
    public_capture = {key: capture_outcome[key] for key in (
        "manifest", "captureSha256", "manifestIdentity", "runFolderIdentity", "serviceJobId",
        "changeId", "studyId", "planHash")}

    def observe_capture():
        result = tool("test_job", what="undoProbe", args=dict(action="inspectPublicStudyCaptureFiles",
                      manifest=original["manifest"], captureSha256=original["captureSha256"],
                      publicCapture=json.dumps(public_capture)), timeoutSeconds=30)
        require(result.get("ok"), f"Could not verify the exact public native capture: {result}")
        observed = result["value"]
        require(Path(observed["manifest"]) == Path(public_capture["manifest"]) and
                observed["captureSha256"].lower() == public_capture["captureSha256"].lower() and
                observed["capturedFiles"] == capture_manifest["capturedFiles"],
                "The three pinned public native files differ from the committed capture receipt.")
        return observed

    report["captureFilesBefore"] = observe_capture()
    operations = ("rebuildStudyVariant", "listOpenDocuments")
    with service_api["connect_service"](pipe, owner, operations) as client:
        ack = report["submission"] = client.request("submit", **request)
        require(ack.get("slot") == "study" and ack.get("changeId"), f"Variant admission failed: {ack}")
    with service_api["connect_service"](pipe, owner, operations) as client:
        retry = client.request("submit", **request)
        require(retry.get("id") == ack["id"], f"Active variant was not recovered: {retry}")
        until = monotonic() + 105
        while monotonic() < until:
            latest = client.request("poll", jobId=ack["id"])
            require(latest.get("ok") and latest["state"] != "done", f"Variant ended before the source edit: {latest}")
            if latest["state"] == "acting":
                break
            sleep(.1)
        else:
            raise TimeoutError("The private study never reached its acting stage.")
        began = monotonic()
        read = client.request("submit", operation="listOpenDocuments", requestKey="during-variant", input={})
        require(read.get("ok") and read.get("slot") == "user", f"User read admission failed: {read}")
        read, _ = service_api["poll"](client, read["id"], lambda value: value["state"] == "done", seconds=20, interval=.05)
        report["userReadMs"] = (monotonic() - began) * 1000
        report["userRead"] = read
        validate_user_read(read, original)
        edit = report["userEdit"] = tool("test_job", what="undoProbe", args=dict(action="editRetainedStudyFixture",
                                         manifest=original["manifest"], captureSha256=original["captureSha256"]),
                                         timeoutSeconds=45)
        require(edit.get("ok"), f"Visible original edit did not verify: {edit}")
        readback = edit["value"]
        require(readback["savedDepthMetres"] == .020 and readback["capturedDepthMetres"] == .030 and
                readback["userDepthMetres"] == .035 and readback["userSourceDirty"] and readback["originalDiskPreserved"],
                f"Visible original did not retain the expected live and saved dimensions: {readback}")
        done, states = service_api["poll"](client, ack["id"], lambda value: value["state"] == "done", seconds=120)
        report.update(completed=done, observations=states)
        outcome = done["outcome"]
        require(done.get("slot") == "study" and outcome.get("ok") and
                outcome["capturedDimensionMetres"] == .030 and outcome["variantDimensionMetres"] == .034,
                f"Private variant did not rebuild the captured 30 mm native target to 34 mm: {outcome}")
        require(int(outcome["startedCadUtcTicks"]) <= int(readback["userReadbackUtcTicks"]) <= int(outcome["finishedCadUtcTicks"]),
                "The original readback was outside the private CAD interval.")
    report["captureFilesAfter"] = observe_capture()
    require(report["captureFilesAfter"] == report["captureFilesBefore"],
            "The public native capture changed during variant rebuild.")
    with TemporaryDirectory() as folder:
        receipt_path, input_path = [Path(folder) / leaf for leaf in ("receipt.json", "input.json")]
        receipt_path.write_text(json.dumps(outcome), encoding="utf-8")
        input_path.write_text(json.dumps(payload), encoding="utf-8")
        result = subprocess.run([str(args.verifier_python), str(TOOLS / "e3-verify-study-variant.py"),
                                 outcome["stepPath"], outcome["manifest"], outcome["captureManifest"],
                                 str(receipt_path), str(input_path), "--expected-dimensions-mm", "40", "20", "34",
                                 "--expected-volume-mm3", "27200", "--exercise-negative-cases"],
                                check=True, capture_output=True, text=True, timeout=90)
        measurement = report["independent"] = json.loads(result.stdout)
        require(all(isclose(axis, expected, abs_tol=1e-4, rel_tol=0) for axis, expected in
                    zip(measurement["dimensionsMm"], [40, 20, 34], strict=True)) and
                isclose(measurement["volumeMm3"], 27200, abs_tol=1e-3, rel_tol=0),
                "The independent STEP differs from the qualification fixture cross-section or volume.")
    logs = data_root / "logs"
    attached = f'study.attached {outcome["pid"]}@{outcome["startUtcTicks"]} startupMs='
    markers = [line.split(attached)[1] for log in logs.glob("bridge-*.log")
               for line in log.read_text(encoding="utf-8-sig").splitlines() if attached in line]
    require(len(markers) == 1 and re.fullmatch(r"[0-9,]+", markers[0]), "Missing exact private startup timing.")
    report["startupMs"] = int(markers[0].replace(",", ""))
    with service_api["connect_service"](pipe, owner, operations) as client:
        replay = client.request("submit", **request)
        require(replay.get("id") == ack["id"] and replay.get("outcome") == outcome, "Completed variant replay differs.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int, help="Exact disposable SolidWorks generation, initially empty")
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("evidence", type=Path, help="New JSON report")
    parser.add_argument("--verifier-python", type=Path, default=Path(sys.executable), help="Windows Python with OCP installed.")
    parser.add_argument("--study-executable", type=Path, help="Also exercise the public private-slot variant of this capture.")
    parser.add_argument("--approval-helper", required=True, type=Path)
    args = parser.parse_args()
    args.tray = True
    evidence = dict(pid=args.pid, utcStartTicks=str(args.utc_start_ticks), passed=False)
    with args.evidence.open("x", encoding="utf-8") as stream:
        try:
            exercise(args, evidence)
            evidence["passed"] = True
        except Exception as error:
            evidence["failure"] = str(error)
            raise
        finally:
            json.dump(evidence, stream, indent=2)
            stream.write("\n")


if __name__ == "__main__":
    main()
