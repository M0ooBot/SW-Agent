#!/usr/bin/env python3
"""SPEC/11 S0a: replay issue #26's read-only snippet through a Debug test-instance bridge on a held fixture.

Spike11.Safety <year> s0a builds the #26-shaped fixture in its own SolidWorks, opens it and writes ready.json. This
script, run from WSL, starts the Debug bridge from a Smoke build output against exactly that process (--sw-pid and
--test-allow pid@ticks), with SWAGENT_READ_STAGE_TRACE naming a file in the spike's run folder, so the worker's
VerifiedReadExecutor and ReadScope stage marks (Debug only) survive a crash. It then runs, one assembly at a time,
the snippet from #26 (Kit.Docs.FindOpenDocument + GetComponents(true).Length, effects read-only), checks after each
call that the SolidWorks process is alive and whether Windows logged an SLDWORKS Application Error or Hang, and
finally writes the release file the spike waits for. Nothing here touches any other SolidWorks.

Usage: tools/s11-read-crash-probe.py <app dir as a WSL path> <ready.json as a WSL path> [--repeat N]
                                    [--instance NAME] [--shim <SwAgent.Shim.exe as a WSL path>]

The app dir holds SwAgent.Bridge.exe (a Smoke build output, or a dev-install test instance's app folder); the shim
defaults to the one beside it. Issue #51 runs it against tools/dev-install.ps1 -Instance crash51 -SkipTask.
"""

import argparse
import json
import os
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, run
from threading import Thread
from time import monotonic, sleep, strftime, gmtime

SNIPPET = """
var doc = Kit.Docs.FindOpenDocument(ctx.Params.GetString("title"))
    ?? throw new InvalidOperationException("The assembly is not open.");
ctx.SetResult(((AssemblyDoc)doc).GetComponents(true) is object[] components ? components.Length : 0);
"""


def windows_path(path):
    return run(["wslpath", "-w", str(path)], check=True, capture_output=True, text=True).stdout.strip()


def powershell(script):
    return run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
               capture_output=True, text=True, cwd="/mnt/c").stdout


def alive(pid):
    return f'"{pid}"' in run(["tasklist.exe", "/FI", f"PID eq {pid}", "/FO", "CSV", "/NH"],
                             capture_output=True, text=True, cwd="/mnt/c").stdout


def crash_events(since_utc, pid=None):
    """SLDWORKS Application Error (1000) and Application Hang (1002) records since a UTC ISO time, of one process
    when pid is given (the records name it as "process id: 0x<hex>")."""
    script = (
        f"$since = [DateTime]::Parse('{since_utc}').ToLocalTime(); "
        "Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000,1002; StartTime=$since} -ErrorAction SilentlyContinue | "
        "Where-Object { $_.Message -match 'SLDWORKS' } | "
        "ForEach-Object { [pscustomobject]@{ time = $_.TimeCreated.ToUniversalTime().ToString('o'); id = $_.Id; "
        "message = ($_.Message -split [Environment]::NewLine | Select-Object -First 8) -join ' | ' } } | ConvertTo-Json -Compress"
    )
    text = powershell(script).strip()
    if not text:
        return []
    value = json.loads(text)
    records = value if isinstance(value, list) else [value]
    if pid is None:
        return records
    marker = f"process id: {pid:#x}".lower()
    return [record for record in records if marker in record["message"].lower()
            or f"process id: {pid}" in record["message"].lower()]


class Shim:
    def __init__(self, exe, instance):
        self.process = Popen([exe, "--instance", instance, "--caller", "windows"], stdin=PIPE, stdout=PIPE,
                             text=True, encoding="utf-8")
        self.output = Queue()
        self.sequence = 0
        Thread(target=self._read, daemon=True).start()
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={},
                                    clientInfo=dict(name="S11ReadCrashProbe", version="1")), 60)
        self._send(dict(jsonrpc="2.0", method="notifications/initialized", params={}))

    def _read(self):
        for line in self.process.stdout:
            self.output.put(json.loads(line))
        self.output.put(None)

    def _send(self, message):
        self.process.stdin.write(json.dumps(message) + "\n")
        self.process.stdin.flush()

    def rpc(self, method, params, seconds):
        self.sequence += 1
        self._send(dict(jsonrpc="2.0", id=self.sequence, method=method, params=params))
        deadline = monotonic() + seconds
        while True:
            try:
                reply = self.output.get(timeout=max(0.1, deadline - monotonic()))
            except Empty as error:
                raise TimeoutError(f"{method} timed out") from error
            if reply is None:
                raise RuntimeError(f"The shim exited during {method}.")
            if reply.get("id") == self.sequence:
                if "error" in reply:
                    raise RuntimeError(json.dumps(reply["error"]))
                return reply["result"]

    def tool(self, name, seconds=1800, **arguments):
        deadline = monotonic() + seconds
        while monotonic() < deadline:
            result = self.rpc("tools/call", dict(name=name, arguments=arguments), max(5, deadline - monotonic()))
            payload = json.loads(result["content"][0]["text"])
            if not payload.get("pending"):
                return payload
            name, arguments = "sw_change", {"id": payload["id"], "waitSeconds": 5}
            sleep(0.25)
        raise TimeoutError(name)

    def close(self):
        try:
            self.process.stdin.close()
            self.process.wait(timeout=15)
        except Exception:  # noqa: BLE001 - best effort on the way out
            self.process.kill()


def now():
    return strftime("%Y-%m-%dT%H:%M:%SZ", gmtime())


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("app", type=Path)
    parser.add_argument("ready", type=Path)
    parser.add_argument("--repeat", type=int, default=3, help="extra timed runs on assemblies that pass preflight")
    parser.add_argument("--instance", default="s11s0", help="the test instance name the bridge and shim use")
    parser.add_argument("--shim", type=Path, help="SwAgent.Shim.exe, when it is not beside the bridge")
    args = parser.parse_args()
    ready = json.loads(args.ready.read_text(encoding="utf-8-sig"))
    # The spike serializes the assembly rows with their C# member names (Title, Path, Visible, Dirty).
    ready["assemblies"] = [{key[0].lower() + key[1:]: value for key, value in row.items()} for row in ready["assemblies"]]
    run_folder = args.ready.parent
    pid, ticks = ready["pid"], ready["startTicks"]
    trace = run_folder / "read-stages.jsonl"
    report = dict(ready=ready, started=now(), trace=windows_path(trace), calls=[])
    env = dict(os.environ, SWAGENT_READ_STAGE_TRACE=windows_path(trace),
               WSLENV=":".join(filter(None, [os.environ.get("WSLENV"), "SWAGENT_READ_STAGE_TRACE"])))
    bridge = Popen([str(args.app / "SwAgent.Bridge.exe"), "--instance", args.instance, "--test-headless",
                    "--sw-pid", str(pid), "--test-allow", f"{pid}@{ticks}"], stdin=PIPE, env=env)
    shim = None
    try:
        sleep(2)
        shim = Shim(str(args.shim or args.app / "SwAgent.Shim.exe"), args.instance)
        deadline = monotonic() + 120
        while monotonic() < deadline:
            status = shim.tool("sw_status", seconds=60)
            sw = status.get("solidWorks") or {}
            if status.get("state") == "ready" and status.get("connection") == "attached" and sw.get("pid") == pid:
                break
            sleep(1)
        else:
            raise RuntimeError("The worker did not attach to the pinned process.")
        report["status"] = {k: status.get(k) for k in ("state", "connection", "solidWorks", "health", "bridge")}
        print(json.dumps(report["status"]), flush=True)

        def call(assembly, attempt):
            started = now()
            clock = monotonic()
            try:
                result = shim.tool("sw_run_snippet", code=SNIPPET, effects="read-only", targets=[assembly["path"]],
                                   params={"title": assembly["title"]},
                                   purpose="SPEC/11 S0a: replay issue #26's read-only component count")
                error = None
            except Exception as failure:  # noqa: BLE001 - recorded, then the run goes on
                result, error = None, repr(failure)
            entry = dict(assembly=assembly["title"], attempt=attempt, started=started, finished=now(),
                         seconds=round(monotonic() - clock, 3), solidWorksAlive=alive(pid),
                         crashEvents=crash_events(started, pid), error=error,
                         ok=(result or {}).get("ok"), value=(result or {}).get("value"),
                         code=((result or {}).get("error") or {}).get("code"),
                         message=((result or {}).get("error") or {}).get("message"),
                         findings=(result or {}).get("findings"), result=result)
            report["calls"].append(entry)
            print(json.dumps({k: entry[k] for k in ("assembly", "attempt", "seconds", "ok", "value", "code", "message",
                                                     "solidWorksAlive", "crashEvents")}), flush=True)
            return entry

        passed = []
        for assembly in ready["assemblies"]:
            entry = call(assembly, 1)
            if not entry["solidWorksAlive"]:
                break
            if entry["ok"]:
                passed.append(assembly)
        for attempt in range(2, 2 + args.repeat):
            for assembly in passed:
                if not alive(pid):
                    break
                call(assembly, attempt)
        if alive(pid):
            final = shim.tool("sw_status", seconds=60)
            report["finalStatus"] = {k: final.get(k) for k in ("state", "connection", "solidWorks", "health")}
    finally:
        report["finished"] = now()
        report["crashEventsWholeRun"] = crash_events(report["started"], pid)
        (run_folder / "read-crash-probe.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        if shim:
            shim.close()
        try:
            bridge.stdin.close()
            bridge.wait(timeout=30)
        except Exception:  # noqa: BLE001
            bridge.kill()
        (run_folder / "release").write_text("released by s11-read-crash-probe.py\n", encoding="utf-8")
    print(json.dumps(dict(report=windows_path(run_folder / "read-crash-probe.json"),
                          calls=len(report["calls"]), crashEvents=report["crashEventsWholeRun"])), flush=True)


if __name__ == "__main__":
    main()
