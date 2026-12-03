"""Qualify frontend process loss while the isolated Echo worker owns a native read."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from ctypes import POINTER, WinDLL, WinError, byref, get_last_error
from ctypes.wintypes import BOOL, FILETIME, HANDLE
from datetime import datetime, timezone
from hashlib import sha256
import json
import os
from pathlib import Path
import re
from time import monotonic, sleep

import psutil
import win32api
import win32con
import win32event
import win32process

_get_process_times = WinDLL("kernel32", use_last_error=True).GetProcessTimes
_get_process_times.argtypes = [HANDLE, POINTER(FILETIME), POINTER(FILETIME), POINTER(FILETIME), POINTER(FILETIME)]
_get_process_times.restype = BOOL


def require(ok, reason):
    if not ok:
        raise RuntimeError(str(reason))

@contextmanager
def owned_handle(handle):
    try:
        yield handle
    finally:
        handle.Close()



def creation_filetime(handle):
    times = [FILETIME() for _ in range(4)]
    if not _get_process_times(int(handle), *(byref(time) for time in times)):
        raise WinError(get_last_error())
    return (times[0].dwHighDateTime << 32) | times[0].dwLowDateTime


def status_filetime(value):
    # The seventh fractional digit is preserved separately since datetime stops at microseconds.
    precise = re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{6}(\d)\+00:00", value)
    require(precise, "The isolated bridge did not report a precise UTC creation time.")
    elapsed = datetime.fromisoformat(value) - datetime(1601, 1, 1, tzinfo=timezone.utc)
    return (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + elapsed.microseconds * 10 + int(precise[1])


def capture_frontend(bridge, bridge_identity, executable, starts, *, expected_starts, can_retire):
    pids = starts.read_text(encoding="utf-8").splitlines()
    require(len(pids) == expected_starts and all(re.fullmatch("[1-9][0-9]*", pid) for pid in pids), pids)
    pid = int(pids[-1])
    require(pid not in (os.getpid(), bridge.pid) and bridge.poll() is None, "The isolated bridge is no longer running.")
    access = win32con.PROCESS_QUERY_INFORMATION | win32con.SYNCHRONIZE
    if can_retire:
        access |= win32con.PROCESS_TERMINATE
    handle = win32api.OpenProcess(access, False, pid)
    try:
        with owned_handle(win32api.OpenProcess(win32con.PROCESS_QUERY_INFORMATION, False, bridge.pid)) as parent:
            creation = creation_filetime(parent)
        require(bridge_identity["pid"] == bridge.pid and creation == status_filetime(bridge_identity["start"]),
                "The captured parent generation differs from the isolated bridge.")
        process = psutil.Process(pid)
        actual_exe = Path(process.exe()).resolve(strict=True)
        argv = process.cmdline()
        frontend_start = creation_filetime(handle)
        require(actual_exe == executable and len(argv) == 3 and Path(argv[0]).resolve(strict=True) == executable
                and argv[1:] == ["--fake-extension", "qualification"] and process.ppid() == bridge.pid
                and process.username().casefold() == psutil.Process().username().casefold()
                and frontend_start > creation and win32event.WaitForSingleObject(handle, 0) == win32event.WAIT_TIMEOUT
                and bridge.poll() is None, "The fixture start does not identify an isolated, live Echo frontend child.")
        return handle, {"pid": pid, "creationFileTime": frontend_start, "parentPid": bridge.pid,
                        "parentCreationFileTime": creation, "executable": str(actual_exe)}
    except BaseException:
        handle.Close()
        raise


def verify_native_receipt(owner, observer, job_id, expected_result, digest, evidence):
    owner_history = owner("sw_changes_list")
    owner_rows = [dict(zip(owner_history["columns"], row, strict=True)) for row in owner_history["rows"]]
    matching = [row for row in owner_rows if row["id"] == job_id]
    require(len(matching) == 1 and matching[0]["outcome"] == "ok" and
            all(matching[0]["extension"].get(key) == value for key, value in
                {"id": "echo", "entry": "revision", "digest": digest}.items()), owner_history)
    foreign_history = observer("sw_changes_list")
    id_column = foreign_history["columns"].index("id")
    require(all(row[id_column] != job_id for row in foreign_history["rows"]), foreign_history)
    foreign = observer("sw_change", id=job_id, waitSeconds=0)
    require(foreign.get("ok") is False and foreign.get("error", {}).get("code") in {"not_owner", "not_found"}
            and "jobHash" not in foreign and "value" not in foreign, foreign)
    evidence["foreignLookup"] = foreign["error"]["code"]
    replayed = owner("sw_change", id=job_id, waitSeconds=0)
    require(replayed.get("ok") and replayed.get("value") == expected_result["value"]
            and replayed.get("jobHash") == expected_result["jobHash"], replayed)
    evidence.update(ownerHistory=matching[0], absentFromIndependentHistory=True, replayed=replayed)


def prove(root, package, gate, bridge, bridge_identity, owner_rpc, owner, observer, destination, revision, evidence):
    def call(name, /, **arguments):
        result = owner_rpc("tools/call", {"name": name, "arguments": arguments}, deadline=monotonic() + 25)
        return json.loads(result["content"][0]["text"])

    def read_status():
        status = json.loads((root / "status.json").read_bytes())
        require(status["bridge"] == bridge_identity and bridge.poll() is None, "The isolated bridge generation changed.")
        return status

    starts = gate.parent / "starts"
    arm, entered, release = (Path(f"{gate}.{suffix}") for suffix in ("arm", "entered", "release"))
    require(not any(path.exists() for path in (arm, entered, release)), "Expected an unused read gate.")
    home = root / "extensions" / "echo" / "1.0.0"
    inventory_bytes = (home / "package.json").read_bytes()
    require(sha256(inventory_bytes).hexdigest() == package["inventoryDigest"], "The fixture inventory changed after acceptance.")
    hashes = {item["path"]: item["sha256"] for item in json.loads(inventory_bytes)["files"]}
    executable = (home / "frontend" / "SwAgent.Host.exe").resolve(strict=True)
    require(executable.is_relative_to(home.resolve()) and
            sha256(executable.read_bytes()).hexdigest() == hashes["frontend/SwAgent.Host.exe"],
            "The isolated frontend executable is not the accepted fixture.")
    owner_echo = owner("echo_add", a=4, b=3)
    require(owner_echo.get("ok") and owner_echo.get("sum") == 7 and owner_echo.get("sessionLabel"), owner_echo)
    label = owner_echo["sessionLabel"]
    with ThreadPoolExecutor(max_workers=1) as pool:
        with arm.open("x", encoding="ascii"):
            pass
        try:
            submitted = pool.submit(call, "echo_revision", model=str(destination))
            initial = evidence["initialRoute"] = submitted.result(timeout=26)
            route_id = initial.get("id", "")
            require(initial.get("pending") and re.fullmatch("e_[0-9a-f]{32}", route_id), initial)
            expected_worker = (Path(bridge.args[0]).resolve().parent / "worker" / "SwAgent.Host.exe").resolve(strict=True)
            workers = [child for child in psutil.Process(bridge.pid).children()
                       if Path(child.exe()).resolve() == expected_worker]
            require(len(workers) == 1, "Expected the isolated bridge's one native worker.")
            worker = workers[0]
            limit = monotonic() + 8
            while monotonic() < limit:
                status = read_status()
                active = [item for item in status["extensionCalls"] if item["id"] == route_id and
                          item["tool"] == "echo_revision" and item["extension"] == "echo"
                          and item["stage"] == "acting" and item["session"] == label]
                running = status["running"] or {}
                try:
                    announced_pid = entered.read_bytes()
                except (FileNotFoundError, PermissionError):
                    announced_pid = b""
                if (active and running.get("stage") == "acting"
                        and announced_pid == str(worker.pid).encode("ascii") and worker.is_running()):
                    break
                sleep(.1)
            else:
                raise TimeoutError("The exact routed native read never reached its worker gate.")
            job_id = running.get("id", "")
            attribution = running.get("service", {})
            expected = {"id": "echo", "entry": "revision", "digest": package["digest"]}
            require(re.fullmatch("j_[0-9A-HJKMNP-TV-Z]{26}", job_id)
                    and all(running["extension"].get(key) == value for key, value in expected.items())
                    and attribution.get("initiatingSession") == label and attribution.get("extension") == "echo",
                    running)
            observed = observer("sw_status", deadline=monotonic() + 5)
            jobs = [slot["running"] for slot in observed.get("queue", []) if slot.get("running")]
            independent = next((job for job in jobs if job.get("jobId") == job_id), None)
            require(independent and independent.get("stage") == "acting"
                    and independent.get("service", {}).get("initiatingSession") == label
                    and independent.get("yours") is not True, observed)
            evidence["actingRoute"] = active[0]
            evidence["actingNativeJob"] = running
            evidence["independentQueueJob"] = independent
            evidence["actingWorkerPid"] = worker.pid
            handle, frontend = capture_frontend(bridge, bridge_identity, executable, starts,
                                                expected_starts=1, can_retire=True)
            with owned_handle(handle):
                current = read_status()
                require(current["sessions"]["agent"] == 2 and (current["running"] or {}).get("id") == job_id
                        and (current["running"] or {}).get("stage") == "acting"
                        and [item["id"] for item in current["extensionCalls"]] == [route_id]
                        and worker.is_running()
                        and evidence["actingWorkerPid"] not in (frontend["pid"], bridge.pid, current["solidWorks"]["pid"])
                        and not release.exists(), "The exclusive routed read is no longer eligible for the exit probe.")
                evidence["originalFrontend"] = frontend
                # This handle already belongs to the verified process generation. No PID lookup occurs here.
                win32api.TerminateProcess(handle, 70)
                require(win32event.WaitForSingleObject(handle, 5000) == win32event.WAIT_OBJECT_0
                        and win32process.GetExitCodeProcess(handle) == 70, "The isolated frontend did not exit.")
                evidence["frontendExitCode"] = 70
            failed = evidence["routeAfterFrontendExit"] = owner("sw_change", id=route_id, waitSeconds=1,
                                                               deadline=monotonic() + 9)
            require(failed.get("ok") is False and failed.get("error", {}).get("code") == "extension_unavailable", failed)
            pending = evidence["nativeJobAfterFrontendExit"] = call("sw_change", id=job_id, waitSeconds=0)
            require(pending.get("pending") and pending.get("stage") == "acting" and pending.get("id") == job_id, pending)
        finally:
            with release.open("x", encoding="ascii"):
                pass
    complete = evidence["nativeJobComplete"] = owner("sw_change", id=job_id, waitSeconds=3, deadline=monotonic() + 20)
    require(complete.get("ok") and complete.get("value", {}).get("revision") == revision
            and complete["value"].get("dependency") == "1.0.0.0" and complete.get("jobHash"), complete)
    verify_native_receipt(owner, observer, job_id, complete, package["digest"],
                          evidence.setdefault("ownerReceipt", {}))
    resumed = evidence["callThroughReplacement"] = owner("echo_add", a=14, b=23)
    require(resumed.get("ok") and resumed.get("sum") == 37 and resumed.get("sessionLabel") == label, resumed)
    replacement_handle, replacement = capture_frontend(bridge, bridge_identity, executable, starts,
                                                       expected_starts=2, can_retire=False)
    replacement_handle.Close()
    require(replacement["pid"] != frontend["pid"] and replacement["creationFileTime"] > frontend["creationFileTime"], replacement)
    evidence["replacementFrontend"] = replacement
