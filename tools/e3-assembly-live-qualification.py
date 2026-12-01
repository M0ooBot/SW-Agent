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

from e3_assembly_live_matrix import CASES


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
    fixture_state = case if case in ("busy", "unprotected") else "clean"
    launch = ["powershell.exe", "-NoProfile", "-File", windows(args.fixture_launcher),
              "-Year", args.year, "-FixturePath", windows(args.assembly), "-FixtureState", fixture_state,
              "-SpikeExe", windows(args.spike)]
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
            ready = [item for item in read_events(fixture_log) if item.get("ev") == "qualificationFixture.ready"]
            if len(ready) == 1:
                break
        sleep(.35)
    else:
        raise TimeoutError(f"Fixture never became ready. Inspect {launcher_log} before any additional CAD launch.")

    (ready,) = ready
    release = native_path(ready["release"])
    pid = ready["pid"]
    if (pid <= 0 or pid == args.excluded_pid or ready["utcStartTicks"] <= 0 or ready["revision"] != REVISIONS[args.year] or
            ready.get("preExisting") != args.pre_existing or
            ready["fixtureState"] != fixture_state or ready["target"].casefold() != windows(args.assembly).casefold() or
            not release.is_relative_to(fixture_root / "data" / "runs") or release.name != "release-fixture"):
        raise RuntimeError(f"The ready receipt cannot bind an owned fixture. See {fixture_log}.")

    try:
        if hashes is None:
            hashes = {windows(path).casefold(): sha256(path.read_bytes()).hexdigest() for path in family}
        if {path.casefold(): digest.lower() for path, digest in ready["hashes"].items()} != hashes:
            raise RuntimeError("The parked native fixture does not match the qualified saved family.")
        command = [sys.executable, str(TOOLS / "e3-assembly-live-edit.py"), str(args.app), str(pid),
                   str(ready["utcStartTicks"]), str(result), "--revision", REVISIONS[args.year],
                   "--assembly", str(args.assembly), "--approval-helper", str(args.approval_helper),
                   "--fixture-log", str(fixture_log), "--disposable"]
        focused_options = {"pilot": ["--settings", "--recycle-cleanup"],
                           "settings": ["--settings-only"], "whole-restore": ["--whole-restore-only"]}
        command += focused_options.get(case, ["--matrix", case])
        if args.allow_unavailable_input_desktop:
            command.append("--allow-unavailable-input-desktop")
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
        discarded = any(event.get("ev") == "qualificationFixture.discarded" and event.get("pid") == pid and
                        event.get("documentCount") == 0 for event in evidence)
        exited = any(event.get("ev") == "stop.done" and event.get("pid") == pid and event.get("exited") is True and
                     event.get("exitCode") == 0 for event in evidence)
        if (not discarded or not exited or len(complete) != 1 or complete[0].get("changedSavedFiles") != [] or
                len(final_stage) != 1 or final_stage[0].get("fixtureState") != fixture_state or
                any(event.get("ev") in ("run.failed", "run.cancelled") for event in evidence)):
            raise RuntimeError(f"Owned cleanup requires closed documents and a verified exit. See {fixture_log}.")
        print(f"{args.year} {case}: exact fixture PID {pid} disposed ({fixture_log})", flush=True)

    if completed.returncode != 0:
        raise RuntimeError(f"Installed client failed. See {result} and {case}.client.txt under {args.output}.")
    if not json.loads(result.read_text(encoding="utf-8")).get("passed"):
        raise RuntimeError(f"Installed client did not prove success. See {result}.")
    return hashes


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("year", choices=REVISIONS)
    parser.add_argument("assembly", type=Path)
    parser.add_argument("app", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--spike", type=Path, required=True)
    parser.add_argument("--approval-helper", type=Path, required=True)
    parser.add_argument("--allow-unavailable-input-desktop", action="store_true")
    parser.add_argument("--generate", action="store_true", help="Generate the native family directly at a new assembly path")
    parser.add_argument("--run-beside", help="Exact authorized pre-existing SolidWorks generation (PID@UTC-start-ticks)")
    parser.add_argument("--disposable", action="store_true", required=True)
    parser.add_argument("--case", action="append", choices=("pilot", "settings", "whole-restore", *CASES),
                        help="One or more cases in order. Default is pilot then the full matrix.")
    args = parser.parse_args()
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
