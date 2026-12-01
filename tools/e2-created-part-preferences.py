#!/usr/bin/env python3
"""Prove X3.4 through a Windows-installed Debug bridge and its shim, driven from WSL.

Use a dedicated empty SolidWorks process with its default part template available.
Cleanup confirmations belong to the disposable installation. The final deadline
case may leave its single clean untitled part for the operator to close.
"""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, ExitStack
import json
from math import isclose
from pathlib import Path
import re
from runpy import run_path
from subprocess import run
from time import monotonic, sleep
from uuid import uuid4


PREFERENCE = "swInputDimValOnCreate"
ENUM = f"swUserPreferenceToggle_e.{PREFERENCE}"
FLAGS = f"""new {{
    prompt = ctx.Sw.GetUserPreferenceToggle((int){ENUM}),
    batch = ctx.Sw.CommandInProgress
}}"""
SCOPED = f"""
using (Kit.Batch(ctx.Document!))
{{
    Kit.Prefs.With({ENUM}, SCOPED_PROMPT, () =>
    {{
        if (ctx.Sw.GetUserPreferenceToggle((int){ENUM}) != SCOPED_PROMPT || !ctx.Sw.CommandInProgress)
            throw new InvalidOperationException("Both X3.4 scopes must take effect before the callback.");
        CALLBACK
    }});
    if (ctx.Sw.GetUserPreferenceToggle((int){ENUM}) != INITIAL_PROMPT || !ctx.Sw.CommandInProgress)
        throw new InvalidOperationException("Disposing the preference scope must preserve the batch.");
}}
"""
DIMENSION = """
var sketchManager = model.SketchManager;
model.ClearSelection2(true);
var plane = (Feature?)model.FirstFeature();
while (plane is not null && plane.GetTypeName2() != "RefPlane")
    plane = (Feature?)plane.GetNextFeature();
if (plane is null || !plane.Select2(false, 0))
    throw new InvalidOperationException("The part template has no selectable reference plane.");
sketchManager.InsertSketch(true);
try
{
    var line = sketchManager.CreateLine(.010, .010, 0, .035, .010, 0);
    model.ClearSelection2(true);
    if (line is null || !line.Select4(false, null))
        throw new InvalidOperationException("Could not select the disposable sketch line.");
    if (model.AddDimension2(.020, .025, 0) is not DisplayDimension)
        throw new InvalidOperationException("AddDimension2 did not return a display dimension.");
}
finally
{
    model.ClearSelection2(true);
    sketchManager.InsertSketch(true);
}
"""
MEASURE = """
var sketch = (Feature?)model.FirstFeature();
while (sketch is not null && sketch.GetTypeName2() != "ProfileFeature")
    sketch = (Feature?)sketch.GetNextFeature();
if (sketch is null)
    throw new InvalidOperationException("The sketch is missing after batch disposal.");
var display = (DisplayDimension?)sketch.GetFirstDisplayDimension()
    ?? throw new InvalidOperationException("The sketch has no display dimension.");
if (sketch.GetNextDisplayDimension(display) is not null)
    throw new InvalidOperationException("Expected exactly one display dimension.");
var dimension = (Dimension?)display.GetDimension2(0)
    ?? throw new InvalidOperationException("The display dimension has no system value.");
ctx.SetResult(new { metres = dimension.SystemValue, count = 1, state = FLAGS });
""".replace("FLAGS", FLAGS)
THROWN = "X34 intentional callback failure"


def scoped(callback, initial_prompt, scoped_prompt):
    return (SCOPED.replace("CALLBACK", callback)
            .replace("INITIAL_PROMPT", str(initial_prompt).lower())
            .replace("SCOPED_PROMPT", str(scoped_prompt).lower()))


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


@contextmanager
def follow_through(action, evidence, label):
    failure = None
    try:
        yield
    except BaseException as error:
        failure = error
        evidence[label + "PrimaryError"] = repr(error)
        raise
    finally:
        try:
            action()
        except Exception as error:
            evidence[label + "FinalizationError"] = repr(error)
            if failure is None:
                raise
            failure.add_note(f"{label} also failed during finalization: {error!r}")


def owned_artifact_refs(receipt):
    artifacts = receipt.get("artifacts") or receipt.get("retainedArtifacts", [])
    return list(dict.fromkeys(item["artifactRef"] for item in artifacts
                              if item["artifactRef"].startswith("artifact:")))


def command(args):
    return run(args, capture_output=True, text=True, check=True, timeout=25).stdout.strip()


def log_matches(data, component, pattern):
    for path in sorted((data / "logs").glob(f"{component}-*.log")):
        for line in path.read_text(encoding="utf-8").splitlines():
            if match := re.search(pattern, line):
                yield match


def journal_entries(data, pid):
    path = data / "journal" / "user.json"
    if not path.is_file():
        return []
    content = json.loads(path.read_text(encoding="utf-8"))
    return [entry for section in content["instances"] if section["swPid"] == pid for entry in section["entries"]]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Isolated Windows installation's app directory as a WSL path")
    parser.add_argument("pid", type=int, help="Dedicated SolidWorks Windows PID")
    parser.add_argument("utc_start_ticks", type=int, help="Dedicated SolidWorks process start time in .NET UTC ticks")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--approval-helper", type=Path, required=True,
                        help="Windows-side copy of the reviewed helper, supplied as a WSL path")
    parser.add_argument("--shim-exe", type=Path, help="Installed Windows shim executable as a WSL path")
    parser.add_argument("--revision-major", choices=("32", "33", "34"), default="34")
    args = parser.parse_args()
    if args.shim_exe is None:
        args.shim_exe = args.app / "SwAgent.Shim.exe"
    args.tray = True

    scripts = Path(__file__).resolve().parent
    require(args.approval_helper.read_bytes() == (scripts / "approve-dev-write.ps1").read_bytes(),
            "The Windows-side approval helper differs from the reviewed workspace script.")
    connect = run_path(str(scripts / "e2-holdoff-probe.py"))["connect"]
    read_pending = run_path(str(scripts / "e2-dev-write-approval.py"))["read_pending"]
    powershell = ["powershell.exe", "-NoProfile", "-NonInteractive"]
    helper = command(["wslpath", "-w", str(args.approval_helper)])
    local = command([*powershell, "-Command", "[Environment]::GetFolderPath('LocalApplicationData')"])
    instance = "e2x34" + uuid4().hex[:12]
    data = Path(command(["wslpath", "-u", local])) / f"SwAgentData-{instance}"
    evidence = {"instance": instance, "pid": args.pid, "passed": False}
    try:
        with ExitStack() as stack:
            tool = connect(args, stack, instance=instance, bridge_options=("--test-commands", "--test-approve-writes"),
                           revision_major=args.revision_major)

            def store(label, result):
                evidence[label] = result
                return result

            def flags(label, expected=None):
                result = store(label, tool("test_job", what="readCreatedPartFlags"))
                require(result.get("ok"), result)
                observed = {key: result["value"][key] for key in ("prompt", "batch")}
                require(expected is None or observed == expected, result)
                return observed

            def inventory(label):
                result = store(label, tool("sw_query", code="OpenDocuments()"))
                require(result.get("ok"), result)
                return result["value"]

            def create(label, code, preferences=None, deadline_seconds=70):
                params = {} if preferences is None else {"preferences": preferences}
                return store(label, tool("sw_run_snippet", code=code, params=params, newDocument="part",
                                         effects="edits-open-document", writeContract="agent-v1",
                                         recoveryPolicy="agent-managed", requestKey=uuid4().hex,
                                         timeoutMinutes=1, purpose=f"Disposable X3.4 acceptance {label}",
                                         deadline=monotonic() + deadline_seconds))

            def cleanup(label, prior):
                documents = inventory(label + "Before")
                if not documents:
                    return
                refs = owned_artifact_refs(prior)
                if (len(refs) != 1 or not prior.get("changeId") or len(documents) != 1
                        or not documents[0]["Visible"] or documents[0]["Path"]):
                    store(label + "Retained", documents)
                    raise RuntimeError("The surviving fixture has no unique, safe cleanup receipt.")
                title = documents[0]["Title"]
                with ThreadPoolExecutor(max_workers=1) as pool:
                    pending = pool.submit(tool, "sw_cleanup_change", changeId=prior["changeId"], artifactRefs=refs,
                                          deadline=monotonic() + 90)
                    try:
                        change = read_pending(data / "changes", pending, "sw_cleanup_change", args.pid)
                        approval = store(label + "Approval", json.loads(command([
                            *powershell, "-File", helper, "-Instance", instance,
                            "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks),
                            "-ChangeId", change, "-Action", "Close", "-Destination", title, "-DocumentKind", "part",
                            "-PriorChangeId", prior["changeId"], "-PriorProof", refs[0], "-AsJson"])))
                        result = store(label, pending.result(timeout=70))
                        require(result.get("ok") and result.get("planHash") == approval["planHash"], result)
                    except Exception:
                        store(label + "Retained", documents)
                        raise
                remaining = inventory(label + "After")
                if remaining:
                    store(label + "Retained", remaining)
                    raise RuntimeError("Cleanup left the disposable study open.")

            status = store("initialStatus", tool("sw_status"))
            capability = status["writeCapabilities"]["isolatedPartCreation"]
            require(PREFERENCE in capability["preferences"] and capability.get("batch") is True, status)
            baseline = flags("initialFlags")
            prompt = baseline["prompt"]
            require(type(prompt) is bool and baseline["batch"] is False, "Expected no command in progress.")
            require(inventory("initialInventory") == [], "Use a dedicated SolidWorks process without open documents.")

            def fixture(label):
                return follow_through(lambda: cleanup(label + "Cleanup", evidence.get(label, {})), evidence, label)

            with fixture("unlisted"):
                rejected = create("unlisted", 'throw new Exception("Unlisted declaration reached act.");', ["swStepAP"])
                require(not rejected.get("ok") and rejected.get("error", {}).get("code") == "invalid_argument", rejected)
                require(inventory("afterUnlisted") == [], "Unlisted declaration opened a document.")

            with fixture("undeclared"):
                undeclared = create("undeclared", f'Kit.Prefs.With({ENUM}, false, () => throw new Exception("Unexpected callback"));')
                require(not undeclared.get("ok") and "does not grant changes to application preferences" in json.dumps(undeclared)
                        and "Unexpected callback" not in json.dumps(undeclared.get("error")), undeclared)
                flags("afterUndeclaredFlags", baseline)

            with fixture("outsideGrant"):
                outside = create("outsideGrant",
                                 'Kit.Prefs.With(swUserPreferenceToggle_e.swAlwaysUseDefaultTemplates, false, '
                                 '() => throw new Exception("Unexpected callback"));',
                                 [PREFERENCE])
                require(not outside.get("ok") and "outside the approved isolated part creation scope" in json.dumps(outside)
                        and "Unexpected callback" not in json.dumps(outside.get("error")), outside)
                flags("afterOutsideGrantFlags", baseline)

            with fixture("dimension"):
                geometry = ("var model = ctx.Document ?? throw new InvalidOperationException();\n"
                            + scoped(DIMENSION, prompt, False) + MEASURE)
                started = monotonic()
                success = create("dimension", geometry, [PREFERENCE])
                elapsed = store("dimensionSeconds", monotonic() - started)
                require(elapsed < 45, f"Dimension job took {elapsed:.1f} seconds.")
                require(success.get("ok") and success["result"]["count"] == 1
                        and isclose(success["result"]["metres"], .025, abs_tol=1e-8)
                        and success["result"]["state"] == baseline, success)
                dimension_status = store("afterDimensionStatus", tool("sw_status"))
                require(not {"dialog", "userDialog"}.intersection(dimension_status), dimension_status)
                flags("afterDimensionFlags", baseline)

            with fixture("thrown"):
                thrown = create("thrown", scoped(f'throw new InvalidOperationException("{THROWN}");', prompt, not prompt),
                                [PREFERENCE])
                require(not thrown.get("ok") and THROWN in json.dumps(thrown.get("error")), thrown)
                flags("afterThrowFlags", baseline)
                require(journal_entries(data, args.pid) == [], "The callback left a replay obligation.")

            # The product's worker deadline is the fault injector. Hold the callback
            # after both values were read back, without entering a native modal.
            marker = "X34 entered both scopes " + uuid4().hex
            callback = f'ctx.Log("{marker}"); System.Threading.Thread.Sleep(100_000);'

            def verify_replay():
                limit = monotonic() + 40
                while monotonic() < limit:
                    entries = store("afterReplayJournal", journal_entries(data, args.pid))
                    replay = store("afterReplayStatus", tool("sw_status", deadline=limit))
                    if (replay.get("state") == "ready" and replay.get("solidWorks", {}).get("pid") == args.pid
                            and not replay.get("running") and not entries):
                        break
                    sleep(.5)
                else:
                    raise TimeoutError("The replacement worker did not replay and attach.")
                flags("afterReplayFlags", baseline)
                leftovers = inventory("afterReplayInventory")
                prior = evidence.get("lostWorker", {})
                if leftovers and prior.get("ok") and len(owned_artifact_refs(prior)) == 1:
                    cleanup("lostWorkerUnexpectedSuccessCleanup", prior)
                    leftovers = inventory("afterReplayCleanup")
                if leftovers:
                    store("lostWorkerRetained", leftovers)
                require(len(leftovers) <= 1 and all(item["Visible"] and not item["Path"] and not item["Dirty"]
                                                    for item in leftovers), leftovers)

            with follow_through(verify_replay, evidence, "lostWorker"):
                with ThreadPoolExecutor(max_workers=1) as pool:
                    pending = pool.submit(create, "lostWorker", scoped(callback, prompt, not prompt), [PREFERENCE], 105)
                    limit = monotonic() + 35
                    witnesses = []
                    while monotonic() < limit and not pending.done():
                        witnesses = list(log_matches(data, "worker", rf"\[(\d+)\] script.progress (j_[A-Z0-9]+) {marker}$"))
                        if witnesses:
                            break
                        sleep(.2)
                    require(len(witnesses) == 1, "The worker did not report entering the X3.4 scopes.")
                    worker, job = witnesses[0].groups()
                    evidence["liveScopeWitness"] = {"workerPid": int(worker), "jobId": job, "marker": marker}
                    entries = store("journalBeforeKill", journal_entries(data, args.pid))
                    require(len(entries) == 2
                            and any(e["kind"] == "commandInProgress" and e["old"] is False for e in entries)
                            and any(e["kind"] == "preference" and e["preference"] == 10 and e["old"] is prompt for e in entries),
                            entries)
                    lost = pending.result(timeout=90)
                require(not lost.get("ok"), lost)
                kills = [item[0] for item in log_matches(data, "bridge", rf"worker.deadlineKill pid={worker} job={job}$")]
                require(len(kills) == 1, "The bridge did not kill the worker that entered both scopes.")
                evidence["deadlineKill"] = kills[0]
            evidence["passed"] = True
    finally:
        args.evidence.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
