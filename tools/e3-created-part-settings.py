#!/usr/bin/env python3
"""Qualify the isolated part settings scopes through a pinned Debug bridge and its installed shim."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, contextmanager
from hashlib import sha256
import json
import os
from pathlib import Path
import re
from runpy import run_path
from subprocess import PIPE, Popen, run
from time import monotonic, sleep
from uuid import uuid4


TOOLS = Path(__file__).resolve().parent
POWERSHELL = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass"]
PREFERENCE = "swInputDimValOnCreate"
PREFERENCE_ID = f"(int)swUserPreferenceToggle_e.{PREFERENCE}"
PREFS_ONLY = f"""
Kit.Prefs.With(swUserPreferenceToggle_e.{PREFERENCE}, false, () => {{
    ctx.SetResult(ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID}));
}});
"""
UNSUPPORTED_TOGGLE = """
Kit.Prefs.With(swUserPreferenceToggle_e.swSketchAutomaticRelations, false, () => ctx.SetResult(true));
"""
DIMENSION_SKETCH = f"""
var doc = ctx.Document;
var commandBefore = ctx.Sw.CommandInProgress;
var preferenceBefore = ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID});
var preferenceInverse = preferenceBefore;
Kit.Prefs.With(swUserPreferenceToggle_e.{PREFERENCE}, !preferenceBefore, () => {{
    preferenceInverse = ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID});
}});
var preferenceBetween = ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID});
bool commandInside = false, preferenceInside = true;
double dimensionMetres = 0;
using (Kit.Batch(doc))
{{
    commandInside = ctx.Sw.CommandInProgress;
    Kit.Prefs.With(swUserPreferenceToggle_e.{PREFERENCE}, false, () => {{
        preferenceInside = ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID});
        if (preferenceInside || !commandInside)
            throw new InvalidOperationException("The requested scopes did not take effect.");
        var plane = (Feature)((PartDoc)doc).FeatureByName("Front Plane");
        if (plane == null || !plane.Select2(false, 0))
            throw new InvalidOperationException("The default part template must have Front Plane.");
        var sketch = doc.SketchManager;
        sketch.InsertSketch(true);
        var line = sketch.CreateLine(.01, .01, 0, .04, .01, 0);
        if (line == null || !line.Select4(false, null))
            throw new InvalidOperationException("Could not select the sketch line.");
        var display = (DisplayDimension)doc.AddDimension2(.025, .02, 0);
        if (display == null)
            throw new InvalidOperationException("AddDimension2 did not return a dimension.");
        dimensionMetres = ((Dimension)display.GetDimension2(0)).SystemValue;
        doc.ClearSelection2(true);
        sketch.InsertSketch(true);
    }});
}}
ctx.SetResult(new {{ commandBefore, commandInside, preferenceBefore, preferenceInverse,
    preferenceBetween, preferenceInside, dimensionMetres,
    commandAfter = ctx.Sw.CommandInProgress, preferenceAfter = ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID}) }});
"""


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def command(argv, timeout=15):
    result = run(argv, capture_output=True, text=True, timeout=timeout)
    require(result.returncode == 0, f"Command failed: {result.stdout} {result.stderr}")
    return result.stdout.strip()


def windows(path):
    return command(["wslpath", "-w", str(path.resolve())])


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def journal_entries(root, pid):
    journal = root / "journal" / "user.json"
    if not journal.exists():
        return []
    instances = read_json(journal)["instances"]
    require(all(item["swPid"] == pid for item in instances), "The isolated journal names another CAD process.")
    return [entry for instance in instances for entry in instance["entries"]]


def kill_worker(args, checkpoint, bridge, instance):
    worker_pid, worker_ticks = checkpoint[:2]
    bridge_pid = bridge["pid"]
    bridge_start = bridge["start"].replace("'", "''")
    require(worker_pid.isdecimal() and worker_ticks.isdecimal() and int(worker_pid) not in (args.pid, bridge_pid),
            "The scope checkpoint did not identify a worker process.")
    worker_path = windows(args.app / "worker" / "SwAgent.Host.exe").replace("'", "''")
    bridge_path = windows(args.app / "SwAgent.Bridge.exe").replace("'", "''")
    # Open the exact process handle before checking its generation and ancestry.
    script = rf"""
    $ErrorActionPreference = 'Stop'
    $bridge = Get-Process -Id {bridge_pid}
    [void]$bridge.Handle
    $bridgeStart = [DateTimeOffset]::Parse('{bridge_start}').UtcDateTime.Ticks
    $listener = Get-CimInstance Win32_Process -Filter 'ProcessId={bridge_pid}'
    if (!$listener -or $bridge.StartTime.ToUniversalTime().Ticks -ne $bridgeStart -or
            $bridge.Path -ne '{bridge_path}' -or $listener.CommandLine -notmatch '(?:^|\s)--instance\s+"?{instance}"?(?:\s|$)') {{
        throw 'The bridge process does not match the isolated instance and generation.'
    }}
    $worker = Get-Process -Id {int(worker_pid)}
    [void]$worker.Handle
    if ($worker.StartTime.ToUniversalTime().Ticks -ne {int(worker_ticks)} -or $worker.Path -ne '{worker_path}') {{
        throw 'The checkpoint worker does not match the exact installed generation.'
    }}
    $cad = Get-Process -Id {args.pid}
    if ($cad.StartTime.ToUniversalTime().Ticks -ne {args.utc_start_ticks} -or $cad.ProcessName -ne 'SLDWORKS') {{
        throw 'The disposable SolidWorks generation changed.'
    }}
    $child = Get-CimInstance Win32_Process -Filter 'ProcessId={int(worker_pid)}'
    if (!$child) {{ throw 'No process ancestry was found for the exact worker.' }}
    $parent = Get-CimInstance Win32_Process -Filter "ProcessId=$($child.ParentProcessId)"
    if (!$parent -or ($parent.ProcessId -ne {bridge_pid} -and
            ($parent.ParentProcessId -ne {bridge_pid} -or $parent.ExecutablePath -ne '{worker_path}'))) {{
        throw 'The checkpoint worker is outside the isolated bridge process tree.'
    }}
    $worker.Kill()
    if (!$worker.WaitForExit(10000)) {{ throw 'The exact worker did not exit.' }}
    """
    command([*POWERSHELL, "-Command", script], timeout=20)
    return dict(pid=int(worker_pid), startTicks=worker_ticks, bridgePid=bridge_pid, bridgeStarted=bridge["start"])


@contextmanager
def dimension_prompt_fixture(tool, read_settings, report, root, args):
    original = report["fixtureOriginalSettings"] = read_settings()
    require(original["command"] is False, "Start with CommandInProgress false.")

    def set_prompt(enabled):
        reply = tool("test_job", what="setDimensionFixturePreference", args={"value": enabled}, timeoutSeconds=15)
        require(reply.get("ok") and reply["value"]["now"] is enabled, reply)

    marker = root / "dimension-prompt-fixture.json"
    if not original["preference"]:
        report["fixturePreferenceRestoreMarker"] = str(marker)
        with marker.open("x", encoding="utf-8") as output:
            json.dump({"version": 1, "pid": args.pid, "startTicks": str(args.utc_start_ticks),
                       "revision": args.revision, "preferenceId": original["preferenceId"],
                       "original": original["preference"]}, output)
            output.flush()
            os.fsync(output.fileno())

    try:
        if not original["preference"]:
            set_prompt(True)
        seeded = report["initialSettings"] = read_settings()
        require(seeded == {**original, "preference": True}, seeded)
        yield seeded
    finally:
        set_prompt(original["preference"])
        report["fixtureRestoredSettings"] = read_settings()
        require(report["fixtureRestoredSettings"] == original, report["fixtureRestoredSettings"])
        if not original["preference"]:
            marker.unlink()


def replay(args, root, report, bridge, ready, read_settings, inventory, edit, original, saved=None, *, route=None, verify_inventory=None):
    report["phase"] = "worker interruption checkpoint"
    checkpoint = root / "created-part-settings.checkpoint"
    temporary_preference = not original["preference"]
    code = f"""
using (Kit.Batch(ctx.Document))
{{
    Kit.Prefs.With(swUserPreferenceToggle_e.{PREFERENCE}, {str(temporary_preference).lower()}, () => {{
        var path = {json.dumps(windows(checkpoint))};
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        System.IO.File.WriteAllLines(path + ".tmp", new[]
        {{
            process.Id.ToString(), process.StartTime.ToUniversalTime().Ticks.ToString(),
            ctx.Document.GetTitle(), ctx.Sw.CommandInProgress.ToString(),
            ctx.Sw.GetUserPreferenceToggle({PREFERENCE_ID}).ToString()
        }});
        System.IO.File.Move(path + ".tmp", path);
        System.Threading.Thread.Sleep(60000);
    }});
}}
"""
    request_key = uuid4().hex
    with ThreadPoolExecutor(max_workers=1) as pool:
        pending = pool.submit(edit, code, "Hold both journaled scopes for exact worker interruption",
                              preferences=[PREFERENCE], request_key=request_key, deadline=monotonic() + 110)
        # A cold assembly checkpoint can take longer than a part-only write.
        stop = monotonic() + 75
        while not checkpoint.exists() and not pending.done() and monotonic() < stop:
            sleep(.1)
        if pending.done():
            report["interruptionCall"] = pending.result()
            raise RuntimeError("The edit finished before its in-scope checkpoint.")
        require(checkpoint.is_file() and bridge.poll() is None, "The in-scope checkpoint did not appear.")
        observed = checkpoint.read_text(encoding="utf-8").splitlines()
        require(len(observed) == 5 and observed[2] and observed[3:] == ["True", str(temporary_preference)],
                f"The checkpoint did not measure both changed settings: {observed}")
        report["interruptionCheckpoint"] = observed
        entries = report["interruptionJournal"] = journal_entries(root, args.pid)
        require(any(entry["kind"] == "preference" and entry["preference"] == original["preferenceId"]
                    and entry["old"] is original["preference"] for entry in entries)
                and any(entry["kind"] == "commandInProgress" and entry["old"] is False for entry in entries),
                f"The two live settings did not have durable prior values: {entries}")
        records = [read_json(path) for path in (root / "changes").glob("c_*.json")]
        acting = [record for record in records if record["stages"][-1]["stage"] == "acting"]
        require(len(acting) == 1, "Expected one isolated change in its acting stage.")
        record = acting[0]
        plan = record["approval"]["plan"]
        require(record["tool"] == "sw_run_snippet" and record["instance"]["pid"] == args.pid
                and plan["route"] == (route or ("live-edit" if saved else "isolated-part-creation"))
                and (saved is None or plan["document"]["path"].casefold() == windows(saved).casefold())
                and plan["requiresApproval"] is False
                and plan["request"]["params"]["preferences"] == [PREFERENCE],
                f"The active plan did not bind the claimed setting: {plan}")
        report["interruptedChangeId"] = record["id"]
        status = read_json(root / "status.json")
        require(status["solidWorks"]["pid"] == args.pid and status["solidWorks"]["revision"] == args.revision,
                "The isolated bridge status no longer names the qualified SolidWorks process.")
        report["phase"] = "exact worker interruption"
        report["interruptedWorker"] = kill_worker(args, observed, status["bridge"], report["instance"])
        interrupted = report["interruptionCall"] = pending.result(timeout=75)
    report["phase"] = "replacement worker replay"
    require(interrupted.get("changeId") == record["id"] and interrupted.get("actDispatched") is True
            and not interrupted.get("ok") and interrupted.get("requestedWriteCompleted") is False,
            f"The interrupted mutation was not reported as incomplete: {interrupted}")
    report["recoveredAttachment"] = ready()
    require(bridge.poll() is None and read_json(root / "status.json")["bridge"] == status["bridge"],
            "Recovery must happen under the original bridge.")
    require(journal_entries(root, args.pid) == [], "The replacement worker left outstanding journal entries.")
    report["recoveredSettings"] = read_settings()
    require(report["recoveredSettings"] == original and journal_entries(root, args.pid) == [],
            "Worker recovery did not restore both application settings and clear their journal.")
    worker_log = "\n".join(path.read_text(encoding="utf-8-sig") for path in (root / "logs").glob("worker-*.log"))
    report["replayEvents"] = [line for line in worker_log.splitlines()
                              if "replay.commandInProgress" in line or "replay.preference" in line]
    restored_events = [re.search(r"\[(\d+)\] (replay\.\w+) (.+)", line) for line in report["replayEvents"]]
    restored_command = {int(match[1]) for match in restored_events if match
                        and match[2] == "replay.commandInProgress" and match[3] == "set back to False"}
    restored_value = str(original["preference"]).lower()
    restored_preference = {int(match[1]) for match in restored_events if match and match[2] == "replay.preference"
                           and match[3] == f"Toggle preference {original['preferenceId']} set back to {restored_value}"}
    replacement = restored_command & restored_preference
    require(len(replacement) == 1 and int(observed[0]) not in replacement,
            f"Expected explicit recovery replay events: {report['replayEvents']}")
    report["replayedByWorkerPid"] = replacement.pop()
    remaining = report["inventoryAfterInterruption"] = inventory()
    if verify_inventory is not None:
        verify_inventory(remaining, observed[2])
    elif saved:
        require(len(remaining) == 1 and remaining[0]["Title"] == observed[2] and remaining[0]["Visible"]
                and remaining[0]["Path"].casefold() == windows(saved).casefold() and not remaining[0]["Dirty"],
                f"Recovery did not preserve the sole saved fixture: {remaining}")
    else:
        require(len(remaining) <= 1 and all(doc["Title"] == observed[2] and not doc["Path"] and doc["Visible"]
                                            for doc in remaining),
                f"Recovery left an unexpected open document: {remaining}")
    report["retainedDisposablePart"] = observed[2] if remaining else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Windows-local Debug app directory as a WSL path")
    parser.add_argument("pid", type=int, help="Disposable SolidWorks PID")
    parser.add_argument("utc_start_ticks", type=int, help="Exact SolidWorks process generation")
    parser.add_argument("evidence", type=Path, help="New JSON report path")
    parser.add_argument("--revision", required=True, help="Exact SolidWorks revision expected")
    parser.add_argument("--approval-helper", required=True, type=Path,
                        help="Reviewed approve-dev-write.ps1 copied to Windows-local storage as a WSL path")
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true")
    parser.add_argument("--disposable", action="store_true", required=True,
                        help="Confirm that the exact pinned, empty SolidWorks process is disposable")
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--live-part", action="store_true",
                       help="Measure the scopes on an already open part and interrupt a subsequent live edit")
    modes.add_argument("--baseline", action="store_true",
                        help="Reproduce the original grant refusal without sketching or killing a worker")
    args = parser.parse_args()
    args.app = args.app.resolve()
    require(args.pid > 0 and args.utc_start_ticks > 0, "A positive PID and UTC generation are required.")
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The Windows-side approval helper must match the reviewed workspace copy.")
    helper = windows(args.approval_helper)
    local = command([*POWERSHELL, "-Command", "[Environment]::GetFolderPath('LocalApplicationData')"])
    instance = "e3partsettings" + uuid4().hex[:12]
    root = Path(command(["wslpath", "-u", local])) / f"SwAgentData-{instance}"
    report = dict(instance=instance, dataRoot=str(root), revision=args.revision, pid=args.pid,
                  startTicks=str(args.utc_start_ticks),
                  mode="baseline" if args.baseline else "live-part" if args.live_part else "acceptance",
                  phase="attach and inspect pinned fixture", passed=False)
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            qualify(args, root, helper, report)
            report["phase"] = "complete"
            report["passed"] = True
        except Exception as error:
            report["failure"] = str(error)
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")


def read_preference_id(args):
    return int(command([*POWERSHELL, "-Command", f"""
        $ErrorActionPreference = 'Stop'
        $cad = Get-Process -Id {args.pid}
        if ($cad.StartTime.ToUniversalTime().Ticks -ne {args.utc_start_ticks} -or $cad.ProcessName -ne 'SLDWORKS') {{
            throw 'The disposable SolidWorks generation changed.'
        }}
        $dll = Join-Path (Split-Path $cad.Path) 'SolidWorks.Interop.swconst.dll'
        $enum = [Reflection.Assembly]::LoadFrom($dll).GetType('SolidWorks.Interop.swconst.swUserPreferenceToggle_e', $true)
        $enum.GetField('{PREFERENCE}').GetRawConstantValue()
        """]))


def qualify(args, root, helper, report):
    launcher = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    pending_change = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    instance = report["instance"]
    preference_id = read_preference_id(args)

    with ExitStack() as stack:
        bridge = Popen([args.app / "SwAgent.Bridge.exe", "--instance", instance, "--test-jobs",
                        "--sw-pid", str(args.pid), "--test-allow", f"{args.pid}@{args.utc_start_ticks}",
                        "--test-commands", "--test-approve-writes"], stdin=PIPE)
        stack.callback(launcher["stop"], bridge, instance)
        sleep(1)
        deadline = monotonic() + 35
        _, tool = launcher["open_shim"](args, stack, instance, deadline)

        def ready():
            deadline = monotonic() + 45
            while monotonic() < deadline:
                status = tool("sw_status", deadline=deadline)
                sw = status.get("solidWorks", {})
                if status.get("state") == "ready" and status.get("connection") == "attached":
                    require(sw.get("pid") == args.pid and sw.get("revision") == args.revision,
                            f"Unexpected SolidWorks attachment: {sw}")
                    return sw
                sleep(.5)
            raise TimeoutError("The worker did not attach to the exact SolidWorks process.")

        def read_settings():
            # The Debug probes return the live values they read before their own temporary,
            # journaled zero-hold scopes. This works even with no open target for a read snippet.
            preference = tool("test_job", what="setPreference",
                              args=dict(kind="toggle", id=preference_id, value=True, holdMs=0), timeoutSeconds=15)
            require(preference.get("ok") and preference["value"]["old"] is preference["value"]["now"], preference)
            command_state = tool("test_job", what="setCommandInProgress", args={"holdMs": 0}, timeoutSeconds=15)
            require(command_state.get("ok"), command_state)
            return dict(preference=preference["value"]["old"], preferenceId=preference_id,
                        command=command_state["value"]["old"])

        def inventory():
            result = tool("sw_query", code="OpenDocuments()")
            require(result.get("ok"), result)
            return result["value"]

        def create(code, purpose, *, preferences=None, request_key=None, deadline=None):
            parameters = {} if preferences is None else dict(preferences=preferences)
            return tool("sw_run_snippet", code=code, purpose=purpose, effects="edits-open-document",
                        newDocument="part", writeContract="agent-v1", recoveryPolicy="agent-managed",
                        params=parameters, requestKey=request_key or uuid4().hex, deadline=deadline)

        def clean(label, receipt):
            windows_open = inventory()
            if not windows_open:
                return
            artifacts = receipt.get("artifacts") or receipt.get("retainedArtifacts") or []
            refs = [item["artifactRef"] for item in artifacts if item.get("artifactRef", "").startswith("artifact:")]
            require(len(windows_open) == len(refs) == 1 and not windows_open[0]["Path"] and windows_open[0]["Visible"],
                    f"The exact owned fixture cannot be cleaned safely: {windows_open}, {receipt}")
            original = receipt["changeId"]
            with ThreadPoolExecutor(max_workers=1) as pool:
                operation = pool.submit(tool, "sw_cleanup_change", changeId=original, artifactRefs=refs,
                                        deadline=monotonic() + 100)
                try:
                    change = pending_change(root / "changes", operation, "sw_cleanup_change", args.pid)
                    approval = [*POWERSHELL, "-File", helper, "-Instance", instance,
                                "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks),
                                "-ChangeId", change, "-Action", "Close", "-Destination", windows_open[0]["Title"],
                                "-DocumentKind", "part", "-PriorChangeId", original, "-PriorProof", refs[0], "-AsJson"]
                    if args.allow_unavailable_input_desktop:
                        approval.append("-AllowUnavailableInputDesktop")
                    approved = json.loads(command(approval, timeout=35))
                    result = report[label] = operation.result(timeout=65)
                    require(result.get("ok") and result.get("outcome") == "success"
                            and result.get("changeId") == change and result.get("planHash") == approved["planHash"], result)
                except BaseException:
                    stack.close()
                    raise
            require(inventory() == [], "Exact cleanup left an unexpected model open.")

        report["attachment"] = ready()
        require(inventory() == [], "Start with an empty disposable SolidWorks process.")
        original = report["initialSettings"] = read_settings()
        if args.baseline:
            report["phase"] = "original preference refusal"
            refusal = report["baselineRefusal"] = create(PREFS_ONLY, "Reproduce the missing isolated preference grant",
                                                           preferences=[PREFERENCE])
            try:
                require(refusal.get("actDispatched") is True and not refusal.get("ok")
                        and "the route does not grant changes to application preferences" in
                        json.dumps(refusal.get("error")).lower(), refusal)
            finally:
                clean("baselineCleanup", refusal)
            require(read_settings() == original, "The baseline changed a setting.")
            return
        original = stack.enter_context(dimension_prompt_fixture(tool, read_settings, report, root, args))

        if args.live_part:
            report["phase"] = "live part dimension and settings"
            output = Path("/mnt/c/SwAgentSpikes") / (instance + "-output")
            output.mkdir(exist_ok=False)
            saved = output / "live-part-settings.sldprt"
            blank = report["blank"] = create("ctx.SetResult(true);", "Create the sole disposable live target")

            def reconcile_fixture():
                if "savedSha256" in report:
                    return
                try:
                    observed = report["lastKnownInventory"] = inventory()
                    if len(observed) == 1 and observed[0].get("Path") and saved.is_file() and (
                            observed[0]["Path"].casefold() == windows(saved).casefold()):
                        report["savedFixture"] = windows(saved)
                    elif len(observed) == 1 and not observed[0].get("Path"):
                        clean("liveFixtureCleanup", blank)
                except Exception as error:
                    report["fixtureReconciliationError"] = str(error)

            stack.callback(reconcile_fixture)
            docs = inventory()
            require(blank.get("ok") and len(docs) == 1 and docs[0]["Visible"] and not docs[0]["Path"], docs)
            title = docs[0]["Title"]

            def edit(code, purpose, *, preferences, request_key=None, deadline=None):
                return tool("sw_run_snippet", code=code, purpose=purpose, effects="edits-open-document",
                            targets=[target], writeContract="agent-v1", recoveryPolicy="agent-managed",
                            params=dict(preferences=preferences), requestKey=request_key or uuid4().hex,
                            deadline=deadline)

            target = "doc:" + title
            dimensioned = report["dimensioned"] = edit(DIMENSION_SKETCH, "Dimension a line on the open target",
                                                        preferences=[PREFERENCE])
            require(dimensioned.get("ok") and dimensioned.get("outcome") == "success", dimensioned)
            check_dimension(dimensioned["result"], original)
            plan = read_json(root / "changes" / (dimensioned["changeId"] + ".json"))["approval"]["plan"]
            require(plan["route"] == "live-edit" and plan["document"]["title"] == title, plan)
            require(read_settings() == original and journal_entries(root, args.pid) == [], "Live settings changed.")

            report["phase"] = "first save of the measured fixture"
            with ThreadPoolExecutor(max_workers=1) as pool:
                operation = pool.submit(tool, "sw_run_snippet", code=run_path(str(TOOLS / "e2-agent-flows.py"))["FIRST_SAVE"],
                    purpose="Save the dimensioned disposable part", effects="writes-new-files", targets=[target],
                    outputFolder=windows(output), params=dict(fileName=saved.name), writeContract="agent-v1",
                    recoveryPolicy="agent-managed", requestKey=uuid4().hex, deadline=monotonic() + 75)
                change = pending_change(root / "changes", operation, "sw_run_snippet", args.pid)
                approval = [*POWERSHELL, "-File", helper, "-Instance", instance, "-SolidWorksProcessId", str(args.pid),
                            "-SolidWorksStartTicks", str(args.utc_start_ticks), "-ChangeId", change, "-Action", "Save",
                            "-Destination", windows(saved), "-AsJson"]
                if args.allow_unavailable_input_desktop:
                    approval.append("-AllowUnavailableInputDesktop")
                approved = json.loads(command(approval, timeout=35))
                result = report["firstSave"] = operation.result(timeout=65)
                require(result.get("ok") and result.get("changeId") == change
                        and result.get("planHash") == approved["planHash"] and saved.is_file(), result)
            target = windows(saved)
            report["savedFixture"] = target
            before = sha256(saved.read_bytes()).hexdigest()
            replay(args, root, report, bridge, ready, read_settings, inventory, edit, original, saved)
            require(before == sha256(saved.read_bytes()).hexdigest(), "The interrupted edit changed the saved bytes.")
            report["savedSha256"] = before
            return

        report["phase"] = "negative preference cases"
        unlisted = report["unlisted"] = create("ctx.SetResult(true);", "Refuse a preference outside the list",
                                               preferences=[PREFERENCE, "swInputDimValOnCreate_unsupported"])
        require(not unlisted.get("ok") and unlisted.get("error", {}).get("code") == "invalid_argument"
                and "params.preferences" in json.dumps(unlisted["error"])
                and unlisted.get("actDispatched") is not True and inventory() == [], unlisted)
        undeclared = report["undeclared"] = create(PREFS_ONLY, "Refuse a toggle absent from the request")
        clean("undeclaredCleanup", undeclared)
        require(not undeclared.get("ok") and undeclared.get("actDispatched") is True
                and "not declared in params.preferences" in json.dumps(undeclared.get("error")), undeclared)
        outside_scope = report["unsupportedToggle"] = create(
            UNSUPPORTED_TOGGLE, "Refuse a different toggle even with the allowed declaration", preferences=[PREFERENCE])
        clean("unsupportedToggleCleanup", outside_scope)
        require(not outside_scope.get("ok") and outside_scope.get("actDispatched") is True
                and f"only supports the {PREFERENCE} toggle" in json.dumps(outside_scope.get("error")), outside_scope)
        require(read_settings() == original and journal_entries(root, args.pid) == [],
                "A refused request changed a setting or left journal entries.")

        report["phase"] = "normal preference and batch scopes"
        positive = report["dimensioned"] = create(DIMENSION_SKETCH, "Dimension one line in the isolated part",
                                                  preferences=[PREFERENCE])
        try:
            require(positive.get("ok") and positive.get("outcome") == "success", positive)
            check_dimension(positive["result"], original)
            stages = read_json(root / "changes" / (positive["changeId"] + ".json"))["stages"]
            report["dimensionStages"] = [step["stage"] for step in stages]
            require("acting" in report["dimensionStages"] and "confirming" not in report["dimensionStages"],
                    "The dimensioned creation entered an approval dialog or never acted.")
            report["normalExitSettings"] = read_settings()
            require(report["normalExitSettings"] == original and journal_entries(root, args.pid) == [],
                    "Normal exit did not restore both application settings.")
        finally:
            clean("dimensionedCleanup", positive)

        # Worker recycle invalidates live ownership witnesses. Run interruption last and leave
        # its exact untitled fixture named in the report if it survives, without guessing ownership.
        replay(args, root, report, bridge, ready, read_settings, inventory, create, original)


def check_dimension(measure, original):
    require(original["preference"] is True and measure["commandInside"] is True and measure["preferenceInside"] is False
            and measure["commandBefore"] is measure["commandAfter"] is original["command"]
            and measure["preferenceInverse"] is not original["preference"]
            and measure["preferenceBefore"] is measure["preferenceBetween"] is
            measure["preferenceAfter"] is original["preference"]
            and abs(measure["dimensionMetres"] - .03) < 1e-7, measure)


if __name__ == "__main__":
    main()
