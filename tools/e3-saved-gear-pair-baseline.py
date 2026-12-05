#!/usr/bin/env python3
r"""Exercise public strict refusal on a saved assembly in a private CAD generation.

Operator setup: use an isolated Windows study desktop/profile and empty CAD
generation. Stage the matching Debug Smoke bridge, shim, and worker under
C:\SwAgentSpikes\<instance>\bin, with the isolated profile's LOCALAPPDATA
at C:\SwAgentSpikes\<instance>\p\AppData\Local. Start the private bridge
with --instance, --test-jobs, and --sw-pid plus one --test-allow PID@UTC-ticks.
Run from that profile. On completion the launcher owns process teardown.
If empty inventory cannot be verified, the launcher retains the scratch files and failure receipt.
"""

import argparse
from contextlib import ExitStack
from ctypes import byref, create_unicode_buffer, wintypes
from datetime import datetime, timezone
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import sys
from runpy import run_path
from subprocess import TimeoutExpired, run
from time import monotonic
from uuid import uuid4

TOOLS = Path(__file__).resolve().parent
TURN_EVIDENCE = run_path(str(TOOLS / "seeded-turn-evidence.py"))
MARKER = "historical-saved-pair-unexpected-user-callback"
PROTECTED_SPLINE_REFUSAL = "Sketch 'Tooth Space Sketch' includes a spline segment whose live geometry cannot be verified."
POPULATED_PREPARE = "preparePopulatedSeededAssembly"
SPLINE_EDIT_PREPARE = "prepareSplineEditSeededAssembly"
SPLINE_EDIT_VERIFY = "verifySplineEditSeededAssembly"
POPULATION_PROGRESS = "population-progress.jsonl"


def require(condition, detail):
    if not condition:
        raise RuntimeError(str(detail))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", type=Path, required=True)
    parser.add_argument("--instance", required=True)
    parser.add_argument("--data-root", type=Path, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--ticks", type=int, required=True)
    parser.add_argument("--revision", choices=("32.5.0", "34.0.0"), required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--qualified-population", type=Path)
    parser.add_argument("--rebuild-only-study", action="store_true")
    parser.add_argument("--spline-edit", action="store_true")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    require(not args.spline_edit or args.instance.startswith("e3populatedasm"),
            "The spline edit requires a dedicated populated assembly cohort.")
    qualification = turn_qualification_path(args)
    if qualification is not None:
        require(qualification.is_file() and str(qualification.resolve(strict=True)) == str(qualification),
                "The sealed prior populated receipt must be the canonical private file.")
        scope = ("Debug-only standalone full-depth rebuild study" if args.rebuild_only_study else
                 "Debug-only native seeded 20/60 turn diagnostic")
    elif args.spline_edit:
        scope = "public assembly gear-mate edit and restoring full-depth rebuild"
    elif args.instance.startswith("e3populatedasm"):
        scope = "clean native population and closure for the driven turn"
    elif args.instance.startswith("e3seededassembly"):
        scope = "saved empty assembly and declared 20/60 inputs"
    else:
        scope = "historical external 20/40 strict refusal baseline"
    report = {"passed": False, "scope": scope,
              "pid": args.pid, "revision": args.revision,
              "runner": {"executable": sys.executable, "localAppData": os.environ.get("LOCALAPPDATA")}}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            outcome = qualify(args, report)
            report["passed"] = outcome and not args.rebuild_only_study
            if args.rebuild_only_study:
                report["rebuildStudyCompleted"] = outcome and report.get("rebuildStudyJournal", {}).get("verified") is True
        except Exception as error:
            report["failure"] = str(error)
            report["scratchAuthorityEscaped"] = (
                "Scratch authority escaped:" in json.dumps(report) or
                ("inventoryBefore" in report and report["inventoryBefore"].get("value") != []))
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")
            output.flush()
            os.fsync(output.fileno())
    return 0 if report["passed"] or report.get("rebuildStudyCompleted") is True else 1


def process_proof(bridge_pid, cad_pid, evidence=None, expected=None):
    seeded = expected is not None
    shim_pid = expected["shimPid"] if seeded else 0
    script = rf"""
$ErrorActionPreference = 'Stop'
function ReadExact($procId) {{
    $process = Get-Process -Id $procId
    $identity = @{{pid = $process.Id; image = $process.Path; startTicks = [string]$process.StartTime.ToUniversalTime().Ticks}}
    if (${str(seeded).lower()}) {{
        $kernel = Get-CimInstance Win32_Process -Filter "ProcessId=$procId"
        if (!$kernel -or !$kernel.CommandLine -or !$kernel.ExecutablePath -or $kernel.ExecutablePath -ine $identity.image) {{
            throw "Could not corroborate process $procId."
        }}
        $identity.parent = $kernel.ParentProcessId
        $identity.commandLine = $kernel.CommandLine
    }}
    $identity
}}
$bridge = Get-CimInstance Win32_Process -Filter 'ProcessId={bridge_pid}'
$children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId={bridge_pid} AND Name='SwAgent.Host.exe'")
if (!$bridge -or !$bridge.CommandLine -or $children.Count -ne 1) {{ throw 'Expected the private bridge and its sole worker.' }}
$cads = @(Get-Process -Name SLDWORKS)
if ($cads.Count -ne 1 -or $cads[0].Id -ne {cad_pid}) {{ throw 'Expected the sole private SolidWorks process.' }}
$proof = @{{bridge = (ReadExact {bridge_pid}); worker = (ReadExact $children[0].ProcessId);
  cad = (ReadExact {cad_pid}); commandLine = $bridge.CommandLine}}
if (${str(seeded).lower()}) {{
    $proof.runner = ReadExact {os.getpid()}
    $proof.shim = ReadExact {shim_pid}
    try {{ $proof.mainWindowTelemetry = [string]$cads[0].MainWindowHandle.ToInt64() }} catch {{ }}
}} else {{ $proof.cadWindow = [string]$cads[0].MainWindowHandle.ToInt64() }}
$proof | ConvertTo-Json -Compress -Depth 3
"""
    try:
        result = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
                     capture_output=True, encoding="utf-8", timeout=20, check=False)
        require(result.returncode == 0 and len(result.stdout) <= 65536, "Kernel process query failed.")
        proof = json.loads(result.stdout)
    except (OSError, TimeoutExpired, ValueError, RuntimeError):
        if seeded:
            evidence["refusedAt"] = "kernel-process-query"
        raise RuntimeError("Could not read the bounded kernel process inventory.") from None
    if seeded:
        record_seeded_processes(evidence, proof, expected)
        return evidence
    proof["desktop"] = desktop_proof(int(proof["cadWindow"]), cad_pid)
    return proof


def native_process_proof(pid, start_ticks):
    from ctypes import WinDLL, POINTER, WinError

    kernel = WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    kernel.CloseHandle.restype = wintypes.BOOL
    kernel.IsWow64Process2.argtypes = (wintypes.HANDLE, POINTER(wintypes.USHORT), POINTER(wintypes.USHORT))
    kernel.IsWow64Process2.restype = wintypes.BOOL
    kernel.GetProcessTimes.argtypes = (wintypes.HANDLE,) + (POINTER(wintypes.FILETIME),) * 4
    kernel.GetProcessTimes.restype = wintypes.BOOL

    handle = kernel.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        raise WinError()
    try:
        times = [wintypes.FILETIME() for _ in range(4)]
        if not kernel.GetProcessTimes(handle, *(byref(value) for value in times)):
            raise WinError()
        born = times[0]
        ticks = (born.dwHighDateTime << 32 | born.dwLowDateTime) + 504911232000000000
        require(str(ticks) == start_ticks, f"Kernel process {pid} no longer has its reported creation time.")
        process_machine = wintypes.USHORT()
        native_machine = wintypes.USHORT()
        if not kernel.IsWow64Process2(handle, byref(process_machine), byref(native_machine)):
            raise WinError()
        return {"processMachine": process_machine.value, "nativeMachine": native_machine.value}
    finally:
        kernel.CloseHandle(handle)


def windows_argv(command):
    from ctypes import WinDLL, POINTER, WinError

    shell32 = WinDLL("shell32", use_last_error=True)
    kernel32 = WinDLL("kernel32", use_last_error=True)
    shell32.CommandLineToArgvW.argtypes = (wintypes.LPCWSTR, POINTER(wintypes.INT))
    shell32.CommandLineToArgvW.restype = POINTER(wintypes.LPWSTR)
    kernel32.LocalFree.argtypes = (wintypes.HLOCAL,)
    kernel32.LocalFree.restype = wintypes.HLOCAL
    count = wintypes.INT()
    argv = shell32.CommandLineToArgvW(command, byref(count))
    if not argv:
        raise WinError()
    try:
        return [argv[index] for index in range(count.value)]
    finally:
        kernel32.LocalFree(argv)


def desktop_proof(cad_window, cad_pid, evidence=None):
    from ctypes import WinDLL
    user32 = WinDLL("user32", use_last_error=True)
    kernel32 = WinDLL("kernel32", use_last_error=True)
    user32.IsWindowVisible.argtypes = (wintypes.HWND,)
    user32.IsWindowVisible.restype = wintypes.BOOL
    user32.GetWindowThreadProcessId.argtypes = (wintypes.HWND, wintypes.LPDWORD)
    user32.GetWindowThreadProcessId.restype = wintypes.DWORD
    user32.GetThreadDesktop.argtypes = (wintypes.DWORD,)
    user32.GetThreadDesktop.restype = wintypes.HANDLE
    user32.GetUserObjectInformationW.argtypes = (wintypes.HANDLE, wintypes.INT, wintypes.LPVOID,
                                                wintypes.DWORD, wintypes.LPDWORD)
    user32.GetUserObjectInformationW.restype = wintypes.BOOL
    user32.OpenInputDesktop.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    user32.OpenInputDesktop.restype = wintypes.HANDLE
    user32.CloseDesktop.argtypes = (wintypes.HANDLE,)
    user32.CloseDesktop.restype = wintypes.BOOL
    kernel32.GetCurrentThreadId.restype = wintypes.DWORD

    def name(desktop):
        buf = create_unicode_buffer(256)
        size = wintypes.DWORD()
        require(desktop and user32.GetUserObjectInformationW(desktop, 2, buf, 512, byref(size)),
                "Could not read the exact Windows desktop name.")
        return buf.value

    owner = wintypes.DWORD()
    cad_thread = user32.GetWindowThreadProcessId(cad_window, byref(owner))
    visible = bool(user32.IsWindowVisible(cad_window))
    if evidence is not None:
        evidence["windowOwner"] = {"pid": owner.value, "thread": cad_thread, "visible": visible}
    require(cad_thread and owner.value == cad_pid and visible,
            "The observed CAD window is not visible or is not owned by the pinned process.")
    cad_desktop = name(user32.GetThreadDesktop(cad_thread))
    runner_desktop = name(user32.GetThreadDesktop(kernel32.GetCurrentThreadId()))
    input_desktop = user32.OpenInputDesktop(0, False, 0x0001)
    try:
        active_desktop = name(input_desktop)
    finally:
        if input_desktop:
            user32.CloseDesktop(input_desktop)
    desktop = {"cadThread": cad_thread, "cadDesktop": cad_desktop,
               "runnerDesktop": runner_desktop, "inputDesktop": active_desktop}
    if evidence is not None:
        evidence["desktop"] = desktop
    require(cad_desktop == runner_desktop and cad_desktop.casefold() != active_desktop.casefold(),
            "The CAD window and driver must share a private desktop distinct from the input desktop.")
    return desktop


def utc_ticks(value):
    started = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?\+00:00", value or "", flags=re.ASCII)
    require(started is not None, "The bridge did not report its exact SolidWorks start time.")
    elapsed = datetime.fromisoformat(started[1]).replace(tzinfo=timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
    return (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + int((started[2] or "").ljust(7, "0"))


def turn_qualification_path(args):
    if re.fullmatch(r"e3seededturn[a-f0-9]{14}", args.instance) is None:
        require(args.qualified_population is None and not getattr(args, "rebuild_only_study", False), "Qualified population evidence is accepted only in the seeded turn cohort.")
        return None
    private_evidence = Path(r"C:\SwAgentSpikes") / args.instance / "evidence"
    qualification = private_evidence / "qualified-population.json"
    require(str(args.evidence) == str(private_evidence / "baseline.json") and
            str(args.qualified_population) == str(qualification),
            "The turn runner requires its exact private evidence and sealed prior populated receipt.")
    return qualification


def seeded_expectations(args, bridge_pid, shim_pid):
    cad_folder = {"32.5.0": "SOLIDWORKS (2)", "34.0.0": "SOLIDWORKS (3)"}[args.revision]
    cad = Path(r"C:\Program Files\SOLIDWORKS Corp") / cad_folder / "SLDWORKS.exe"
    bridge = args.app / "SwAgent.Bridge.exe"
    worker = args.app / "worker" / "SwAgent.Host.exe"
    runner = Path(sys.executable)
    shim = args.app / "SwAgent.Shim.exe"
    runner_argv = [str(runner), "-B", "-u", str(TOOLS / "e3-saved-gear-pair-baseline.py"), "--app", str(args.app),
                   "--instance", args.instance, "--data-root", str(args.data_root), "--pid", str(args.pid),
                   "--ticks", str(args.ticks), "--revision", args.revision, "--evidence", str(args.evidence),
                   "--disposable"]
    qualification = turn_qualification_path(args)
    if qualification is not None:
        runner_argv.extend(("--qualified-population", str(qualification)))
    if getattr(args, "rebuild_only_study", False):
        runner_argv.append("--rebuild-only-study")
    if getattr(args, "spline_edit", False):
        runner_argv.append("--spline-edit")
    return {
        "shimPid": shim_pid,
        "roles": {
            "cad": (args.pid, os.getppid(), cad, [str(cad)]),
            "bridge": (bridge_pid, os.getppid(), bridge,
                       [str(bridge), "--instance", args.instance, "--test-jobs", "--sw-pid", str(args.pid),
                        "--test-allow", f"{args.pid}@{args.ticks}"]),
            "worker": (None, bridge_pid, worker, None),
            "runner": (os.getpid(), os.getppid(), runner, runner_argv),
            "shim": (shim_pid, os.getpid(), shim, [str(shim), "--instance", args.instance, "--caller", "windows"]),
        },
        "cadTicks": str(args.ticks),
        "instance": args.instance,
        "cadPid": args.pid,
    }


def unique_json_keys(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Duplicate worker selection keys.")
    return result


def verify_worker_selection(command_argument, cad_pid, cad_ticks):
    selection = json.loads(command_argument, object_pairs_hook=unique_json_keys)
    require(type(selection) is dict and set(selection) == {"seq", "excluded", "allowedOnly"}
            and type(selection["seq"]) is int and selection["seq"] == 0 and selection["excluded"] == [],
            "The worker selection is not the expected isolated allowlist.")
    allowed = selection["allowedOnly"]
    require(type(allowed) is list and len(allowed) == 1, "The worker must allow exactly one CAD generation.")
    cad = allowed[0]
    require(type(cad) is dict and set(cad) == {"pid", "start"} and type(cad["pid"]) is int
            and cad["pid"] == cad_pid and type(cad["start"]) is str,
            "The worker allowlist does not pin the expected CAD process.")
    # The worker's JSON serializer can trim fractional trailing zeros. Compare exact Windows ticks.
    require(utc_ticks(cad["start"]) == cad_ticks, "The worker allowlist has the wrong CAD creation time.")


def record_seeded_processes(evidence, raw, expected):
    stage = "kernel-process-shape"
    try:
        role_names = expected["roles"].keys()
        require(len({raw[role]["pid"] for role in role_names}) == len(role_names),
                "The private process IDs must be distinct.")
        require(raw["commandLine"] == raw["bridge"]["commandLine"], "The bridge command line changed during sampling.")
        for role, (pid, parent, image, expected_argv) in expected["roles"].items():
            stage = f"{role}-process-identity"
            process = raw[role]
            start = process["startTicks"]
            actual_pid = process["pid"]
            require(type(actual_pid) is int and 0 < actual_pid <= 0xffffffff and (pid is None or actual_pid == pid)
                    and type(process["parent"]) is int and process["parent"] == parent
                    and isinstance(start, str) and re.fullmatch(r"[1-9][0-9]{0,18}", start)
                    and Path(process["image"]) == image, "Process identity does not match the expected private process.")
            if role == "cad":
                require(start == expected["cadTicks"], "CAD process has the wrong creation time.")
            stage = f"{role}-command-line"
            command = process["commandLine"]
            require(isinstance(command, str) and 0 < len(command) <= 4096, "Process command line is invalid.")
            argv = windows_argv(command)
            require(argv and Path(argv[0]) == image, "The executable argument is incorrect.")
            if role == "worker":
                require(len(argv) == 11 and argv[1::2] == ["--pipe", "--slot", "--selection", "--instance", "--sw-pid"]
                        and re.fullmatch(r"SwAgent-worker-[a-f0-9]{32}", argv[2]) and argv[4] == "user"
                        and argv[8] == expected["instance"] and argv[10] == str(expected["cadPid"]),
                        "The worker argument list is incorrect.")
                stage = "worker-selection"
                verify_worker_selection(argv[6], expected["cadPid"], int(expected["cadTicks"]))
            else:
                require(argv[1:] == expected_argv[1:], "The process argument list is incorrect.")
            stage = f"{role}-kernel-birth-and-architecture"
            native = native_process_proof(actual_pid, start)
            require((native["processMachine"], native["nativeMachine"]) == (0, 0x8664), "Expected native x64.")
            evidence[role] = {"pid": actual_pid, "startTicks": start, "image": str(image), "parent": parent,
                              "commandLineSha256": sha256(command.encode("utf-8")).hexdigest(), **native}
        evidence["commandLineSha256"] = evidence["bridge"]["commandLineSha256"]
        telemetry = raw.get("mainWindowTelemetry")
        if isinstance(telemetry, str) and re.fullmatch(r"-?[0-9]{1,19}", telemetry):
            evidence["mainWindowTelemetry"] = telemetry
    except (KeyError, ValueError, TypeError, RuntimeError, OSError):
        evidence["refusedAt"] = stage
        raise RuntimeError(f"The private process proof failed at {stage}.") from None


def seeded_continuity_changes(before, current):
    # The Win32 MainWindowHandle heuristic is recorded separately. All of these
    # fields must come from the verified process family and the native frame.
    keys = ("cad", "bridge", "worker", "runner", "shim", "nativeFrame", "cadWindow", "windowOwner", "desktop")
    return [key for key in keys if key not in before or key not in current or before[key] != current[key]]


def verify_retained_live_inventory(retained, observed, dirty_paths=None):
    parent = retained["assembly"].casefold()
    expected = {entry["path"].casefold(): entry["live"] for entry in retained["scratch"]}
    dirty = {parent} if dirty_paths is None else {path.casefold() for path in dirty_paths}
    actual = {row["Path"].casefold(): row for row in observed}
    require(len(observed) == len(actual) == len(retained["scratch"]) == len(expected) and
            set(actual) == set(expected) and parent in expected and dirty <= set(expected) and
            all(row["Dirty"] is (path in dirty) and row["IsActive"] is (path == parent) and
                row["Visible"] is expected[path]["visible"] and
                row["ActiveConfiguration"] == expected[path]["configuration"]
                for path, row in actual.items()),
            "The retained live inventory differs from the exact populated family and expected save flags.")


def qualify(args, report):
    seeded = re.fullmatch(r"e3(?:seededassembly|populatedasm|seededturn)[a-f0-9]{14}", args.instance) is not None
    require(seeded or re.fullmatch(r"e3savedpair[a-f0-9]{14}", args.instance), "Use a dedicated fixture instance.")
    private = Path(r"C:\SwAgentSpikes") / args.instance
    require(args.app == private / "bin" and args.app.resolve(strict=True) == args.app,
            "Use the exact privately staged Debug Smoke program folder.")
    local = Path(os.environ["LOCALAPPDATA"])
    require(local == private / "p" / "AppData" / "Local", "The launcher must supply the exact private CAD profile.")
    require(local.is_absolute() and local.resolve(strict=True) == local,
            "Use the canonical private LOCALAPPDATA inherited from the fixture launcher.")
    root = local / ("SwAgentData-" + args.instance)
    require(root == args.data_root and root.resolve(strict=True) == root,
            "The explicit data root must match the exact isolated fixture instance and inherited profile.")
    status_path = root / "status.json"
    require(status_path.resolve(strict=True) == status_path, "The private status file is redirected.")
    published = report["publishedStatus"] = json.loads(status_path.read_text(encoding="utf-8-sig"))
    bridge_pid = published.get("bridge", {}).get("pid")
    require(type(bridge_pid) is int and bridge_pid > 0 and published.get("solidWorks", {}).get("pid") == args.pid,
            "The named private bridge must publish the authorized CAD attachment.")
    proof = report["processProofBefore"] = {}
    if not seeded:
        historical = process_proof(bridge_pid, args.pid)
        command = historical.pop("commandLine")
        require(Path(historical["bridge"]["image"]) == args.app / "SwAgent.Bridge.exe" and
                Path(historical["worker"]["image"]) == args.app / "worker" / "SwAgent.Host.exe" and
                historical["cad"]["pid"] == args.pid and int(historical["cad"]["startTicks"]) == args.ticks,
                "Unexpected bridge, worker or kernel CAD process identity.")
        bridge = args.app / "SwAgent.Bridge.exe"
        expected_argv = ["--instance", args.instance, "--test-jobs", "--sw-pid", str(args.pid),
                         "--test-allow", f"{args.pid}@{args.ticks}"]
        argv = windows_argv(command)
        require(argv and Path(argv[0]) == bridge and argv[1:] == expected_argv,
                "The private bridge command line does not bind the exact fixture arguments.")
        historical["commandLineSha256"] = sha256(command.encode("utf-8")).hexdigest()
        proof.update(historical)
        report["bridgeArgv"] = [str(bridge), *expected_argv]
    open_shim = run_path(str(TOOLS / "e2-holdoff-probe.py"))["open_shim"]
    normalize = run_path(str(TOOLS / "e3-u2-assembly.py"))["normalize_measurement"]
    with ExitStack() as stack:
        shim_pids = []
        _, tool = open_shim(args, stack, args.instance, monotonic() + 30, caller=("windows",),
                            started=lambda process: shim_pids.append(process.pid),
                            client_name="Seeded saved assembly refusal" if seeded else "Historical saved pair refusal")
        status = report["status"] = tool("sw_status", detail="full")
        sw = status.get("solidWorks", {})
        started = sw.get("started")
        require(status.get("state") == "ready" and status.get("connection") == "attached" and
                sw.get("pid") == args.pid and sw.get("revision") == args.revision and utc_ticks(started) == args.ticks,
                "The installed bridge did not select the authorized fixture generation.")
        worker_generation = status.get("writeCapabilities", {}).get("workerGeneration")
        require(worker_generation, "The private worker lacks its generation identifier.")
        lease = uuid4().hex if seeded else None
        expected = seeded_expectations(args, bridge_pid, shim_pids[0]) if seeded else None

        turn_mode = re.fullmatch(r"e3seededturn[a-f0-9]{14}", args.instance) is not None

        def fixture(action, record_as=None, *, turn_seconds=None):
            args_for_job = dict(action=action, pid=args.pid, started=started)
            if lease is not None:
                args_for_job["lease"] = lease
            compute_seconds = fixture_compute_seconds(action, turn=turn_mode, turn_seconds=turn_seconds)
            reply_grace = 20
            if turn_mode and action in ("measurePopulatedSeededTurn", "measurePopulatedSeededRebuild",
                                        "observeSeededAssemblyFrame"):
                reply_grace += TURN_EVIDENCE["TURN_OBSERVER_GRACE_SECONDS"]
            result = normalize(tool("test_job", what="phaseEFixture", timeoutSeconds=compute_seconds,
                                    deadline=monotonic() + compute_seconds + reply_grace, args=args_for_job), root)
            report[record_as or action] = result
            require(result.get("ok") is True and result.get("queueReceipt", {}).get("jobId") and
                    isinstance(result.get("value"), dict), result)
            if result["value"].get("preserveLiveForOperator") is True:
                report["preserveLiveForOperator"] = True
            if result["value"].get("rawRangeDriftObserved") is True:
                report["rawRangeDriftObserved"] = True
            return result["value"]

        def capture_seeded(phase, sample):
            frame = sample["nativeFrame"] = fixture("observeSeededAssemblyFrame", f"{phase}FrameJob")
            require(frame.get("cadPid") == args.pid and frame.get("cadStartTicks") == str(args.ticks)
                    and frame.get("workerPid") == sample["worker"]["pid"]
                    and frame.get("workerStartTicks") == sample["worker"]["startTicks"]
                    and frame.get("instance") == args.instance
                    and isinstance(frame.get("frame"), str) and re.fullmatch(r"[1-9][0-9]{0,18}", frame["frame"])
                    and int(frame["frame"]) < 2**63,
                    f"{phase} native frame does not belong to the exact pinned CAD and worker.")
            sample["cadWindow"] = frame["frame"]
            desktop_proof(int(frame["frame"]), args.pid, sample)
            # The worker frame receipt was sampled between the first process set and this one.
            after_frame = sample["kernelAfterFrame"] = {}
            process_proof(bridge_pid, args.pid, after_frame, expected)
            require(all(after_frame[key] == sample[key] for key in ("cad", "bridge", "worker", "runner", "shim")),
                    f"{phase} process family changed during the native frame observation.")
            require(desktop_proof(int(frame["frame"]), args.pid, after_frame) == sample["desktop"]
                    and after_frame["windowOwner"] == sample["windowOwner"],
                    f"{phase} native frame owner or desktop changed during observation.")

        def sample_generation(phase):
            sample = report[phase] = {}
            if seeded:
                process_proof(bridge_pid, args.pid, sample, expected)
                capture_seeded(phase, sample)
                changes = seeded_continuity_changes(proof, sample)
                report[f"{phase}Changes"] = changes
                require(not changes, f"{phase} verified process, native frame or desktop changed: {changes}")
            else:
                historical_sample = process_proof(bridge_pid, args.pid)
                command = historical_sample.pop("commandLine")
                historical_sample["commandLineSha256"] = sha256(command.encode("utf-8")).hexdigest()
                sample.update(historical_sample)
                require(sample == proof, f"{phase} private process or desktop changed.")
            return sample

        if seeded:
            process_proof(bridge_pid, args.pid, proof, expected)
            capture_seeded("processProofBefore", proof)
        sample_generation("processProofBeforeStage")
        initial = report["inventoryBefore"] = tool("sw_query", code="OpenDocuments().ToArray()")
        require(initial.get("ok") and initial.get("value") == [], "The private generation must start empty.")

        def verify_empty_final_generation(retained=None, dirty_paths=None):
            final = report["inventoryAfter"] = tool("sw_query", code="OpenDocuments().ToArray()")
            end_status = report["statusAfter"] = tool("sw_status", detail="full")
            sample_generation("processProofAfter")
            require(end_status.get("state") == "ready" and end_status.get("connection") == "attached" and
                    end_status.get("solidWorks") == sw and
                    end_status.get("writeCapabilities", {}).get("workerGeneration") == worker_generation,
                    "The final public attachment or worker generation changed.")
            report["processProofAfterVerified"] = True
            require(final.get("ok") is True and isinstance(final.get("value"), list), final)
            if retained is None:
                require(final["value"] == [], final)
                return
            verify_retained_live_inventory(retained, final["value"], dirty_paths)
            report["retainedTurnInventoryVerified"] = True

        def verify_staged_generation(case=None):
            suffix = "" if case is None else case.capitalize()
            staged_status = report[f"statusBeforeEdit{suffix}"] = tool("sw_status", detail="full")
            sample_generation(f"processProofBeforeEdit{suffix}")
            require(staged_status.get("state") == "ready" and staged_status.get("connection") == "attached" and
                    staged_status.get("solidWorks") == sw and
                    staged_status.get("writeCapabilities", {}).get("workerGeneration") == worker_generation,
                    "The public attachment or worker generation changed before editing.")

        if seeded:
            return qualify_seeded(args, report, tool, fixture, verify_staged_generation, verify_empty_final_generation)

        prepared = fixture("prepareSavedGearPair")
        if prepared.get("disposition") == "closed-references-do-not-bind-to-scratch":
            require(prepared.get("verified") is False and prepared.get("nativeOpenAttempted") is False and
                    isinstance(prepared.get("dependencyDiagnosis"), list), prepared)
            report["diagnosticDisposition"] = prepared["disposition"]
            report["failure"] = "The as-copied assembly does not bind exclusively to scratch in both reference inventories."
            verify_empty_final_generation()
            return False
        require(prepared.get("verified") is True, prepared)
        primary_failed = False
        try:
            require(prepared.get("readOnlyReopenVerified") is True and prepared.get("revision") == args.revision, prepared)
            assembly = Path(prepared["assembly"])
            require(assembly == Path(r"C:\SwAgentSpikes") / (args.instance + "-output") / "spur pair.SLDASM", prepared)
            verify_staged_generation()
            refused = report["publicEdit"] = tool(
                "sw_run_snippet", code=f'ctx.SetResult("{MARKER}");',
                purpose="Reproduce strict protected spline refusal on the disposable historical gear pair",
                effects="edits-open-document", targets=[str(assembly)], params={"expectNoNetChange": True},
                requestKey=uuid4().hex, writeContract="agent-v1", recoveryPolicy="agent-managed")
            verify_refusal(tool, report, refused)
        except Exception:
            primary_failed = True
            raise
        finally:
            try:
                closed = fixture("closeSavedGearPair")
                require(closed.get("verified") is True and closed.get("closed") is True and
                        all(closed[field] == prepared[field] for field in ("assembly", "originals", "scratch", "live")), closed)
                verify_empty_final_generation()
            except Exception as cleanup_error:
                report["cleanupFailure"] = str(cleanup_error)
                if not primary_failed:
                    raise
        return True



def verify_qualified_population(args, current):
    with args.qualified_population.open(encoding="utf-8-sig") as evidence:
        prior = json.load(evidence)
    prior_job = prior["preparePopulatedSeededAssembly"]
    prior_population = prior_job["value"]
    require(prior["passed"] is True and prior_job["ok"] is True and prior_population["verified"] is True and
            prior["revision"] == current["revision"] == args.revision, "The prior native population did not qualify.")

    require(prior.get("populationForTurnVerified") is True,
            "The prior population was not qualified for a driven turn.")
    verify_population_for_turn(prior, prior_population)
    TURN_EVIDENCE["compare_population"](prior_population, current)
    return prior.get("populationProgress")


def verify_population_for_turn(report, prepared):
    require(report["inventoryBefore"].get("ok") is True and report["inventoryBefore"].get("value") == [],
            "The staged population must start with a verified empty inventory.")
    require(report["scratchClosureVerified"] is True and report["processProofAfterVerified"] is True and
            report["inventoryAfter"].get("ok") is True and report["inventoryAfter"].get("value") == [],
            "The staged population must end with verified native closure and worker continuity.")
    require(report["declaredInputCases"] == {}, "Population qualification must contain no public edit cases.")
    job_ids = set()
    for key in (POPULATED_PREPARE, "closeSeededAssembly"):
        job = report[key]
        queue = job["queueReceipt"]
        require(job["ok"] is True and queue["outcome"] == "succeeded" and queue["workerDispatched"] is True and
                re.fullmatch(r"j_[A-Z0-9]{26}", queue["jobId"]) and queue["jobId"] not in job_ids and
                type(queue["workerRunMs"]) is int and queue["workerRunMs"] > 0,
                "The population and closure require distinct terminal native worker receipts.")
        job_ids.add(queue["jobId"])
    require(report[POPULATED_PREPARE]["value"] == prepared, "The population receipt differs from the staged fixture.")
    progress = report["populationProgress"]
    require(progress.get("partialTail") is not True and not progress.get("error") and
            progress.get("lastRecord", {}).get("state") == "returned" and
            tuple(progress["protectedBoundaryMs"]) == TURN_EVIDENCE["POPULATION_BOUNDARIES"],
            "The durable population journal did not cover each protected boundary.")
    verify_seeded_closure(report, prepared, report["closeSeededAssembly"]["value"], True, lambda: None)


def fixture_compute_seconds(action, *, turn=False, turn_seconds=None):
    if turn:
        if action in ("measurePopulatedSeededTurn", "measurePopulatedSeededRebuild"):
            require(type(turn_seconds) is int and 120 <= turn_seconds <= TURN_EVIDENCE["TURN_MAX_SECONDS"],
                    "The turn job requires a bounded qualified timing plan.")
            return turn_seconds
        if action == "observeSeededAssemblyFrame":
            return TURN_EVIDENCE["TURN_FRAME_SECONDS"]
    # The earlier U2 population and measurement jobs each allowed 120 seconds.
    # This single held job also opens four copies, measures around the native
    # boundaries, and saves, closes and reopens the parent.
    return 300 if action in (POPULATED_PREPARE, SPLINE_EDIT_PREPARE) else 90


PUBLISHED_OBSERVATION = (
    ("afterSave/armReadHandle", ()),
    ("afterSaveGraph", ("originalScratch", "readHandle")),
    ("beforeClose", ("originalScratch", "readHandle")),
    ("afterClose", ("originalScratch", "readHandle")),
    ("afterClosedDependencies", ("originalScratch", "readHandle")),
    ("beforeNativeReopen", ("originalScratch", "readHandle", "read")),
    ("writableReopen", ()),
    ("sealPreReopenReadHandle", ("originalScratch", "readHandle", "read")),
    ("releasedReadHandleForNativeReopen", ("originalScratch", "read")),
    ("afterNativeReopen", ("originalScratch", "read")),
    ("afterNativeReopen/armReadHandle", ()),
    ("restoreReadHandleCoverage", ("originalScratch", "read", "readHandle")),
    ("afterWritableReopenAndActivation", ("originalScratch", "read", "readHandle")),
    ("beforeProtectedPhase", ("originalScratch", "readHandle")),
)


def verify_published_observation(prepared, observations):
    destination = prepared["assembly"]
    population = prepared["population"]
    [file] = [entry for entry in prepared["scratch"] if entry["path"] == destination]
    fingerprint = file["fingerprint"]
    require(population.get("publishedObservationReopenVerified") is True and
            population["destination"] == destination and len(observations) == len(PUBLISHED_OBSERVATION),
            "The exact populated scratch output has incomplete reopen observation.")
    for row, (stage, modes) in zip(observations, PUBLISHED_OBSERVATION):
        detail = row["detail"]
        require(row["stage"] == "publishedObservation/" + stage and detail["path"] == destination,
                "The published observation path or handoff sequence differs.")
        if stage == "writableReopen":
            require(row["state"] == "authorized" and detail["operation"] == "OpenDoc6" and
                    detail["allowDiskWrites"] is False and detail["published"] == fingerprint,
                    "The pinned writable reopen intent or file identity differs.")
        else:
            require(row["state"] == "verified" and detail["fingerprint"] == fingerprint and
                    all(detail.get(mode) == [] for mode in modes),
                    "A published or continuously protected scratch observation failed.")
    return [row["stage"] for row in observations]


def record_population_progress(path, report, prepared, instance, cad_pid, cad_ticks, action=POPULATED_PREPARE):
    summary = report["populationProgress"] = {"path": str(path), "records": 0}
    starts = {}
    durations = {}
    published = []
    try:
        require(path.resolve(strict=True) == path, "The population progress journal is redirected.")
        with path.open("rb") as stream:
            for line in stream:
                if not line.endswith(b"\n"):
                    summary["partialTail"] = True
                    break
                row = json.loads(line)
                if summary["records"] == 0:
                    proof = report["processProofBefore"]
                    require(row["stage"] == action and row["state"] == "authority" and
                            row["detail"] == {"instance": instance, "cadPid": cad_pid,
                                              "cadStartTicks": str(cad_ticks), "workerPid": proof["worker"]["pid"],
                                              "workerStartTicks": proof["worker"]["startTicks"]},
                            "The population progress journal does not belong to the exact private worker and CAD.")
                summary["records"] += 1
                stage = row["stage"]
                if stage.startswith("publishedObservation/"):
                    published.append(row)
                    summary["lastPublishedObservation"] = {"stage": stage, "state": row["state"], "detail": row["detail"]}
                elapsed = row["elapsedMs"]
                previous = summary.get("lastRecord", {}).get("elapsedMs", 0)
                require(type(elapsed) is int and elapsed >= previous, "Non-monotonic population progress timing.")
                if stage.startswith("measureProtectedParts/") and stage.count("/") == 1:
                    if row["state"] == "started":
                        require(stage not in starts and stage.split("/", 1)[1] not in durations,
                                "Duplicate protected boundary start.")
                        starts[stage] = elapsed
                    elif row["state"] == "returned":
                        require(stage in starts, "Protected boundary returned without a start.")
                        durations[stage.split("/", 1)[1]] = elapsed - starts.pop(stage)
                summary["lastRecord"] = {"stage": row["stage"], "state": row["state"], "elapsedMs": row["elapsedMs"]}
                if row["state"] == "rawRange" and row["detail"].get("rawRangeDrift") is True:
                    report["rawRangeDriftObserved"] = True
                    report["preserveLiveForOperator"] = True
        require(summary["records"] > 0, "The population progress journal is empty.")
        if prepared is not None and prepared.get("verified") is True:
            require(not summary.get("partialTail") and summary["lastRecord"]["stage"] == action and
                    summary["lastRecord"]["state"] == "returned", "The successful population journal is incomplete.")
            require(not starts and tuple(durations) == TURN_EVIDENCE["POPULATION_BOUNDARIES"],
                    "The successful population journal omitted an expected protected boundary pair; rerun population.")
            summary["protectedBoundaryMs"] = durations
            summary["publishedObservation"] = verify_published_observation(prepared, published)
    except (OSError, RuntimeError, ValueError, KeyError, TypeError) as error:
        summary["error"] = str(error)
        if prepared is not None and prepared.get("verified") is True:
            report["preserveLiveForOperator"] = True
            report["populationDisposition"] = "retained-unverified"
            raise


def verify_seeded_closure(report, prepared, closed, populated, verify_empty_final_generation):
    require(prepared is not None and prepared.get("verified") is True and closed.get("verified") is True and
            closed.get("closed") is True and closed.get("scratchWriteObservationVerified") is True and
            {key: value for key, value in closed.items()
             if key not in ("closed", "scratchWriteObservationVerified", "postPublicPartMeasurements")} == prepared, closed)
    if populated:
        require(closed.get("postPublicPartMeasurements") ==
                prepared["population"]["partMeasurements"]["beforePublicEdit"], closed)
    verify_empty_final_generation()
    report["scratchClosureVerified"] = True


def qualify_seeded(args, report, tool, fixture, verify_staged_generation, verify_empty_final_generation):
    turn = args.instance.startswith("e3seededturn")
    populated = turn or args.instance.startswith("e3populatedasm")
    spline_edit = getattr(args, "spline_edit", False)
    prepare_action = SPLINE_EDIT_PREPARE if spline_edit else POPULATED_PREPARE
    prepared = None
    primary_failed = False
    turn_attempted = False
    try:
        try:
            prepared = fixture(prepare_action if populated else "prepareSeededAssembly")
        finally:
            if populated:
                if prepared is None or prepared.get("verified") is not True:
                    report["preserveLiveForOperator"] = True
                    report["populationDisposition"] = "retained-unverified"
                progress_path = Path(r"C:\SwAgentSpikes") / args.instance / "evidence" / POPULATION_PROGRESS
                record_population_progress(progress_path, report, prepared, args.instance, args.pid, args.ticks, prepare_action)
        require(prepared.get("verified") is True, prepared)
        root = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
        assembly = str(root / ("Populated.sldasm" if populated else "U2Drive.sldasm"))
        layout, pinion, wheel = [str(root / leaf) for leaf in ("Layout.sldprt", "P.sldprt", "W.sldprt")]
        require(prepared.get("assembly") == assembly and prepared.get("declaredInputs") == [layout, pinion, wheel]
                and prepared.get("blankOccurrences") == 0 and prepared.get("blankMates") == 0
                and prepared.get("revision") == args.revision, prepared)
        cases = report["declaredInputCases"] = {}
        if populated:
            population = prepared.get("population") or {}
            protected = [layout, pinion, wheel]
            require(population.get("cleanReopenVerified") is True and
                    population.get("save") == {"returned": True, "errors": 0, "warnings": 0} and
                    len(population.get("occurrences", [])) == 3 and len(population.get("mates", [])) == (4 if spline_edit else 5) and
                    all(set(population.get("closedDependencies", {}).get(mode, [])) == set(protected)
                        for mode in ("stored", "searched")), prepared)
            if spline_edit:
                verify_staged_generation("populated")
                report["preserveLiveForOperator"] = True
                edit_spline_assembly(tool, fixture, report, prepared, verify_empty_final_generation)
                return True
            if turn:
                prior_progress = verify_qualified_population(args, prepared)
                try:
                    budget = report["turnBudget"] = TURN_EVIDENCE["plan_turn_budget"](
                        prior_progress, report.get("populationProgress"), rebuild_only=args.rebuild_only_study)
                except ValueError:
                    report["turnTimingAdmission"] = "refused-before-dispatch"
                    raise
                report["turnTimingAdmission"] = "admitted-for-worker-reserve-check"
                qualification = sha256(args.qualified_population.read_bytes()).hexdigest().upper()
                verify_staged_generation("turn")
                turn_attempted = True
                action = ("measurePopulatedSeededRebuild" if args.rebuild_only_study else "measurePopulatedSeededTurn")
                measurement = fixture(action, turn_seconds=budget["turnSeconds"])
                if args.rebuild_only_study:
                    require(measurement.get("verified") is False and
                            measurement.get("receiptPath") == str(root / "seeded-turn.ndjson") and
                            measurement.get("qualifiedPopulationSha256") == qualification,
                            "The rebuild observation does not bind the exact scratch cohort.")
                    if measurement.get("observedRawRangeDrift") is True:
                        report["rebuildStudyPostNativeChecks"] = {
                            "graphAndPoses": "not-sampled-after-drift",
                            "inventoryAndSaveFlags": "not-sampled-after-drift",
                            "resolvedDependencies": "not-sampled-after-drift",
                            "fileObserversAndDisk": "not-verified-after-drift",
                            "workerFrameObservation": "not-sampled-after-drift",
                        }
                    report["rebuildStudyJournal"] = TURN_EVIDENCE["validate_rebuild_study"](
                        root / "seeded-turn.ndjson", instance=args.instance, revision=args.revision,
                        pid=args.pid, ticks=args.ticks, qualification=qualification, prepared=prepared,
                        measurement=measurement)
                    if (measurement.get("rebuildStudyDisposition") == "no-change" and
                            measurement.get("preserveLiveForOperator") is True):
                        verify_empty_final_generation(retained=prepared, dirty_paths={
                            row["path"] for row in report["rebuildStudyJournal"]["nativeFinalInventory"] if row["dirty"]
                        })
                    turn_attempted = False
                    return True
                require(measurement.get("verified") is True and
                        measurement.get("turnAndRestorationVerified") is True and
                        measurement.get("diskVerified") is True, measurement)
                require(measurement.get("receiptPath") == str(root / "seeded-turn.ndjson") and
                        measurement.get("qualifiedPopulationSha256") == qualification,
                        "The reported turn journal does not bind the exact scratch lease and prior evidence.")
                report["turnJournal"] = TURN_EVIDENCE["validate_journal"](
                    root / "seeded-turn.ndjson", instance=args.instance, revision=args.revision,
                    pid=args.pid, ticks=args.ticks, qualification=qualification, prepared=prepared,
                    parent_dirty=measurement["parentDirty"], canonical_exact=True, dirty_children=measurement["dirtyChildren"])
                dirty_paths = set(measurement["dirtyChildren"])
                if measurement["parentDirty"]:
                    dirty_paths.add(prepared["assembly"])
                require(measurement.get("preserveLiveForOperator") is bool(dirty_paths), measurement)
                if dirty_paths:
                    verify_empty_final_generation(retained=prepared, dirty_paths=dirty_paths)
                    report["turnDisposition"] = "verified-motion-and-restoration-retained-dirty-scratch"
                else:
                    report["turnDisposition"] = "verified-motion-and-restoration-clean-parent"
                turn_attempted = False
                return True
            verify_staged_generation("populated")
        else:
            targets_by_case = (("combined", [assembly, layout, pinion, wheel]),
                               ("pinion", [assembly, pinion]),
                               ("wheel", [assembly, wheel]))
            purpose = "Reproduce strict protection of declared saved gear inputs on a clean empty assembly"
            for name, targets in targets_by_case:
                verify_staged_generation(name)
                case = cases[name] = {"targets": targets}
                case["publicEdit"] = tool(
                    "sw_run_snippet", code=f'ctx.SetResult("{MARKER}");',
                    purpose=purpose,
                    effects="edits-open-document", targets=targets, params={"expectNoNetChange": True},
                    requestKey=uuid4().hex, writeContract="agent-v1", recoveryPolicy="agent-managed")
                verify_declared_input_refusal(tool, case, args.revision, args.data_root)
                durable = case["publicEditDurable"]
                require(re.fullmatch(r"[a-f0-9]{64}", durable.get("planHash") or ""), durable)
                require(all("result" not in reply and not reply.get("checkpointId") and not reply.get("checkpoint") and
                            MARKER not in json.dumps(reply.get("findings", [])) and
                            not any(row.get("kind") == "checkpointRetained" for row in reply.get("findings", []))
                            for reply in (case["publicEdit"], durable)), case)
    except Exception:
        primary_failed = True
        raise
    finally:
        if not populated:
            finish_declared_input_rehearsal(report, fixture, prepared, primary_failed, verify_empty_final_generation)
        elif turn_attempted:
            report["preserveLiveForOperator"] = True
        if populated and prepared is not None and prepared.get("verified") is True and not report.get("preserveLiveForOperator"):
            try:
                closed = fixture("closeSeededAssembly")
                verify_seeded_closure(report, prepared, closed, populated and not turn, verify_empty_final_generation)
            except Exception as error:
                report["cleanupFailure"] = str(error)
                if not primary_failed:
                    raise
        elif populated and not report.get('splineAssemblyEditVerified') and (not turn or not report.get('preserveLiveForOperator')):
            try:
                verify_empty_final_generation()
            except Exception as error:
                report["finalGenerationFailure"] = str(error)
    if populated and not turn:
        verify_population_for_turn(report, prepared)
        report["populationForTurnVerified"] = True
    return True

GEAR_MATE_EDIT = r"""
var model = ctx.Document!;
var assembly = (AssemblyDoc)model;
var stem = System.IO.Path.GetFileNameWithoutExtension(model.GetPathName());
model.ClearSelection2(true);
if (!model.Extension.SelectByID2($"Gear Axis@PINION_OCCURRENCE@{stem}", "AXIS", 0, 0, 0, false, 1, null, 0) ||
    !model.Extension.SelectByID2($"Gear Axis@WHEEL_OCCURRENCE@{stem}", "AXIS", 0, 0, 0, true, 1, null, 0))
    throw new System.IO.IOException("Could not select both resolved gear axes.");
var mate = assembly.AddMate5((int)swMateType_e.swMateGEAR, (int)swMateAlign_e.swMateAlignCLOSEST,
    false, 0, 0, 0, 20, 60, 0, 0, 0, false, false, 0, out var status);
model.ClearSelection2(true);
if (mate is null || status != (int)swAddMateError_e.swAddMateError_NoError)
    throw new System.IO.IOException($"Could not add gear mate ({status}).");
ctx.SetResult("gear-mate-added");
"""


def verify_successful_spline_edit(reply, replay, marker):
    for observed in (reply, replay):
        change = observed.get("changeId", "")
        require(observed.get("ok") is True and observed.get("route") == "live-assembly-edit" and
                observed.get("actDispatched") is True and observed.get("stage") == "verified" and
                observed.get("outcome") == "success" and "error" not in observed and
                observed.get("requestedWriteCompleted") is not False and observed.get("result") == marker and
                re.fullmatch(r"c_[A-Z0-9]{26}", change) and re.fullmatch(r"[a-f0-9]{64}", observed.get("planHash", "")),
                observed)
        queue = observed["queueReceipt"]
        jobs = queue["jobs"]
        require(queue.get("changeId") == change and queue.get("resource") == "solidworks" and
                queue.get("slot") == "user" and queue.get("workerDispatched") is True and
                queue.get("outcome") == "success" and [job.get("changeStage") for job in jobs] == ["preflight", "act"] and
                len({job["jobId"] for job in jobs}) == 2 and
                all(job.get("workerDispatched") is True and job.get("outcome") == "succeeded" and
                    re.fullmatch(r"j_[A-Z0-9]{26}", job["jobId"]) for job in jobs), observed)
    require(all(replay.get(key) == reply.get(key) for key in
                ("changeId", "planHash", "result", "created", "removed", "changed",
                 "moved", "dirtyComponents", "nativeRebuildSamples", "checkpointId")) and
            [job["jobId"] for job in reply["queueReceipt"]["jobs"]] ==
            [job["jobId"] for job in replay["queueReceipt"]["jobs"]],
            {"immediate": reply, "durable": replay})


def edit_spline_assembly(tool, fixture, report, prepared, verify_inventory):
    paths = {row["path"]: row["name"] for row in prepared["population"]["occurrences"]}
    names = [paths[path] for path in prepared["declaredInputs"][1:]]
    require(all(re.fullmatch(r"[A-Za-z0-9_-]+", name) for name in names), "Unexpected fixture occurrence name.")
    code = GEAR_MATE_EDIT.replace("PINION_OCCURRENCE", names[0]).replace("WHEEL_OCCURRENCE", names[1])

    def edit(label, snippet, marker, **params):
        reply = report[label] = tool(
            "sw_run_snippet", code=snippet, purpose="Qualify protected equation curves in a disposable assembly",
            effects="edits-open-document", targets=[prepared["assembly"]], params=params, deadline=monotonic() + 180,
            requestKey=uuid4().hex, writeContract="agent-v1", recoveryPolicy="agent-managed")
        change = reply.get("changeId", "")
        require(re.fullmatch(r"c_[A-Z0-9]{26}", change), reply)
        replay = report[label + "Durable"] = tool("sw_change", id=change)
        verify_successful_spline_edit(reply, replay, marker)
        return reply

    added = edit("addGearMate", code, "gear-mate-added")
    mates = added["created"]["mates"]
    require(len(mates) == 1 and not added["created"]["components"] and
            not any(added["removed"].values()) and not added["changed"]["mates"] and
            not added["dirtyComponents"] and not added["unprotected"], added)
    mate = mates[0]
    require(mate["nativeType"] == 10 and [endpoint["component"] for endpoint in mate["endpoints"]] == names
            and not mate["error"] and not mate["warning"] and not mate["suppressed"], mate)
    ratio = json.loads(mate["definition"])
    require(ratio == {"GearRatioNumerator": 60, "GearRatioDenominator": 20, "Reverse": False}, mate)

    restored = edit("restoringFullDepthRebuild", """
if (!ctx.Document!.ForceRebuild3(false))
    throw new System.IO.IOException("The full-depth assembly rebuild failed.");
ctx.SetResult("full-depth-rebuild-returned");
""", "full-depth-rebuild-returned", expectNoNetChange=True)
    require(not any(restored["created"].values()) and not any(restored["removed"].values())
            and not any(restored["changed"].values()) and not restored["moved"]
            and not restored["unprotected"] and restored["nativeRebuildSamples"] >= 1, restored)

    dirty = {prepared["assembly"]} | {path for path, name in paths.items() if name in restored["dirtyComponents"]}
    proof = fixture(SPLINE_EDIT_VERIFY)
    require(proof.get("diskVerified") is True and proof.get("verified") is True and
            all(proof[key] == prepared[key] for key in ("assembly", "scratch", "originals")) and
            set(proof["postPublicPartMeasurements"]) == set(prepared["declaredInputs"]) and
            all(row["exactContentMatches"] is True and row["rawRangeInventoryMatches"] is True
                for row in proof["postPublicPartMeasurements"].values()), proof)
    observed_mate = proof["postPublicGearMate"]
    require(all(observed_mate[key] == mate[key] for key in
                ("name", "nativeType", "alignment", "definition", "error", "warning", "suppressed")) and
            [endpoint["component"] for endpoint in observed_mate["endpoints"]] == names and
            all(endpoint["portableEntity"] for endpoint in observed_mate["endpoints"]), observed_mate)
    verify_inventory(retained=prepared, dirty_paths=dirty)
    report["splineAssemblyEditVerified"] = True


def validate_populated_refusal(case, prepared, reply):
    assembly = prepared["assembly"]
    layout, pinion, wheel = prepared["declaredInputs"]
    sources = prepared["population"]["strictPartReads"]
    require(case["targets"] == [assembly] and set(sources) == {layout, pinion, wheel} and
            sources[layout].get("verified") is True and
            any(sources[path].get("verified") is False for path in (pinion, wheel)) and
            all(sources[path].get("verified") is True or
                sources[path] == {"verified": False, "error": PROTECTED_SPLINE_REFUSAL} for path in (pinion, wheel)),
            "The strict refusal did not bind the exact populated parent and protected gear members.")
    change_id = reply.get("changeId")
    diagnostic = reply.get("diagnostic", {})
    require(isinstance(change_id, str) and re.fullmatch(r"c_[A-Z0-9]{26}", change_id) and
            reply.get("ok") is False and reply.get("route") == "live-assembly-edit" and
            reply.get("stage") == "backup" and reply.get("outcome") == "failed" and
            reply.get("actDispatched") is False and reply.get("requestedWriteCompleted") is False and
            reply.get("recoveryGuarantee") == "no-act" and reply.get("writeContract") == "agent-v1" and
            reply.get("recoveryPolicy") == "agent-managed" and
            isinstance(reply.get("planHash"), str) and re.fullmatch(r"[a-f0-9]{64}", reply["planHash"]) and
            reply.get("error") == {"code": "preflight_failed", "message": PROTECTED_SPLINE_REFUSAL} and
            diagnostic.get("revision") == prepared["revision"] and diagnostic.get("affectedScope") == [assembly] and
            diagnostic.get("attemptedRoute") == "live-assembly-edit" and diagnostic.get("kind") == "request" and
            diagnostic.get("failingPrerequisite") == PROTECTED_SPLINE_REFUSAL and
            diagnostic.get("approvalCouldProceed") is False,
            "Expected the precise protected spline backup refusal before act dispatch.")
    findings = reply.get("findings")
    require(isinstance(findings, list) and MARKER not in json.dumps(findings) and
            not any(row.get("kind") == "checkpointRetained" for row in findings) and
            "result" not in reply and not reply.get("checkpointId") and not reply.get("checkpoint"),
            "The populated refusal unexpectedly published a result or checkpoint.")
    queue = reply.get("queueReceipt", {})
    jobs = queue.get("jobs", [])
    # The write transaction's scheduled act job can fail in its backup preparation.
    # The public act-dispatched flag records whether the requested action entered execution.
    require(queue.get("changeId") == change_id and queue.get("slot") == "user" and
            queue.get("resource") == "solidworks" and queue.get("workerDispatched") is True and
            queue.get("outcome") == "failed" and len(jobs) == 2 and
            [(job.get("changeStage"), job.get("outcome")) for job in jobs] ==
            [("preflight", "succeeded"), ("act", "preflight_failed")] and
            all(job.get("slot") == "user" and job.get("resource") == "solidworks" and
                job.get("workerDispatched") is True and re.fullmatch(r"j_[A-Z0-9]{26}", job.get("jobId") or "")
                for job in jobs) and jobs[0]["jobId"] != jobs[1]["jobId"],
            "The populated refusal queue does not prove successful preflight followed by a backup refusal.")
    return change_id


def verify_populated_refusal(case, prepared):
    direct, durable = case["publicEdit"], case["publicEditDurable"]
    validate_populated_refusal(case, prepared, direct)
    validate_populated_refusal(case, prepared, durable)
    binding = ("changeId", "planHash", "route", "stage", "actDispatched", "requestedWriteCompleted",
               "error", "diagnostic", "recoveryGuarantee", "findings", "queueReceipt")
    require(all(direct[field] == durable[field] for field in binding),
            "The direct and durable populated refusal evidence differs.")


def finish_declared_input_rehearsal(report, fixture, prepared, primary_failed, verify_empty_final_generation):
    cleanup_error = None
    try:
        closed = fixture("closeSeededAssembly")
        if prepared is not None and prepared.get("verified") is True:
            require(closed.get("closed") is True and closed.get("scratchWriteObservationVerified") is True and
                    {key: value for key, value in closed.items()
                     if key not in ("closed", "scratchWriteObservationVerified")} == prepared, closed)
        else:
            require(closed.get("disposition") == "not-staged" or
                    closed.get("closed") is True and closed.get("scratchWriteObservationVerified") is True, closed)
        report["scratchClosureVerified"] = True
    except Exception as error:
        cleanup_error = error
        report["cleanupFailure"] = str(error)
    try:
        verify_empty_final_generation()
    except Exception as error:
        report["finalGenerationFailure"] = str(error)
        cleanup_error = cleanup_error or error
    if not primary_failed and cleanup_error is not None:
        raise cleanup_error


def verify_declared_input_receipt(receipt, targets, revision, data_root):
    # The act worker checks live protected parts before marking the act started,
    # opening a checkpoint, or executing the callback.
    refusal = "Sketch 'Tooth Space Sketch' includes a spline segment whose live geometry cannot be verified."
    change_id = receipt.get("changeId", "")
    require(re.fullmatch(r"c_[A-Z0-9]{26}", change_id) and
            re.fullmatch(r"[a-f0-9]{64}", receipt.get("planHash") or "") and
            receipt.get("ok") is False and receipt.get("outcome") == "failed" and
            receipt.get("route") == "live-assembly-edit" and receipt.get("stage") == "backup" and
            receipt.get("actDispatched") is False and receipt.get("requestedWriteCompleted") is False and
            receipt.get("writeContract") == "agent-v1" and receipt.get("recoveryPolicy") == "agent-managed" and
            receipt.get("recoveryGuarantee") == "no-act" and
            receipt.get("error") == {"code": "preflight_failed", "message": refusal} and
            all(field not in receipt for field in ("result", "checkpointId", "checkpoint", "artifacts", "output", "outputs", "outputFolder")),
            "The declared inputs did not produce the exact pre-act spline refusal.")
    diagnostic = receipt.get("diagnostic", {})
    require(diagnostic.get("revision") == revision and diagnostic.get("attemptedRoute") == receipt["route"] and
            diagnostic.get("kind") == "request" and diagnostic.get("failingPrerequisite") == refusal and
            diagnostic.get("affectedScope") == targets and "outputFolder" in diagnostic and
            diagnostic["outputFolder"] is None and diagnostic.get("approvalCouldProceed") is False,
            "The strict refusal diagnostic is not bound to the exact declared inputs and no-output request.")
    findings = receipt.get("findings", [])
    require([(row.get("kind"), row.get("path")) for row in findings] ==
            [("inputHoldOff", targets[0]), ("backupRetained", str(data_root / "backups" / change_id))] and
            MARKER not in json.dumps(findings),
            "The pre-act refusal shows unexpected findings or artifacts.")
    queue = receipt.get("queueReceipt", {})
    require(queue.get("slot") == "user" and queue.get("resource") == "solidworks" and
            queue.get("workerDispatched") is True and queue.get("outcome") == "failed" and
            queue.get("changeId") == change_id, "The queue did not record the exact failed request.")
    jobs = queue.get("jobs", [])
    require([(job.get("changeStage"), job.get("outcome")) for job in jobs] ==
            [("preflight", "succeeded"), ("act", "preflight_failed")] and
            all(job.get("slot") == "user" and job.get("resource") == "solidworks" and
                job.get("workerDispatched") is True and re.fullmatch(r"j_[A-Z0-9]{26}", job.get("jobId", ""))
                for job in jobs) and jobs[0]["jobId"] != jobs[1]["jobId"],
            "The queue did not record a successful worker preflight and failed act gate.")


def verify_declared_input_refusal(tool, case, revision, data_root):
    immediate = case["publicEdit"]
    targets = case["targets"]
    verify_declared_input_receipt(immediate, targets, revision, data_root)
    durable = case["publicEditDurable"] = tool("sw_change", id=immediate["changeId"])
    verify_declared_input_receipt(durable, targets, revision, data_root)
    require(all(durable.get(field) == immediate.get(field) for field in
                ("changeId", "planHash", "findings", "diagnostic", "queueReceipt")),
            "The immediate and durable refusals disagree on the plan, declared inputs, or dispatched jobs.")


def verify_refusal(tool, report, refused):
    change_id = refused.get("changeId", "")
    error = refused.get("error", {})
    require(re.fullmatch(r"c_[A-Z0-9]{26}", change_id) and refused.get("ok") is False and
            refused.get("route") == "live-assembly-edit" and refused.get("stage") == "acting" and
            refused.get("actDispatched") is True and refused.get("requestedWriteCompleted") is False and
            "result" not in refused and not refused.get("checkpointId") and not refused.get("checkpoint") and
            MARKER not in json.dumps(refused.get("findings", [])) and
            error.get("code") == "query_failed" and "Tooth Space Sketch" in error.get("message", "") and
            "includes a spline segment whose live geometry cannot be verified" in error.get("message", ""), refused)
    jobs = refused["queueReceipt"]["jobs"]
    require(all(any(job.get("changeStage") == stage and job.get("workerDispatched") is True
                    for job in jobs) for stage in ("preflight", "act")), jobs)
    durable = report["publicEditDurable"] = tool("sw_change", id=change_id)
    require(all(durable.get(field) == refused.get(field) for field in
                ("changeId", "planHash", "route", "stage", "actDispatched", "requestedWriteCompleted", "error")) and
            [job.get("jobId") for job in durable["queueReceipt"]["jobs"]] == [job.get("jobId") for job in jobs], durable)


if __name__ == "__main__":
    raise SystemExit(main())
