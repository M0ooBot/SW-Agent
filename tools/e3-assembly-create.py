#!/usr/bin/env python3
"""Qualify isolated assembly creation and owned-document cleanup through an installed Debug MCP shim."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
import json
from pathlib import Path
import re
from runpy import run_path
from subprocess import PIPE, Popen
from time import monotonic, sleep
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
helpers = run_path(str(TOOLS / "e3-created-part-settings.py"))
require = helpers["require"]
command = helpers["command"]
windows = helpers["windows"]
POWERSHELL = helpers["POWERSHELL"]

SKETCH = """
var doc = ctx.Document!;
if (!doc.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0))
    throw new InvalidOperationException("The default template must contain Front Plane.");
doc.SketchManager.InsertSketch(true);
if (doc.SketchManager.CreateLine(.011, .013, 0, .032, .023, 0) is null)
    throw new InvalidOperationException("Could not create the dirty bystander sketch.");
doc.SketchManager.InsertSketch(true);
doc.ClearSelection2(true);

"""
INSERT_MATE = """
var doc = ctx.Document!;
var asm = (AssemblyDoc)doc;
var paths = ctx.Params.GetFiles("targets");
var anchor = asm.AddComponent5(paths[0], 0, "", false, "", 0, 0, 0);
var drive = asm.AddComponent5(paths[1], 0, "", false, "", .03, 0, 0);
if (anchor is null || drive is null)
    throw new InvalidOperationException("Could not insert both declared saved parts.");
if (drive.IsFixed())
{
    if (!drive.Select4(false, null, false))
        throw new InvalidOperationException("Could not select the floating component.");
    asm.UnfixComponent();
}
doc.ClearSelection2(true);
if (!(anchor.FeatureByName("Front Plane") as Feature)!.Select2(false, 1) ||
    !(drive.FeatureByName("Front Plane") as Feature)!.Select2(true, 1))
    throw new InvalidOperationException("Could not select both component planes.");
var mate = asm.AddMate5((int)swMateType_e.swMateCOINCIDENT, (int)swMateAlign_e.swMateAlignCLOSEST, false,
    0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, out int status);
doc.ClearSelection2(true);
if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
    throw new InvalidOperationException($"The native mate call failed ({status}).");
int healthyMates = 0;
for (var group = doc.FirstFeature() as Feature; group is not null; group = group.GetNextFeature() as Feature)
{
    if (group.GetTypeName2() != "MateGroup")
        continue;
    for (var feature = group.GetFirstSubFeature() as Feature; feature is not null; feature = feature.GetNextSubFeature() as Feature)
        if (feature.GetTypeName2().StartsWith("Mate", StringComparison.Ordinal) &&
            feature.GetErrorCode2(out var warning) == 0 && !warning)
            healthyMates++;
}
if (healthyMates != 1)
    throw new InvalidOperationException("Exactly one healthy mate must appear in the assembly feature tree.");
ctx.SetResult(new { components = asm.GetComponentCount(false), mateStatus = status, healthyMates });
"""


def cleanup_subject(receipt):
    """Bind approval to one retained artifact and its exact live document token."""
    records = [item for key in ("artifacts", "retainedArtifacts")
               for item in receipt.get(key) or []]
    findings = [row for row in receipt.get("findings", []) if row.get("kind") == "artifactRetained"]
    refs = {item.get("artifactRef") for item in records} | {row.get("path") for row in findings}
    require(len(refs) == 1, receipt)
    reference = next(iter(refs))
    require(isinstance(reference, str) and re.fullmatch(r"artifact:[a-f0-9]{32}", reference), receipt)

    def is_document_ref(token):
        return isinstance(token, str) and re.fullmatch(r"document:[a-f0-9]{32}", token) is not None

    docs = [receipt.get("document"), *(item.get("document") for item in records)]
    structured = [doc["documentRef"] for doc in docs if isinstance(doc, dict) and "documentRef" in doc]
    structured.extend(item["documentRef"] for item in records if "documentRef" in item)
    require(all(is_document_ref(token) for token in structured), receipt)
    tokens = set(structured)
    for row in [*records, *findings]:
        words = (row.get("detail") or "").split()
        if words and is_document_ref(words[0]):
            tokens.add(words[0])
    require(len(tokens) == 1, receipt)
    return reference, next(iter(tokens))


def qualify(args, report):
    launcher = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    pending_change = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    instance = "e3assemblycreate" + uuid4().hex[:10]
    local = command([*POWERSHELL, "-Command", "[Environment]::GetFolderPath('LocalApplicationData')"])
    root = Path(command(["wslpath", "-u", local])) / f"SwAgentData-{instance}"
    report.update(instance=instance, dataRoot=str(root), pid=args.pid, expectedRevision=args.revision)

    with ExitStack() as stack:
        bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--test-jobs",
                        "--sw-pid", str(args.pid), "--test-allow", f"{args.pid}@{args.utc_start_ticks}",
                        "--test-commands", "--test-approve-writes"], stdin=PIPE)
        stack.callback(launcher["stop"], bridge, instance)
        sleep(1)
        _, tool = launcher["open_shim"](args, stack, instance, monotonic() + 35)
        deadline = monotonic() + 45
        while monotonic() < deadline:
            status = tool("sw_status", deadline=deadline)
            if status.get("state") == "ready" and status.get("connection") == "attached":
                break
            sleep(.5)
        else:
            raise TimeoutError("The worker did not attach.")
        report["status"] = status
        require(status["solidWorks"]["pid"] == args.pid and status["solidWorks"]["revision"] == args.revision, "The bridge attached to an unexpected SolidWorks generation.")
        route = status["writeCapabilities"]["isolatedAssemblyCreation"]
        require(route["state"] == "conditional" and route["approvalPolicy"] == "none", route)

        def inventory():
            result = tool("sw_query", code="OpenDocuments().ToArray()")
            require(result.get("ok"), result)
            return result["value"]

        def describe(document):
            reply = tool("sw_describe_document", target=document["documentRef"])
            require(reply.get("ok"), reply)
            return {key: reply[key] for key in document}

        def create(kind, code, purpose, *, targets=()):
            script = "try { " + code + ' } catch (Exception error) { ctx.Failed("fixture", error.Message); }'
            return tool("sw_run_snippet", code=script, purpose=purpose, effects="edits-open-document",
                        newDocument=kind, writeContract="agent-v1", recoveryPolicy="agent-managed", targets=list(targets),
                        requestKey=uuid4().hex, deadline=monotonic() + 85)

        def successful(label, kind, code, *, targets=()):
            receipt = report[label] = create(kind, code, label, targets=targets)
            require(receipt.get("ok") and receipt["document"]["path"] == "" and receipt["document"]["visible"]
                    and receipt["verification"] == dict(bystandersPreserved=True, noNativeSave=True), receipt)
            record = helpers["read_json"](root / "changes" / (receipt["changeId"] + ".json"))
            plan = record["approval"]["plan"]
            require(plan["requiresApproval"] is False and
                    all(stage["stage"] != "confirming" for stage in record["stages"]), record)
            return receipt

        def clean(label, kind, receipt):
            reference, document_ref = cleanup_subject(receipt)
            origin = receipt["changeId"]
            document = receipt.get("document")
            if not document or document.get("documentRef") != document_ref:
                document = tool("sw_describe_document", target=document_ref)
                require(document.get("ok") and document.get("documentRef") == document_ref, document)
            with ThreadPoolExecutor(max_workers=1) as pool:
                operation = pool.submit(tool, "sw_cleanup_change", changeId=origin, artifactRefs=[reference],
                                        deadline=monotonic() + 100)
                change = pending_change(root / "changes", operation, "sw_cleanup_change", args.pid)
                approval = [*POWERSHELL, "-File", windows(args.approval_helper), "-Instance", instance,
                            "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks),
                            "-ChangeId", change, "-Action", "Close", "-Destination", document["title"],
                            "-DocumentKind", kind, "-PriorChangeId", origin, "-PriorProof", reference, "-AsJson"]
                if args.allow_unavailable_input_desktop:
                    approval.append("-AllowUnavailableInputDesktop")
                try:
                    approved = json.loads(command(approval, timeout=35))
                    result = report[label] = operation.result(timeout=65)
                except BaseException:
                    stack.close()
                    raise
            require(result.get("ok") and result.get("outcome") == "success" and result["changeId"] == change
                    and result["planHash"] == approved["planHash"], result)
            require(len(result["artifacts"]) == 1 and result["artifacts"][0]["artifactRef"] == reference,
                    result)

        require(inventory() == [], "Start with an empty disposable SolidWorks process.")
        if args.no_op_only:
            empty = successful("emptyAssembly", "assembly", "ctx.SetResult(true);")
            require(not empty["document"]["dirty"], empty)
            clean("emptyAssemblyCleanup", "assembly", empty)
            report["finalDocuments"] = inventory()
            require(report["finalDocuments"] == [], "The no-op fixture left open documents.")
            return
        disk = {str(path): sha256(path.read_bytes()).hexdigest() for path in args.inputs}
        dirty_part = successful("dirtyPart", "part", SKETCH)
        dirty_assembly = successful("dirtyAssembly", "assembly", SKETCH)
        bystanders = [dirty_part["document"], dirty_assembly["document"]]
        before = report["beforeBystanders"] = [describe(item) for item in bystanders]
        require(all(item["dirty"] and item["visible"] for item in before), before)

        declined = report["untitledInput"] = create("assembly", "ctx.SetResult(false);", "Decline untitled input",
                                                   targets=[dirty_part["document"]["documentRef"]])
        require(not declined.get("ok") and declined.get("actDispatched") is False, declined)
        arrival = successful("assemblyCreate", "assembly", INSERT_MATE, targets=[windows(path) for path in args.inputs])
        require(arrival.get("result", {}).get("components") == 2
                and arrival["result"].get("healthyMates") == 1, arrival)
        visible = report["visibleAfterCreate"] = [doc["Title"] for doc in inventory() if doc["Visible"]]
        require(set(visible) == {item["title"] for item in [*bystanders, arrival["document"]]}, visible)
        require([describe(item) for item in bystanders] == before, "Assembly insertion changed a bystander.")
        clean("assemblyCleanup", "assembly", arrival)
        visible = report["visibleAfterCleanup"] = [doc["Title"] for doc in inventory() if doc["Visible"]]
        require(set(visible) == {item["title"] for item in bystanders}, visible)

        if args.reconciliation_cases:
            one_part = """
var paths = ctx.Params.GetFiles("targets");
if (((AssemblyDoc)ctx.Document!).AddComponent5(paths[0], 0, "", false, "", 0, 0, 0) is null)
    throw new InvalidOperationException("The first declared part did not insert.");
"""
            trigger = 'throw new InvalidOperationException("Deliberate assembly fixture failure.");'
            for label, snippet, expected_hidden in (("failureWithoutInsertion", trigger, 0),
                                                     ("failureAfterInsertion", one_part + trigger, 1)):
                failed = report[label] = create("assembly", snippet, label, targets=[windows(path) for path in args.inputs])
                require(not failed.get("ok") and failed.get("actDispatched") is True
                        and "Deliberate assembly fixture failure" in failed["error"]["message"], failed)
                loaded = [doc for doc in inventory() if doc["Path"]]
                require(len(loaded) == expected_hidden and all(not doc["Visible"] for doc in loaded), loaded)
                clean(label + "Cleanup", "assembly", failed)
                require(all(not doc["Path"] for doc in inventory()), "Failure cleanup retained a worker-owned input.")

        retained = report["failedPart"] = create("part", SKETCH + """
throw new InvalidOperationException("Deliberate acceptance failure after creating an owned sketch.");
""", "Fail creation with retained untitled part")
        require(not retained.get("ok") and retained.get("actDispatched") is True, retained)
        clean("failedPartCleanupBesideAssembly", "part", retained)
        report["afterBystanders"] = [describe(item) for item in bystanders]
        require(report["afterBystanders"] == before, "Cleanup changed a bystander.")
        require(all(sha256(Path(path).read_bytes()).hexdigest() == digest for path, digest in disk.items()),
                "Cleanup or assembly creation changed a saved component file.")
        report["savedInputHashes"] = disk
        clean("dirtyAssemblyTeardown", "assembly", dirty_assembly)
        clean("dirtyPartTeardown", "part", dirty_part)
        report["finalDocuments"] = inventory()
        require(report["finalDocuments"] == [], "The fixture left open documents.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Windows-local Debug app directory as a WSL path")
    parser.add_argument("pid", type=int, help="Disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int, help="Exact SolidWorks process generation")
    parser.add_argument("evidence", type=Path, help="New JSON report path")
    parser.add_argument("--revision", required=True)
    parser.add_argument("--inputs", nargs=2, type=Path, required=True, help="Two saved native part fixtures as WSL paths")
    parser.add_argument("--approval-helper", required=True, type=Path)
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true")
    parser.add_argument("--no-op-only", action="store_true", help="Qualify a clean empty assembly and its cleanup")
    parser.add_argument("--reconciliation-cases", action="store_true",
                        help="Also fail an assembly snippet before and after inserting a declared input")
    parser.add_argument("--disposable", required=True, action="store_true")
    args = parser.parse_args()
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The local approval helper must match the reviewed workspace version.")
    report = {"passed": False}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, report)
            report["passed"] = True
        except Exception as error:
            report["failure"] = str(error)
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")


if __name__ == "__main__":
    main()
