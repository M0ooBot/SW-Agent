#!/usr/bin/env python3
"""Measure a guarded test-1 study worker alongside the visible user-slot worker on Windows."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
import json
from math import isclose
from pathlib import Path
from runpy import run_path
from secrets import token_hex
import subprocess
from threading import Event, Lock, Thread
from time import monotonic, sleep
from uuid import uuid4

import pywintypes
import win32gui
import win32process


TOOLS = Path(__file__).resolve().parent


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def powershell(command):
    return subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
                          check=True, capture_output=True, text=True, timeout=15).stdout.strip()


def solidworks_generations():
    return json.loads(powershell(
        "$rows = @(Get-Process SLDWORKS -ErrorAction SilentlyContinue | ForEach-Object {"
        "  @{pid=$_.Id; ticks=$_.StartTime.ToUniversalTime().Ticks.ToString(); exe=$_.Path}"
        "}); ConvertTo-Json -Compress -InputObject $rows"))


def generation(process):
    matches = [row for row in solidworks_generations() if row["pid"] == process.pid]
    require(len(matches) == 1 and process.poll() is None, f"Owned process {process.pid} no longer exists.")
    return matches[0]


def owned_windows(pid):
    samples = []

    def observe(handle, _):
        try:
            _, owner = win32process.GetWindowThreadProcessId(handle)
            if owner == pid:
                left, top, right, bottom = win32gui.GetWindowRect(handle)
                samples.append(dict(hwnd=handle, visible=bool(win32gui.IsWindowVisible(handle)),
                                    iconic=bool(win32gui.IsIconic(handle)), title=win32gui.GetWindowText(handle),
                                    windowClass=win32gui.GetClassName(handle), x=left, y=top,
                                    width=right-left, height=bottom-top))
        except pywintypes.error as error:
            if error.winerror != 1400:
                raise
        return True

    win32gui.EnumWindows(observe, None)
    return samples


def terminate_owned(process, identity):
    if process.poll() is not None:
        return
    require(generation(process) == identity, "Refusing to close a SolidWorks generation the test does not own.")
    process.terminate()
    process.wait(timeout=20)


def launch(exe, *, hidden):
    startup = subprocess.STARTUPINFO()
    if hidden:
        startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        startup.wShowWindow = subprocess.SW_HIDE
    began = monotonic()
    # The application's own background flag is documented in SOLIDWORKS Task Scheduler Help.
    process = subprocess.Popen([str(exe), *(["/b"] if hidden else [])], startupinfo=startup)
    try:
        identity = generation(process)
        return process, identity, began
    except Exception:
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=20)
        raise


def shown_windows(rows):
    return [row for row in rows if row["visible"] and not row["iconic"] and row["width"] > 0 and row["height"] > 0]


class WindowTrace:
    def __init__(self, pid, start):
        self.pid = pid
        self.start = start
        self.events = []
        self.error = None
        self.lock = Lock()
        self.stop = Event()
        self.reader = Thread(target=self.sample, daemon=True)
        self.reader.start()

    def sample(self):
        previous = None
        try:
            while not self.stop.is_set():
                current = shown_windows(owned_windows(self.pid))
                if current != previous:
                    with self.lock:
                        self.events.append(dict(seconds=monotonic() - self.start, windows=current))
                    previous = current
                self.stop.wait(0.1)
        except pywintypes.error as error:
            self.error = str(error)

    def snapshot(self):
        with self.lock:
            return list(self.events)

    def close(self):
        self.stop.set()
        self.reader.join(timeout=5)


def blocking_windows(rows, startup_notifications):
    # Only the exact observed startup windows may persist through the independent mechanism test.
    return [row for row in shown_windows(rows) if row["hwnd"] not in startup_notifications or
            row["windowClass"] != "swBalloonTip" or row["title"]]


def settle_hidden(trace):
    deadline = monotonic() + 25
    while monotonic() < deadline:
        if trace.error:
            raise RuntimeError(f"Study window sampling failed: {trace.error}")
        events = trace.snapshot()
        now = monotonic() - trace.start
        if events and not events[-1]["windows"] and now - events[-1]["seconds"] >= 3:
            return now
        sleep(0.25)
    raise TimeoutError(f"Study windows did not become continuously hidden: {trace.snapshot()}")


def step_geometry(path):
    from OCP.Bnd import Bnd_Box
    from OCP.BRepBndLib import BRepBndLib
    from OCP.BRepGProp import BRepGProp
    from OCP.GProp import GProp_GProps

    shape = run_path(str(TOOLS / "e3-planar-step-mapping.py"))["read_step"](path)
    bounds = Bnd_Box()
    BRepBndLib.AddOptimal_s(shape, bounds, False, False)
    start_x, start_y, start_z, end_x, end_y, end_z = bounds.Get()
    volume = GProp_GProps()
    BRepGProp.VolumeProperties_s(shape, volume)
    return dict(extentsMm=[end_x-start_x, end_y-start_y, end_z-start_z], volumeMm3=volume.Mass())


def wait_for(query, timeout, message):
    deadline = monotonic() + timeout
    while monotonic() < deadline:
        if value := query():
            return value
        sleep(0.25)
    raise TimeoutError(message)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path, help="Probe-enabled Windows bridge directory")
    parser.add_argument("solidworks", type=Path, help="Actual installed SolidWorks 2026 executable")
    parser.add_argument("fixture_run", help="Clean Spike02 source for the independent visible user fixture")
    parser.add_argument("evidence", type=Path)
    parser.add_argument("--capture-manifest", type=Path, help="Verified E3 capture receipt. Omit to measure startup only.")
    parser.add_argument("--retained-source", action="store_true",
                        help="Reuse only the original disposable generation named in the capture receipt.")
    parser.add_argument("--prepare-background", action="store_true",
                        help="Measure official API background mode on the exact empty study worker.")
    parser.add_argument("--cad-only-despite-notification", action="store_true",
                        help="Measure CAD independently if only the known nonmodal startup notification remains.")
    args = parser.parse_args()

    require(args.solidworks.is_file() and args.solidworks.name.casefold() == "sldworks.exe",
            "Supply the executable for the installed SolidWorks 2026.")
    running = solidworks_generations()
    manifest = None
    manifest_hash = None
    if args.capture_manifest:
        manifest_bytes = args.capture_manifest.read_bytes()
        manifest = json.loads(manifest_bytes)
        manifest_hash = sha256(manifest_bytes).hexdigest()
        require(manifest.get("verified") and manifest.get("capturePublished"), "Expected a published, verified study manifest.")
    borrowed_user = None
    if args.retained_source:
        require(manifest is not None and len(running) == 1, "Expected only the retained disposable source generation.")
        borrowed_user = running[0]
        require(borrowed_user["pid"] == manifest["sourcePid"] and
                borrowed_user["ticks"] == str(manifest["sourceStartUtcTicks"]) and
                Path(borrowed_user["exe"]) == args.solidworks, "The running generation is not the retained fixture owner.")
    else:
        require(running == [], "This proof requires no SolidWorks processes at startup.")
    args.tray = False
    instance = "e3slots" + uuid4().hex[:12]
    study_id = f"study-spike-{uuid4().hex}"
    evidence = dict(instance=instance, studyId=study_id,
                    captureManifest=str(args.capture_manifest) if args.capture_manifest else None,
                    captureManifestSha256=manifest_hash, studyLaunchMode="/b and SW_HIDE", passed=False)
    mcp_tools = run_path(str(TOOLS / "e2-holdoff-probe.py"))
    connect, open_shim = mcp_tools["connect"], mcp_tools["open_shim"]
    service_tools = run_path(str(TOOLS / "e3-live-service-proof.py"))
    connect_service, poll = service_tools["connect_service"], service_tools["poll"]
    sid = powershell("[Security.Principal.WindowsIdentity]::GetCurrent().User.Value")
    pipe = rf"\\.\pipe\SwAgent-{sid}-{instance}"
    token = token_hex(32)
    with args.evidence.open("x", encoding="utf-8") as report:
        try:
            with ExitStack() as stack:
                if borrowed_user:
                    user_generation = borrowed_user
                else:
                    user, user_generation, user_started = launch(args.solidworks, hidden=False)
                    stack.callback(terminate_owned, user, user_generation)
                user_pid = user_generation["pid"]
                evidence["user"] = user_generation
                initial = wait_for(
                    lambda: [w for w in owned_windows(user_pid) if w["visible"] and "2026" in w["title"]],
                    45, "The visible disposable user instance did not open its normal main window.")
                evidence["userWindowsBeforeStudy"] = initial
                evidence["userStartupSeconds"] = None if borrowed_user else monotonic() - user_started

                study, study_generation, study_started = launch(args.solidworks, hidden=True)
                stack.callback(terminate_owned, study, study_generation)
                trace = WindowTrace(study.pid, study_started)

                def save_windows():
                    trace.close()
                    evidence["studyWindowTransitions"] = trace.snapshot()
                    if trace.error:
                        evidence["studyWindowSamplingError"] = trace.error

                stack.callback(save_windows)
                evidence["study"] = study_generation
                actual = {row["pid"]: row for row in solidworks_generations()}
                require(user_generation != study_generation and actual == {user_pid: user_generation, study.pid: study_generation},
                        "The requested study launch did not produce exactly two owned SolidWorks generations.")
                args.pid, args.utc_start_ticks = user_pid, user_generation["ticks"]
                tool = connect(args, stack, instance=instance, expected_documents=3 if borrowed_user else 0, bridge_options=(
                    "--test-allow", f"{study.pid}@{study_generation['ticks']}",
                    "--test-slots", "1", "--test-slot-sw-pid", f"test-1={study.pid}",
                ))

                def fixture(action, **fields):
                    reply = tool("test_job", what="undoProbe", args={"action": action, **fields}, timeoutSeconds=75)
                    require(reply.get("ok"), f"User fixture {action} failed: {reply}")
                    return reply["value"]

                def release_retained():
                    evidence["userCleanup"] = fixture("releaseStudyFixture", manifest=str(args.capture_manifest))
                    require(tool("sw_query", code="OpenDocuments().Count").get("value") == 0,
                            "The retained original fixture did not close cleanly.")

                if borrowed_user:
                    stack.callback(release_retained)

                def study_read():
                    value = tool("sw_query", slot="test-1", code="OpenDocuments().Count", deadline=monotonic() + 15)
                    return value if value.get("ok") and value.get("value") == 0 else None

                evidence["initialStudyRead"] = wait_for(study_read, 45, "The study slot did not bind an empty second instance.")
                evidence["studyStartupToReadSeconds"] = monotonic() - study_started
                evidence["studyWindowsAtReady"] = owned_windows(study.pid)
                if args.prepare_background:
                    background = tool("test_job", what="studyVariantProbe", slot="test-1", args={
                        "pid": study.pid, "started": int(study_generation["ticks"]), "prepareBackground": True,
                    }, timeoutSeconds=15)
                    evidence["backgroundMode"] = background
                    require(background.get("ok") and background["value"]["backgroundAfter"] and
                            not background["value"]["visibleAfter"], f"Study background preparation failed: {background}")

                startup_notifications = set()
                try:
                    evidence["studySettledHiddenSeconds"] = settle_hidden(trace)
                except TimeoutError:
                    if manifest is None or not args.cad_only_despite_notification:
                        raise
                    remaining = shown_windows(owned_windows(study.pid))
                    startup_notifications = {row["hwnd"] for row in remaining if row["windowClass"] == "swBalloonTip" and not row["title"]}
                    if blocking_windows(remaining, startup_notifications):
                        raise
                    evidence["studySettledHiddenSeconds"] = None
                    evidence["knownNonmodalStartupNotifications"] = remaining
                evidence["startupWasHidden"] = not any(item["windows"] for item in trace.snapshot())
                require(generation(study) == study_generation, "The study process generation changed before dispatch.")
                if manifest is None:
                    evidence["passed"] = evidence["startupWasHidden"]
                    return 0 if evidence["passed"] else 2

                if borrowed_user:
                    expected_paths = {item["path"].casefold() for item in manifest["originalInputs"]}
                    original_child = manifest["originalInputs"][1]["path"].casefold()
                else:
                    fixture("prepare", pid=user_pid, fixtureRun=args.fixture_run)
                    setup = fixture("prepareOpenStep", fixture="dimension")
                    evidence["visibleControl"] = setup["live"]
                    expected_paths = {setup["live"]["path"].casefold()}
                    original_child = setup["live"]["path"].casefold()

                def user_documents(documents):
                    return ({item["Path"].casefold() for item in documents} == expected_paths and
                            any(item["Path"].casefold() == original_child and item["Dirty"] for item in documents))

                try:
                    queries, finished = [], {}
                    _, edit_tool = open_shim(args, stack, instance, monotonic() + 15) if borrowed_user else (None, None)

                    def timed(key, call, **fields):
                        try:
                            return call("test_job", **fields)
                        finally:
                            finished[key] = monotonic()

                    with ThreadPoolExecutor(max_workers=2) as pool:
                        begin = monotonic()
                        edit_future = None
                        future = pool.submit(timed, "study", tool, what="studyVariantProbe", slot="test-1", args={
                            "pid": study.pid,
                            "started": int(study_generation["ticks"]),
                            "captureManifest": str(args.capture_manifest),
                            "captureSha256": manifest_hash,
                            "outputLeaf": "variant.step",
                            "dimensionMetres": 0.034,
                        }, timeoutSeconds=90, deadline=monotonic() + 135)
                        with connect_service(pipe, token) as service:
                            while not future.done():
                                tick = monotonic()
                                ack = service.request("submit", requestKey=f"parallel-{len(queries)}",
                                                      operation="listOpenDocuments", input={}, studyId=study_id)
                                receipt, _ = poll(service, ack["id"], lambda row: row["state"] == "done", seconds=15, interval=0.1)
                                outcome = receipt["outcome"]
                                require(outcome.get("ok") and user_documents(outcome["value"]),
                                        f"The study slot blocked or changed the visible user model: {receipt}")
                                queries.append(dict(id=ack["id"], elapsedMs=(monotonic() - tick) * 1000,
                                                    overlapped=not future.done()))
                                require(not blocking_windows(owned_windows(study.pid), startup_notifications),
                                        "A blocking or unrecognized study window appeared while CAD was active.")
                                if borrowed_user and not future.done() and edit_future is None:
                                    edit_future = pool.submit(timed, "originalEdit", edit_tool, what="undoProbe", args={
                                        "action": "editRetainedStudyFixture", "manifest": str(args.capture_manifest),
                                    }, timeoutSeconds=75)
                        result = future.result()
                        if edit_future:
                            evidence["originalEdit"] = edit_future.result()
                            evidence["originalEditFinishedBeforeStudy"] = finished["originalEdit"] < finished["study"]
                    require(trace.error is None, f"Study window sampling failed: {trace.error}")
                    evidence["studyElapsedSeconds"] = finished["study"] - begin
                    visible_during_cad = [row for row in trace.snapshot() if row["windows"] and
                                          begin - trace.start <= row["seconds"] <= finished["study"] - trace.start]
                    trace_events = trace.snapshot()
                    active_before = [row for row in trace_events if row["seconds"] < begin - trace.start]
                    if active_before and active_before[-1]["windows"]:
                        visible_during_cad.insert(0, active_before[-1])
                    evidence["studyVisibleDuringCad"] = visible_during_cad
                    require(not any(blocking_windows(row["windows"], startup_notifications)
                                    for row in visible_during_cad),
                            f"A blocking or unrecognized study window appeared during the variant job: {visible_during_cad}")
                    evidence["userReadLatency"] = queries
                    evidence["studyResult"] = result
                    require(result.get("ok"), f"The private study rebuild failed: {result}")
                    variant = result["value"]
                    step = Path(variant["stepPath"])
                    require(step.is_relative_to(args.capture_manifest.parent), "The reported STEP escaped its run.")
                    snapshot = step.read_bytes()
                    require(sha256(snapshot).hexdigest() == variant["stepSha256"].lower() and
                            isclose(variant["capturedDepthMetres"], manifest["capturedChildDepthMetres"], abs_tol=1e-8) and
                            isclose(variant["variantDepthMetres"], 0.034, abs_tol=1e-8) and
                            variant["remainingDocuments"] == 0, "The study receipt did not bind the verified input and output.")
                    archive = args.evidence.with_suffix(".step")
                    with archive.open("xb") as output:
                        output.write(snapshot)
                    evidence["stepArchive"] = str(archive)
                    evidence["stepGeometry"] = step_geometry(archive)
                    require(any(isclose(extent, 34.0, rel_tol=0, abs_tol=1e-4)
                                for extent in evidence["stepGeometry"]["extentsMm"]),
                            "The isolated STEP does not independently measure the 34 mm variant.")
                    require(any(query["overlapped"] for query in queries), "No user read completed while the study job was active.")
                    if borrowed_user:
                        edit = evidence.get("originalEdit", {})
                        edited = edit.get("value", {})
                        require(edit.get("ok") and isclose(edited["userDepthMetres"], 0.035, abs_tol=1e-8) and
                                edited["originalDiskPreserved"] and edited["capturedBytesPreserved"],
                                "The guarded visible-original edit did not preserve both saved and captured bytes.")
                        evidence["originalReadbackDuringStudyCad"] = (
                            int(variant["startedCadUtcTicks"]) <= int(edited["userReadbackUtcTicks"]) <=
                            int(variant["finishedCadUtcTicks"]))
                    else:
                        require(fixture("sample", fixture="dimension") == setup["live"],
                                "The study changed or saved the visible control.")

                    # Stop precisely the process this test started, then exercise both existing slots.
                    terminate_owned(study, study_generation)
                    evidence["studyAfterLoss"] = wait_for(
                        lambda: (reply if (reply := tool("sw_query", slot="test-1", code="OpenDocuments().Count",
                                                        deadline=monotonic() + 12)).get("error", {}).get("code")
                                 == "sw_not_running" else None),
                        30, "The study slot continued returning live data after its exact generation exited.")
                    reply = tool("sw_query", code="OpenDocuments()")
                    evidence["userAfterStudyLoss"] = reply
                    require(reply.get("ok") and user_documents(reply["value"]) and
                            user_generation in solidworks_generations(), "The user slot did not survive study process loss.")
                    if borrowed_user:
                        require(evidence["originalReadbackDuringStudyCad"],
                                "The measured original edit readback did not overlap the study's CAD interval.")
                finally:
                    if not borrowed_user:
                        evidence["userCleanup"] = fixture("reopenRecordedCapture", fixture="dimension",
                                                          cleanupToken=setup["cleanupToken"])
                if not borrowed_user:
                    require(isclose(evidence["userCleanup"]["depthMetres"], 0.025, abs_tol=1e-8) and
                            evidence["userCleanup"]["saveFlag"] is False, "The visible saved-source control changed.")
                    require(tool("sw_query", code="OpenDocuments().Count").get("value") == 0,
                            "The visible control did not close cleanly.")
            evidence["cadMechanismPassed"] = True
            evidence["passed"] = evidence["startupWasHidden"] and not evidence["studyVisibleDuringCad"]
            return 0 if evidence["passed"] else 2
        except Exception as error:
            evidence["failure"] = str(error)
            raise
        finally:
            try:
                evidence["remainingSolidWorks"] = solidworks_generations()
            except (subprocess.SubprocessError, ValueError) as error:
                evidence["remainingSolidWorksError"] = str(error)
            report.write(json.dumps(evidence, indent=2) + "\n")


if __name__ == "__main__":
    raise SystemExit(main())
