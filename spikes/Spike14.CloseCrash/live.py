"""Live checks of what stays exposed after the unrestricted write's sink went (spike 14), against disposable SolidWorks 2024.

    python3 spikes/Spike14.CloseCrash/live.py <case> --exe <driver exe> [--instance wsold] [--summary file]

idle    SW-Agent runs ordinary jobs (a verified read, an unrestricted write, a checked edit), then the driver builds and closes
        the mated assembly and drawing from outside, 12 cycles.
reads   12 verified reads that open a closed mated assembly hidden, so SW-Agent opens and closes it itself.
beside  the driver closes assembly and drawing, 12 cycles, while verified reads of another document run back to back.
dead    a process advises an application event and is killed; then the driver closes assembly and drawing, 12 cycles.
killedread
        a verified read's worker is killed while its script runs, then the driver closes assembly and drawing, 6 cycles.
deaddoc, splitdead, splitlive
        build in one process, advise from another (document sinks, or an application sink), close from a third; the advising
        process is killed first, except in splitlive.
"""

import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import signal
import subprocess
from threading import Thread
from time import monotonic, sleep

_spec = importlib.util.spec_from_file_location("drawing", Path(__file__).resolve().parents[2] / "tools" / "s12-drawing-live-check.py")
drawing_check = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(drawing_check)
s2, ps, wsl = drawing_check.s2, drawing_check.ps, drawing_check.wsl

# The assembly alone: a verified read refuses the closed drawing on 2024 (scope.read-drawing).
READ = 'ctx.SetResult(Kit.Read.FeatureTree(ctx.Params.GetFiles("targets")[0]).Count);'
SLEEP = 'System.Threading.Thread.Sleep(20000); ctx.SetResult(1);'
OTHER = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var part = (ModelDoc2)ctx.Sw.NewDocument(ctx.Sw.GetUserPreferenceStringValue(8), 0, 0, 0) ?? throw new InvalidOperationException("No part template.");
part.Extension.SelectByID2("Front Plane", "PLANE", 0, 0, 0, false, 0, null, 0);
part.SketchManager.InsertSketch(true);
part.SketchManager.CreateCornerRectangle(0, 0, 0, 0.03, 0.02, 0);
_ = part.FeatureManager.FeatureExtrusion3(true, false, false, 0, 0, 0.012, 0, false, false, false, false, 0, 0, false, false,
    false, false, true, true, true, 0, 0, false) ?? throw new InvalidOperationException("The extrusion failed.");
if (!part.Extension.SaveAs3(ctx.Params.GetString("part"), 0, 1, null, null, ref errors, ref warnings)) throw new InvalidOperationException("Not saved.");
ctx.SetResult(1);
'''
OPEN_PART = drawing_check.GUARD + r'''
int errors = 0, warnings = 0;
var part = ctx.Sw.OpenDoc6(ctx.Params.GetString("part"), 1, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException("Not opened.");
ctx.SetResult(part.GetTitle());
'''
CLOSE_ALL = drawing_check.GUARD + "ctx.Sw.CloseAllDocuments(true); ctx.SetResult(ctx.Sw.GetDocumentCount());"
DIMENSION = r'''
var doc = ctx.Document!;
var depth = (Dimension)doc.Parameter("D1@Boss-Extrude1");
using (Kit.Batch(doc))
    depth.SetSystemValue3(0.015, 1, null);
ctx.SetResult(depth.SystemValue);
'''


def driver(args, run, work, *rest):
    """The driver to its end; its lines are kept beside the run."""
    output = subprocess.run([wsl(args.exe), "--pid", str(run.sw[0]), "--work", work, "--settle-ms", "3000", *rest],
                            capture_output=True, text=True, timeout=1500)
    Path(wsl(run.folder) + f"/driver-{Path(work.replace(chr(92), '/')).name}.jsonl").write_text(output.stdout + output.stderr, encoding="utf-8")
    if output.returncode == 2:
        raise SystemExit(f"The driver refused its options: {output.stderr.strip()}")
    return dict(exit=output.returncode, cycles=output.stdout.count('"cycle.survived"'))


def unfinished(out, cycle, step, answer):
    """A step that failed with SolidWorks still there is no clean cycle: the session says so. (Exit 10 is a SolidWorks gone.)"""
    if answer["exit"] != 10:
        out["error"] = f"cycle {cycle}: the {step} ended with exit {answer['exit']}"


def brief(result):
    """What a job answered, short."""
    error = result.get("error") or {}
    return {key: value for key, value in dict(ok=result.get("ok"), verification=result.get("verification"), code=error.get("code"),
                                              rule=error.get("ruleId"), message=(error.get("message") or "")[:200]).items() if value}


def read(run, label, code, targets, **params):
    result = run.call("sw_run_snippet", timeout=600, code=code, purpose=f"Spike 14 live check: {label}.", effects="read-only",
                      verification="verified", targets=targets, params=params)
    run.record("read", label=label, result=result)
    return result


def idle(args, run, out):
    work = run.folder + r"\fixtures"
    out["built"] = driver(args, run, work, "--cycles", "1")
    if out["built"]["exit"] != 0:
        unfinished(out, 1, "build", out["built"])
    part = work + r"\p2.SLDPRT"
    out["jobs"] = jobs = {}
    jobs["unrestricted write"] = brief(run.snippet("open the part", OPEN_PART, params=dict(part=part, pid=run.sw[0])))
    jobs["verified read"] = brief(read(run, "verified read", READ, [part]))  # of the open part: a closed one is refused
    checked = run.call("sw_run_snippet", timeout=600, code=DIMENSION, purpose="Spike 14 live check: a checked edit.",
                       effects="edits-open-document", writeContract="agent-v1", recoveryPolicy="agent-managed", targets=[part])
    run.record("checked", result=checked)
    jobs["checked edit"] = brief(checked)
    jobs["close"] = brief(run.snippet("close all", CLOSE_ALL, params=dict(pid=run.sw[0])))
    sleep(10)
    out["outside"] = driver(args, run, run.folder + r"\outside", "--cycles", "12")


def reads(args, run, out):
    work = run.folder + r"\fixtures"
    out["built"] = driver(args, run, work, "--cycles", "1")
    if out["built"]["exit"] != 0:
        unfinished(out, 1, "build", out["built"])
    out["reads"] = rows = []
    for cycle in range(1, 13):
        result = brief(read(run, f"closed assembly {cycle}", READ, [work + r"\mated1.SLDASM"]))
        sleep(3)
        rows.append(dict(result, alive=run.alive()))
        if not rows[-1]["alive"]:
            break


def beside(args, run, out):
    """Verified reads that sleep, back to back, while the driver closes; a snippet's read may take 30 seconds."""
    work = run.folder + r"\fixtures"
    ps(f"New-Item -ItemType Directory -Force '{work}' | Out-Null")
    part = work + r"\other.SLDPRT"
    s2.require(run.snippet("another part", OTHER, params=dict(part=part, pid=run.sw[0]), output=work).get("ok"), "No other part.")
    rows, done = [], []

    def long_reads():
        while not done:
            began = monotonic()
            try:
                result = brief(read(run, "read beside", SLEEP, [part]))
            except Exception as error:  # noqa: BLE001 - a fault shows as a failed call
                result = dict(error=str(error)[:200])
            rows.append(dict(result, seconds=round(monotonic() - began)))
            sleep(0.5)

    thread = Thread(target=long_reads)
    thread.start()
    sleep(5)
    began = monotonic()
    try:
        out["outside"] = driver(args, run, run.folder + r"\outside", "--reopen", "--keep-others", "--cycles", "12")
    finally:
        out["outsideSeconds"] = round(monotonic() - began)
        done.append(True)
        thread.join()
        out["reads"] = rows


def dead(args, run, out):
    holder = subprocess.Popen([wsl(args.exe), "--pid", str(run.sw[0]), "--work", run.folder + r"\holder", "--event-sink", "fileopen",
                               "--hold-sink"], stdout=subprocess.PIPE, text=True)
    own = None
    for line in holder.stdout:
        if '"ev":"held"' in line:
            own = json.loads(line)["own"]
            break
    s2.require(own, "The holder did not advise.")
    ps(f"Stop-Process -Id {own} -Force")  # our own driver process, by its id
    holder.wait(timeout=60)
    out["holderKilled"] = own
    sleep(5)
    out["outside"] = driver(args, run, run.folder + r"\outside", "--reopen", "--cycles", "12")


def advising(args, run, sink, held=None):
    """A process of ours that has advised and now waits: (the process, how many sinks it advised, its Windows id)."""
    extra = ["--raw-docs", args.raw_docs] if sink == "docraw" and args.raw_docs else []
    process = subprocess.Popen([wsl(args.exe), "--pid", str(run.sw[0]), "--work", run.folder + r"\holder", "--event-sink", sink,
                                "--hold-sink", *extra], stdout=subprocess.PIPE, text=True)
    own, advised = None, 0
    for line in process.stdout:
        advised += '"ev":"sink.advised"' in line
        if '"ev":"held"' in line:
            row = json.loads(line)
            own = row["own"]
            if held is not None:
                held.update(row)
            break
    s2.require(own, "The holder did not advise.")
    return process, advised, own


def end_own(process, own):
    ps(f"Stop-Process -Id {int(own)} -Force -ErrorAction SilentlyContinue; exit 0")  # our own driver process, by its id
    process.wait(timeout=60)


def holder(args, run, sink, held=None):
    """A process that advises, and is killed by its own id: what it advised stays in SolidWorks."""
    process, advised, own = advising(args, run, sink, held)
    end_own(process, own)
    sleep(3)
    return advised


def split(args, run, out, sink, dies=True, cycles=2):
    """Build in one process, advise from another, close from a third: `cycles` of them, ending at the first that fails."""
    out["cycles"] = rows = []
    for cycle in range(1, cycles + 1):
        work = run.folder + rf"\cycle{cycle}"
        built = driver(args, run, work, "--build-open")
        row = dict(built=built["exit"])
        rows.append(row)
        if built["exit"] != 0:
            unfinished(out, cycle, "build", built)
            break
        if dies:
            row["advised"] = holder(args, run, sink)
            row["close"] = driver(args, run, work, "--close-open")
        else:
            process, row["advised"], own = advising(args, run, sink)
            try:
                row["close"] = driver(args, run, work, "--close-open")
            finally:
                end_own(process, own)
        if row["close"]["exit"] != 0:
            unfinished(out, cycle, "close", row["close"])
            break


def deaddoc(args, run, out):
    split(args, run, out, "document")


def splitdead(args, run, out):
    split(args, run, out, "fileopen")


def splitlive(args, run, out):
    split(args, run, out, "fileopen", dies=False)


def sinkonly(args, run, out):
    """Our own sinks on the open documents, as a read leaves them, alive while another process closes; no job runs."""
    split(args, run, out, "docraw", dies=False, cycles=6)


def sinkchurn(args, run, out):
    """As "beside" without SW-Agent: our own document sinks advised and taken off again every 20 s, as back-to-back reads do,
    while another process reopens and closes the assembly and its drawing."""
    holder = subprocess.Popen([wsl(args.exe), "--pid", str(run.sw[0]), "--work", run.folder + r"\holder", "--event-sink", "docraw",
                               "--hold-sink", "--churn", "20000", *(["--raw-docs", args.raw_docs] if args.raw_docs else []),
                               *(["--reads", args.reads] if args.reads else [])],
                              stdout=subprocess.PIPE, text=True)
    own, lines = None, []
    for line in holder.stdout:
        lines.append(line)
        if '"ev":"held"' in line:
            own = json.loads(line)["own"]
            break
    s2.require(own, "The holder did not start.")
    drain = Thread(target=lambda: lines.extend(holder.stdout))
    drain.start()
    try:
        out["outside"] = driver(args, run, run.folder + r"\outside", "--reopen", "--keep-others", "--cycles", "12")
    finally:
        end_own(holder, own)
        drain.join(timeout=30)
        Path(wsl(run.folder) + "/holder.jsonl").write_text("".join(lines), encoding="utf-8")
        out["churns"] = sum('"sink.churned"' in line for line in lines)
        out["advised"] = sum('"sink.advised"' in line for line in lines)


def baseline(args, run, out):
    """No SW-Agent job and no bridge: how many application sinks SolidWorks reports by itself, at once and after a minute."""
    out["counts"] = counts = []
    for wait in (0, 60):
        sleep(wait)
        output = subprocess.run([wsl(args.exe), "--pid", str(run.sw[0]), "--work", run.folder + r"\count", "--count-sinks"],
                                capture_output=True, text=True, timeout=600)
        counts.append(next((json.loads(line) for line in output.stdout.splitlines() if '"ev":"sinks"' in line), output.stderr[:300]))


OWN_CLOSE = r'''
int errors = 0, warnings = 0;
var drawing = ctx.Sw.OpenDoc6(ctx.Params.GetString("drawing"), 3, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The drawing did not open ({errors}).");
var assembly = ctx.Sw.OpenDoc6(ctx.Params.GetString("assembly"), 2, 1, "", ref errors, ref warnings) ?? throw new InvalidOperationException($"The assembly did not open ({errors}).");
ctx.Sw.CloseDoc(drawing.GetTitle());
ctx.Sw.CloseDoc(assembly.GetTitle());
ctx.SetResult(1);
'''
EDIT = r'''
var depth = (Dimension)ctx.Document!.Parameter("D1@Boss-Extrude1");
using (Kit.Batch(ctx.Document!))
    depth.SetSystemValue3(ctx.Params.GetNumber("depth"), 1, null);
'''


def writes(args, run, out):
    """As "beside", with checked edits of another part back to back in place of reads: SW-Agent's own part of a write holds
    CommandInProgress with document sinks advised."""
    work = run.folder + r"\fixtures"
    ps(f"New-Item -ItemType Directory -Force '{work}' | Out-Null")
    part = work + r"\other.SLDPRT"
    s2.require(run.snippet("another part", OTHER, params=dict(part=part, pid=run.sw[0]), output=work).get("ok"), "No other part.")
    if args.clean:
        Path(wsl(run.data + r"\clean-documents.txt")).write_text(args.clean, encoding="utf-8")
        run.stop_bridge()
        run.start_bridge("auto")
    rows, done = [], []

    def edits():
        count = 0
        while not done:
            count += 1
            began = monotonic()
            try:
                result = brief(run.call("sw_run_snippet", timeout=600, code=EDIT, purpose="Spike 14 live check: an edit beside closes.",
                                        effects="edits-open-document", writeContract="agent-v1", recoveryPolicy="agent-managed",
                                        targets=[part], params=dict(depth=0.012 + 0.001 * (count % 5))))
            except Exception as error:  # noqa: BLE001 - a fault shows as a failed call
                result = dict(error=str(error)[:200])
            rows.append(dict(result, seconds=round(monotonic() - began)))
            sleep(0.5)

    thread = Thread(target=edits)
    thread.start()
    sleep(5)
    try:
        out["outside"] = driver(args, run, run.folder + r"\outside", "--reopen", "--keep-others", "--cycles", "12")
    finally:
        done.append(True)
        thread.join()
        out["writes"] = rows
        if args.clean:
            Path(wsl(run.data + r"\clean-documents.txt")).unlink(missing_ok=True)


def ownclose(args, run, out):
    """SW-Agent closes a mated assembly and its drawing itself: an unrestricted snippet that opens and closes both, then a
    feature tree read of the closed assembly, which opens it hidden and closes it."""
    work = run.folder + r"\fixtures"
    out["built"] = driver(args, run, work, "--cycles", "1")
    if out["built"]["exit"] != 0:
        unfinished(out, 1, "build", out["built"])
    out["cycles"] = rows = []
    paths = dict(assembly=work + r"\mated1.SLDASM", drawing=work + r"\mated1.SLDDRW")
    for cycle in range(1, 13):
        row = {}
        rows.append(row)
        try:
            row["snippet"] = brief(run.snippet("open and close both", OWN_CLOSE, params=paths))
            row["tree"] = brief(run.call("sw_feature_tree", timeout=600, file=paths["assembly"]))
        except Exception as error:  # noqa: BLE001 - a fault shows as a failed call
            row["error"] = str(error)[:200]
        sleep(3)
        row["alive"] = run.alive()
        if not row["alive"]:
            break


def test_worker(name, local):
    """The worker executable of the test instance of that full name; refuses the installed SW-Agent and anything unnamed."""
    s2.require(re.fullmatch(r"[a-z0-9][a-z0-9-]{0,31}", name or ""), f"Not a test instance's name: {name!r}")
    path = local + rf"\SwAgent-{name}\app\worker\SwAgent.Host.exe"
    s2.require(Path(wsl(path)).exists(), f"Test instance '{name}' is not installed.")
    return path


def killed(args, run, out):
    """The unrestricted write advises the documents open at its start; its worker is killed while the snippet runs."""
    executable = test_worker(args.instance, run.local)
    out["cycles"] = rows = []
    for cycle in range(1, 7):
        work = run.folder + rf"\cycle{cycle}"
        built = driver(args, run, work, "--build-open")
        held = {}

        def write():
            try:
                held["result"] = brief(run.call("sw_run_snippet", timeout=600, effects="unrestricted", targets=[],
                                                purpose="Spike 14 live check: a write whose worker is killed.",
                                                code="System.Threading.Thread.Sleep(20000); ctx.SetResult(1);"))
            except Exception as error:  # noqa: BLE001 - the kill shows as a failed call
                held["result"] = str(error)[:300]

        thread = Thread(target=write)
        thread.start()
        sleep(8)
        workers = ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe'\" | "
                     f"Where-Object {{ $_.ExecutablePath -eq '{executable}' }} | ForEach-Object {{ $_.ProcessId }}").split()
        if workers:  # this test instance's own; one kill may end another of them
            ps(f"Stop-Process -Id {','.join(str(int(worker)) for worker in workers)} -Force -ErrorAction SilentlyContinue; exit 0")
        thread.join()
        sleep(5)
        row = dict(built=built["exit"], killedWorkers=len(workers), write=held.get("result"))
        row["close"] = driver(args, run, work, "--close-open")
        rows.append(row)
        if row["close"]["exit"] != 0:
            unfinished(out, cycle, "close", row["close"])
            break


def killedread(args, run, out):
    """As "killed", but the job is a verified read, which on 2024 advises no application sink."""
    executable = test_worker(args.instance, run.local)
    out["cycles"] = rows = []
    for cycle in range(1, 7):
        work = run.folder + rf"\cycle{cycle}"
        built = driver(args, run, work, "--build-open", "--other-active")  # a read refuses while a drawing is active
        held = {}

        def reading():
            try:
                held["result"] = brief(read(run, "a read whose worker is killed", SLEEP, [work + r"\mated1.SLDASM"]))
            except Exception as error:  # noqa: BLE001 - the kill shows as a failed call
                held["result"] = str(error)[:300]

        thread = Thread(target=reading)
        thread.start()
        sleep(8)
        workers = ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe'\" | "
                     f"Where-Object {{ $_.ExecutablePath -eq '{executable}' }} | ForEach-Object {{ $_.ProcessId }}").split()
        if workers:  # this test instance's own
            ps(f"Stop-Process -Id {','.join(str(int(worker)) for worker in workers)} -Force -ErrorAction SilentlyContinue; exit 0")
        thread.join()
        sleep(5)
        row = dict(built=built["exit"], killedWorkers=len(workers), read=held.get("result"))
        row["close"] = driver(args, run, work, "--close-open")
        rows.append(row)
        if row["close"]["exit"] != 0:
            unfinished(out, cycle, "close", row["close"])
            break


def cookie(args, run, out):
    """As "dead", but another process removes the dead sink by its recorded cookie before the closes."""
    held = {}
    holder(args, run, "raw", held)
    output = subprocess.run([wsl(args.exe), "--pid", str(run.sw[0]), "--work", run.folder + r"\unadvise", "--unadvise-cookie",
                             str(held["cookie"])], capture_output=True, text=True, timeout=600)
    out["removal"] = next((json.loads(line) for line in output.stdout.splitlines() if '"ev":"unadvised"' in line), output.stderr[:300])
    out["outside"] = driver(args, run, run.folder + r"\outside", "--reopen", "--cycles", "12")


CASES = dict(idle=idle, reads=reads, beside=beside, dead=dead, deaddoc=deaddoc, splitdead=splitdead, splitlive=splitlive, killed=killed,
             killedread=killedread, cookie=cookie, sinkonly=sinkonly, baseline=baseline, sinkchurn=sinkchurn, writes=writes, ownclose=ownclose)


def session(args, number):
    bridged = args.case not in UNBRIDGED
    run = drawing_check.Run(argparse.Namespace(year=args.year, instance=args.instance, keep_solidworks=False)) if bridged else \
        s2.Run(argparse.Namespace(year=args.year, instance="crash-spike", keep_solidworks=False))
    out = {"case": args.case, "session": number, "year": args.year, "instance": args.instance if bridged else None}
    try:
        run.start_solidworks()
        # Who else runs: no other worker may be beside this one, so that only the build under test advises anything.
        out["workers"] = ps("Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe'\" | ForEach-Object { $_.ExecutablePath }").split("\n")
        if bridged:
            out["product"] = args.product
            if args.reads_flag:
                Path(wsl(run.data + r"\command-in-progress-reads.txt")).write_text(args.reads_flag, encoding="utf-8")
            run.start_bridge("auto")
        try:
            CASES[args.case](args, run, out)
            if out.get("outside", {}).get("exit", 0) not in (0, 10):
                out["error"] = f"the closes from outside ended with exit {out['outside']['exit']}"
        except Exception as error:  # noqa: BLE001 - whether SolidWorks is gone decides
            out["error"] = str(error)[:600]
        sleep(3)
        out["gone"] = not run.alive()
    finally:
        try:
            run.close()
        finally:
            out["crash"] = getattr(run, "crash", None)
            if out.get("gone") and run.sw:  # its own error report, told by its parent; the harness has copied the dump
                out["reportsEnded"] = ps(f"Get-CimInstance Win32_Process -Filter \"Name='sldexitapp.exe'\" | Where-Object {{ "
                                         f"$_.ParentProcessId -eq {run.sw[0]} }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force; $_.ProcessId }}").split()
            out["folder"] = run.folder
    return out


# The cases that run no SW-Agent.
UNBRIDGED = ("dead", "deaddoc", "splitdead", "splitlive", "cookie", "sinkonly", "baseline", "sinkchurn")


def source_digest(commit):
    """What tools/dev-install.ps1 records as sourceSha256, taken from the commit itself."""
    repository = Path(__file__).resolve().parents[2]
    listed = subprocess.run(["git", "-C", str(repository), "ls-tree", "-r", "-z", commit, "--", "src", "Directory.Build.props",
                             "Directory.Build.targets", "Directory.Packages.props", "global.json"],
                            capture_output=True, check=True).stdout.decode()
    lines = sorted(f"{path} {meta.split()[2]}" for meta, path in (row.split("\t", 1) for row in listed.split("\0") if row))
    return hashlib.sha256("\n".join(lines).encode()).hexdigest()


def installed_record(instance, commit, allow_unrecorded=False):
    """The instance's install record; with a commit, refuses an install that was not built from that commit's sources. An install
    with no record is refused unless that is allowed, and then said."""
    local = subprocess.run(["powershell.exe", "-NoProfile", "-Command", "$env:LOCALAPPDATA"], capture_output=True, text=True,
                           check=True).stdout.strip()
    app = Path("/mnt/" + local[0].lower() + local[2:].replace("\\", "/")) / f"SwAgent-{instance}" / "app"
    record = app / "install-record.json"
    product = json.loads(record.read_text(encoding="utf-8-sig")) if record.exists() else None
    if product is None and not commit:
        if not allow_unrecorded:
            raise SystemExit(f"{instance} has no install record, so what it was built from is unknown; nothing was started. "
                             "Pass --allow-unrecorded to run it all the same.")
        print(f"WARNING: {instance} has no install record: what it was built from is unknown.", flush=True)
    if commit:
        if product is None or product.get("sourceSha256") != source_digest(commit):
            raise SystemExit(f"{instance} was not built from the sources of {commit}; nothing was started.")
        for name, digest in product["sha256"].items():
            if hashlib.sha256((app / name.replace("\\", "/")).read_bytes()).hexdigest().upper() != digest:
                raise SystemExit(f"{instance}: {name} is not the file that was installed; nothing was started.")
    return product


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("case", choices=CASES)
    parser.add_argument("--exe", required=True)
    parser.add_argument("--year", choices=sorted(s2.SOLIDWORKS), default="2024")
    parser.add_argument("--instance", default="wsold")
    parser.add_argument("--sessions", type=int, default=1)
    parser.add_argument("--allow-unrecorded", action="store_true", help="run an instance installed without a record")
    parser.add_argument("--expect-commit", default=None, help="refuse to run unless the instance was built from this commit's sources")
    parser.add_argument("--summary", default=None)
    parser.add_argument("--reads-flag", choices=("on", "off"), default=None, help="CommandInProgress in reads, for the test instance")
    parser.add_argument("--reads", choices=("same", "other"), default=None, help="sinkchurn: COM reads during the wait")
    parser.add_argument("--clean", choices=("on", "shadow"), default=None, help="writes: the clean-documents rule, for the test instance")
    parser.add_argument("--raw-docs", default=None, help="sinkonly: the kinds of document given a sink (part,asm,drw)")
    args = parser.parse_args()
    args.product = None if args.case in UNBRIDGED else installed_record(args.instance, args.expect_commit, args.allow_unrecorded)
    signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    crashes = 0
    for number in range(1, args.sessions + 1):
        out = session(args, number)
        line = json.dumps(out)
        print("SESSION " + line, flush=True)
        if args.summary:
            with open(args.summary, "a", encoding="utf-8") as file:
                file.write(line + "\n")
        crashes += bool(out.get("gone"))
        # The split control arms stop at their first crash, "deaddoc" at its second; both otherwise run every session asked for.
        # The other cases stop at their second crash or their first clean session.
        if args.case in ("splitdead", "splitlive"):
            if crashes:
                break
        elif crashes >= 2 or (args.case != "deaddoc" and not out.get("gone") and not out.get("error")):
            break


if __name__ == "__main__":
    main()
