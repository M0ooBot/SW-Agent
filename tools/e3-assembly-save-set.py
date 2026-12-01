#!/usr/bin/env python3
"""Qualify an owned first-save set through an installed Debug bridge and its real tray reviews (Windows Python)."""

import argparse
from base64 import b64encode
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import hashlib
import json
from pathlib import Path
from runpy import run_path
from shutil import copyfile
from subprocess import PIPE, Popen, run
from time import monotonic, sleep
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass"]
SET_ROUTE = "first-native-save-set"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def powershell(*args, timeout=35):
    reply = run([*POWERSHELL, *args], capture_output=True, text=True, timeout=timeout)
    require(reply.returncode == 0, f"PowerShell command failed: {reply.stdout} {reply.stderr}")
    return reply.stdout.strip()


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def qualify(args, report):
    launch = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    bridge_test = run_path(str(TOOLS / "e3-service-grants.py"))["test_command"]
    public = run_path(str(TOOLS / "e3-live-service-proof.py"))
    read_pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    instance = report["instance"]
    local = Path(powershell("-Command", "[Environment]::GetFolderPath('LocalApplicationData')"))
    sid = powershell("-Command", "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value")
    require(sid.startswith("S-1-"), "Could not establish the current Windows user SID.")
    pipe = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    root = local / f"SwAgentData-{instance}"
    output = Path(r"C:\SwAgentSpikes") / f"{instance}-output"
    output.mkdir(exist_ok=False)
    report.update(dataRoot=str(root), output=str(output))

    with ExitStack() as stack:
        bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--test-jobs",
                        "--sw-pid", str(args.pid), "--test-allow", f"{args.pid}@{args.utc_start_ticks}",
                        "--test-commands", "--test-approve-writes"], stdin=PIPE)
        stack.callback(launch["stop"], bridge, instance)
        sleep(1)
        _, tool = launch["open_shim"](args, stack, instance, monotonic() + 30, client_name="X3.3 first-save set")
        limit = monotonic() + 45
        while monotonic() < limit:
            status = tool("sw_status", detail="full", deadline=limit)
            if status.get("state") == "ready" and status.get("connection") == "attached":
                break
            sleep(.3)
        else:
            raise TimeoutError("The installed worker did not attach to the disposable CAD generation.")
        sw = status["solidWorks"]
        require(sw["pid"] == args.pid and sw["revision"] == args.revision, f"Unexpected CAD attachment: {sw}")
        report["attachment"] = sw
        capability = report["firstSaveSetCapability"] = status["writeCapabilities"]["firstSaveSet"]
        qualification = capability["qualification"]
        require(capability["state"] == "conditional" and capability["approvalPolicy"] == "tray-confirmation" and
                qualification["revision"] == args.revision and qualification["state"] in {"unverified-revision", "verified"} and
                "firstSave" in status["writeCapabilities"]["nativeSave"] and
                "firstSaveSet" not in status["writeCapabilities"]["nativeSave"],
                f"The installed candidate does not advertise the confirmed set route for this revision: {capability}")
        require(tool("sw_query", code="OpenDocuments()")["value"] == [],
                "Start with an empty, disposable SolidWorks generation.")

        _, other_session = launch["open_shim"](args, stack, instance, monotonic() + 25, client_name="X3.3 other session")

        def record_leftovers():
            try:
                result = other_session("sw_query", code="OpenDocuments()", deadline=monotonic() + 8)
                require(result.get("ok"), result)
                report["leftoverDocuments"] = [{"title": item["Title"], "path": item["Path"]} for item in result["value"]]
            except Exception as error:
                report["leftoversObservationError"] = str(error)

        stack.callback(record_leftovers)

        def create(kind, code="ctx.SetResult(true);", targets=None):
            receipt = tool("sw_run_snippet", purpose=f"Create the disposable {kind} fixture",
                           writeContract="agent-v1", recoveryPolicy="agent-managed", effects="edits-open-document",
                           newDocument=kind, targets=targets or [], code=code, requestKey=uuid4().hex)
            require(receipt.get("ok"), f"Could not create {kind}: {receipt}")
            return receipt["document"]["documentRef"]

        def request(refs, folder, names, *, save_members=None, after="", overwrite=False):
            calls = [(source, folder / leaf) for source, leaf in zip(refs, names)]
            if save_members is not None:
                calls = [calls[index] for index in save_members]
            code = "\n".join(
                f"Kit.Docs.FirstSaveOwned({json.dumps(source)}, SwPath.FromString({json.dumps(str(path))}));"
                for source, path in calls
            ) + "\n" + after
            return dict(purpose="Give the exact owned documents their first native file paths",
                        writeContract="agent-v1", recoveryPolicy="agent-managed", effects="writes-new-files",
                        outputFolder=str(folder), targets=refs, params=dict(fileNames=names, overwrite=overwrite),
                        code=code, requestKey=uuid4().hex)

        def confirm(label, fields, *, decline=False):
            folder = Path(fields["outputFolder"])
            destinations = [str(folder / name) for name in fields["params"]["fileNames"]]
            with ThreadPoolExecutor(max_workers=1) as pool:
                pending = pool.submit(tool, "sw_run_snippet", deadline=monotonic() + 115, **fields)
                try:
                    change = read_pending(root / "changes", pending, "sw_run_snippet", args.pid)
                    record = read_json(root / "changes" / f"{change}.json")
                    approval = record["approval"]
                    plan = approval["plan"]
                    require(plan["route"] == SET_ROUTE and plan["requiresApproval"] and
                            [item["destination"].casefold() for item in plan["evidence"]["saveSet"]["targets"]] ==
                            [path.casefold() for path in destinations],
                            f"The one review did not bind every destination: {plan}")
                    if decline:
                        encode = lambda text: b64encode(text.encode()).decode("ascii")
                        declined = bridge_test(
                            pipe, f"decline-write {change} {approval['nonce']} {approval['planHash']} "
                                  f"{encode('Save')} {encode(destinations[0])}", public)
                        require(declined.get("ok"), f"Real tray decline did not succeed: {declined}")
                    else:
                        changes = json.loads(powershell("-File", str(args.approval_helper), "-Instance", instance,
                            "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks),
                            "-ChangeId", change, "-Action", "Save", "-Destination", destinations[0], "-AsJson",
                            "-AllowUnavailableInputDesktop"))
                        require(changes["planHash"] == approval["planHash"], "The confirmed tray plan changed.")
                    result = report[label] = pending.result(timeout=75)
                    require(result.get("changeId") == change, f"Wrong change receipt: {result}")
                    durable = read_json(root / "changes" / f"{change}.json")
                    require(sum(step["stage"] == "confirming" for step in durable["stages"]) == 1,
                            f"The operation needed more than one tray decision: {durable['stages']}")
                    return result
                except BaseException:
                    stack.close()
                    raise

        def check_saved(result, refs, paths, statuses):
            rows = result["files"]
            require([row["previousDocumentRef"] for row in rows] == refs and
                    [row["destination"].casefold() for row in rows] == [str(path).casefold() for path in paths] and
                    [row["status"] for row in rows] == statuses, f"The result does not name every confirmed outcome: {rows}")
            for row, path in zip(rows, paths):
                if row["status"] == "saved":
                    require(path.is_file() and row["verified"] and row["document"]["documentRef"] == row["previousDocumentRef"] and
                            row["document"]["path"].casefold() == str(path).casefold() and row["nativeSha256"].casefold() == sha(path),
                            f"The exact saved path and live remap were not established: {row}")
                else:
                    require(not path.exists(), f"Unexecuted destination appeared: {path}")

        report["phase"] = "owned part set and decline"
        parts = [create("part"), create("part")]
        names = ["Anchor.sldprt", "Drive.sldprt"]
        part_paths = [output / name for name in names]
        decline = confirm("declined", request(parts, output, names), decline=True)
        require(decline.get("error", {}).get("code") == "not_confirmed" and not any(path.exists() for path in part_paths),
                f"Decline dispatched a native first save: {decline}")
        foreign = report["foreignOwner"] = other_session("sw_run_snippet", **request(parts, output, names))
        require(not foreign.get("ok") and not foreign.get("actDispatched") and not any(path.exists() for path in part_paths),
                f"Another session could first-save the owned parts: {foreign}")

        single_fields = request([parts[-1]], output, ["CrossSessionSingle.sldprt"])
        single_fields["params"] = {"fileName": "CrossSessionSingle.sldprt"}
        foreign_single = report["foreignOwnerSingle"] = other_session(
            "sw_run_snippet", deadline=monotonic() + 28, **single_fields)
        require(not foreign_single.get("ok") and not foreign_single.get("actDispatched") and
                not (output / "CrossSessionSingle.sldprt").exists() and
                "another first-save owner session" in foreign_single.get("error", {}).get("message", ""),
                f"The compatible single-file route bypassed active ownership: {foreign_single}")

        saved = confirm("parts", request(parts, output, names))
        require(saved.get("ok") and saved.get("outcome") == "success", f"First-save set failed: {saved}")
        check_saved(saved, parts, part_paths, ["saved", "saved"])

        report["phase"] = "assembly first save and reopened paths"
        assembly_code = "\n".join(
            f"if (((AssemblyDoc)ctx.Document).AddComponent5({json.dumps(str(path))}, 0, \"\", false, \"\", {i * .04}, 0, 0) is null) "
            "throw new InvalidOperationException(\"The saved part could not be inserted.\");"
            for i, path in enumerate(part_paths)
        )
        assembly = create("assembly", assembly_code, [str(path) for path in part_paths])
        assembly_path = output / "Gearbox.sldasm"
        saved_assembly = confirm("assembly", request([assembly], output, [assembly_path.name]))
        require(saved_assembly.get("ok"), f"Assembly first save failed: {saved_assembly}")
        check_saved(saved_assembly, [assembly], [assembly_path], ["saved"])
        archived = saved_assembly["files"][0]["savedVerificationCopy"]
        child_paths = report["reopenedChildPaths"] = tool("sw_query",
            code=f"References({json.dumps(archived)}).Where(x => x.Exists).Select(x => x.Path.WindowsPath).ToArray()")
        require(child_paths.get("ok") and {path.casefold() for path in child_paths["value"]} ==
                {str(path).casefold() for path in part_paths}, f"The reopened assembly did not retain both native paths: {child_paths}")

        independent = report["independentNativeReopen"] = tool("test_job", what="phaseEFixture", args=dict(
            action="reopenSavedAssembly", pid=args.pid, started=sw["started"], path=str(assembly_path),
            sha256=saved_assembly["files"][0]["nativeSha256"],
            feature=json.dumps({path.name: sha(path) for path in part_paths})), timeoutSeconds=60)
        reopened = independent.get("value", {})
        require(independent.get("ok") and reopened.get("startedWithEmptyInventory") and
                {path.casefold() for path in reopened.get("resolvedChildPaths", [])} ==
                {str(path).casefold() for path in part_paths} and tool("sw_query", code="OpenDocuments()")["value"] == [],
                f"The native assembly did not reopen and resolve both checked child files from an empty inventory: {independent}")

        report["phase"] = "partial first save and overwrite"
        partial = output / "failure"
        partial.mkdir()
        more_parts = [create("part"), create("part")]
        fail_names = ["SavedBeforeFailure.sldprt", "NeverInvoked.sldprt"]
        unrelated = partial / "unexpected.txt"
        trouble = f"System.IO.File.WriteAllText({json.dumps(str(unrelated))}, \"disposable fixture\");\n" + \
            'throw new InvalidOperationException("Intentional failure after first save.");'
        failure = confirm("partial", request(more_parts, partial, fail_names, save_members=[0], after=trouble))
        require(not failure.get("ok") and failure.get("outcome") == "partial", f"The native partial result was lost: {failure}")
        check_saved(failure, more_parts, [partial / name for name in fail_names], ["saved", "not-saved"])

        require(any(item.get("kind") == "changedDuringJob" and
                    item.get("path", "").casefold() == str(unrelated).casefold()
                    for item in failure.get("findings", [])) and unrelated.is_file(),
                f"The partial output audit did not report the unrelated path: {failure}")
        unrelated.unlink()

        replacement = partial / "ApprovedOverwrite.sldprt"
        copyfile(part_paths[0], replacement)
        original = sha(replacement)
        rejected = report["occupiedWithoutOverwrite"] = tool("sw_run_snippet",
            **request([more_parts[1]], partial, [replacement.name]))
        require(not rejected.get("ok") and not rejected.get("actDispatched") and sha(replacement) == original,
                f"An undeclared overwrite was accepted: {rejected}")
        overwritten = confirm("overwrite", request([more_parts[1]], partial, [replacement.name], overwrite=True))
        require(overwritten.get("ok"), f"Explicit overwrite failed: {overwritten}")
        check_saved(overwritten, [more_parts[1]], [replacement], ["saved"])
        require(sha(Path(overwritten["files"][0]["previousDestinationBackup"])) == original,
                "The verified original overwrite destination was not retained.")

        for row in (failure["files"][0], overwritten["files"][0]):
            closed = tool("test_job", what="phaseEFixture", args=dict(action="closeSaveSetPart", pid=args.pid,
                          started=sw["started"], path=row["destination"], sha256=row["nativeSha256"]), timeoutSeconds=35)
            require(closed.get("ok"), f"The saved disposable part could not be closed: {closed}")
        require(tool("sw_query", code="OpenDocuments()")["value"] == [], "The acceptance fixture left open documents.")


def sha(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Installed Debug bridge app directory")
    parser.add_argument("pid", type=int, help="Empty disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int, help="Exact disposable process generation")
    parser.add_argument("evidence", type=Path, help="New JSON output path")
    parser.add_argument("--revision", required=True)
    parser.add_argument("--approval-helper", type=Path, required=True)
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The approval helper must match the reviewed source.")
    report = dict(instance="e3saveset" + uuid4().hex[:14], pid=args.pid, revision=args.revision,
                  startTicks=str(args.utc_start_ticks), phase="attach", passed=False)
    with args.evidence.open("x", encoding="utf-8") as evidence_file:
        try:
            qualify(args, report)
            report.update(phase="complete", passed=True)
        except Exception as error:
            report["failure"] = str(error)
            raise
        finally:
            json.dump(report, evidence_file, indent=2)
            evidence_file.write("\n")


if __name__ == "__main__":
    main()
