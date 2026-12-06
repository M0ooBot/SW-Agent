#!/usr/bin/env python3
"""SPEC/11 S3 acceptance: the observed read through an installed test-instance MCP path, on a held disposable fixture.

Spike11.Safety <year> s3 --reuse <S0a fixture> opens the issue #26 fixture (module 6 holds issue #23's nested virtual
sub-assembly) and a lightweight assembly (issue #7's shape) in its own SolidWorks and writes ready-s3.json. This script,
run from WSL, starts the installed Debug bridge of test instance s11s3 pinned to exactly that process (--sw-pid,
--test-allow pid@ticks, --test-commands), talks to it through the installed shim, and records:

  guarded_unchanged   the same reads, verified, in Guarded: refused as before, each naming its rule; observed refused
  auto_observed_read  in Auto: #23 (virtual components and their bodies), #7 (lightweight bodies and mates, nothing
                      resolved), and the #26 mate audit (GetComponents and GetMates on every component through ctx.Sw);
                      a lightweight part's file as a target is refused without opening it
  write_during_read   an isolated part creation submitted while a long observed read runs is admitted, not blocked
  ask                 Ask refuses observed with mode.observed-read

After each call: the SolidWorks process is alive and Windows logged no SLDWORKS Application Error or Hang. The open
documents (paths, visibility, save state) and the lightweight count must be the same at the end as at the start. It
then writes s3-observed-read.json beside ready-s3.json and the release file the spike waits for.

Usage: tools/s11-s3-observed-read.py <ready-s3.json as a WSL path> [--keep]
"""

import argparse
import json
import os
from pathlib import Path
from queue import Empty, Queue
from subprocess import PIPE, Popen, run
from threading import Thread
from pathlib import PureWindowsPath
from time import gmtime, monotonic, sleep, strftime

INSTANCE = "s11s3"
LOCAL = Path(run(["wslpath", run(["cmd.exe", "/c", "echo %LOCALAPPDATA%"], capture_output=True, text=True,
                                 cwd="/mnt/c").stdout.strip()], capture_output=True, text=True).stdout.strip())
BRIDGE = LOCAL / f"SwAgent-{INSTANCE}" / "app" / "SwAgent.Bridge.exe"
SHIM = LOCAL / f"SwAgentData-{INSTANCE}" / "bin" / "SwAgent.Shim.exe"

VIRTUAL = r"""
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]);
var rows = new List<object>();
foreach (Component2 c in (object[])((AssemblyDoc)doc).GetComponents(false))
{
    if (!c.IsVirtual) continue;
    var bodies = c.GetBodies3((int)swBodyType_e.swSolidBody, out _) as object[];
    rows.Add(new { name = c.Name2, children = (c.GetChildren() as object[])?.Length ?? 0, bodies = bodies?.Length ?? 0,
        faces = bodies?.OfType<Body2>().Sum(b => b.GetFaceCount()) ?? 0 });
}
ctx.SetResult(new { document = doc.GetTitle(), virtualComponents = rows });
"""

LIGHTWEIGHT = r"""
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]);
var asm = (AssemblyDoc)doc;
var before = asm.GetLightWeightComponentCount();
var rows = new List<object>();
foreach (Component2 c in (object[])asm.GetComponents(false))
{
    var suppression = c.GetSuppression2();
    var bodies = c.GetBodies3((int)swBodyType_e.swSolidBody, out _) as object[];
    var faces = bodies?.OfType<Body2>().SelectMany(b => (object[])b.GetFaces()).OfType<Face2>()
        .Select(f => Math.Round(f.GetArea() * 1e6, 1)).OrderBy(a => a).ToArray() ?? [];
    rows.Add(new { name = c.Name2, suppression, suppressionAfter = c.GetSuppression2(), bodies = bodies?.Length ?? 0, faces });
}
var mates = new List<object>();
for (var feature = doc.FirstFeature() as Feature; feature is not null; feature = feature.GetNextFeature() as Feature)
{
    if (feature.GetTypeName2() != "MateGroup") continue;
    for (var sub = feature.GetFirstSubFeature() as Feature; sub is not null; sub = sub.GetNextSubFeature() as Feature)
    {
        if (sub.GetSpecificFeature2() is not Mate2 mate) continue;
        var entities = Enumerable.Range(0, mate.GetMateEntityCount()).Select(i => mate.MateEntity(i))
            .Select(e => new { component = e.ReferenceComponent?.Name2, type = e.ReferenceType2, reference = e.Reference is not null }).ToArray();
        mates.Add(new { name = sub.Name, type = mate.Type, entities });
    }
}
ctx.SetResult(new { lightweightBefore = before, lightweightAfter = asm.GetLightWeightComponentCount(), components = rows, mates });
"""

AUDIT = r"""
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]);
var components = (object[])((AssemblyDoc)doc).GetComponents(false);
int withMates = 0, mateReferences = 0, entities = 0;
var byType = new SortedDictionary<int, int>();
foreach (Component2 c in components)
{
    if (c.GetMates() is not object[] list) continue;
    withMates++;
    foreach (var item in list)
    {
        if (item is not Mate2 mate) continue;
        mateReferences++;
        entities += mate.GetMateEntityCount();
        byType[mate.Type] = byType.GetValueOrDefault(mate.Type) + 1;
    }
}
var hold = ctx.Params.GetInt("holdSeconds");
for (var waited = 0; waited < hold * 10; waited++)
{
    ctx.Cancel.ThrowIfCancellationRequested();
    System.Threading.Thread.Sleep(100);
}
ctx.SetResult(new { components = components.Length, componentsWithMates = withMates, mateReferences, entities,
    byType = byType.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value) });
"""

CREATE = "ctx.SetResult(ctx.Document!.GetTitle());"

READ_TREE = 'ctx.SetResult(Kit.Read.FeatureTree(ctx.Params.GetFiles("targets")[0]).Count);'

DRAWING = r"""
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]);
ctx.SetResult(new { title = doc.GetTitle(), visible = doc.Visible, sheets = ((DrawingDoc)doc).GetSheetCount() });
"""

SAVE = r"""
var doc = (ModelDoc2)ctx.Sw.GetOpenDocumentByName(ctx.Params.GetFiles("targets")[0]);
int errors = 0, warnings = 0;
doc.SetSaveFlag();
var saved = doc.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref errors, ref warnings);
ctx.SetResult(new { saved, errors, warnings });
"""

# Changes the part DocumentVisible default and the working directory, then holds (cancellable) for holdSeconds.
PREFS = r"""
ctx.Sw.DocumentVisible(false, (int)swDocumentTypes_e.swDocPART);
ctx.Sw.SetCurrentWorkingDirectory(System.IO.Path.GetTempPath());
var hold = ctx.Params.GetInt("holdSeconds");
for (var waited = 0; waited < hold * 10; waited++)
{
    ctx.Cancel.ThrowIfCancellationRequested();
    System.Threading.Thread.Sleep(100);
}
ctx.SetResult(new { cwd = ctx.Sw.GetCurrentWorkingDirectory(), part = ctx.Sw.GetDocumentVisible((int)swDocumentTypes_e.swDocPART) });
"""

READBACK = r"""
ctx.SetResult(new { cwd = ctx.Sw.GetCurrentWorkingDirectory(), part = ctx.Sw.GetDocumentVisible((int)swDocumentTypes_e.swDocPART),
    assembly = ctx.Sw.GetDocumentVisible((int)swDocumentTypes_e.swDocASSEMBLY),
    drawing = ctx.Sw.GetDocumentVisible((int)swDocumentTypes_e.swDocDRAWING) });
"""

INVISIBLE_PART = ('OpenDocuments().Where(d => !d.Visible && d.Type == DocType.Part && d.Path != null)'
                  '.Select(d => d.Path!.WindowsPath).OrderBy(p => p).FirstOrDefault()')


def now():
    return strftime("%Y-%m-%dT%H:%M:%SZ", gmtime())


def windows_path(path):
    return run(["wslpath", "-w", str(path)], check=True, capture_output=True, text=True).stdout.strip()


def powershell(script, timeout=180):
    return run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
               capture_output=True, text=True, cwd="/mnt/c", timeout=timeout).stdout


def alive(pid):
    return f'"{pid}"' in run(["tasklist.exe", "/FI", f"PID eq {pid}", "/FO", "CSV", "/NH"],
                             capture_output=True, text=True, cwd="/mnt/c").stdout


def crash_events(since_utc, pid):
    script = (
        f"$since = [DateTime]::Parse('{since_utc}').ToLocalTime(); "
        "Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000,1002; StartTime=$since} -ErrorAction SilentlyContinue | "
        "Where-Object { $_.Message -match 'SLDWORKS' } | "
        "ForEach-Object { [pscustomobject]@{ time = $_.TimeCreated.ToUniversalTime().ToString('o'); id = $_.Id; "
        "message = ($_.Message -split [Environment]::NewLine | Select-Object -First 8) -join ' | ' } } | ConvertTo-Json -Compress"
    )
    text = powershell(script).strip()
    rows = [] if not text else json.loads(text)
    rows = rows if isinstance(rows, list) else [rows]
    hexpid = format(pid, "x")
    return [row for row in rows if hexpid in row["message"].lower() or str(pid) in row["message"]]


def test_command(command):
    """One Debug pipe command (SPEC/02 §16) to this instance's bridge, as the tray's handler runs it."""
    script = r"""
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "SwAgent-$sid-%s", [IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(5000)
$reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8, $false, 1024, $true)
$writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 1024, $true)
$writer.AutoFlush = $true
$writer.WriteLine((@{ role = 'test'; protocol = 2; client = 's11-s3'; sessionId = [Guid]::NewGuid().ToString('N') } | ConvertTo-Json -Compress))
[void]$reader.ReadLine()
$writer.WriteLine('%s')
$reader.ReadLine()
$pipe.Dispose()
""" % (INSTANCE, command)
    answer = json.loads(powershell(script).strip().splitlines()[-1])
    if not answer.get("ok"):
        raise RuntimeError(f"{command}: {answer}")
    return answer


class Shim:
    def __init__(self):
        self.process = Popen([str(SHIM), "--instance", INSTANCE, "--caller", "windows"], stdin=PIPE, stdout=PIPE,
                             text=True, encoding="utf-8")
        self.output = Queue()
        self.sequence = 0
        Thread(target=self._read, daemon=True).start()
        self.rpc("initialize", dict(protocolVersion="2024-11-05", capabilities={},
                                    clientInfo=dict(name="S11ObservedReadAcceptance", version="1")), 60)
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
        sequence = self.sequence
        self._send(dict(jsonrpc="2.0", id=sequence, method=method, params=params))
        deadline = monotonic() + seconds
        while True:
            try:
                reply = self.output.get(timeout=max(0.1, deadline - monotonic()))
            except Empty as error:
                raise TimeoutError(f"{method} timed out") from error
            if reply is None:
                raise RuntimeError(f"The shim exited during {method}.")
            if reply.get("id") == sequence:
                if "error" in reply:
                    raise RuntimeError(json.dumps(reply["error"]))
                return reply["result"]

    def call(self, name, seconds=120, **arguments):
        result = self.rpc("tools/call", dict(name=name, arguments=arguments), seconds)
        return json.loads(result["content"][0]["text"])

    def tool(self, name, seconds=1800, **arguments):
        deadline = monotonic() + seconds
        payload = self.call(name, max(5, deadline - monotonic()), **arguments)
        while payload.get("pending"):
            if monotonic() > deadline:
                raise TimeoutError(name)
            payload = self.call("sw_change", 60, id=payload.get("changeId") or payload["id"], waitSeconds=5)
        return payload

    def close(self):
        try:
            self.process.stdin.close()
            self.process.wait(timeout=15)
        except Exception:  # noqa: BLE001 - best effort on the way out
            self.process.kill()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("ready", type=Path)
    parser.add_argument("--keep", action="store_true", help="leave the spike holding the fixture")
    args = parser.parse_args()
    ready = json.loads(args.ready.read_text(encoding="utf-8-sig"))
    pid, ticks = ready["pid"], ready["startTicks"]
    top = ready["top"]
    m6 = str(PureWindowsPath(top).parent / "m6" / "m6.SLDASM")
    lw_top = ready["lightweightTop"]
    lw_part = ready["lightweightParts"][0]
    report = dict(ready=ready, started=now(), bridge=windows_path(BRIDGE), shim=windows_path(SHIM), cases={}, checks=[])
    run_folder = args.ready.parent
    failures = []

    def check(name, condition, detail=None):
        report["checks"].append(dict(name=name, ok=bool(condition), detail=detail))
        print(("PASS " if condition else "FAIL ") + name + ("" if condition else f": {json.dumps(detail)[:600]}"), flush=True)
        if not condition:
            failures.append(name)

    bridge = Popen([str(BRIDGE), "--instance", INSTANCE, "--test-headless", "--sw-pid", str(pid),
                    "--test-allow", f"{pid}@{ticks}", "--test-commands"], stdin=PIPE)
    shim = None
    try:
        sleep(3)
        shim = Shim()
        deadline = monotonic() + 180
        while True:
            status = shim.call("sw_status", 60)
            sw = status.get("solidWorks") or {}
            if status.get("state") == "ready" and status.get("connection") == "attached" and sw.get("pid") == pid:
                break
            if monotonic() > deadline:
                raise RuntimeError(f"The worker did not attach to the pinned process: {status}")
            sleep(1)
        report["status"] = {k: status.get(k) for k in ("state", "connection", "solidWorks", "health", "bridge", "safetyMode")}
        print(json.dumps(report["status"]["solidWorks"]), flush=True)

        def call(case, name, **arguments):
            started = now()
            clock = monotonic()
            result = shim.tool(name, **arguments)
            entry = dict(started=started, seconds=round(monotonic() - clock, 3), arguments={k: v for k, v in arguments.items() if k != "code"},
                         solidWorksAlive=alive(pid), crashEvents=crash_events(started, pid), result=result)
            report["cases"][case] = entry
            check(f"{case}: SolidWorks alive, no crash record", entry["solidWorksAlive"] and not entry["crashEvents"], entry["crashEvents"])
            return result

        def documents():
            rows = []
            while True:
                code = (f"OpenDocuments().OrderBy(d => d.Title).Select(d => d.Title + \"|\" + d.Visible + \"|\" + d.Dirty)"
                        f".Skip({len(rows)}).Take(10).ToArray()")
                reply = shim.tool("sw_query", code=code)
                if not reply.get("ok") or reply.get("truncated") or not isinstance(reply.get("value"), list):
                    return reply
                rows.extend(reply["value"])
                if len(reply["value"]) < 10:
                    return rows

        def snippet(case, code, target, verification=None, **params):
            arguments = dict(code=code, effects="read-only", targets=[target], purpose=f"SPEC/11 S3 acceptance: {case}",
                             params=params or None)
            if verification:
                arguments["verification"] = verification
            return call(case, "sw_run_snippet", **{k: v for k, v in arguments.items() if v is not None})

        def refused(result, codes=("preflight_failed",)):
            error = result.get("error") or {}
            return result.get("ok") is False and error.get("code") in codes and error.get("ruleId") not in (None, "unclassified")

        baseline = report["baselineDocuments"] = documents()
        check("baseline: open documents listed", isinstance(baseline, list) and len(baseline) > 10, baseline)

        # auto_observed_read
        test_command("safety-mode auto")
        status = shim.call("sw_status", 60)
        check("auto: sw_status.safetyMode.observedReads available", (status.get("safetyMode") or {}).get("observedReads") == "available", status.get("safetyMode"))
        for case, target in (("auto.virtual-top", top), ("auto.virtual-m6", m6)):
            result = snippet(case, VIRTUAL, target)  # verification omitted: Auto defaults to auto, observed for an assembly
            value = result.get("value") or {}
            check(f"{case}: observed read returned the virtual components", result.get("ok") and result.get("verification") == "observed"
                  and isinstance(value.get("virtualComponents"), list) and len(value["virtualComponents"]) > 0, result)
        nested = [row for row in report["cases"]["auto.virtual-m6"]["result"].get("value", {}).get("virtualComponents", []) if row.get("children")]
        check("auto.virtual-m6: the nested virtual sub-assembly (#23) is read with its child", len(nested) > 0, report["cases"]["auto.virtual-m6"]["result"].get("value"))

        result = snippet("auto.lightweight", LIGHTWEIGHT, lw_top, "observed")
        value = result.get("value") or {}
        rows = value.get("components") or []
        check("auto.lightweight: observed read returned the lightweight bodies and mates (#7)",
              result.get("ok") and result.get("verification") == "observed" and rows and all(r["bodies"] >= 0 for r in rows)
              and any(r["faces"] for r in rows) and value.get("mates") is not None, result)
        check("auto.lightweight: nothing resolved", value.get("lightweightBefore") == value.get("lightweightAfter") == ready.get("lightweightCount")
              and all(r["suppression"] == r["suppressionAfter"] for r in rows), value)

        result = snippet("auto.lightweight-file", 'ctx.SetResult(Kit.Read.FeatureTree(ctx.Params.GetFiles("targets")[0]).Count);', lw_part, "observed")
        check("auto.lightweight-file: a lightweight part's file is refused without opening it",
              result.get("ok") is False and (result.get("error") or {}).get("ruleId") == "scope.read-lightweight", result.get("error"))
        again = snippet("auto.lightweight-after", LIGHTWEIGHT, lw_top, "observed")
        check("auto.lightweight-after: still lightweight after the refused target",
              (again.get("value") or {}).get("lightweightAfter") == ready.get("lightweightCount"), again.get("value"))

        result = snippet("auto.audit", AUDIT, top, "observed", holdSeconds=0)
        value = result.get("value") or {}
        check("auto.audit: every mate read with GetComponents and GetMates (#26)", result.get("ok") and result.get("verification") == "observed"
              and value.get("components", 0) > 50 and value.get("mateReferences", 0) > 0, result)

        # Review cases (SPEC/11 §6.1 items 3-6, S0d).
        def kinds(result):
            return [finding.get("kind") for finding in result.get("findings") or []]

        def same_documents(case):
            rows = documents()
            check(f"{case}: the open documents, visibility and save state are unchanged", rows == baseline,
                  dict(before=baseline, after=rows))

        result = snippet("auto.retained", READ_TREE, ready["retainAssembly"])
        check("auto.retained: a closed assembly whose part is open is read observed (retainLoadedDependencies)",
              result.get("ok") and result.get("verification") == "observed" and isinstance(result.get("value"), int), result)
        same_documents("auto.retained")

        result = snippet("auto.lightweight-dependency", READ_TREE, ready["lightweightOther"])
        error = result.get("error") or {}
        check("auto.lightweight-dependency: a closed assembly using a part held lightweight elsewhere is refused before any open",
              error.get("code") == "preflight_failed" and error.get("ruleId") == "scope.read-lightweight"
              and error.get("overridable") is False and error.get("reason") == "no-relaxed-path"
              and "lw-a" in (error.get("message") or "") and "query" not in (error.get("message") or "").lower()
              and (error.get("nextStep") or "").startswith("Target the assembly"), error)
        again = snippet("auto.lightweight-dependency-after", LIGHTWEIGHT, lw_top, "observed")
        check("auto.lightweight-dependency: lw-top keeps every lightweight component",
              (again.get("value") or {}).get("lightweightAfter") == ready.get("lightweightCount"), again.get("value"))
        same_documents("auto.lightweight-dependency")

        invisible = shim.tool("sw_query", code=INVISIBLE_PART)
        report["invisiblePart"] = invisible
        if invisible.get("ok") and isinstance(invisible.get("value"), str):
            result = snippet("auto.invisible", READ_TREE, invisible["value"], "observed")
            check("auto.invisible: an invisible part is read under the hidden-open claim",
                  result.get("ok") and result.get("verification") == "observed" and isinstance(result.get("value"), int), result)
            same_documents("auto.invisible")
        else:
            check("auto.invisible: an invisible part of the fixture was found", False, invisible)

        result = snippet("auto.drawing", DRAWING, ready["drawing"])
        value = result.get("value") or {}
        check("auto.drawing: a closed drawing is opened hidden and read observed",
              result.get("ok") and result.get("verification") == "observed" and value.get("visible") is False and value.get("sheets", 0) >= 1, result)
        same_documents("auto.drawing")

        result = snippet("auto.verified-fallback", READ_TREE, ready["scratch"])
        check("auto.verified-fallback: an open visible part no assembly holds falls back to the verified read (#52 merged)",
              result.get("ok") and result.get("verification") == "verified", result)

        prefs = snippet("prefs.before", READBACK, ready["scratch"], "observed").get("value")
        result = snippet("prefs.change", PREFS, ready["scratch"], "observed", holdSeconds=0)
        check("prefs.change: the script's DocumentVisible and working directory changes are reported and restored",
              result.get("ok") and kinds(result).count("preferenceChanged") == 2
              and all("was restored" in f.get("detail", "") for f in result.get("findings") or [] if f.get("kind") == "preferenceChanged"), result)
        readback = snippet("prefs.after", READBACK, ready["scratch"], "observed").get("value")
        check("prefs.after: the preferences are as they were", readback == prefs and prefs is not None, dict(before=prefs, after=readback))

        result = snippet("auto.save", SAVE, ready["scratch"], "observed")
        error = result.get("error") or {}
        check("auto.save: a save during the read withholds the value", error.get("code") == "verify_failed"
              and error.get("ruleId") == "floor.read-saved" and "value" not in result and "solidWorksSave" in kinds(result), result)

        def stopped(case, expected_code, cancel, **extra):
            started = now()
            first = shim.call("sw_run_snippet", 120, code=PREFS, effects="read-only", targets=[ready["scratch"]], verification="observed",
                              purpose=f"SPEC/11 S3 acceptance: {case}", params={"holdSeconds": 240}, **extra)
            job = first.get("id") or first.get("changeId")
            if cancel and first.get("pending"):
                sleep(2)
                report.setdefault("cancelAnswers", {})[case] = shim.call("sw_cancel", 60, id=job)
            final = first
            deadline = monotonic() + 300
            while final.get("pending") and monotonic() < deadline:
                final = shim.call("sw_change", 60, id=job, waitSeconds=10)
            report["cases"][case] = dict(started=started, first=first, result=final, solidWorksAlive=alive(pid),
                                         crashEvents=crash_events(started, pid))
            check(f"{case}: SolidWorks alive, no crash record", alive(pid) and not report["cases"][case]["crashEvents"],
                  report["cases"][case]["crashEvents"])
            check(f"{case}: the read ended {expected_code}", first.get("pending") and (final.get("error") or {}).get("code") == expected_code, final)
            after = snippet(f"{case}.after", READBACK, ready["scratch"], "observed").get("value")
            check(f"{case}: the preferences were restored", after == prefs, dict(before=prefs, after=after))
            return final

        final = stopped("cancel.mid-read", "cancelled", cancel=True)
        check("cancel.mid-read: the restore is reported", "preferenceChanged" in kinds(final), kinds(final))
        final = stopped("deadline.mid-read", "timeout", cancel=False, timeoutMinutes=1)
        check("deadline.mid-read: the script was stopped by the worker, not killed", "reached its deadline" in
              ((final.get("error") or {}).get("message") or "") and "preferenceChanged" in kinds(final), final)
        same_documents("review cases")

        # write_during_read: a long observed read, then an isolated part creation: admitted, not blocked.
        holder = {}
        reader_shim = Shim()

        def long_read():
            holder["result"] = reader_shim.tool("sw_run_snippet", code=AUDIT, effects="read-only", targets=[top], verification="observed",
                                                purpose="SPEC/11 S3 acceptance: a long observed read", params={"holdSeconds": 25})
        reader = Thread(target=long_read)
        started = now()
        reader.start()
        sleep(4)  # the long read holds the worker for its 25 s hold
        status = shim.call("sw_status", 60)
        report["statusDuringRead"] = {k: status.get(k) for k in ("queue", "writeChange", "running")}
        check("write_during_read: the observed read holds no write slot", status.get("writeChange") is None, status.get("writeChange"))
        alive_at_submit = reader.is_alive()
        submitted = shim.call("sw_run_snippet", 120, code=CREATE, effects="edits-open-document", newDocument="part",
                              writeContract="agent-v1", recoveryPolicy="agent-managed",
                              purpose="SPEC/11 S3 acceptance: a write submitted during an observed read")
        report["writeSubmitted"] = submitted
        check("write_during_read: the write is admitted while the read runs",
              alive_at_submit and (submitted.get("pending") or submitted.get("ok")) and submitted.get("error") is None, submitted)
        written = submitted
        while written.get("pending"):
            written = shim.call("sw_change", 60, id=written.get("changeId") or written["id"], waitSeconds=10)
        reader.join(timeout=300)
        reader_shim.close()
        report["cases"]["write_during_read"] = dict(started=started, write=written, read=holder.get("result"),
                                                   solidWorksAlive=alive(pid), crashEvents=crash_events(started, pid))
        check("write_during_read: the write finished and the read returned observed",
              written.get("ok") and (holder.get("result") or {}).get("verification") == "observed", dict(write=written, read=holder.get("result")))
        artifacts = sorted({value for key, value in walk(written) if key == "artifactRef"})
        created_title = None
        if written.get("changeId") and artifacts:
            cleanup = shim.tool("sw_cleanup_change", changeId=written["changeId"], artifactRefs=artifacts)
            report["cleanup"] = cleanup
            # Informational: cleanup's own proof rules (S4, issue #20) can retain the part on this fixture; it stays open.
            print("INFO write_during_read cleanup: " + json.dumps(dict(ok=cleanup.get("ok"), error=cleanup.get("error")))[:400], flush=True)
            if cleanup.get("ok") is not True:
                created_title = (written.get("document") or {}).get("title")

        listed = shim.call("sw_changes_list", 60, includeReads=True, limit=50)
        report["changesList"] = listed
        reads = [row for row in listed.get("rows", []) if isinstance(row[-1], dict) and row[-1].get("verification") == "observed"]
        check("sw_changes_list includeReads lists the observed reads", len(reads) >= 6, len(reads))

        # guarded_unchanged: the verified read refuses these as before, now with rule ids.
        test_command("safety-mode guarded")
        for case, code, target in (("guarded.virtual-top", VIRTUAL, top), ("guarded.virtual-m6", VIRTUAL, m6),
                                   ("guarded.audit", AUDIT, top)):
            params = {"holdSeconds": 0} if code is AUDIT else {}
            result = snippet(case, code, target, **params)
            check(f"{case}: refused with a classified rule", refused(result), result.get("error"))
            if refused(result):
                error = result["error"]
                check(f"{case}: overridable through the observed read", error.get("overridable") is True and "observed" in (error.get("nextStep") or ""), error)
        result = snippet("guarded.observed", VIRTUAL, top, "observed")
        check("guarded.observed: refused as mode.observed-read, overridable",
              (result.get("error") or {}).get("ruleId") == "mode.observed-read" and result["error"].get("overridable") is True, result.get("error"))

        # Ask cannot ask yet (S5): it refuses observed with the same rule and says so.
        test_command("safety-mode ask")
        result = snippet("ask.observed", VIRTUAL, top, "observed")
        check("ask.observed: refused as mode.observed-read", (result.get("error") or {}).get("ruleId") == "mode.observed-read", result.get("error"))

        final = report["finalDocuments"] = documents()
        created = [row for row in final if created_title and row.startswith(created_title + "|")] if isinstance(final, list) else []
        check("end: the open documents, their visibility and save state are as they were (but a retained created part)",
              isinstance(final, list) and [row for row in final if row not in created] == baseline,
              dict(before=baseline, after=final))
        final_status = shim.call("sw_status", 60)
        report["finalStatus"] = {k: final_status.get(k) for k in ("state", "connection", "solidWorks", "health", "safetyMode")}
        check("end: health is not restart_recommended", (final_status.get("health") or {}).get("state") != "restart_recommended"
              if isinstance(final_status.get("health"), dict) else final_status.get("health") != "restart_recommended", final_status.get("health"))
        # Last: the verified read of the lightweight assembly passes its preflight in Guarded (S0d: lightweight occurrences are
        # recorded as suppressed) and so reaches ReadSessionNotices, which crashed SolidWorks before #52 (issue #51). With
        # origin/fix/assembly-event-crash merged it must leave SolidWorks running.
        test_command("safety-mode guarded")
        started = now()
        try:
            result = shim.tool("sw_run_snippet", code=LIGHTWEIGHT, effects="read-only", targets=[lw_top],
                               purpose="SPEC/11 S3 acceptance: guarded lightweight read (issue #51 reference)")
        except Exception as failure:  # noqa: BLE001
            result = dict(error=repr(failure))
        report["cases"]["guarded.lightweight"] = dict(started=started, result=result, solidWorksAlive=alive(pid),
                                                      crashEvents=crash_events(started, pid), checked=False)
        print("INFO guarded.lightweight: " + json.dumps(dict(ok=result.get("ok"), error=result.get("error"),
                                                              crash=report["cases"]["guarded.lightweight"]["crashEvents"]))[:600], flush=True)
        check("guarded.lightweight: the verified read leaves SolidWorks running (#52)",
              report["cases"]["guarded.lightweight"]["solidWorksAlive"] and not report["cases"]["guarded.lightweight"]["crashEvents"],
              report["cases"]["guarded.lightweight"])
    finally:
        report["finished"] = now()
        report["crashEventsWholeRun"] = crash_events(report["started"], pid)
        report["failures"] = failures
        (run_folder / "s3-observed-read.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        if shim:
            shim.close()
        try:
            bridge.stdin.close()
            bridge.wait(timeout=30)
        except Exception:  # noqa: BLE001
            bridge.kill()
        if not args.keep:
            (run_folder / "release").write_text("released by s11-s3-observed-read.py\n", encoding="utf-8")
    print(json.dumps(dict(report=windows_path(run_folder / "s3-observed-read.json"), failures=failures,
                          crashEvents=report["crashEventsWholeRun"])), flush=True)
    return 1 if failures else 0


def walk(node):
    if isinstance(node, dict):
        for key, value in node.items():
            yield key, value
            yield from walk(value)
    elif isinstance(node, list):
        for value in node:
            yield from walk(value)


if __name__ == "__main__":
    raise SystemExit(main())
