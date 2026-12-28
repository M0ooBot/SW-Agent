"""Runs Spike16.SaveVeto's step lists, each in a disposable SolidWorks of its own that the acceptance harness starts and ends.

    python3 spikes/Spike16.SaveVeto/run.py --year 2026 --exe <built exe, Windows path> --summary out.jsonl name=steps ...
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


def close(run):
    """The harness's close. After a crash it has copied the dump, and a SOLIDWORKS Error Report window (sldexitapp.exe) that
    belongs to this run's own SolidWorks, by its parent process or its command line, is ended. A window that does not name
    that PID is left on the screen: it may be another run's."""
    crashed = run.sw is not None and not run.alive()
    try:
        run.close()
    finally:
        if crashed:
            pid = run.sw[0]
            ended = s2.ps("Get-CimInstance Win32_Process -Filter \"Name='sldexitapp.exe'\" | Where-Object { "
                          f"$_.ParentProcessId -eq {pid} -or $_.CommandLine -match '\\b{pid}\\b' }} | "
                          "ForEach-Object { Stop-Process -Id $_.ProcessId -Force; $_.ProcessId }")
            print(f"CRASH SolidWorks {pid} was gone; its error reports ended: {ended.split() or 'none found, any window is left'}",
                  flush=True)


def session(args, name, steps):
    run = s2.Run(argparse.Namespace(year=args.year, instance="save-spike", keep_solidworks=False))
    result = {"scenario": name, "year": args.year, "steps": steps, "rows": []}
    try:
        run.start_solidworks()
        output = subprocess.run([s2.wsl(args.exe), "--pid", str(run.sw[0]), "--work", run.folder + r"\work", "--steps", steps],
                                capture_output=True, text=True, timeout=900)
        Path(s2.wsl(run.folder) + "/driver.jsonl").write_text(output.stdout + output.stderr, encoding="utf-8")
        result["exit"] = output.returncode
        for line in output.stdout.splitlines():
            row = json.loads(line) if line.startswith("{") else {}
            if row.get("ev") in ("probe", "refuse", "readonly", "did", "failed"):
                result["rows"].append({key: value for key, value in row.items() if key not in ("t", "src")})
            if row.get("ev") == "attached":
                result["revision"] = row["revision"]
        if output.returncode != 0:
            result["error"] = (output.stderr or output.stdout)[-600:]
        run.attached = output.returncode == 0
    finally:
        try:
            close(run)
        except s2.Failed as error:
            result["left"] = str(error)
        finally:
            result["folder"] = run.folder
    return result


def short(row):
    if row["ev"] == "probe":
        return f"{row['step']}: {'UNSAVED' if row['unsaved'] else 'clean'}{'' if row['written'] else ' (not written)'} {','.join(row['heard'])}"
    if row["ev"] in ("refuse", "readonly"):
        return f"{row['step']}: refused={row['refusedIt']} {','.join(row['heard'])}"
    return f"{row.get('step')}: {json.dumps(row.get('outcome') or row.get('error'))[:120]} {','.join(row.get('heard') or [])}"


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--year", choices=sorted(s2.SOLIDWORKS), default="2026")
    parser.add_argument("--exe", required=True)
    parser.add_argument("--summary", required=True)
    parser.add_argument("--minutes", type=float, default=16, help="no session is started after this long")
    parser.add_argument("scenarios", nargs="+")
    args = parser.parse_args()
    signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    began = monotonic()
    for scenario in args.scenarios:
        name, steps = scenario.split("=", 1)
        if monotonic() - began > args.minutes * 60:
            print("NOT RUN " + name, flush=True)
            continue
        result = session(args, name, steps)
        with open(args.summary, "a", encoding="utf-8") as out:
            out.write(json.dumps(result) + "\n")
        print(f"SCENARIO {name} {result.get('revision')} exit={result.get('exit')} {result.get('error', '')[:300]}", flush=True)
        for row in result["rows"]:
            print("  " + short(row), flush=True)
        if "left" in result:
            raise SystemExit(result["left"])


if __name__ == "__main__":
    main()
