#!/usr/bin/env python3
r"""Live check of the repeat that ends at the save-copy, and of the compute-time estimates (SPEC/12), through a Debug
test-instance bridge. It reuses the fixtures of s12-assembly-reads-live-check.py, starts its own disposable SolidWorks and
never touches the installed SW-Agent, its data, or another SolidWorks.

One case a run, so that the measuring lock is held only for that case:

  python3 tools/s12-repeat-exit-live-check.py 2026 --case repeat --wait-lock 60

Cases, each a checked edit of a freshly opened assembly:
  repeat   one part; a declared part is inserted.
  small    two parts; one is suppressed.
  large    the 18 occurrences of 9 parts of 300 circles; the free one is suppressed.
  virtual  a virtual component and a saved one; the saved one is suppressed.

Checked: the first capture ends at its save-copy (no hidden open before the repeat), one checkpoint folder is kept, the edit is
applied once, and the receipt says what happened. Printed: both compute-time estimates beside the time that followed them, and
the act's steps.
"""

import argparse
from datetime import datetime
import importlib.util
import json
from pathlib import Path
import signal
import sys
from threading import Event, Thread
from time import monotonic, sleep, strftime

_spec = importlib.util.spec_from_file_location("reads", Path(__file__).with_name("s12-assembly-reads-live-check.py"))
reads = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(reads)
ps, wsl, require = reads.ps, reads.wsl, reads.require

CASES = ("repeat", "small", "large", "virtual")

# A SolidWorks that once failed to load its CAM add-in asks at each start whether to load it, and waits. "Yes, continue" keeps
# the setting as it is; answered only in the SolidWorks this run started.
ANSWER_CAM = (reads.ANSWER_PROMPTS
              .replace('Text(window) != "Simulation Student Edition"', 'Text(window) != "SOLIDWORKS Design"')
              .replace('''if (buttons.TryGetValue("&No", out button) || buttons.TryGetValue("OK", out button))''',
                       '''foreach (var each in buttons) if (each.Key.StartsWith("&Yes, continue to load SOLIDWORKS CAM"))''')
              .replace("PostMessage(button, ", "PostMessage(each.Value, ")
              .replace("IntPtr button;", ""))


def answer_cam(r, done):
    while not done.wait(1):
        if getattr(r, "sw", None):
            try:
                ps(ANSWER_CAM.replace("PID", str(int(r.sw[0]))))
            except Exception as error:  # noqa: BLE001
                r.record("prompts.failed", error=repr(error)[:500])

BOXES = reads.COMMON + r'''
var made = new List<string>();
foreach (var leaf in new[] { "a.SLDPRT", "b.SLDPRT", "extra.SLDPRT" })
{
    var d = Part();
    Plate(d);
    made.Add(Done(d, leaf));
}
ctx.SetResult(made);
'''
INSERT = r'''
var assembly = (AssemblyDoc)ctx.Document!;
_ = assembly.AddComponent5(ctx.Params.GetString("input"), 0, "", false, "", 0, 0.2, 0) ?? throw new InvalidOperationException("No component.");
ctx.SetResult(((object[])assembly.GetComponents(true)).Length);
'''
# The components and how many of them are suppressed, as the open assembly has them.
STATE = reads.GUARD + r'''
var all = ((object[])((AssemblyDoc)ctx.Sw.ActiveDoc).GetComponents(true)).Cast<Component2>().ToArray();
ctx.SetResult(new { count = all.Length, suppressed = all.Count(c => c.GetSuppression2() == 0), virtualCount = all.Count(c => c.IsVirtual) });
'''

FIRST = ["saveAs.begin", "saveAs.end", "repeat"]
SECOND = ["saveAs.begin", "saveAs.end", "reopen.begin", "reopen.end", "source.verify.begin", "source.verify.end"]


class Run(reads.Run):
    def call(self, name, timeout=300, **arguments):
        # While a prompt holds the start of SolidWorks, the status is not yet an answer that can be read.
        for attempt in range(60):
            try:
                return super().call(name, timeout=timeout, **arguments)
            except json.JSONDecodeError:
                if name != "sw_status" or attempt == 59:
                    raise
                sleep(2)


def log_lines(r, change):
    logs = Path(wsl(r.data)) / "logs"
    return [line for log in sorted(logs.glob("worker-*.log"))
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines() if change in line]


def stamp(line):
    return datetime.fromisoformat(line.split()[0].replace("Z", "+00:00"))


def run_case(r, case, folder, expect):
    def make(label, code, **params):
        return r.ok(label, code, params=dict(folder=folder, pid=r.sw[0], **params), output=folder)["result"]

    def holder(parts, virtual=-1):
        return make("assembly", reads.COMMON + reads.HOLDER, parts="|".join(parts), name=case + ".SLDASM", virtual=virtual)

    inputs, params, code = [], {}, reads.suppress_code()
    if case == "large":
        for index in range(9):
            make(f"bench part {index}", reads.COMMON + reads.BENCH_PART, index=index)
        bench = make("bench assembly", reads.COMMON + reads.BENCH_ASSEMBLY)
        require(bench["mates"] == 16, "The bench assembly has not its 16 mates", bench)
        path, params = bench["path"], dict(component=bench["free"])
    else:
        a, b, extra = make("parts", BOXES)
        if case == "repeat":
            path, code = holder([a])["path"], INSERT
            inputs, params = [extra], dict(input=extra)
        else:
            made = holder([a, b], virtual=0 if case == "virtual" else -1)
            path, params = made["path"], dict(component=made["names"][-1])

    # A declared part is opened beforehand: one the worker opens itself breaks its own saved-file observation, with or without a
    # repeat (s12-read-savings-live-check.py, case input).
    r.open([*inputs, path])
    before = r.ok("state before", STATE, params=dict(pid=r.sw[0]))["result"]
    target = r.describe(path)
    started = monotonic()
    result = r.checked(case, code, targets=[target, *inputs], params=params)
    total = round(monotonic() - started, 1)
    after = r.ok("state after", STATE, params=dict(pid=r.sw[0]))["result"]
    change = str(result.get("changeId"))
    lines = log_lines(r, change)
    r.record("log", case=case, lines=lines)
    expect("the write succeeded", bool(result.get("ok")), result)

    steps = [line.rsplit(": ", 1)[1].strip() for line in lines if "assembly.checkpoint " in line]
    expect("the first capture ended at its save-copy, with no hidden open", steps == FIRST + SECOND, steps)
    repeated = result.get("checkpointRepeated") or {}
    expect("the receipt says the copy was discarded unopened",
           "discarded unopened" in repeated.get("reason", "") and repeated.get("movedAt") == "the save-copy"
           and repeated.get("saveFlagBefore") is False and repeated.get("saveFlagAfter") is True
           and result.get("saveFlagSet") is True, result)
    folders = [found for found in (Path(wsl(r.data)) / "backups" / change).rglob("checkpoint-*") if found.is_dir()]
    expect("one checkpoint folder is kept, the receipt's", [f.name for f in folders] == [result.get("checkpointId")],
           dict(folders=[f.name for f in folders], receipt=result.get("checkpointId")))
    expect("no discarded copy was left", "discardedCopyUnverified" not in json.dumps(result), result)
    if case == "repeat":
        once = after["count"] == before["count"] + 1 and after["suppressed"] == before["suppressed"]
    else:
        once = after["count"] == before["count"] and after["suppressed"] == before["suppressed"] + 1
    expect("the edit is applied once", once, dict(before=before, after=after))
    if case == "virtual":
        expect("the assembly holds its virtual component", before["virtualCount"] == 1 and after["virtualCount"] == 1, after)

    checks = {}
    for line in lines:
        if "assembly.timeCheck " in line:
            words = line.split("assembly.timeCheck ", 1)[1].split()
            checks[words[1]] = (stamp(line), dict(word.split("=") for word in words[2:]))
    expect("both estimates and the verification's time are logged",
           set(checks) == {"before-repeat", "before-snippet", "verified"}, list(checks))
    if "verified" in checks:
        for name in ("before-repeat", "before-snippet"):
            if name in checks:
                at, values = checks[name]
                took = round((checks["verified"][0] - at).total_seconds(), 1)
                need = float(values["needSeconds"])
                expect(f"{name}: estimate {need} s covers the {took} s that followed", need >= took, values)
                print(f"        {name}: need {need} s, followed by {took} s ({need / max(took, 0.1):.2f}x)")
        print(f"        snippet to end of verification: {checks['verified'][1]['snippetToEndSeconds']} s")
    print(f"        total {total} s")
    for row in reads.phase_lines(r):
        if row.get("changeId") == result.get("changeId") and str(row.get("route", "")).startswith("agent-v1"):
            print(f"        {row.get('route')} {row.get('totalMs')} ms: "
                  + " ".join(f"{p['name']}={p['ms']}" for p in row.get("phases", []) if p["ms"] >= 100))
    r.record("write", case=case, seconds=total, result=result)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("year", choices=sorted(reads.savings.s2.SOLIDWORKS))
    parser.add_argument("--case", choices=CASES, required=True)
    parser.add_argument("--instance", default="s12asm")
    parser.add_argument("--keep-solidworks", action="store_true")
    parser.add_argument("--wait-lock", type=float, default=0, help="Minutes to wait for the measuring lock")
    args = parser.parse_args()
    # Stopping the script unwinds it, so the disposable SolidWorks is closed and the lock released.
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, lambda received, frame: sys.exit(128 + received))
    deadline = monotonic() + 60 * args.wait_lock
    while True:
        try:
            release = reads.savings.take_lock()
            break
        except SystemExit:
            if monotonic() > deadline:
                raise
            sleep(1)
    print(f"{strftime('%H:%M:%S')} took the measuring lock", flush=True)
    failed = []
    try:
        r = Run(args)

        def expect(name, ok, evidence):
            r.record("case", name=name, passed=bool(ok))
            print(f"{'ok  ' if ok else 'FAIL'} {args.case}: {name}", flush=True)
            if not ok:
                failed.append(name)
                print(json.dumps(evidence, default=str)[:3000])

        done = Event()
        watcher = Thread(target=answer_cam, args=(r, done), daemon=True)
        watcher.start()
        try:
            r.start_solidworks()
            r.start_bridge("auto")
            folder = r.folder + r"\fixtures"
            ps(f"New-Item -ItemType Directory -Force '{folder}' | Out-Null")
            run_case(r, args.case, folder, expect)
        except Exception as error:  # noqa: BLE001
            expect("the case ran to its end", False, repr(error))
        finally:
            done.set()
            watcher.join(30)
            r.close()
        print(f"{strftime('%H:%M:%S')} Evidence: {r.folder}\\evidence.jsonl")
    finally:
        release()
    if failed:
        raise SystemExit("FAILED: " + "; ".join(failed))
    print("PASSED")


if __name__ == "__main__":
    main()
