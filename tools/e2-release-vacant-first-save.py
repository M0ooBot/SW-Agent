"""Measure the isolated ordinary Release first-save actor with normal Windows approvals."""

from argparse import ArgumentParser
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
from pathlib import Path
from runpy import run_path
from subprocess import run
from time import monotonic, sleep
from types import SimpleNamespace
from uuid import uuid4
import json
import re


CODE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));'
TOOLS = Path(__file__).resolve().parent
connect = run_path(str(TOOLS / "e2-holdoff-probe.py"))["connect"]
pending = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def windows(path):
    return run(["wslpath", "-w", str(path)], capture_output=True, text=True, check=True).stdout.strip()


def local_history(instance):
    path = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                "[Environment]::GetFolderPath('LocalApplicationData')"],
               capture_output=True, text=True, check=True).stdout.strip()
    return Path(run(["wslpath", "-u", path], capture_output=True, text=True, check=True).stdout.strip()) / (
        "SwAgentData-" + instance)


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("debug_fixture_app", type=Path, help="Debug Smoke output with the created-part fixture enabled")
    parser.add_argument("release_app", type=Path, help="Ordinary Release Host staged in the pinned test transport")
    parser.add_argument("disposable_directory", type=Path, help="Existing scratch directory for evidence and new output")
    parser.add_argument("pid", type=int)
    parser.add_argument("utc_start_ticks", type=int)
    parser.add_argument("instance", help="Exact isolated name accepted by the Release Host transport")
    parser.add_argument("--overwrite", action="store_true", help="Measure both inverses for an explicitly occupied destination")
    parser.add_argument("--ordinary-occupied", action="store_true",
                        help="Switch from the Debug authoring worker to the Release actor once the exact occupied fixture is ready")
    parser.add_argument("--interrupt", choices=("reserved", "takeover", "after-save", "after-release"),
                        help="Measure a guarded interruption before or after a native transition")
    parser.add_argument("--resume", action="store_true", help="Confirm recovery and its inverse after the exact window release")
    args = parser.parse_args()
    if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,31}", args.instance):
        parser.error("instance must contain 1–32 lowercase letters, digits or hyphens and begin with a letter or digit")
    if args.interrupt and not args.overwrite:
        parser.error("--interrupt requires the occupied Debug fixture")
    if args.ordinary_occupied and (not args.overwrite or args.interrupt):
        parser.error("--ordinary-occupied requires --overwrite and supports no test interruption")
    if args.resume and args.interrupt not in {"after-save", "after-release"}:
        parser.error("--resume requires a post-native interruption")
    history = local_history(args.instance)
    pinned = dict(pid=args.pid, utc_start_ticks=args.utc_start_ticks, tray=True)
    release = SimpleNamespace(app=args.release_app, **pinned)
    debug = SimpleNamespace(app=args.debug_fixture_app, **pinned)
    report = {"instance": args.instance, "pid": args.pid, "utcStartTicks": args.utc_start_ticks, "passed": False}
    folder = args.disposable_directory / ("disposable-output-" + uuid4().hex)

    def visible(tool, label, title, *, path=None, dirty=True):
        result = report[label] = tool("sw_query", code="OpenDocuments()")
        items = result.get("value")
        require(isinstance(items, list) and len(items) == 1, result)
        item = items[0]
        require(item.get("Title") == title and item.get("IsActive") and item.get("Visible") and
                item.get("Dirty") is dirty and (item.get("Path") or None) == path, result)

    def measure(tool, label, method, request, action, direction, title, *, previous=None, same_window, partial=False,
                interrupted=None):
        with ThreadPoolExecutor(max_workers=1) as pool:
            outcome = pool.submit(tool, method, **request, deadline=monotonic() + 170)
            change = pending(history / "changes", outcome, method, args.pid)
            durable = json.loads((history / "changes" / (change + ".json")).read_text(encoding="utf-8"))
            approval = report[label + "Approval"] = durable["approval"]
            plan = approval["firstSavePlan"]
            scope = plan["scope"]
            predecessor = previous["changeId"] if previous is not None else None
            require(plan["title"] == title and scope["direction"] == direction and
                    scope["edit"]["destination"] == destination and scope.get("priorChangeId") == predecessor and
                    (previous is None or scope.get("priorLease") == previous["lease"] and
                     scope.get("priorManifestHash") == previous["manifestSha256"]), durable)
            if args.overwrite and label != "priorSeed":
                current = None if direction == 3 else initial["savedDisk"] if direction == 1 else seed["savedDisk"]
                require(scope["edit"].get("overwrite") is True and plan.get("currentDisk") == current, durable)
            if interrupted is not None:
                resume = scope["resume"]
                require(resume["interruptedChangeId"] == interrupted["changeId"] and
                        resume["releaseSha256"] == interrupted["resumeReleaseSha256"], durable)
            print(f"VISIBLE APPROVAL {action} exact change {change}, part {title}, "
                  f"destination {destination}, predecessor {predecessor}", flush=True)
            receipt = report[label] = outcome.result(timeout=150)
        if partial:
            require(not receipt.get("ok") and receipt["changeId"] == change and receipt.get("outcome") == "partial", receipt)
            return receipt, None
        require(receipt.get("ok") and receipt["changeId"] == change and receipt["destination"] == destination and
                receipt["planHash"] == approval["planHash"] and receipt["sameWindow"] is same_window, receipt)
        manifest = (history / "backups" / change / "first-save-manifest.json").read_bytes()
        require(sha256(manifest).hexdigest().upper() == receipt["manifestSha256"], receipt)
        archive = report[label + "Manifest"] = json.loads(manifest)
        require(archive["changeId"] == change and archive["destination"] == destination, archive)
        return receipt, archive

    def create_fixture(tool, action):
        created = tool("sw_run_snippet", code="ctx.SetResult(ctx.Document is not null);",
                       effects="edits-open-document", newDocument="part", targets=[],
                       purpose="Create a disposable untitled part for the first-save fixture")
        require(created.get("ok") and created.get("lease"), created)
        result = tool("test_job", what="createdPartProbe", args=dict(
            fixture=action, changeId=created["changeId"], lease=created["lease"]), timeoutSeconds=75)
        state = result.get("value", result)
        expected = (0.020, 0.035) if action == "edit" else (0.011, None)
        require(state.get("dirty") and (state.get("firstSketchMetres"), state.get("laterSketchMetres")) == expected, result)
        state["creationChangeId"] = created["changeId"]
        return state

    def save_request(fixture, *, overwrite=False):
        params = {"fileName": leaf}
        if overwrite:
            params["overwrite"] = True
        return dict(
            code=CODE, purpose="Save this exact disposable untitled part in its existing window",
            effects="writes-new-files", targets=["doc:" + fixture["title"]], outputFolder=windows(folder),
            params=params)

    def first_save(tool, label, fixture, *, overwrite=False, partial=False):
        return measure(tool, label, "sw_run_snippet", save_request(fixture, overwrite=overwrite),
                       "First save", 0, fixture["title"], same_window=True, partial=partial)

    def saved_tree(tool, label, file=None):
        tree = report[label] = tool("sw_feature_tree", file=file or destination)
        require(tree.get("ok") and "rows" in tree, tree)
        return tree["rows"]

    def close_clean_fixture(tool, label, receipt):
        visible(tool, label + "BeforeClose", receipt["title"], path=destination, dirty=False)
        print(f"READY FOR NORMAL EXACT CLEAN CLOSE: {destination}", flush=True)
        deadline = monotonic() + 120
        while monotonic() < deadline:
            report[label] = tool("sw_query", code="OpenDocuments()")
            if report[label].get("value") == []:
                return
            sleep(2)
        raise RuntimeError(f"The exact clean saved fixture stayed open: {report[label]}")

    def close_owned_untitled(tool, fixture):
        with ThreadPoolExecutor(max_workers=1) as pool:
            outcome = pool.submit(tool, "sw_undo_change", changeId=fixture["creationChangeId"], deadline=monotonic() + 150)
            change = pending(history / "changes", outcome, "sw_undo_change", args.pid)
            plan = json.loads((history / "changes" / (change + ".json")).read_text(encoding="utf-8"))["approval"]["createdPartPlan"]
            require(plan["title"] == fixture["title"] and plan["scope"]["priorChangeId"] == fixture["creationChangeId"], plan)
            print(f"VISIBLE APPROVAL Close part exact change {change}, part {fixture['title']}, "
                  f"predecessor {fixture['creationChangeId']}", flush=True)
            receipt = report["closeAfterInterrupt"] = outcome.result(timeout=145)
            require(receipt.get("ok") and receipt["changeId"] == change and receipt.get("manifestSha256"), receipt)
        require(tool("sw_query", code="OpenDocuments()").get("value") == [], receipt)

    def verify_interruption(tool, fixture, seed, original_tree):
        armed = report["armed"] = tool("test_job", what="createdPartProbe", args=dict(
            armFirstSaveFault=args.interrupt, targetTitle=fixture["title"], outputFolder=windows(folder),
            priorSha256=seed["savedDisk"]["sha256"]), timeoutSeconds=40)
        require(armed.get("ok") and armed.get("value", {}).get("armed") == args.interrupt, armed)
        failure, _ = first_save(tool, "interrupted", fixture, overwrite=True, partial=True)
        findings = {item["kind"]: item for item in failure["findings"]}
        intent = json.loads((history / "backups" / failure["changeId"] / "first-save-intent.json").read_text(encoding="utf-8"))
        require(intent["priorDestination"]["original"] == seed["savedDisk"], intent)
        original_id = identity_text(seed["savedDisk"])
        require("Injected overwrite fixture interruption" in findings["firstSaveInterrupted"]["detail"], failure)
        observation = findings["firstSaveDestination"]["detail"]
        if args.interrupt == "after-save":
            visible(tool, "afterInterruptedSave", leaf, path=destination, dirty=False)
            require(identity_text(intent["reservation"]) in observation and original_id not in observation and
                    intent["reservation"]["sha256"] not in observation and "firstSaveCompensated" not in findings, failure)
            old = findings["firstSavePriorEscrow"]
            require(original_id in old["detail"] and saved_tree(tool, "savedOldEscrow", old["path"]) == original_tree, failure)
            if args.resume:
                require(failure.get("undo") == "backup" and failure.get("lease") and failure.get("manifestSha256"), failure)
                manifest = (history / "backups" / failure["changeId"] / "first-save-manifest.json").read_bytes()
                require(sha256(manifest).hexdigest().upper() == failure["manifestSha256"], failure)
                return failure | {"title": leaf}, json.loads(manifest)
            close_clean_fixture(tool, "closedAfterInterruptedSave", {"title": leaf})
            result = saved_tree(tool, "afterInterruptedSaveNativeTree")
            require(any(row[0] == "FirstSketch" for row in result) and not any(row[0] == "LaterSketch" for row in result), result)
            require(tool("sw_query", code="OpenDocuments()").get("value") == [], "The final native read retained a window.")
            return
        require(saved_tree(tool, "afterInterruptNativeTree") == original_tree, failure)
        visible(tool, "afterInterruptUntitled", fixture["title"])
        require(seed["savedDisk"]["sha256"] in observation, failure)
        if args.interrupt == "reserved":
            require("firstSaveCompensated" in findings and original_id in observation, failure)
        else:
            require("firstSaveCompensationBlocked" in findings and original_id not in observation and
                    original_id in findings["firstSavePriorEscrow"]["detail"], failure)
        close_owned_untitled(tool, fixture)

    def identity_text(file):
        identity = file["identity"]
        return f"native ID {identity['volume']}:{identity['low']}:{identity['high']}"

    def verify_interrupted_release(tool, fixture, saved, initial, seed, original_tree):
        armed = report["armed"] = tool("test_job", what="createdPartProbe", args=dict(
            armFirstSaveFault="after-release", sourceTitle=fixture["title"], targetTitle=saved["title"],
            outputFolder=windows(folder), priorSha256=initial["savedDisk"]["sha256"],
            priorChangeId=saved["changeId"], priorLease=saved["lease"], priorManifestHash=saved["manifestSha256"]),
            timeoutSeconds=40)
        require(armed.get("ok") and armed.get("value", {}).get("armed") == "after-release", armed)
        failure, _ = measure(tool, "interruptedRelease", "sw_undo_change", {"changeId": saved["changeId"]},
                             "Restore untitled", 1, saved["title"], previous=saved, same_window=False, partial=True)
        findings = {item["kind"]: item for item in failure["findings"]}
        require("after released" in findings["firstSaveInterrupted"]["detail"] and
                findings["firstSaveDestination"]["detail"] == "Observed destination vacant.", failure)
        old = findings["firstSavePriorEscrow"]
        displaced = findings["firstSaveSavedEscrow"]
        require(identity_text(seed["savedDisk"]) in old["detail"] and
                identity_text(initial["savedDisk"]) in displaced["detail"] and
                saved_tree(tool, "releasedOldEscrow", old["path"]) == original_tree, failure)
        result = saved_tree(tool, "releasedSavedEscrow", displaced["path"])
        require(any(row[0] == "FirstSketch" for row in result) and not any(row[0] == "LaterSketch" for row in result), result)
        require(tool("sw_query", code="OpenDocuments()").get("value") == [], failure)
        return failure

    def prepare_occupied(tool):
        prior_fixture = report["priorFixture"] = create_fixture(tool, "edit")
        seeded, saved_prior = first_save(tool, "priorSeed", prior_fixture)
        visible(tool, "seedSaved", seeded["title"], path=destination, dirty=False)
        close_clean_fixture(tool, "seedClosed", seeded)
        prior_tree = saved_tree(tool, "seedNativeTree")
        require(any(row[0] == "LaterSketch" for row in prior_tree), prior_tree)
        source = report["fixture"] = create_fixture(tool, "decoy")
        visible(tool, "occupiedFixture", source["title"])
        return source, saved_prior, prior_tree

    try:
        folder.mkdir()
        leaf = "first-saved.SLDPRT"
        destination = windows(folder / leaf)
        if not args.overwrite:
            with ExitStack() as stack:
                tool = connect(debug, stack)
                fixture = report["fixture"] = create_fixture(tool, "edit")
                visible(tool, "fixtureInventory", fixture["title"])
        seed = None
        if args.ordinary_occupied:
            with ExitStack() as stack:
                tool = connect(debug, stack, instance=args.instance)
                fixture, seed, original_tree = prepare_occupied(tool)
        with ExitStack() as stack:
            tool = connect(release, stack, instance=args.instance, expected_documents=0 if args.overwrite and not args.ordinary_occupied else 1)
            if args.overwrite:
                if not args.ordinary_occupied:
                    fixture, seed, original_tree = prepare_occupied(tool)
                refusal = report["occupiedWithoutApproval"] = tool("sw_run_snippet", **save_request(fixture))
                require(not refusal.get("ok") and "occupied" in json.dumps(refusal).lower(), refusal)
            visible(tool, "initialRelease", fixture["title"])
            if args.interrupt and args.interrupt != "after-release":
                measured = verify_interruption(tool, fixture, seed, original_tree)
                if not args.resume:
                    report["passed"] = True
                    return
                saved, initial = measured
            else:
                saved, initial = first_save(tool, "saved", fixture, overwrite=args.overwrite)
            require(initial["originalContent"] == fixture["sketchStateSha256"] and initial["originalDirty"], initial)
            visible(tool, "afterSave", saved["title"], path=destination, dirty=False)
            if args.interrupt == "after-release":
                interrupted = verify_interrupted_release(tool, fixture, saved, initial, seed, original_tree)
                if not args.resume:
                    report["passed"] = True
                    return
                require(interrupted.get("undo") == "backup" and len(interrupted.get("resumeReleaseSha256", "")) == 64, interrupted)
                recovered, restored = measure(tool, "resumed", "sw_undo_change", {"changeId": interrupted["changeId"]},
                    "Recover untitled", 3, saved["title"], previous=saved, same_window=False, interrupted=interrupted)
            else:
                recovered, restored = measure(tool, "restored", "sw_undo_change", {"changeId": saved["changeId"]},
                    "Restore untitled", 1, saved["title"], previous=saved, same_window=False)
            require(initial["savedDisk"] == restored["savedDisk"] and
                    initial["originalContent"] == restored["originalContent"], restored)
            if seed is None:
                require(list(folder.iterdir()) == [], "The approved destination was not vacant after withdrawal.")
            else:
                require(seed["savedDisk"] != initial["savedDisk"] and
                        all(item["previousDestination"]["original"] == seed["savedDisk"] for item in (initial, restored)) and
                        restored["previousDestination"]["copy"]["sha256"] == seed["savedDisk"]["sha256"] and
                        recovered["priorDestinationLocation"] == destination, restored)
                require(saved_tree(tool, "restoredClosedNativeTree") == original_tree,
                        "The independently reopened prior destination feature tree changed.")
            visible(tool, "afterRestore", recovered["title"])
            replayed, republished = measure(tool, "replayed", "sw_undo_change", {"changeId": recovered["changeId"]},
                "Restore saved", 2, recovered["title"], previous=recovered, same_window=False)
            require(initial["savedDisk"] == republished["savedDisk"] and
                    initial["originalContent"] == republished["originalContent"], republished)
            if seed is not None:
                require(republished["previousDestination"]["original"] == seed["savedDisk"] and
                        replayed["priorDestinationLocation"] != destination, republished)
            visible(tool, "afterReplay", replayed["title"], path=destination, dirty=False)
            close_clean_fixture(tool, "final", replayed)
            if seed is not None:
                new_tree = saved_tree(tool, "finalSavedNativeTree")
                require(any(row[0] == "FirstSketch" for row in new_tree) and
                        not any(row[0] == "LaterSketch" for row in new_tree), new_tree)
                require(tool("sw_query", code="OpenDocuments()").get("value") == [], "The final native read retained a window.")
            report["passed"] = True
    finally:
        (args.disposable_directory / (folder.name + ".json")).write_text(
            json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
