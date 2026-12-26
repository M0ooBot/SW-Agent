#!/usr/bin/env python3
"""The first live run of the harness's start and close (s11-s2-acceptance.py): one year at a time, no other SolidWorks
running, the PC otherwise quiet, and only when the run's coordinator or owner says so. Records, every few seconds, whether
SolidWorks says its start has completed, its main window's class and every dialog it shows. From WSL:

  python3 tools/harness-first-run.py 2026 run       checks 1 to 4: the CAM question if it comes (watched, then "Yes"),
                                                    loading to the end, a document read, refused while untold, then closed
  python3 tools/harness-first-run.py 2026 next      check 5: the next start asks nothing (no CAM question, no toolbar box)
  python3 tools/harness-first-run.py 2026 stopped   check 6, last: a run stopped during loading leaves SolidWorks up, fails
                                                    and names it. Then start any other live script: it must refuse.
  python3 tools/harness-first-run.py 2026 signalled check 6 too: SIGTERM to a real live script while its SolidWorks loads
  python3 tools/harness-first-run.py 2026 close --pid P --ticks T
                                                    ends the one "stopped" left, once it has finished loading
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import subprocess
import sys
from threading import Timer
from time import monotonic, sleep, strftime
from types import SimpleNamespace


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


s2 = load("s2", "s11-s2-acceptance.py")
flag = load("flag", "s12-command-flag-live-check.py")

# Asked of Windows alone, so that it answers also while SolidWorks does not.
LOOK = s2.WINDOWS + r"""
$process = Get-Process -Id __PID__ -ErrorAction SilentlyContinue
if (-not $process) { ConvertTo-Json -Compress @{ running = $false }; exit 0 }
ConvertTo-Json -Compress @{ running = $true; cpu = [int]$process.CPU
  mainWindow = [OwnSolidWorks]::ClassOf($process.MainWindowHandle); dialogs = @([OwnSolidWorks]::Dialogs($process.Id)) }
"""
# Asked of SolidWorks: the call can block for as long as a start hangs.
# Its PowerShell ends itself when the call does not return.
COMPLETED_SECONDS = 30
COMPLETED = s2.ends_itself(COMPLETED_SECONDS) + s2.WINDOWS + r"""
try { $sw = __LOOKUP__; if ($null -ne $sw) { [string](Ask $sw 'StartupProcessCompleted') } else { 'not registered' } } catch { 'rejected the call' }
"""
CAM = "continue to load SOLIDWORKS CAM"
MAKE_PART = s2.WINDOWS + r"""
$sw = __LOOKUP__
$part = Ask $sw 'NewDocument' @((Ask $sw 'GetUserPreferenceStringValue' @(8)), 0, 0, 0)
Ask $part 'GetTitle'
"""


def resolve(script, pid):
    return script.replace("__LOOKUP__", s2.LOOKUP).replace("__PID__", str(pid))


class Evidence:
    def __init__(self, year, mode):
        folder = rf"C:\SwAgentSpikes\harness-first-run\{strftime('%Y%m%d-%H%M%S')}-{year}-{mode}"
        s2.ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
        self.folder = folder
        self.file = open(s2.wsl(folder) + "/evidence.jsonl", "a", encoding="utf-8")

    def __call__(self, event, **fields):
        line = json.dumps(dict(ev=event, at=strftime("%H:%M:%S"), **fields), ensure_ascii=False)
        self.file.write(line + "\n")
        self.file.flush()
        print(line[:900], flush=True)


def look_at(record, pid):
    look = json.loads(s2.ps(resolve(LOOK, pid)))
    try:
        look["completed"] = s2.ps(resolve(COMPLETED, pid), timeout=COMPLETED_SECONDS + 30)
    except (subprocess.TimeoutExpired, s2.Failed):  # it ended itself, or could not be ended
        look["completed"] = "busy"
    record("look", **look)
    s2.require(look["running"], "SolidWorks ended while loading")
    look["question"] = any(CAM in box for box in look["dialogs"])
    return look


def answer_boxes(record, pid):
    answered = s2.ps(s2.ACKNOWLEDGE.replace("PID", str(pid)))
    if answered:
        record("boxes", boxes=json.loads(answered))


def load_to_the_end(record, pid):
    """Watches until StartupProcessCompleted, answering "Yes" to the CAM question only after watching it for a while.
    Returns every box it saw."""
    deadline, held, asked, boxes_seen, gone, clicked = monotonic() + s2.LOAD_SECONDS, 0, [], [], None, False
    while monotonic() < deadline:
        look = look_at(record, pid)
        boxes_seen += [box for box in look["dialogs"] if box not in boxes_seen]
        if look["question"]:
            held += 1
            asked.append(look["completed"])
            if look["completed"] == "True":
                # The check has failed, and what else "completed" does not mean is not known: answer, and leave it be.
                answer_boxes(record, pid)
                record("check 2", holds=False, completed_while_open=asked)
                raise s2.Failed(f"SolidWorks reads as loaded while the CAM question is open. It was answered \"Yes\", and SolidWorks "
                                f"PID {pid} is left running: close it by hand once it has finished loading.")
        # Five looks with the question open, for check 2; every other known box is answered at once.
        if look["dialogs"] and (not look["question"] or held >= 5):
            answer_boxes(record, pid)
            clicked = clicked or look["question"]
        if clicked:
            # True from the first look that no longer sees the question, however late that is.
            gone = gone or not look["question"]
        if look["completed"] == "True" and not look["question"]:
            record("check 2", holds=True if asked else "not seen", completed_while_open=asked)
            record("check 3", holds=gone if asked else "not seen", loading_finished=True, question_gone_after_yes=gone)
            s2.require(gone is not False, f"The CAM question was still open after \"Yes\"; SolidWorks PID {pid} is left running")
            return boxes_seen
        sleep(2)
    if clicked:
        record("check 3", holds=False, loading_finished=False, question_gone_after_yes=bool(gone))
    raise s2.Failed(f"SolidWorks PID {pid} did not finish loading; it is left running. Never end it while it starts.")


class Proof(s2.Run):
    """A bridge of an installed test instance on the run's SolidWorks, to ask the worker what it sees."""

    def __init__(self, args, record, pid, ticks, temp):
        super().__init__(SimpleNamespace(instance=args.instance, year=args.year, keep_solidworks=True))
        self.sw, self.temp, self.created = (pid, ticks), temp, set()
        self.record = record

    def worker_temp(self):
        """The worker's own Path.GetTempPath(), which is where it looks for virtual parts."""
        self.watch_boxes()
        try:
            self.start_bridge("auto")
            result = self.snippet("the worker's temporary folder", "ctx.SetResult(System.IO.Path.GetTempPath());")
            s2.require(result.get("ok"), "The worker did not say", result)
            return result["result"]
        finally:
            self.stopping = True
            self.stop_bridge()


def signalled(args, record):
    """Check 6 on a real live script: SIGTERM while its SolidWorks loads."""
    child = subprocess.Popen([sys.executable, "-u", str(Path(__file__).with_name(args.script)), args.year],
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    lines, timer = [], None
    for line in child.stdout:
        print(line, end="", flush=True)
        lines.append(line)
        if timer is None and '"solidworks.started"' in line:
            timer = Timer(10, child.send_signal, [signal.SIGTERM])
            timer.start()
    code = child.wait()
    said = "".join(lines)
    waited = "it is waited for" in said
    end = "stopped" if '"solidworks.stopped"' in said else "left running" if '"solidworks.leftRunning"' in said else "not said"
    holds = timer is not None and code != 0 and waited and end != "not said"
    record("check 6 on a live script", holds=holds, script=args.script, exit_code=code, said_it_waits=waited, solidworks=end)
    s2.require(holds, "The stopped live script did not do what check 6 asks")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("mode", choices=["run", "next", "stopped", "signalled", "close"])
    parser.add_argument("--pid", type=int)
    parser.add_argument("--ticks", type=int)
    parser.add_argument("--instance", default="s12clean", help="run: the installed test instance whose worker is asked")
    parser.add_argument("--script", default="s12-command-flag-live-check.py",
                        help="signalled: a live script that handles SIGTERM, with its test instance installed")
    args = parser.parse_args()
    # A stop unwinds the script, so that the lock is released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    if args.mode == "signalled":
        signalled(args, Evidence(args.year, args.mode))  # the live script takes the lock itself
        return
    release = flag.take_lock()
    try:
        record = Evidence(args.year, args.mode)
        options = s2.sw_user_options.read(s2.ps)
        users = s2.ps("[IO.Path]::GetTempPath()").rstrip("\\")
        users_icons = s2.count_icons(users)
        record("user temp before", folder=users, icons=users_icons)
        roots, titles, failed = [record.folder], (), []
        if args.mode == "close":
            s2.require(args.pid and args.ticks, "close needs --pid and --ticks, as \"stopped\" printed them")
            pid, ticks = args.pid, args.ticks
            marker = f"{s2.STARTED}\\{pid}-{ticks}"
            s2.require(s2.ps(f"Test-Path -LiteralPath '{marker}'") == "True",
                       f"No run started a SolidWorks with PID {pid} and these ticks, so it is not closed")
            temp = s2.ps(f"Get-Content -LiteralPath '{marker}' -Encoding UTF8")
        else:
            temp = s2.new_temp_folder()
            began = monotonic()
            pid, ticks = s2.start_disposable(s2.SOLIDWORKS[args.year], s2.major_of(args.year), temp)
            record("started", pid=pid, ticks=ticks, temp=temp)
        if args.mode == "stopped":
            sleep(10)
            how = s2.close_solidworks(pid, ticks, roots, wait=1)
            record("check 6", answer=how, holds=how == "left: still starting", pid=pid, ticks=ticks)
            raise s2.Failed(f"SolidWorks PID {pid} is left running ({how}). Now start another live script: it must refuse. After it "
                            f"has finished loading: harness-first-run.py {args.year} close --pid {pid} --ticks {ticks}")
        if args.mode != "close":
            boxes = load_to_the_end(record, pid)
            record("loaded", seconds=round(monotonic() - began), icons_in_own_folder=s2.count_icons(temp),
                   icons_in_user_temp=s2.count_icons(users), user_temp_unchanged=s2.count_icons(users) == users_icons)
            if args.mode == "next":
                unwanted = [box for box in boxes if CAM in box or "Toolbar information" in box]
                record("check 5", unwanted=unwanted, holds=not unwanted)
                failed += ["check 5: the next start asked something"] if unwanted else []
        if args.mode == "run":
            seen = Proof(args, record, pid, ticks, temp).worker_temp()
            holds = seen.rstrip("\\").lower() == temp.lower()
            record("worker temp", seen=seen, expected=temp, holds=holds)
            failed += [] if holds else ["the worker does not see the temporary folder of its SolidWorks"]
            title = s2.ps(resolve(MAKE_PART, pid))
            refused = s2.close_solidworks(pid, ticks, roots, wait=150)
            record("check 1", made=title, refused_while_untold=refused, holds="did not make" in refused)
            s2.require("did not make" in refused, "The close did not read the document it was not told of", refused)
            titles = (title,)
        started = monotonic()
        measured = []
        how = s2.close_solidworks(pid, ticks, roots, titles, measured=measured)
        marker = s2.ps(f"Test-Path '{s2.STARTED}\\{pid}-{ticks}'")
        record("check 4" if args.mode == "run" else "closed", answer=how, seconds=round(monotonic() - started), marker_left=marker,
               measured=measured)
        if how == "ended" and temp:
            record("temporary.removed", folder=temp, icons=s2.remove_temp(temp))
        record("user temp after", icons=s2.count_icons(users), unchanged=s2.count_icons(users) == users_icons)
        for line in s2.sw_user_options.changed(options, s2.sw_user_options.read(s2.ps)):
            record("userOptions.changed", change=line)
        s2.require(how == "ended" and marker == "False", f"SolidWorks PID {pid} was not ended", how)
        s2.require(not failed, "; ".join(failed))
    finally:
        release()


if __name__ == "__main__":
    main()
