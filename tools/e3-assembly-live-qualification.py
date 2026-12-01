#!/usr/bin/env python3
"""Run installed X3.2 acceptance with a fresh, guarded SolidWorks fixture for each case."""

from argparse import ArgumentParser
from hashlib import sha256
import json
from pathlib import Path
import re
from subprocess import Popen, check_output, run
import sys
from time import monotonic, sleep

from e3_assembly_live_matrix import CASES, OCCURRENCE_CASES, STAGED_CASES, same_fixture_geometry, validate_occurrence_stage


TOOLS = Path(__file__).resolve().parent
REVISIONS = {"2024": "32.5.0", "2026": "34.1.1"}
RUNS = Path("/mnt/c/SwAgentBuild/x3-assembly-runs")


def windows(path):
    return check_output(["wslpath", "-w", str(path.resolve())], text=True).strip()


def native_path(path):
    return Path(check_output(["wslpath", "-u", path], text=True).strip()).resolve()


def read_events(log):
    events = []
    if log.is_file():
        for line in log.read_text(encoding="utf-8-sig").splitlines():
            try:
                events.append(json.loads(line))
            except json.JSONDecodeError:
                continue  # An active fixture may still be writing its last line.
    return events


def qualify_case(args, case, family, hashes):
    result = args.output / f"{case}.json"
    launcher_log = args.output / f"{case}.launcher.txt"
    fixture_state = case if case in STAGED_CASES else "clean"
    launch = ["powershell.exe", "-NoProfile", "-File", windows(args.fixture_launcher),
              "-Year", args.year, "-FixturePath", windows(args.assembly), "-FixtureState", fixture_state,
              "-SpikeExe", windows(args.spike)]
    if args.revision != REVISIONS[args.year]:
        launch += ["-Revision", args.revision]
    if args.cam_mode != "default":
        launch += ["-CamMode", args.cam_mode]
    if hashes is None:
        launch.append("-GenerateFixture")
    if case == "pilot":
        launch.append("-DiagnoseMates")
    if args.run_beside:
        launch += ["-RunBeside", args.run_beside]
    with launcher_log.open("x", encoding="utf-8") as output:
        launcher = Popen(launch, stdout=output, stderr=output)
    print(f"{args.year} {case}: starting fresh fixture (launcher log {launcher_log})", flush=True)

    deadline = monotonic() + 220
    while monotonic() < deadline:
        if launcher.poll() is not None:
            raise RuntimeError(f"Fixture launcher exited {launcher.returncode} before ready. See {launcher_log}.")
        match = re.search(rf"Receipts: C:\\SwAgentBuild\\x3-assembly-runs\\({args.year}-[a-f0-9]{{32}})",
                          launcher_log.read_text(encoding="utf-8-sig", errors="replace"))
        if match:
            fixture_root = RUNS / match[1]
            fixture_log = fixture_root / "stdout.jsonl"
            fixture_events = read_events(fixture_log)
            ready = [item for item in fixture_events if item.get("ev") == "qualificationFixture.ready"]
            if len(ready) == 1:
                break
        sleep(.35)
    else:
        raise TimeoutError(f"Fixture never became ready. Inspect {launcher_log} before any additional CAD launch.")

    (ready,) = ready
    release = native_path(ready["release"])
    pid = ready["pid"]
    launches = [event for event in read_events(fixture_log) if event.get("ev") == "start.launched"]
    if (len(launches) != 1 or launches[0].get("pid") != pid or launches[0].get("gracefulOnly") is not True or
            launches[0].get("startTimeUtcTicks") != ready["utcStartTicks"]):
        raise RuntimeError(f"The fixture did not launch under the exact graceful-only policy. See {fixture_log}.")
    if (pid <= 0 or pid == args.excluded_pid or ready["utcStartTicks"] <= 0 or ready["revision"] != args.revision or
            ready.get("preExisting") != args.pre_existing or
            ready["fixtureState"] != fixture_state or ready["target"].casefold() != windows(args.assembly).casefold() or
            release.parent.parent != fixture_root / "data" / "runs" or release.name != "release-fixture"):
        raise RuntimeError(f"The ready receipt cannot bind an owned fixture. See {fixture_log}.")

    source = release.parent / "X3Occurrence.SLDPRT"
    checked_files = family
    expected_hashes = None
    try:
        if not validate_occurrence_stage(ready, fixture_state, windows(source)):
            raise RuntimeError("The ready receipt lacks the requested exact occurrence stage.")
        if hashes is None:
            hashes = {windows(path).casefold(): sha256(path.read_bytes()).hexdigest() for path in family}
        expected_hashes = dict(hashes)
        if case in OCCURRENCE_CASES:
            if source.resolve() != source:
                raise RuntimeError("The fixture occurrence source is redirected.")
            checked_files = (*family, source)
            expected_hashes[windows(source).casefold()] = sha256(source.read_bytes()).hexdigest()
        if {path.casefold(): digest.lower() for path, digest in ready["hashes"].items()} != expected_hashes:
            raise RuntimeError("The parked native fixture does not match the qualified saved family.")
        if case == "virtual-saved":
            saved = [item for item in fixture_events if item.get("ev") == "qualificationFixture.embeddedSaved"]
            reopened = [item for item in fixture_events if item.get("ev") == "qualificationFixture.embeddedReopened"]
            if (len(saved) != 1 or len(reopened) != 1 or
                    not fixture_events.index(saved[0]) < fixture_events.index(reopened[0]) < fixture_events.index(ready) or
                    any(item.get("pid") != pid or item.get("target") != ready["target"] for item in (*saved, *reopened)) or
                    saved[0].get("hash", "").lower() != expected_hashes[ready["target"].casefold()] or
                    saved[0]["beforeSave"]["virtualDocument"]["dirty"] is not True or
                    not same_fixture_geometry(saved[0]["beforeSave"]["geometry"], ready["occurrence"]["geometry"]) or
                    reopened[0].get("witness") != ready["occurrence"]):
                raise RuntimeError(f"The generated embedded part lacks an exact save and clean reopen witness. See {fixture_log}.")
        command = [sys.executable, str(TOOLS / "e3-assembly-live-edit.py"), str(args.app), str(pid),
                   str(ready["utcStartTicks"]), str(result), "--revision", args.revision,
                   "--assembly", str(args.assembly), "--approval-helper", str(args.approval_helper),
                   "--fixture-log", str(fixture_log), "--disposable"]
        focused_options = {"pilot": ["--settings", "--recycle-cleanup"],
                           "settings": ["--settings-only"], "whole-restore": ["--whole-restore-only"]}
        command += focused_options.get(case, ["--matrix", case])
        if args.allow_unavailable_input_desktop:
            command.append("--allow-unavailable-input-desktop")
        if args.expect_occurrence_refusal:
            command.append("--expect-occurrence-refusal")
        if args.cam_mode != "default":
            command += ["--cam-mode", args.cam_mode]
        with (args.output / f"{case}.client.txt").open("x", encoding="utf-8") as client_log:
            completed = run(command, stdout=client_log, stderr=client_log, check=False)
    finally:
        with release.open("x", encoding="utf-8") as marker:
            marker.write("release\n")
        if launcher.wait(timeout=95) != 0:
            raise RuntimeError(f"Fixture teardown failed. Inspect {fixture_log} before another CAD launch.")
        evidence = read_events(fixture_log)
        complete = [event for event in evidence if event.get("ev") == "qualificationFixture.finished"]
        final_stage = [event for event in evidence if event.get("ev") == "qualificationFixture.stageWitness"]
        discarded = [event for event in evidence if event.get("ev") == "qualificationFixture.discarded"]
        fingerprint_exit = {windows(path).casefold(): sha256(path.read_bytes()).hexdigest() for path in checked_files}
        discarded_unchanged = (len(discarded) == 1 and discarded[0].get("pid") == pid and
                               discarded[0].get("documentCount") == 0 and
                               discarded[0].get("changedSavedFiles") == [] and
                               {path.casefold(): digest.lower() for path, digest in discarded[0]["hashes"].items()} ==
                               expected_hashes == fingerprint_exit)
        retired = [event for event in evidence if event.get("ev") == "stop.done"]
        exited = (len(retired) == 1 and retired[0].get("pid") == pid and retired[0].get("gracefulOnly") is True and
                  retired[0].get("exited") is True and retired[0].get("exitCode") == 0 and
                  any(event.get("ev") == "stop.exitApp" and event.get("pid") == pid and
                      event.get("outcome") == "ExitApp sent after closing 0 own documents" for event in evidence))
        if (not discarded_unchanged or not exited or len(complete) != 1 or complete[0].get("changedSavedFiles") != [] or
                len(final_stage) != 1 or final_stage[0].get("fixtureState") != fixture_state or
                any(event.get("ev") in ("run.failed", "run.cancelled", "start.abandoned", "stop.forcedKill") for event in evidence)):
            raise RuntimeError(f"Owned cleanup requires closed documents and a verified exit. See {fixture_log}.")
        if args.cam_mode != "default":
            cam = ready["cam"]
            startup_receipt = json.loads((fixture_root / "cam-startup.json").read_text(encoding="utf-8-sig"))
            startup = cam["startup"]
            after_cam = [event.get("witness") for event in evidence if event.get("ev") == "qualificationFixture.camBeforeExit"]
            if after_cam != [cam] or startup_receipt["before"] != startup or startup_receipt["after"] != startup:
                raise RuntimeError(f"CAM session or startup evidence differs after fixture retirement. See {fixture_log}.")
        print(f"{args.year} {case}: exact fixture PID {pid} disposed ({fixture_log})", flush=True)

    if completed.returncode != 0:
        raise RuntimeError(f"Installed client failed. See {result} and {case}.client.txt under {args.output}.")
    client_evidence = json.loads(result.read_text(encoding="utf-8"))
    if not client_evidence.get("passed"):
        raise RuntimeError(f"Installed client did not prove success. See {result}.")
    if case in OCCURRENCE_CASES:
        before = final_stage[0].get("occurrenceBefore")
        after = final_stage[0].get("occurrenceAfter")
        observed = client_evidence["finalNativeOccurrence"]
        fields = ("name", "path", "configuration", "suppression", "virtual", "loaded", "fixed", "childPath", "childTitle")
        if (before != ready["occurrence"] or not isinstance(after, dict) or
                any(after[key] != observed[key] for key in fields) or
                after["persistentReference"] != before["persistentReference"]):
            raise RuntimeError(f"The final native teardown witness disagrees with the installed client. See {fixture_log}.")
        if case == "virtual-saved" and (after["virtualDocument"]["dirty"] is not False or
                after["virtualDocument"]["visible"] is not False or observed["childDirty"] is not False or
                not same_fixture_geometry(after["geometry"], observed["geometry"])):
            raise RuntimeError(f"The clean embedded geometry changed before teardown. See {fixture_log}.")
        left, right = after.get("transform"), observed.get("transform")
        if (left is None) != (right is None) or left is not None and (
                len(left) != 16 or len(right) != 16 or any(abs(a - b) > 1e-9 for a, b in zip(left, right, strict=True))):
            raise RuntimeError(f"The native occurrence frame changed before teardown. See {fixture_log}.")
    return hashes


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("year", choices=REVISIONS)
    parser.add_argument("assembly", type=Path)
    parser.add_argument("app", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--revision", help="Exact installed revision to qualify for the selected year")
    parser.add_argument("--spike", type=Path, required=True)
    parser.add_argument("--approval-helper", type=Path, required=True)
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true")
    parser.add_argument("--generate", action="store_true", help="Generate the native family directly at a new assembly path")
    parser.add_argument("--run-beside", help="Exact authorized pre-existing SolidWorks generation (PID@UTC-start-ticks)")
    parser.add_argument("--disposable", action="store_true", required=True)
    parser.add_argument("--case", action="append", choices=("pilot", "settings", "whole-restore", *CASES, *OCCURRENCE_CASES),
                        help="One or more cases in order. Default is pilot then the full matrix.")
    parser.add_argument("--cam-mode", choices=("default", "active"), default="default",
                        help="Qualify lightweight behavior with the exact native CAM module observed.")
    parser.add_argument("--expect-occurrence-refusal", action="store_true",
                        help="Reproduce the current preflight refusal instead of expecting occurrence support.")
    args = parser.parse_args()
    default_revision = REVISIONS[args.year]
    args.revision = args.revision or default_revision
    major = default_revision.split(".")[0]
    if not re.fullmatch(rf"{major}\.[0-9]+\.[0-9]+", args.revision):
        parser.error("--revision must identify an exact revision of the selected SolidWorks year.")
    args.excluded_pid = None
    args.pre_existing = None
    if args.run_beside:
        if not re.fullmatch(r"[1-9][0-9]*@[1-9][0-9]*", args.run_beside):
            parser.error("--run-beside requires PID@UTC-start-ticks.")
        args.excluded_pid, ticks = map(int, args.run_beside.split("@", 1))
        args.pre_existing = {"pid": args.excluded_pid, "startTimeUtcTicks": ticks}
    args.fixture_launcher = args.app / "e3-assembly-experiments.ps1"
    if not args.fixture_launcher.is_file() or args.fixture_launcher.read_bytes() != (TOOLS / args.fixture_launcher.name).read_bytes():
        parser.error("The installed app must include a local copy of the reviewed fixture launcher.")
    cases = args.case or ("pilot", *CASES)
    if "virtual-saved" in cases and (not args.generate or cases != ["virtual-saved"] or args.expect_occurrence_refusal):
        parser.error("The saved virtual acceptance case requires --generate and an exclusive fresh native family.")
    if args.cam_mode != "default" and (cases != ["lightweight"] or args.expect_occurrence_refusal):
        parser.error("CAM qualification requires the explicit lightweight case and its own expectation.")
    if args.expect_occurrence_refusal and any(case not in OCCURRENCE_CASES for case in cases):
        parser.error("--expect-occurrence-refusal requires explicit occurrence --case values.")
    if len(set(cases)) != len(cases):
        parser.error("Run each case once per receipt directory.")
    if not re.fullmatch(rf"C:\\SwAgentSpikes\\x3-live-assembly-{args.year}-[a-f0-9]{{12}}\\Drive\.SLDASM",
                        windows(args.assembly), flags=re.IGNORECASE):
        parser.error("Supply the exact qualified synthetic family for this SolidWorks year.")
    family = (args.assembly, *(args.assembly.parent / name for name in ("Anchor.SLDPRT", "Drive.SLDPRT", "Follower.SLDPRT")))
    hashes = None if args.generate else {windows(path).casefold(): sha256(path.read_bytes()).hexdigest() for path in family}
    args.output.mkdir()
    for case in cases:
        hashes = qualify_case(args, case, family, hashes)


if __name__ == "__main__":
    main()
