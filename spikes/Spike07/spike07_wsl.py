#!/usr/bin/env python3
r"""Spike 7, the WSL side: bridge start and shim life from WSL (SPEC/00 spike 7, DESIGN.md §6.3-§6.4).

Run from WSL (python3, standard library only), after the user agreed and after
    spike07.ps1 -Action Build      (the stand-ins)
    spike07.ps1 -Action Register   (the on-demand task \SwAgentSpike07)
and remove the task afterwards with spike07.ps1 -Action Unregister. Nothing here touches SolidWorks, and nothing
appears on screen: the stand-in bridge has no window and the shim runs inside this terminal.

Part "start": for each trigger (com, schtasks) and each way of wiring the shim's stdio (devnull; pipes, read to
EOF as an MCP client would), runs "Spike07.Shim trigger --then exit" from the WSL home (so its Windows working
directory is a \\wsl.localhost\... path) and measures whether the WSL command returns at once and whether its
pipes reach EOF at once (an inherited handle held by schtasks or the bridge would keep them open); then reads the
bridge's own log (parent, token, session, working directory, stdio), triggers again to check IgnoreNew, and stops
the bridge.

Part "life": the shim is started by a WSL bash that holds its stdin and stdout (a coproc, as Claude Code would hold
them), lives on its stdin, and the WSL side is then ended in one of five ways:
    stdin-closed   control: the shell closes the shim's stdin and stays alive
    shell-killed   SIGKILL to the shell (its end of the pipes closes; the interop process of the shim survives)
    shell-hup      SIGHUP to the shell's process group, as closing a terminal does
    tree-killed    SIGKILL to the whole process group: the shell and the shim's interop process
    proxy-killed   SIGKILL to the shim's interop process only (the shell keeps the pipes open)
For each, the script measures, on the WSL clock, how long the Windows shim takes to exit (polling tasklist.exe), and
reads from the shim's log why it exited (stdin EOF, an error, the lifetime cap) and whether its parent exited.
A shim still alive after --orphan-seconds is recorded as orphaned and then ended with taskkill (it is the spike's
own process; nothing else is ever killed).

Output: JSON lines on stdout and in <root>\runs\spike07\wsl-<time>.jsonl, and a summary in wsl-<time>-summary.json
beside it, next to the stand-ins' own logs (bridge-<pid>.jsonl, shim-<tag>.jsonl). The spikes root <root> is
C:\SwAgentSpikes, or the Windows path in SWAGENT_SPIKES_ROOT (or --spikes-root); it must be the root spike07.ps1
built and registered the task with, which the preflight checks. Set it once for the shell, so the Build, the Register
and this script all use it (WSLENV passes it on to spike07.ps1 on Windows):
    export SWAGENT_SPIKES_ROOT='C:\SwAgentSpikes7' WSLENV="${WSLENV:+$WSLENV:}SWAGENT_SPIKES_ROOT"
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w spikes/Spike07/spike07.ps1)" -Action Build
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$(wslpath -w spikes/Spike07/spike07.ps1)" -Action Register
    python3 spikes/Spike07/spike07_wsl.py
"""

import argparse
import datetime
import html
import json
import ntpath
import os
import re
import signal
import subprocess
import sys
import time
from pathlib import Path

TASK = "SwAgentSpike07"
SCENARIOS = ["stdin-closed", "shell-killed", "shell-hup", "tree-killed", "proxy-killed"]
TASKLIST = "/mnt/c/Windows/System32/tasklist.exe"
TASKKILL = "/mnt/c/Windows/System32/taskkill.exe"
BRIDGE_IMAGE = "Spike07.Bridge.exe"

# The WSL client of the "life" part. $0 is the shim, $1 the trigger, $2 the log tag, $3 the lifetime cap in minutes.
# It holds the shim's stdin (writes "ping" about once a second) and stdout (drains the "pong" answers). Only bash
# builtins run in the loop (the one-second pause is a read with a timeout on a pipe nobody writes to), so no child
# process ever inherits the pipe ends. The shim's stderr goes to /dev/null: its log file has everything. SIGUSR1
# closes the shim's stdin (the control scenario). When the shim's stdout reaches EOF the shell waits for it and
# reports its exit status.
CLIENT = r'''
exec {pause}<> <(:)
coproc SHIM { exec "$0" trigger --via "$1" --then stdin --tag "$2" --max-minutes "$3" 2>/dev/null; }
shim_pid=$SHIM_PID
echo "proxy=$shim_pid" >&2
# A ping written after the shim's interop process is gone must fail (EPIPE: closed=1 below), not kill this shell with
# SIGPIPE before it can report the EOF and the exit status. Set only after the coproc started, so the shim's interop
# process keeps the default SIGPIPE, as the child of a real MCP client would.
trap '' PIPE
# Own copies of the pipe ends: bash closes the coproc's when the shim exits, which would turn the read below into
# "bad file descriptor" instead of a plain EOF.
exec {out}<&"${SHIM[0]}" {in}>&"${SHIM[1]}"
eval "exec ${SHIM[0]}<&- ${SHIM[1]}>&-"
closed=0
trap 'eval "exec $in>&-"; closed=1; echo "stdin-closed" >&2' USR1
eof=0
while [ "$eof" = 0 ]; do
  if [ "$closed" = 0 ]; then echo ping >&"$in" 2>/dev/null || closed=1; fi
  while true; do
    read -t 0.05 -u "$out" _
    rc=$?
    [ "$rc" -eq 0 ] && continue
    [ "$rc" -le 128 ] && eof=1
    break
  done
  [ "$eof" = 0 ] && read -t 1 -u "$pause" _
done
echo "shim-stdout-eof" >&2
wait "$shim_pid"
echo "shim-exit=$?" >&2
'''

def utc_now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="microseconds").replace("+00:00", "Z")


def parse_utc(text):
    """An ISO time from either side (Windows writes 7 decimals, WSL 6) as an aware datetime, or None."""
    if not text:
        return None
    text = text.rstrip("Z")
    if "." in text:
        head, frac = text.split(".", 1)
        text = f"{head}.{frac[:6]}"
    return datetime.datetime.fromisoformat(text).replace(tzinfo=datetime.timezone.utc)


class Log:
    def __init__(self, path):
        self.path = path
        path.parent.mkdir(parents=True, exist_ok=True)
        self.file = open(path, "a", encoding="utf-8")

    def event(self, ev, **fields):
        line = json.dumps({"t": utc_now(), "src": "wsl", "ev": ev, **fields}, ensure_ascii=False)
        print(line, flush=True)
        self.file.write(line + "\n")
        self.file.flush()


def windows_spikes_root(given=None):
    """The spikes root as Windows and as WSL see it: 'given', else SWAGENT_SPIKES_ROOT (a Windows path), else
    C:\\SwAgentSpikes. It is passed on to the shims through WSLENV; the bridge, started by the task, gets it from the
    task's --root (filled in by spike07.ps1 -Action Register), which the preflight checks against this one."""
    windows = ntpath.normpath(given or os.environ.get("SWAGENT_SPIKES_ROOT") or r"C:\SwAgentSpikes").rstrip("\\")
    os.environ["SWAGENT_SPIKES_ROOT"] = windows
    if "SWAGENT_SPIKES_ROOT" not in os.environ.get("WSLENV", "").split(":"):
        os.environ["WSLENV"] = ":".join(filter(None, [os.environ.get("WSLENV"), "SWAGENT_SPIKES_ROOT"]))
    out = subprocess.run(["wslpath", "-u", windows], capture_output=True, text=True, check=True)
    return windows, Path(out.stdout.strip())


def task_bridge_root(xml):
    """The spikes root the registered task passes its bridge (--root "..."), or None if its XML has none."""
    found = re.search(r'--root\s+"([^"]+)"', html.unescape(xml or ""))
    return ntpath.normpath(found.group(1)).rstrip("\\") if found else None


def read_events(path):
    """Every JSON line of a stand-in's log (a partial last line is skipped)."""
    events = []
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            for line in f:
                try:
                    events.append(json.loads(line))
                except json.JSONDecodeError:
                    pass
    except FileNotFoundError:
        pass
    return events


def first(events, ev):
    return next((e for e in events if e.get("ev") == ev), None)


def windows_processes(image):
    """The PIDs of every Windows process running 'image', or None if tasklist could not say (unknown)."""
    out = subprocess.run([TASKLIST, "/FI", f"IMAGENAME eq {image}", "/NH", "/FO", "CSV"], capture_output=True, text=True)
    if out.returncode != 0:
        return None
    pids = []
    for row in out.stdout.splitlines():
        cells = [c.strip('"') for c in row.split('","')]
        if len(cells) >= 2 and cells[0].strip('"').lower() == image.lower() and cells[1].isdigit():
            pids.append(int(cells[1]))
    return pids


def windows_process_is(pid, image):
    """True if PID 'pid' is a process running 'image', False if not, None if unknown. Checked by image as well as by
    PID, so a PID Windows has reused for another program never counts."""
    pids = windows_processes(image)
    return None if pids is None else pid in pids


def linux_pid_alive(pid):
    """True while the process exists and is not a zombie (killed, but not yet reaped by its parent shell)."""
    try:
        with open(f"/proc/{pid}/stat", encoding="ascii", errors="replace") as f:
            state = f.read().rsplit(")", 1)[1].split()[0]
        return state != "Z"
    except (FileNotFoundError, IndexError):
        return False


class Spike:
    def __init__(self, args):
        self.args = args
        self.windows_root, self.root = windows_spikes_root(args.spikes_root)
        if not (self.root / ".swagent-spikes-root").is_file():
            sys.exit(f"{self.root} is missing or has no .swagent-spikes-root: run spike07.ps1 -Action Build first "
                     "(it prepares the spikes root).")
        self.logs = self.root / "runs" / "spike07"
        self.stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        self.log = Log(self.logs / f"wsl-{self.stamp}.jsonl")
        self.shim, self.shim_kind = self.find_shim()
        self.shim_image = Path(self.shim).name  # the image an orphaned shim must still run before it is ended
        self.summary = {"started": utc_now(), "shim": str(self.shim), "shimKind": self.shim_kind, "start": [], "life": []}

    def find_shim(self):
        if self.args.shim:
            return Path(self.args.shim), "given"
        aot = self.root / "state" / "spike07" / "shim-aot" / "Spike07.Shim.exe"
        jit = self.root / "state" / "spike07" / "shim-jit" / "Spike07.Shim.exe"
        if aot.exists():
            return aot, "native-aot"
        if jit.exists():
            return jit, "jit (does NOT answer the Native AOT question)"
        sys.exit(f"No shim found in {aot.parent} or {jit.parent}: run spike07.ps1 -Action Build first.")

    def tag(self, what):
        return f"{self.stamp}-{what}"

    def shim_events(self, tag):
        return read_events(self.logs / f"shim-{tag}.jsonl")

    def run_shim(self, *shim_args, tag, timeout=60):
        return subprocess.run([str(self.shim), *shim_args, "--tag", tag], cwd=Path.home(),
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=timeout)

    def bridge_files(self):
        return set(self.logs.glob("bridge-*.jsonl"))

    def wait_for_bridge(self, before, seconds):
        """The log file and start event of a bridge whose log appeared after 'before' was taken, or (None, None)."""
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            for path in sorted(self.bridge_files() - before):
                start = first(read_events(path), "bridge.start")
                if start:
                    return path, start
            time.sleep(0.25)
        return None, None

    def stop_bridges(self, reason):
        result = self.run_shim("stop-bridge", tag=self.tag(f"stop-{reason}"))
        self.log.event("bridge.stopRequested", reason=reason, exitCode=result.returncode)

    def wait_for_bridge_exit(self, path, seconds=20):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            done = first(read_events(path), "bridge.exit")
            if done:
                return done
            time.sleep(0.25)
        return None

    # ---- preflight -------------------------------------------------------------------------

    def preflight(self):
        self.log.event("run.begin", shim=str(self.shim), shimKind=self.shim_kind, root=self.windows_root, logs=str(self.logs),
                       cwd=str(Path.home()), wslDistro=os.environ.get("WSL_DISTRO_NAME"))
        tag = self.tag("probe")
        result = self.run_shim("probe", tag=tag)
        task = first(self.shim_events(tag), "com.task")
        self.log.event("preflight.probe", exitCode=result.returncode, task=task)
        if (result.returncode != 0 or not task) and self.args.without_task:
            self.log.event("preflight.withoutTask", note="no task: every trigger fails at GetTask; only the life part means anything")
            return
        if result.returncode != 0 or not task:
            sys.exit(f"The task \\{TASK} is not registered (or not readable): run spike07.ps1 -Action Register first. "
                     f"Shim log: {self.logs / f'shim-{tag}.jsonl'}")
        self.summary["taskXml"] = task.get("xml")
        bridge_root = task_bridge_root(task.get("xml"))
        if bridge_root is None or bridge_root.lower() != self.windows_root.lower():
            sys.exit(f"The task \\{TASK} starts its bridge with the spikes root {bridge_root or '(none: registered by an older '
                     f'spike07.ps1)'}, but this run uses {self.windows_root}: the bridge's logs would not be where this script "
                     "reads them. Run spike07.ps1 -Action Unregister, then -Action Register with the same SWAGENT_SPIKES_ROOT.")
        if not self.no_bridge_running("preflight"):
            sys.exit("A stand-in bridge is still running and did not stop: see the log; it exits by itself within its "
                     "--minutes, or stop it with spike07.ps1 -Action Unregister.")

    def no_bridge_running(self, before):
        """Makes sure no stand-in bridge runs before a trigger (with IgnoreNew a running one would swallow it): asks a
        running one to stop and waits up to 20 s. False if one is still running, or if tasklist could not say."""
        pids = windows_processes(BRIDGE_IMAGE)
        if pids == []:
            return True
        if pids is not None:
            self.stop_bridges(before)
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline:
                pids = windows_processes(BRIDGE_IMAGE)
                if pids == []:
                    return True
                time.sleep(0.5)
        self.log.event("bridge.stillRunning", before=before, pids=pids, unknown=pids is None)
        return False

    def probe_task(self, what):
        """The task as Task Scheduler reports it now (state, last run time, last result), read without running it."""
        tag = self.tag(f"probe-{what}")
        self.run_shim("probe", tag=tag)
        task = first(self.shim_events(tag), "com.task")
        if task:
            task = {k: task.get(k) for k in ("state", "lastRunTime", "lastTaskResult")}
        return task

    # ---- part "start" ----------------------------------------------------------------------

    def start_trial(self, via, stdio):
        tag = self.tag(f"start-{via}-{stdio}")
        if not self.no_bridge_running(f"{via}-{stdio}"):
            trial = {"via": via, "stdio": stdio, "skipped": "a stand-in bridge was still running (or tasklist could not say)"}
            self.log.event("start.trial", **trial)
            self.summary["start"].append(trial)
            return
        before = self.bridge_files()
        # With schtasks the shim waits (at most 10 s) for schtasks' exit code before it exits, so the code is on
        # record; wslReturnSeconds then includes that wait (schtasksExited.ms says how long it was), and whether the
        # caller's pipes are held is read from wslPipesEofSeconds against the shim's own exit.
        wait = ["--wait-trigger-exit"] if via == "schtasks" else []
        argv = [str(self.shim), "trigger", "--via", via, "--then", "exit", *wait, "--tag", tag]
        clock = time.monotonic()
        if stdio == "devnull":
            p = subprocess.Popen(argv, cwd=Path.home(), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL)
            code = p.wait(timeout=120)
            returned = eof = time.monotonic() - clock
        else:
            p = subprocess.Popen(argv, cwd=Path.home(), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                 stderr=subprocess.PIPE)
            p.stdin.close()
            try:
                # communicate() returns only once stdout and stderr reach EOF: a handle to them inherited by schtasks
                # or the bridge would hold it open past the shim's own exit.
                p.communicate(timeout=120)
                eof = time.monotonic() - clock
            except subprocess.TimeoutExpired:
                eof = None
            code = p.wait()
            returned = time.monotonic() - clock if eof is None else eof

        bridge_path, start = self.wait_for_bridge(before, self.args.bridge_wait)
        events = self.shim_events(tag)
        trial = {
            "via": via, "stdio": stdio, "exitCode": code,
            "wslReturnSeconds": round(returned, 3), "wslPipesEofSeconds": None if eof is None else round(eof, 3),
            "shimTrigger": first(events, "trigger.done"),
            "shimFacts": (first(events, "shim.start") or {}).get("facts"),
            "comRun": first(events, "com.run"), "comRunningTask": first(events, "com.runningTask"),
            "schtasks": first(events, "schtasks.createProcess"),
            "schtasksWithoutBreakaway": first(events, "schtasks.createProcess.withoutBreakaway"),
            "schtasksExited": first(events, "schtasks.exited"),
            "shimExit": first(events, "shim.exit"),
            "bridgeStarted": start is not None,
            "bridge": start,
        }

        if start:
            # IgnoreNew: a second trigger while the bridge runs must not start another one.
            before_second = self.bridge_files()
            again_tag = self.tag(f"start-{via}-{stdio}-again")
            second = self.run_shim("trigger", "--via", via, "--then", "exit", *wait, tag=again_tag)
            _, again = self.wait_for_bridge(before_second, 8)
            trial["secondTrigger"] = {"exitCode": second.returncode, "secondBridgeStarted": again is not None,
                                      "secondBridge": again,
                                      "comRun": first(self.shim_events(again_tag), "com.run"),
                                      "schtasksExited": first(self.shim_events(again_tag), "schtasks.exited")}
            self.stop_bridges(f"{via}-{stdio}")
            trial["bridgeExit"] = self.wait_for_bridge_exit(bridge_path)
        trial["taskAfter"] = self.probe_task(f"{via}-{stdio}")
        self.log.event("start.trial", **trial)
        self.summary["start"].append(trial)

    # ---- part "life" -----------------------------------------------------------------------

    def life_trial(self, scenario):
        tag = self.tag(f"life-{scenario}")
        client = subprocess.Popen(["bash", "-c", CLIENT, str(self.shim), self.args.life_via, tag, "10"],
                                  stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
                                  start_new_session=True, text=True)
        proxy = None
        line = client.stderr.readline()
        if line.startswith("proxy="):
            proxy = int(line.strip().split("=", 1)[1])

        # Wait until the Windows shim says it lives on stdin, and has answered a few pings.
        deadline = time.monotonic() + 60
        win_pid = None
        while time.monotonic() < deadline:
            events = self.shim_events(tag)
            waiting = first(events, "shim.waitingOnStdin")
            if waiting and sum(1 for e in events if e.get("ev") == "stdin.line") >= 2:
                win_pid = waiting["pid"]
                break
            time.sleep(0.25)
        trial = {"scenario": scenario, "via": self.args.life_via, "shellPid": client.pid, "proxyPid": proxy,
                 "windowsPid": win_pid}
        if win_pid is None or (scenario == "proxy-killed" and proxy is None):
            trial["error"] = "the shim never reported living on stdin within 60 s, or its interop PID is unknown"
            self.finish_life(trial, tag, client)
            return

        # A Windows-side watcher logs the moment the shim exits and its exit code: a shim that is terminated cannot
        # log its own end. Its own process group, so no kill below reaches it.
        watch_tag = f"{tag}-watch"
        watcher = subprocess.Popen([str(self.shim), "wait-exit", "--pid", str(win_pid), "--timeout-seconds",
                                    str(int(self.args.orphan_seconds)), "--tag", watch_tag],
                                   stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                   start_new_session=True)
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline and not first(self.shim_events(watch_tag), "waitExit.watching"):
            time.sleep(0.1)

        trial["endedAt"] = utc_now()
        clock = time.monotonic()
        if scenario == "stdin-closed":
            os.kill(client.pid, signal.SIGUSR1)
        elif scenario == "shell-killed":
            os.kill(client.pid, signal.SIGKILL)
        elif scenario == "shell-hup":
            os.killpg(client.pid, signal.SIGHUP)
        elif scenario == "tree-killed":
            os.killpg(client.pid, signal.SIGKILL)
        elif scenario == "proxy-killed":
            os.kill(proxy, signal.SIGKILL)

        try:
            watcher.wait(timeout=self.args.orphan_seconds + 30)
        except subprocess.TimeoutExpired:
            watcher.kill()
        watched = first(self.shim_events(watch_tag), "waitExit.done")
        trial["watcherReturnedSeconds"] = round(time.monotonic() - clock, 3)  # WSL clock, includes interop overhead
        trial["watch"] = watched
        if watched and watched.get("exited"):
            # Windows clock both ends: when the watcher saw the exit, against when the WSL side was ended (WSL clock).
            trial["windowsShimExitedSeconds"] = round((parse_utc(watched["t"]) - parse_utc(trial["endedAt"])).total_seconds(), 3)
            trial["orphaned"] = False
        else:
            trial["windowsShimExitedSeconds"] = None
            # True, False, or None when tasklist could not say. By image as well as PID: a reused PID never counts.
            trial["orphaned"] = windows_process_is(win_pid, self.shim_image)
        trial["shellAliveAfter"] = client.poll() is None
        trial["proxyAliveAfter"] = proxy is not None and linux_pid_alive(proxy)
        if trial["orphaned"] is True:
            # The spike's own stand-in, orphaned: end it, so it does not live out its lifetime cap. The filters make
            # taskkill end the PID only while it still runs the shim's image.
            kill = subprocess.run([TASKKILL, "/F", "/FI", f"PID eq {win_pid}", "/FI", f"IMAGENAME eq {self.shim_image}"],
                                  capture_output=True, text=True)
            trial["orphanKilled"] = {"exitCode": kill.returncode, "output": kill.stdout.strip() or kill.stderr.strip()}
        elif trial["orphaned"] is None:
            trial["orphanKilled"] = None
            trial["orphanUnknown"] = (f"tasklist could not say whether PID {win_pid} still runs {self.shim_image}; nothing was "
                                      "killed. It exits by itself at its lifetime cap (10 minutes).")
            print(f"Could not tell whether the shim PID {win_pid} is still running; left alone (it ends itself within "
                  "10 minutes).", file=sys.stderr)
        self.finish_life(trial, tag, client)

    def finish_life(self, trial, tag, client):
        # Give a surviving shell a moment to see the shim's stdout end and report its exit status, then end whatever
        # is left of this trial's WSL side: its own process group only.
        try:
            client.wait(timeout=3)
        except subprocess.TimeoutExpired:
            pass
        try:
            os.killpg(client.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        client.wait()
        trial["shellReported"] = [l.strip() for l in client.stderr.readlines()]
        events = self.shim_events(tag)
        exit_event = first(events, "shim.exit")
        trial["shimExit"] = exit_event
        trial["parentWatch"] = first(events, "parent.watch")
        trial["parentExited"] = first(events, "parent.exited")
        trial["stdoutBroken"] = first(events, "stdout.broken")
        if exit_event and trial.get("endedAt"):
            lag = parse_utc(exit_event["t"]) - parse_utc(trial["endedAt"])
            trial["shimExitLogLagSeconds"] = round(lag.total_seconds(), 3)  # across clocks: WSL's and Windows'
        self.log.event("life.trial", **trial)
        self.summary["life"].append(trial)

    # ---- main --------------------------------------------------------------------------------

    def run(self):
        self.preflight()
        try:
            if self.args.part in ("all", "start"):
                for via in ("com", "schtasks"):
                    for stdio in ("devnull", "pipes"):
                        self.start_trial(via, stdio)
            if self.args.part in ("all", "life"):
                for scenario in self.args.scenarios:
                    self.life_trial(scenario)
                if not self.args.without_task:
                    self.stop_bridges("life")
        finally:
            self.summary["finished"] = utc_now()
            path = self.logs / f"wsl-{self.stamp}-summary.json"
            path.write_text(json.dumps(self.summary, indent=2, ensure_ascii=False), encoding="utf-8")
            self.log.event("run.summary", file=str(path))
            print(f"\nSummary: {path}\nRemove the task when done: spike07.ps1 -Action Unregister", file=sys.stderr)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--shim", help="the Windows shim to run, as a WSL path (default: the AOT shim if built, else the JIT one)")
    parser.add_argument("--spikes-root", help="the spikes root as a Windows path (default: SWAGENT_SPIKES_ROOT, else "
                        "C:\\SwAgentSpikes); the shims get it through WSLENV")
    parser.add_argument("--part", choices=["all", "start", "life"], default="all")
    parser.add_argument("--life-via", choices=["com", "schtasks"], default="com",
                        help="trigger the life part's shims use (default com)")
    parser.add_argument("--scenarios", type=lambda s: [w for w in s.split(",") if w], default=SCENARIOS,
                        help="life scenarios, comma-separated (default: all five)")
    parser.add_argument("--bridge-wait", type=float, default=20, help="seconds to wait for the bridge to log its start")
    parser.add_argument("--orphan-seconds", type=float, default=60,
                        help="seconds after the WSL side ends before a still-running shim counts as orphaned")
    parser.add_argument("--without-task", action="store_true",
                        help="run the life part although the task is not registered (the trigger then fails at GetTask, "
                             "which does not change how the shim lives on its stdin)")
    args = parser.parse_args()
    if args.without_task and args.part != "life":
        parser.error("--without-task needs --part life")
    unknown = [s for s in args.scenarios if s not in SCENARIOS]
    if unknown:
        parser.error(f"unknown scenarios: {', '.join(unknown)}")
    Spike(args).run()


if __name__ == "__main__":
    main()
