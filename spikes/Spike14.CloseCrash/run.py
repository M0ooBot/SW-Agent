"""Runs Spike14.CloseCrash against disposable SolidWorks sessions started and ended by the acceptance harness.

    python3 spikes/Spike14.CloseCrash/run.py --year 2024 --exe <built exe, Windows path> --sessions 10 -- --cycles 1

What follows "--" goes to the program. A summary of every session is printed and appended to summary.jsonl beside the run.
"""

import argparse
import importlib.util
import json
from pathlib import Path
import signal
import subprocess
from time import monotonic

TOOLS = Path(__file__).resolve().parents[2] / "tools"
_spec = importlib.util.spec_from_file_location("s2", TOOLS / "s11-s2-acceptance.py")
s2 = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(s2)


def session(args, rest, number):
    run = s2.Run(argparse.Namespace(year=args.year, instance="crash-spike", keep_solidworks=False))
    result = {"session": number, "args": rest, "done": 0, "gone": None}
    try:
        run.start_solidworks()
        pid = run.sw[0]
        work = run.folder + r"\work"
        output = subprocess.run([s2.wsl(args.exe), "--pid", str(pid), "--work", work, *rest], capture_output=True, text=True,
                                timeout=args.timeout)
        Path(s2.wsl(run.folder) + "/driver.jsonl").write_text(output.stdout + output.stderr, encoding="utf-8")
        for line in output.stdout.splitlines():
            if '"result"' in line or '"failed"' in line or '"attached"' in line:
                print(line[:400], flush=True)
            if '"ev":"sequence"' in line:
                result["sequence"] = json.loads(line)
            if '"cycle.survived"' in line:
                result["done"] += 1
        if output.returncode == 2:
            raise SystemExit(f"The driver refused its options: {output.stderr.strip()}")
        result.update(exit=output.returncode, gone=output.returncode == 10, pid=pid)
        run.attached = output.returncode == 0
    finally:
        try:
            run.close()
        finally:
            result["crash"] = getattr(run, "crash", None)
            result["folder"] = run.folder
    return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--year", choices=sorted(s2.SOLIDWORKS), default="2024")
    parser.add_argument("--exe", required=True)
    parser.add_argument("--sessions", type=int, default=1)
    parser.add_argument("--minutes", type=float, default=22, help="no session is started after this long")
    parser.add_argument("--timeout", type=int, default=1200)
    parser.add_argument("--summary", default=None)
    parser.add_argument("rest", nargs="*")
    args = parser.parse_args()
    signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    began = monotonic()
    for number in range(1, args.sessions + 1):
        if monotonic() - began > args.minutes * 60:
            break
        line = json.dumps(session(args, args.rest, number))
        print("SESSION " + line, flush=True)
        if args.summary:
            with open(args.summary, "a", encoding="utf-8") as out:
                out.write(line + "\n")


if __name__ == "__main__":
    main()
