#!/usr/bin/env python3
"""Qualify live assembly restoring and created-object cleanup through a pinned Debug MCP shim."""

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

from e3_assembly_live_matrix import CASES, FIXTURE, OCCURRENCE_CASES, STAGED_CASES, run_case, validate_occurrence_stage

TOOLS = Path(__file__).resolve().parent
helpers = run_path(str(TOOLS / "e3-created-part-settings.py"))
require = helpers["require"]
command = helpers["command"]
windows = helpers["windows"]
POWERSHELL = helpers["POWERSHELL"]

SETUP = r"""
var doc = ctx.Document!;
var asm = (AssemblyDoc)doc;
var driver = asm.GetComponentByName("Drive-1");
var anglePlane = (Feature)asm.FeatureByName("Top Plane");
var partPlane = (Feature)driver.FeatureByName("Top Plane");
var group = (Feature)doc.FirstFeature();
while (group != null && group.GetTypeName2() != "MateGroup") group = (Feature)group.GetNextFeature();
var priorMates = new HashSet<string>();
for (var item = (Feature?)group.GetFirstSubFeature(); item != null; item = (Feature?)item.GetNextSubFeature())
    priorMates.Add(item.Name);
if (!anglePlane.Select2(false, 1) || !partPlane.Select2(true, 1))
    throw new InvalidOperationException("The pinned fixture planes could not be selected.");
var mate = asm.AddMate5((int)swMateType_e.swMateANGLE, (int)swMateAlign_e.swMateAlignALIGNED, false,
    0, 0, 0, 0, 0, Math.PI / 6, Math.PI / 6, Math.PI / 6, false, false, 0, out int status);
doc.ClearSelection2(true);
if (mate == null || status != (int)swAddMateError_e.swAddMateError_NoError)
    throw new InvalidOperationException($"The temporary assembly drive mate was refused ({status}).");
var items = new List<Feature>();
for (var item = (Feature?)group.GetFirstSubFeature(); item != null; item = (Feature?)item.GetNextSubFeature())
    if (!priorMates.Contains(item.Name)) items.Add(item);
var angle = items.Single();
angle.Name = "X3FixtureDrive";
"""

TEMPORARY = SETUP + r"""
var dim = ((DisplayDimension)angle.GetFirstDisplayDimension()).GetDimension2(0);
var full = dim.FullName;
var name = full[..full.LastIndexOf('@')];
var equations = doc.GetEquationMgr();
int global = equations.Add2(-1, "\"X3FixtureGlobal\" = 30deg", true);
int link = equations.Add2(-1, $"\"{name}\" = \"X3FixtureGlobal\"", true);
if (global < 0 || link < 0) throw new InvalidOperationException("The drive equation was refused.");
equations.Equation[global] = "\"X3FixtureGlobal\" = 60deg";
equations.EvaluateAll();
if (!doc.EditRebuild3()) throw new InvalidOperationException("Could not solve the forward turn.");
var turned = dim.SystemValue;
equations.Equation[global] = "\"X3FixtureGlobal\" = 30deg";
equations.EvaluateAll();
if (!doc.EditRebuild3()) throw new InvalidOperationException("Could not solve the return.");
equations.Delete(link);
equations.Delete(global);
if (!angle.Select2(false, 0) || !doc.Extension.DeleteSelection2(0))
    throw new InvalidOperationException("Could not remove the temporary drive mate.");
doc.ClearSelection2(true);
doc.EditRebuild3();
ctx.SetResult(new { turned });
"""

READ_MATES = r"""
var doc = ctx.Document!;
var group = (Feature)doc.FirstFeature();
while (group != null && group.GetTypeName2() != "MateGroup") group = (Feature)group.GetNextFeature();
var names = new List<string>();
for (var item = (Feature?)group.GetFirstSubFeature(); item != null; item = (Feature?)item.GetNextSubFeature())
    names.Add(item.Name);
ctx.SetResult(names.OrderBy(name => name).ToArray());
"""


RECYCLE_NEIGHBOUR = r"""
var ordered = Mates();
var index = Array.FindIndex(ordered, mate => mate.Name == "X3FixtureDrive");
if (index < 0 || ordered.Length < 2 || ordered.Any(mate => mate.Name == "X3FixtureRecycledNeighbour"))
    throw new InvalidOperationException("The created mate or its original neighbour is ambiguous.");
var original = ordered[index == 0 ? 1 : index - 1];
var originalName = original.Name;
var token = (byte[])doc.Extension.GetPersistReference3(original);
if (token == null || token.Length == 0)
    throw new InvalidOperationException("The existing neighbour does not have a native reference.");
original.Name = "X3FixtureRecycledNeighbour";
if (original.Name != "X3FixtureRecycledNeighbour")
    throw new InvalidOperationException("The existing neighbour could not be renamed.");
ctx.SetResult(new { originalName, token = Convert.ToBase64String(token) });
"""


def qualify(args, report):
    launcher = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    read_pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    instance = "e3assemblyedit" + uuid4().hex[:10]
    local = command([*POWERSHELL, "-Command", "[Environment]::GetFolderPath('LocalApplicationData')"])
    root = Path(command(["wslpath", "-u", local])) / f"SwAgentData-{instance}"
    assembly = windows(args.assembly)
    folder = args.assembly.resolve().parent
    parts = [folder / name for name in ("Anchor.SLDPRT", "Drive.SLDPRT", "Follower.SLDPRT")]
    expected_paths = {windows(path).casefold() for path in [args.assembly, *parts]}
    hashes = {str(path): sha256(path.read_bytes()).hexdigest() for path in [args.assembly, *parts]}
    report.update(instance=instance, dataRoot=str(root), pid=args.pid, expectedRevision=args.revision,
                  assembly=assembly, savedHashes=hashes)

    records = [json.loads(line) for line in args.fixture_log.read_text(encoding="utf-8-sig").splitlines() if line]
    ready_records = [record for record in records if record.get("ev") == "qualificationFixture.ready"]
    require(len(ready_records) == 1 and not any(
        record.get("ev") in ("qualificationFixture.finished", "qualificationFixture.discarded") for record in records),
        "The fixture log must identify one ready fixture awaiting release.")
    ready = report["fixtureReady"] = ready_records[0]
    launches = [record for record in records if record.get("ev") == "start.launched"]
    preflight = [record["running"] for record in records if record.get("ev") == "preflight"]
    authorized = ready.get("preExisting")
    require(len(launches) == 1 and launches[0].get("pid") == args.pid
            and launches[0].get("startTimeUtcTicks") == args.utc_start_ticks
            and launches[0].get("gracefulOnly") is True and len(preflight) == 1 and
            [{"pid": item["pid"], "startTimeUtcTicks": item["startTimeUtcTicks"]} for item in preflight[0]] ==
            ([authorized] if authorized else []) and (not authorized or authorized["pid"] != args.pid),
            "The native harness did not start the requested disposable generation.")
    mode = args.matrix if args.matrix in STAGED_CASES else "clean"
    occurrence = ready.get("occurrence")
    cam = ready.get("cam")
    if args.cam_mode != "default":
        require(isinstance(cam, dict) and cam.get("mode") == args.cam_mode and
                cam.get("pid") == args.pid and cam.get("startTicks") == args.utc_start_ticks and
                cam.get("initiallyLoaded") is True and cam.get("loaded") is True,
                "The exact fixture CAM module state was not qualified before attachment.")
    else:
        require(cam is None, "The launcher and client disagree on CAM qualification mode.")
    runs = args.fixture_log.parent.resolve() / "data" / "runs"
    release = Path(command(["wslpath", "-u", ready["release"]])).resolve()
    require(release.parent.parent == runs and release.name == "release-fixture",
            "The release marker did not bind to one exact owned fixture run.")
    extra = release.parent / "X3Occurrence.SLDPRT"
    require(validate_occurrence_stage(ready, mode, windows(extra)), "The ready receipt lacks the requested exact occurrence stage.")
    if mode in OCCURRENCE_CASES:
        require(extra.resolve() == extra, "The external occurrence source is redirected.")
        hashes[str(extra)] = sha256(extra.read_bytes()).hexdigest()
    require(ready["pid"] == args.pid and ready["utcStartTicks"] == args.utc_start_ticks
            and ready["revision"] == args.revision and ready["target"].casefold() == assembly.casefold()
            and ready.get("fixtureState", "clean") == mode
            and {path.casefold(): digest.casefold() for path, digest in ready["hashes"].items()} ==
                {windows(Path(path)).casefold(): digest for path, digest in hashes.items()},
            "The ready receipt does not match the requested generation, stage and saved fixture bytes.")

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
            raise TimeoutError("The worker did not attach to the disposable fixture.")
        report["status"] = status
        sw = status["solidWorks"]
        require(sw.get("pid") == args.pid and sw.get("revision") == args.revision,
                f"The bridge attached to an unexpected SolidWorks process: {sw}")
        route = status["writeCapabilities"]["liveAssemblyEdit"]
        require(route["state"] == "conditional", route)

        def inventory():
            result = tool("sw_query", code="OpenDocuments().ToArray()")
            require(result.get("ok"), result)
            return result["value"]

        def verify_inventory(documents, title, *, initial=False):
            virtual = occurrence.get("virtualDocument") if occurrence else None
            external = occurrence.get("externalPath") if occurrence else None
            virtual_entry = lambda item: virtual and item["Path"] == virtual["path"] and item["Title"] == virtual["title"]
            external_entry = lambda item: external and item["Path"].casefold() == external.casefold()
            owned = [item for item in documents if not virtual_entry(item) and not external_entry(item)]
            require({item["Path"].casefold() for item in owned} == expected_paths and len(owned) == len(expected_paths)
                    and len(documents) <= len(owned) + int(bool(virtual or external))
                    and (not initial or len(documents) == len(owned) + int(bool(virtual)))
                    and any(item["Title"] == title and item["Visible"] for item in owned),
                    "The open documents do not match the exact disposable family and tracked occurrence.")

        opened = report["openInventory"] = inventory()
        require(sum(item["Visible"] and item["Path"].casefold() == assembly.casefold() for item in opened) == 1, opened)
        title = next(item["Title"] for item in opened if item["Path"].casefold() == assembly.casefold())
        verify_inventory(opened, title, initial=True)

        def full_reply(label, reply):
            if not reply.get("truncated"):
                return reply
            report.setdefault("spilledWireReplies", {})[label] = reply
            change_id = reply.get("changeId", "")
            plan_hash = reply.get("planHash")
            require(isinstance(change_id, str) and re.fullmatch(r"c_[0-9A-HJKMNP-TV-Z]{26}", change_id) and
                    isinstance(plan_hash, str) and re.fullmatch(r"[a-fA-F0-9]{64}", plan_hash) and
                    isinstance(reply.get("fullResultPath"), str),
                    "The truncated reply did not supply a durable change result.")
            results = root.resolve() / "results"
            result_path = Path(command(["wslpath", "-u", reply["fullResultPath"]])).resolve()
            require(results.resolve() == results and result_path.parent == results and result_path.name == f"{change_id}.json",
                    "The complete result is outside this isolated instance or does not match the exact change.")
            full = json.loads(result_path.read_text(encoding="utf-8-sig"))
            require(full.get("changeId") == change_id and full.get("ok") == reply.get("ok") and
                    full.get("planHash") == plan_hash and not full.get("truncated"),
                    "The complete result is inconsistent with its public reply.")
            return full

        def write(label, code, *, extra_targets=(), batch_requested=False, **params):
            reply = tool("sw_run_snippet", code=code, purpose=label, effects="edits-open-document",
                         targets=[assembly, *extra_targets], writeContract="agent-v1", recoveryPolicy="agent-managed",
                         params=params, requestKey=uuid4().hex, deadline=monotonic() + 110,
                         **({"batch": True} if batch_requested else {}))
            reply = full_reply(label, reply)
            report[label] = reply
            return reply

        def no_op(label):
            reply = write(label, READ_MATES, expectNoNetChange=True)
            require(reply.get("ok") and reply["created"] == {"components": [], "mates": []}
                    and reply["removed"] == {"components": [], "mates": []} and not reply["moved"]
                    and not reply["returned"] and reply["checkpoint"]["sha256"], reply)
            return reply["result"]

        def cleanup(label, original, removed, *, retained=()):
            refs = {item["path"] for item in original.get("findings", []) if item.get("kind") == "artifactRetained"}
            require(len(refs) == 1, original)
            reference = next(iter(refs))
            with ThreadPoolExecutor(max_workers=1) as pool:
                operation = pool.submit(tool, "sw_cleanup_change", changeId=original["changeId"],
                                        artifactRefs=[reference], deadline=monotonic() + 120)
                change = read_pending(root / "changes", operation, "sw_cleanup_change", args.pid)
                approval = [*POWERSHELL, "-File", windows(args.approval_helper), "-Instance", instance,
                            "-SolidWorksProcessId", str(args.pid), "-SolidWorksStartTicks", str(args.utc_start_ticks),
                            "-ChangeId", change, "-Action", "Remove", "-Destination", assembly, "-AsJson"]
                if args.allow_unavailable_input_desktop:
                    approval.append("-AllowUnavailableInputDesktop")
                approved = json.loads(command(approval, timeout=40))
                result = report[label] = full_reply(label, operation.result(timeout=75))
            require(result.get("ok") and result["planHash"] == approved["planHash"] and
                    sorted(result["removed"]) == sorted(removed) and len(result["retained"]) == len(retained) and
                    all(any(item.startswith(name + " (") for item in result["retained"]) for name in retained), result)
            return result

        def check_settings():
            preference = helpers["PREFERENCE"]
            preference_id = helpers["read_preference_id"](args)

            def read_settings():
                toggled = tool("test_job", what="setPreference",
                               args=dict(kind="toggle", id=preference_id, value=True, holdMs=0), timeoutSeconds=15)
                command_state = tool("test_job", what="setCommandInProgress", args={"holdMs": 0}, timeoutSeconds=15)
                require(toggled.get("ok") and command_state.get("ok") and
                        toggled["value"]["old"] is toggled["value"]["now"], [toggled, command_state])
                return dict(preference=toggled["value"]["old"], preferenceId=preference_id,
                            command=command_state["value"]["old"])

            status = report["assemblySettingsStatus"] = tool("sw_status")
            require(preference in status["writeCapabilities"]["liveAssemblyEdit"]["preferences"], status)
            original = stack.enter_context(helpers["dimension_prompt_fixture"](tool, read_settings, report, root, args))
            bare = write("assemblyWithoutToggle", helpers["FLAGS_CHECK"], batch_requested=True)
            helpers["require_unchanged_flags"](bare, original)
            code = helpers["DIMENSION_SKETCH"].replace("(PartDoc)doc", "(AssemblyDoc)doc")
            settings = write("normalAssemblySettings", code, preferences=[preference], batch_requested=True)
            require(settings.get("ok") and read_settings() == original, settings)
            helpers["check_dimension"](settings["result"], original)

            def edit(code, purpose, *, preferences=None, batch_requested=False, request_key=None, deadline=None):
                return tool("sw_run_snippet", code=code, purpose=purpose, effects="edits-open-document",
                            targets=[assembly], writeContract="agent-v1", recoveryPolicy="agent-managed",
                            params={"preferences": preferences or []}, requestKey=request_key or uuid4().hex,
                            deadline=deadline, **({"batch": True} if batch_requested else {}))

            duplicate = report["assemblyDuplicatePreference"] = edit(
                "ctx.SetResult(true);", "Refuse duplicate declarations on a disposable assembly",
                preferences=[preference, preference])
            require(not duplicate.get("ok") and duplicate.get("error", {}).get("code") == "invalid_argument"
                    and duplicate.get("actDispatched") is not True, duplicate)

            def ready():
                limit = monotonic() + 45
                while monotonic() < limit:
                    latest = tool("sw_status", deadline=limit)
                    if latest.get("state") == "ready" and latest.get("connection") == "attached":
                        require(latest["solidWorks"]["pid"] == args.pid and latest["solidWorks"]["revision"] == args.revision,
                                "The replacement worker attached to the wrong assembly session.")
                        return latest["solidWorks"]
                    sleep(.5)
                raise TimeoutError("The replacement worker did not replay the live assembly journal.")

            helpers["replay"](args, root, report, bridge, ready, read_settings, inventory, edit,
                              original, args.assembly, route="live-assembly-edit", verify_inventory=verify_inventory)

        if args.settings_only:
            try:
                check_settings()
                verify_inventory(inventory(), title)
            finally:
                require(all(sha256(Path(path).read_bytes()).hexdigest() == digest for path, digest in hashes.items()),
                        "The settings scopes changed saved fixture bytes.")
            return

        if args.matrix:
            try:
                run_case(args, report, write, cleanup, tool, windows, require)
                verify_inventory(inventory(), title)
            finally:
                require(all(sha256(Path(path).read_bytes()).hexdigest() == digest for path, digest in hashes.items()),
                        "The acceptance case changed saved fixture bytes.")
            return

        def whole_restore():
            restored = write("wholeChangeRestoring", TEMPORARY, expectNoNetChange=True)
            require(restored.get("ok") and restored["saveFlagSet"] and not restored["moved"]
                    and restored["nativeRebuildSamples"] >= 2, restored)
            require(abs(restored["result"]["turned"] - 1.0471975511965976) < 1e-9
                    and {item["before"]["name"] for item in restored["returned"]} ==
                    {"Drive-1", "Drive-2", "Follower-1"}, restored)

        if args.whole_restore_only:
            try:
                whole_restore()
                verify_inventory(inventory(), title)
            finally:
                require(all(sha256(Path(path).read_bytes()).hexdigest() == digest for path, digest in hashes.items()),
                        "The restoring scope changed saved fixture bytes.")
            return

        baseline = no_op("initialNoOp")
        whole_restore()

        failed = write("explicitScopeFailure", "try { using (Kit.Assembly.Restoring(ctx.Document!)) {\n"
                       + SETUP + "\n} } catch (System.IO.IOException) { ctx.SetResult(true); }")
        require(not failed.get("ok") and failed.get("actDispatched") and
                failed.get("error", {}).get("code") == "verify_failed", failed)
        findings = failed.get("findings", [])
        require(any(item.get("kind") == "assemblyScopeDifference" and "X3FixtureDrive" in item.get("detail", "")
                    for item in findings), failed)
        cleanup("cleanup", failed, ["X3FixtureDrive"])
        require(no_op("finalNoOp") == baseline, "The failed scope's cleanup changed pre-existing mates.")
        renamed = write("ordinaryFeatureScopeFailure", r"""
try
{
    using (Kit.Assembly.Restoring(ctx.Document!))
    {
        var plane = (Feature)((AssemblyDoc)ctx.Document!).FeatureByName("Top Plane");
        plane.Name = "X3FixtureRenamedPlane";
    }
}
catch (System.IO.IOException) { ctx.SetResult(true); }
""")
        require(not renamed.get("ok") and renamed.get("error", {}).get("code") == "verify_failed" and
                any(item.get("kind") == "assemblyScopeDifference" and "X3FixtureRenamedPlane" in item.get("detail", "")
                    for item in renamed.get("findings", [])), renamed)
        restore_plane = write("restoreOrdinaryFeature", r"""
var plane = (Feature)((AssemblyDoc)ctx.Document!).FeatureByName("X3FixtureRenamedPlane");
plane.Name = "Top Plane";
ctx.SetResult(plane.Name);
""")
        require(restore_plane.get("ok") and restore_plane.get("result") == "Top Plane", restore_plane)

        if args.recycle_cleanup:
            left = write("createdBeforeCleanupRecycle", SETUP)
            require(left.get("ok") and [item["name"] for item in left["created"]["mates"]] == ["X3FixtureDrive"], left)
            generation = status["writeCapabilities"]["workerGeneration"]
            starts = []
            for log in (root / "logs").glob("worker-*.log"):
                for line in log.read_text(encoding="utf-8-sig").splitlines():
                    match = re.search(r"\[(\d+)\] worker.start pipe=(\S+)", line)
                    if match and match[2] == generation:
                        starts.append(match[1])
            require(len(starts) == 1, "The isolated worker log does not identify the current generation.")
            (worker_pid,) = starts
            worker_ticks = command([*POWERSHELL, "-Command",
                                    f"(Get-Process -Id {worker_pid} -ErrorAction Stop).StartTime.ToUniversalTime().Ticks"])
            bridge_status = json.loads((root / "status.json").read_text(encoding="utf-8-sig"))["bridge"]
            report["cleanupInterruptedWorker"] = helpers["kill_worker"](args, [worker_pid, worker_ticks], bridge_status, instance)
            deadline = monotonic() + 45
            while monotonic() < deadline:
                replacement = tool("sw_status", deadline=deadline)
                if (replacement.get("state") == "ready" and replacement.get("connection") == "attached" and
                        replacement["writeCapabilities"]["workerGeneration"] != status["writeCapabilities"]["workerGeneration"]):
                    break
                sleep(.5)
            else:
                raise TimeoutError("The bridge did not return a replacement assembly worker.")
            require(replacement["solidWorks"]["pid"] == args.pid and replacement["solidWorks"]["revision"] == args.revision,
                    "The replacement worker selected the wrong SolidWorks fixture.")
            report["cleanupReplacementWorker"] = replacement["writeCapabilities"]["workerGeneration"]
            verify_inventory(inventory(), title)
            def verify_mate_rename(reply, old, new):
                require(reply.get("ok") and reply["actDispatched"]
                        and reply["created"] == reply["removed"] == {"components": [], "mates": []}
                        and not reply["moved"] and not reply["returned"], reply)
                changes = reply["changed"]
                require(not changes["components"] and not changes["equations"] and changes["features"] is None
                        and not changes["configurations"] and len(changes["mates"]) == 1, reply)
                change = changes["mates"][0]
                require(change["before"]["name"] == old and change["after"] == {**change["before"], "name": new},
                        reply)
                return change

            renamed_mate = "X3FixtureRecycledNeighbour"
            renamed_reply = write("renameExistingNeighbourAfterWorkerRecycle", FIXTURE + RECYCLE_NEIGHBOUR)
            require(renamed_reply.get("ok"), renamed_reply)
            neighbour = renamed_reply["result"]
            old_name = neighbour["originalName"]
            require(old_name in baseline and renamed_mate not in baseline, neighbour)
            rename_change = verify_mate_rename(renamed_reply, old_name, renamed_mate)
            cleanup("recycledCleanup", left, ["X3FixtureDrive"])
            actual = no_op("afterRecycledCleanup")
            expected = (set(baseline) - {old_name}) | {renamed_mate}
            require(len(actual) == len(baseline) and set(actual) == expected,
                    "Cleanup after worker recycle changed the renamed baseline mates.")

            restore_code = FIXTURE + f"""
var token = Convert.FromBase64String({json.dumps(neighbour["token"])});
if (doc.Extension.GetObjectByPersistReference3(token, out int status) is not Feature neighbour ||
    status != 0 || neighbour.Name != {json.dumps(renamed_mate)} ||
    Mates().Any(mate => mate.Name == {json.dumps(old_name)}))
    throw new InvalidOperationException("The exact renamed mate did not survive cleanup.");
neighbour.Name = {json.dumps(old_name)};
if (neighbour.Name != {json.dumps(old_name)})
    throw new InvalidOperationException("The existing mate could not be restored.");
"""
            restore_reply = write("restoreExistingNeighbourAfterRecycledCleanup", restore_code)
            restore_change = verify_mate_rename(restore_reply, renamed_mate, old_name)
            # Native references can be regenerated between snapshots. The restore explicitly resolved the original token.
            require({key: value for key, value in restore_change["before"].items() if key != "identity"} ==
                    {key: value for key, value in rename_change["after"].items() if key != "identity"},
                    "Cleanup changed the renamed mate's native definition.")
            require(no_op("afterRestoringRecycledNeighbour") == baseline,
                    "The restored existing mate did not return the assembly to its baseline inventory.")

        if args.settings:
            check_settings()
        require(all(sha256(Path(path).read_bytes()).hexdigest() == digest for path, digest in hashes.items()),
                "The in-memory edit or cleanup changed saved fixture bytes.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--revision", required=True)
    parser.add_argument("--assembly", required=True, type=Path)
    parser.add_argument("--approval-helper", required=True, type=Path)
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true")
    parser.add_argument("--disposable", action="store_true", required=True)
    parser.add_argument("--settings", action="store_true", help="Also check assembly preference/batch normal exit and crash replay")
    parser.add_argument("--recycle-cleanup", action="store_true", help="Also verify created-mate cleanup after worker replacement and an existing neighbour rename")
    parser.add_argument("--cam-mode", choices=("default", "active"), default="default")
    parser.add_argument("--expect-occurrence-refusal", action="store_true")
    parser.add_argument("--matrix", choices=(*CASES, *OCCURRENCE_CASES), help="Run one additional case from a freshly opened disposable fixture")
    parser.add_argument("--settings-only", action="store_true", help="Run only the preference/Batch scope and replay tests")
    parser.add_argument("--whole-restore-only", action="store_true", help="Check the native rebuild and whole-change restoring")
    parser.add_argument("--fixture-log", type=Path, required=True, help="Spike09 JSONL ready receipt for the owned fixture")
    args = parser.parse_args()
    if args.cam_mode != "default" and (args.matrix != "lightweight" or args.expect_occurrence_refusal):
        parser.error("CAM qualification requires the lightweight case and its own expectation.")
    if args.expect_occurrence_refusal and args.matrix not in OCCURRENCE_CASES:
        parser.error("--expect-occurrence-refusal requires an occurrence matrix case.")
    if args.settings_only and (args.matrix or args.settings or args.whole_restore_only or args.recycle_cleanup):
        parser.error("Use a separate fresh fixture startup for --settings-only.")
    if args.matrix and (args.settings or args.recycle_cleanup):
        parser.error("Use a separate fresh fixture startup for --matrix and pilot checks")
    if args.whole_restore_only and (args.matrix or args.settings or args.recycle_cleanup):
        parser.error("Use a separate fresh fixture startup for --whole-restore-only.")
    require(args.pid > 0 and args.utc_start_ticks > 0,
            "An exact disposable SolidWorks process generation is required.")
    require(re.fullmatch(r"C:\\SwAgentSpikes\\x3-live-assembly-(2024|2026)-[a-f0-9]{12}\\Drive.SLDASM",
                         windows(args.assembly), flags=re.IGNORECASE),
            "Supply the saved assembly from a dedicated disposable case-7 fixture directory.")
    require(args.approval_helper.read_bytes() == (TOOLS / "approve-dev-write.ps1").read_bytes(),
            "The local approval helper must match the reviewed source.")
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
