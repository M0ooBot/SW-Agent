#!/usr/bin/env python3
"""The first live run of the harness's start and close (s11-s2-acceptance.py): one year at a time, no other SolidWorks
running, the PC otherwise quiet, and only when the run's coordinator or owner says so. Records, every few seconds, whether
SolidWorks says its start has completed, its main window's class and every dialog it shows. From WSL:

  python3 tools/harness-first-run.py 2026 run       checks 1 to 4: the CAM question if it comes (watched, then "Yes"),
                                                    loading to the end, a document read, refused while untold, then closed
  python3 tools/harness-first-run.py 2026 next      check 5: the next start asks nothing (no CAM question, no toolbar box)
  python3 tools/harness-first-run.py 2026 stopped   check 6, last: a run stopped during loading leaves SolidWorks up, fails
                                                    and names it. Then start any other live script: it must refuse.
  python3 tools/harness-first-run.py 2026 close --pid P --ticks T
                                                    ends the one "stopped" left, once it has finished loading
"""

import argparse
import importlib.util
import json
from pathlib import Path
from time import monotonic, sleep, strftime


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


s2 = load("s2", "s11-s2-acceptance.py")
flag = load("flag", "s12-command-flag-live-check.py")

LOOK = s2.WINDOWS + r"""
$process = Get-Process -Id __PID__ -ErrorAction SilentlyContinue
if (-not $process) { ConvertTo-Json -Compress @{ running = $false }; exit 0 }
$completed = 'not registered'
try { $sw = __LOOKUP__; if ($sw) { $completed = [string]$sw.StartupProcessCompleted } } catch { $completed = 'rejected the call' }
ConvertTo-Json -Compress @{ running = $true; completed = $completed; cpu = [int]$process.CPU
  mainWindow = [OwnSolidWorks]::ClassOf($process.MainWindowHandle); dialogs = @([OwnSolidWorks]::Dialogs($process.Id)) }
"""
MAKE_PART = s2.WINDOWS + r"""
$sw = __LOOKUP__
$part = $sw.NewDocument($sw.GetUserPreferenceStringValue(8), 0, 0, 0)
$part.GetTitle()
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


def load_to_the_end(record, pid):
    """Watches until StartupProcessCompleted, answering "Yes" to the CAM question only after watching it for a while."""
    deadline, held, asked, boxes_seen = monotonic() + s2.LOAD_SECONDS, 0, [], []
    while monotonic() < deadline:
        look = json.loads(s2.ps(resolve(LOOK, pid)))
        record("look", **look)
        s2.require(look["running"], "SolidWorks ended while loading")
        boxes_seen += [box for box in look["dialogs"] if box not in boxes_seen]
        question = any("continue to load SOLIDWORKS CAM" in box for box in look["dialogs"])
        if question:
            held += 1
            asked.append(look["completed"])
        # Five looks with the question open, for check 2; every other known box is answered at once.
        if look["dialogs"] and (not question or held >= 5):
            answered = s2.ps(s2.ACKNOWLEDGE.replace("PID", str(pid)))
            if answered:
                record("boxes", boxes=json.loads(answered))
        if look["completed"] == "True":
            record("check 2", question_seen=bool(asked), completed_while_open=asked, holds="True" not in asked)
            record("check 3", loading_finished=True, question_seen=bool(asked))
            return boxes_seen
        sleep(2)
    raise s2.Failed(f"SolidWorks PID {pid} did not finish loading; it is left running. Never end it while it starts.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(s2.SOLIDWORKS))
    parser.add_argument("mode", choices=["run", "next", "stopped", "close"])
    parser.add_argument("--pid", type=int)
    parser.add_argument("--ticks", type=int)
    args = parser.parse_args()
    release = flag.take_lock()
    try:
        record = Evidence(args.year, args.mode)
        options = s2.sw_user_options.read(s2.ps)
        roots, titles = [record.folder], ()
        if args.mode == "close":
            s2.require(args.pid and args.ticks, "close needs --pid and --ticks, as \"stopped\" printed them")
            pid, ticks = args.pid, args.ticks
        else:
            pid, ticks = s2.start_disposable(s2.SOLIDWORKS[args.year])
            record("started", pid=pid, ticks=ticks)
        if args.mode == "stopped":
            sleep(10)
            how = s2.close_solidworks(pid, ticks, roots, wait=1, settle=0)
            record("check 6", answer=how, holds=how == "left: still starting", pid=pid, ticks=ticks)
            raise s2.Failed(f"SolidWorks PID {pid} is left running ({how}). Now start another live script: it must refuse. After it "
                            f"has finished loading: harness-first-run.py {args.year} close --pid {pid} --ticks {ticks}")
        if args.mode != "close":
            boxes = load_to_the_end(record, pid)
            if args.mode == "next":
                unwanted = [box for box in boxes if "SOLIDWORKS CAM" in box or "Toolbar information" in box]
                record("check 5", unwanted=unwanted, holds=not unwanted)
        if args.mode == "run":
            title = s2.ps(resolve(MAKE_PART, pid))
            refused = s2.close_solidworks(pid, ticks, roots, wait=150)
            record("check 1", made=title, refused_while_untold=refused, holds="did not make" in refused)
            s2.require("did not make" in refused, "The close did not read the document it was not told of", refused)
            titles = (title,)
        started = monotonic()
        how = s2.close_solidworks(pid, ticks, roots, titles)
        marker = s2.ps(f"Test-Path '{s2.STARTED}\\{pid}-{ticks}'")
        record("check 4" if args.mode == "run" else "closed", answer=how, seconds=round(monotonic() - started), marker_left=marker)
        for line in s2.sw_user_options.changed(options, s2.sw_user_options.read(s2.ps)):
            record("userOptions.changed", change=line)
        s2.require(how == "ended" and marker == "False", f"SolidWorks PID {pid} was not ended", how)
    finally:
        release()


if __name__ == "__main__":
    main()
