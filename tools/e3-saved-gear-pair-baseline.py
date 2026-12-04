#!/usr/bin/env python3
r"""Exercise public strict refusal on a saved historical 20/40 pair.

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
import json
import os
from pathlib import Path
import re
import sys
from runpy import run_path
from subprocess import run
from time import monotonic
from uuid import uuid4

TOOLS = Path(__file__).resolve().parent
MARKER = "historical-saved-pair-unexpected-user-callback"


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
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    scope = ("saved empty assembly and declared 20/60 inputs" if args.instance.startswith("e3seededassembly")
             else "historical external 20/40 strict refusal baseline")
    report = {"passed": False, "scope": scope,
              "pid": args.pid, "revision": args.revision,
              "runner": {"executable": sys.executable, "argv": sys.argv, "localAppData": os.environ.get("LOCALAPPDATA")}}
    with args.evidence.open("x", encoding="utf-8") as output:
        try:
            report["passed"] = qualify(args, report)
        except Exception as error:
            report["failure"] = str(error)
            report["scratchAuthorityEscaped"] = (
                "Scratch authority escaped:" in json.dumps(report) or
                ("inventoryBefore" in report and report["inventoryBefore"].get("value") != []))
            raise
        finally:
            json.dump(report, output, indent=2)
            output.write("\n")
    return 0 if report["passed"] else 1


def process_proof(bridge_pid, cad_pid):
    script = rf"""
$ErrorActionPreference = 'Stop'
function ReadExact($procId) {{
    $process = Get-Process -Id $procId
    @{{pid = $process.Id; image = $process.Path; startTicks = [string]$process.StartTime.ToUniversalTime().Ticks}}
}}
$bridge = Get-CimInstance Win32_Process -Filter 'ProcessId={bridge_pid}'
$children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId={bridge_pid} AND Name='SwAgent.Host.exe'")
if (!$bridge -or !$bridge.CommandLine -or $children.Count -ne 1) {{ throw 'Expected the private bridge and its sole worker.' }}
$cads = @(Get-Process -Name SLDWORKS)
if ($cads.Count -ne 1 -or $cads[0].Id -ne {cad_pid}) {{ throw 'Expected the sole private SolidWorks process.' }}
@{{bridge = (ReadExact {bridge_pid}); worker = (ReadExact $children[0].ProcessId);
  cad = (ReadExact {cad_pid}); cadWindow = [string]$cads[0].MainWindowHandle.ToInt64();
  commandLine = $bridge.CommandLine}} | ConvertTo-Json -Compress -Depth 3
"""
    result = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
                 capture_output=True, encoding="utf-8", timeout=20, check=True)
    proof = json.loads(result.stdout)
    proof["desktop"] = desktop_proof(int(proof["cadWindow"]), cad_pid)
    return proof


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


def desktop_proof(cad_window, cad_pid):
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
    require(cad_thread and owner.value == cad_pid and user32.IsWindowVisible(cad_window),
            "The observed CAD window is not visible or is not owned by the pinned process.")
    cad_desktop = name(user32.GetThreadDesktop(cad_thread))
    runner_desktop = name(user32.GetThreadDesktop(kernel32.GetCurrentThreadId()))
    input_desktop = user32.OpenInputDesktop(0, False, 0x0001)
    try:
        active_desktop = name(input_desktop)
    finally:
        if input_desktop:
            user32.CloseDesktop(input_desktop)
    require(cad_desktop == runner_desktop and cad_desktop.casefold() != active_desktop.casefold(),
            "The CAD window and driver must share a private desktop distinct from the input desktop.")
    return {"cadThread": cad_thread, "cadDesktop": cad_desktop,
            "runnerDesktop": runner_desktop, "inputDesktop": active_desktop}


def qualify(args, report):
    seeded = re.fullmatch(r"e3seededassembly[a-f0-9]{14}", args.instance) is not None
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
    proof = report["processProofBefore"] = process_proof(bridge_pid, args.pid)
    require(Path(proof["bridge"]["image"]) == args.app / "SwAgent.Bridge.exe" and
            Path(proof["worker"]["image"]) == args.app / "worker" / "SwAgent.Host.exe" and
            proof["cad"]["pid"] == args.pid and int(proof["cad"]["startTicks"]) == args.ticks,
            "Unexpected bridge, worker or kernel CAD process identity.")
    argv = windows_argv(proof["commandLine"])
    require(Path(argv[0]) == args.app / "SwAgent.Bridge.exe" and argv.count("--test-jobs") == 1,
            "The private bridge executable and Debug fixture switch did not verify.")
    require("--test-allow-none" not in argv, "The private bridge may not disable its singleton attachment.")
    for flag, value in (("--instance", args.instance), ("--sw-pid", str(args.pid)),
                        ("--test-allow", f"{args.pid}@{args.ticks}")):
        require(argv.count(flag) == 1 and argv[argv.index(flag) + 1:argv.index(flag) + 2] == [value],
                f"The private bridge command line does not bind the single required {flag}.")
    report["bridgeArgv"] = argv
    open_shim = run_path(str(TOOLS / "e2-holdoff-probe.py"))["open_shim"]
    normalize = run_path(str(TOOLS / "e3-u2-assembly.py"))["normalize_measurement"]
    with ExitStack() as stack:
        _, tool = open_shim(args, stack, args.instance, monotonic() + 30, client_name="Historical saved pair refusal")
        status = report["status"] = tool("sw_status", detail="full")
        sw = status.get("solidWorks", {})
        started = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?\+00:00", sw.get("started") or "")
        require(started is not None, "The bridge did not report its exact SolidWorks start time.")
        elapsed = datetime.fromisoformat(started[1]).replace(tzinfo=timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
        ticks = (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + int((started[2] or "").ljust(7, "0"))
        require(status.get("state") == "ready" and status.get("connection") == "attached" and
                sw.get("pid") == args.pid and sw.get("revision") == args.revision and ticks == args.ticks,
                "The installed bridge did not select the authorized fixture generation.")
        worker_generation = status.get("writeCapabilities", {}).get("workerGeneration")
        require(worker_generation and process_proof(bridge_pid, args.pid) == proof, "The worker generation changed before staging.")
        initial = report["inventoryBefore"] = tool("sw_query", code="OpenDocuments().ToArray()")
        require(initial.get("ok") and initial.get("value") == [], "The private generation must start empty.")

        lease = uuid4().hex if seeded else None

        def fixture(action):
            args_for_job = dict(action=action, pid=args.pid, started=sw["started"])
            if lease is not None:
                args_for_job["lease"] = lease
            result = normalize(tool("test_job", what="phaseEFixture", timeoutSeconds=90, deadline=monotonic() + 110,
                                    args=args_for_job), root)
            report[action] = result
            require(result.get("ok") is True and result.get("queueReceipt", {}).get("jobId") and
                    isinstance(result.get("value"), dict), result)
            return result["value"]

        def verify_empty_final_generation():
            final = report["inventoryAfter"] = tool("sw_query", code="OpenDocuments().ToArray()")
            end_status = report["statusAfter"] = tool("sw_status", detail="full")
            end_proof = process_proof(bridge_pid, args.pid)
            require(end_proof == proof and end_status.get("state") == "ready" and
                    end_status.get("connection") == "attached" and end_status.get("solidWorks") == sw and
                    end_status.get("writeCapabilities", {}).get("workerGeneration") == worker_generation,
                    "The private bridge, worker or SolidWorks generation changed.")
            report["processProofAfter"] = end_proof
            report["processProofAfterVerified"] = True
            require(final.get("ok") is True and final.get("value") == [], final)

        def verify_staged_generation():
            staged_status = report["statusBeforeEdit"] = tool("sw_status", detail="full")
            require(process_proof(bridge_pid, args.pid) == proof and staged_status.get("solidWorks") == sw and
                    staged_status.get("writeCapabilities", {}).get("workerGeneration") == worker_generation,
                    "The private worker or CAD generation changed after staging.")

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



def qualify_seeded(args, report, tool, fixture, verify_staged_generation, verify_empty_final_generation):
    prepared = None
    primary_failed = False
    try:
        prepared = fixture("prepareSeededAssembly")
        require(prepared.get("verified") is True, prepared)
        verify_staged_generation()
        root = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
        assembly = str(root / "U2Drive.sldasm")
        layout, pinion, wheel = [str(root / leaf) for leaf in ("Layout.sldprt", "P.sldprt", "W.sldprt")]
        require(prepared.get("assembly") == assembly and prepared.get("declaredInputs") == [layout, pinion, wheel]
                and prepared.get("blankOccurrences") == 0 and prepared.get("blankMates") == 0
                and prepared.get("revision") == args.revision, prepared)
        cases = report["declaredInputCases"] = {}
        for name, targets in (("combined", [assembly, layout, pinion, wheel]),
                              ("pinion", [assembly, pinion]),
                              ("wheel", [assembly, wheel])):
            case = cases[name] = {"targets": targets}
            case["publicEdit"] = tool(
                "sw_run_snippet", code=f'ctx.SetResult("{MARKER}");',
                purpose="Reproduce strict protection of declared saved gear inputs on a clean empty assembly",
                effects="edits-open-document", targets=targets, params={"expectNoNetChange": True},
                requestKey=uuid4().hex, writeContract="agent-v1", recoveryPolicy="agent-managed")
            verify_refusal(tool, case, case["publicEdit"])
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
    return True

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
