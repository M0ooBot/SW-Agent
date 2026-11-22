#!/usr/bin/env python3
"""Exercise input controls through an installed Windows Codex test profile."""

from argparse import ArgumentParser
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from datetime import datetime, timezone
import json
from math import isclose
import os
from pathlib import Path
from queue import Empty, Queue
import re
from runpy import run_path
from shutil import copyfile
from subprocess import PIPE, Popen, run
from tempfile import TemporaryDirectory
from threading import Thread
from time import monotonic, sleep
from uuid import uuid4

parser = ArgumentParser(description="Run installed Windows Codex hold-off controls on one guarded SolidWorks generation.")
parser.add_argument("mode", choices=("release", "stop", "deadline"))
parser.add_argument("instance", help="Isolated installed Debug bridge and Codex plugin instance")
parser.add_argument("pid", type=int)
parser.add_argument("utc_start_ticks", type=int)
parser.add_argument("fixture_run", help="Existing guarded spike 02 fixture run ID")
parser.add_argument("codex_exe", type=Path, help="Native Windows codex.exe as a WSL path")
parser.add_argument("codex_home", type=Path, help="Registered scratch Windows CODEX_HOME as a WSL path")
parser.add_argument("evidence", type=Path)
args = parser.parse_args()
if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,31}", args.instance):
    parser.error("Use a valid isolated test instance name.")
if not args.codex_exe.is_file() or not args.codex_home.is_dir():
    parser.error("Supply an existing Windows Codex executable and its registered scratch profile.")
if args.evidence.exists():
    parser.error("Supply a new evidence file.")

scripts = Path(__file__).resolve().parent
base = args.evidence.resolve().parent
instance = args.instance
pid, ticks = args.pid, args.utc_start_ticks
windows_local_appdata = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                             "[Environment]::GetFolderPath('LocalApplicationData')"],
                            capture_output=True, text=True, check=True).stdout.strip()
local = Path(run(["wslpath", "-u", windows_local_appdata], capture_output=True, text=True,
                 check=True).stdout.strip())
app = local / f"SwAgent-{instance}" / "app"
data = local / f"SwAgentData-{instance}"
helpers = run_path(str(scripts / "e2-holdoff-probe.py"))
edit_body = run_path(str(scripts / "e2-live-part-write-candidate.py"))["CODE"]
tag = f"{args.mode}-{uuid4().hex[:10]}"
evidence = {"case": args.mode, "installedInstance": instance, "pid": pid, "startTicks": ticks}


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def call(name, **arguments):
    return {'tool': name, 'params': arguments}


def fixture(action, **arguments):
    return call('test_job', what='undoProbe', args={'action': action, **arguments}, timeoutSeconds=75)


def run_plan(label, plan):
    env = os.environ.copy()
    env["CODEX_HOME"] = windows_path(args.codex_home)
    env["WSLENV"] = "CODEX_HOME"
    with TemporaryDirectory(dir=base) as scratch, (base / f"{tag}-{label}-codex.log").open("w", encoding="utf-8") as log:
        process = Popen([args.codex_exe, "app-server", "--listen", "stdio://"], env=env, cwd=scratch,
                        stdin=PIPE, stdout=PIPE, stderr=log, text=True, encoding="utf-8")
        request_id = 0
        deadline = monotonic() + 180
        replies = Queue()

        def read_replies():
            try:
                for line in process.stdout:
                    replies.put(line)
            finally:
                replies.put(None)

        Thread(target=read_replies, name="registered-codex-output", daemon=True).start()

        def send(message):
            process.stdin.write(json.dumps(message) + "\n")
            process.stdin.flush()

        def rpc(method, params):
            nonlocal request_id
            request_id += 1
            send(dict(id=request_id, method=method, params=params))
            while monotonic() < deadline:
                try:
                    line = replies.get(timeout=max(0, deadline - monotonic()))
                except Empty:
                    break
                if line is None:
                    raise RuntimeError(f"Native Codex exited while awaiting {method}.")
                reply = json.loads(line)
                if reply.get("id") == request_id:
                    require("error" not in reply, reply.get("error"))
                    return reply["result"]
            raise TimeoutError(f"Native Codex timed out while awaiting {method}.")

        try:
            rpc("initialize", {"clientInfo": {"name": "InstalledInputTrial", "version": "1"},
                               "capabilities": {"experimentalApi": True}})
            send({"method": "initialized"})
            thread = rpc("thread/start", {"cwd": windows_path(scratch), "ephemeral": True,
                                          "approvalPolicy": "never"})["thread"]["id"]
            servers = rpc("mcpServerStatus/list", {"threadId": thread, "detail": "toolsAndAuthOnly"})["data"]
            matching = [server for server in servers if server["name"] == "swagent" and "sw_run_snippet" in server["tools"]]
            require(len(matching) == 1, "The scratch profile did not contain the registered SW-Agent plugin.")
            results = []
            for item in plan:
                arguments = item["params"].copy()
                name = item["tool"]
                if name == "sw_change" and arguments.get("id") == "__previous__":
                    previous = results[-1]
                    arguments["id"] = previous.get("changeId") or previous.get("id")
                    require(arguments["id"], previous)
                while True:
                    response = rpc("mcpServer/tool/call", {"threadId": thread, "server": matching[0]["name"],
                                                         "tool": name, "arguments": arguments})
                    payload = json.loads(response["content"][0]["text"])
                    if name != "sw_change" or not payload.get("pending"):
                        break
                results.append(payload)
            evidence[label + "InstalledClient"] = {"plugin": matching[0]["name"], "platform": "windows"}
            return results
        finally:
            helpers["stop"](process)


def read_status():
    return json.loads((data/'status.json').read_text(encoding='utf-8'))


def wait_for(predicate, seconds, description):
    deadline = monotonic() + seconds
    while monotonic() < deadline:
        result = predicate()
        if result:
            return result
        sleep(0.15)
    raise TimeoutError(description)


def windows_path(path):
    return run(['wslpath','-w',str(path)], text=True, capture_output=True, check=True).stdout.strip()


def invoke_control(name, arguments, timeout):
    # Windows PowerShell can refuse scripts invoked directly from a WSL UNC path.
    with TemporaryDirectory(dir=base) as temporary:
        helper = Path(temporary) / name
        copyfile(scripts / name, helper)
        return run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", windows_path(helper), *arguments],
                   capture_output=True, text=True, timeout=timeout)


def child_worker(bridge_id):
    query = (f"Get-CimInstance Win32_Process -Filter \"Name='SwAgent.Host.exe' AND ParentProcessId={bridge_id}\" "
             '| Select-Object -ExpandProperty ProcessId')
    answer = run(['powershell.exe','-NoProfile','-NonInteractive','-Command',query],
                 capture_output=True,text=True,check=True,timeout=10)
    children = [int(word) for word in answer.stdout.split()]
    return children[0] if len(children) == 1 else None


def verify_solidworks_generation():
    query = (f"$sw = Get-Process -Id {pid} -ErrorAction Stop; "
             "if ($sw.ProcessName -ne 'SLDWORKS') { exit 1 }; $sw.StartTime.ToUniversalTime().Ticks")
    result = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", query],
                 capture_output=True, text=True, check=True, timeout=5)
    require(result.stdout.strip() == str(ticks), "The pinned SolidWorks process generation changed.")


@contextmanager
def bridge(delay=0):
    options = ['--instance', instance, '--sw-pid', str(pid), '--test-allow', f'{pid}@{ticks}',
               '--test-jobs','--test-commands','--test-approve-writes']
    if delay:
        options.extend(['--test-delay-work', str(delay)])
    with (base/f'{tag}-bridge-{delay}.log').open('w', encoding='utf-8') as log:
        launched = datetime.now(timezone.utc)
        process = Popen([app/'SwAgent.Bridge.exe', *options], stdin=PIPE, stdout=log, stderr=log)
        matched = False
        try:
            def ready():
                require(process.poll() is None, 'The installed bridge exited before attach.')
                if (data/'status.json').is_file():
                    status = read_status()
                    sw = status['solidWorks']
                    started = datetime.fromisoformat(status["bridge"]["start"])
                    if started >= launched and sw["state"] == "ready" and sw["pid"] == pid and status["knowledge"]["version"]:
                        return status
            status = wait_for(ready, 20, 'Installed bridge did not attach to the exact fixture generation.')
            matched = True
            yield status['bridge']['pid']
        finally:
            helpers['stop'](process, instance if matched else None)


def record_for(purpose):
    records = [json.loads(path.read_text(encoding='utf-8')) for path in (data/'changes').glob('c_*.json')]
    matching = [record for record in records if record.get('request',{}).get('original',{}).get('purpose') == purpose]
    require(len(matching) <= 1, 'Ambiguous registered test change.')
    return matching[0] if matching else None


def read_event_rows(facts):
    rows = []
    for log in (data/'logs').glob('*'):
        if not log.is_file():
            continue
        for row in log.read_text(encoding='utf-8',errors='replace').splitlines():
            if facts['jobId'] in row and any(term in row for term in ('holdoff.state','worker.stopNow','worker.deadlineKill','worker.kill')):
                rows.append(row)
    return rows


def complete_approval(label, action, target, request):
    with ThreadPoolExecutor(max_workers=1) as pool:
        result = pool.submit(run_plan, label, [request, call('sw_change', id='__previous__', waitSeconds=3)])

        def pending():
            matches = []
            for file in (data/'changes').glob('c_*.json'):
                record = json.loads(file.read_text(encoding='utf-8'))
                if record["tool"] != request["tool"] or record["stages"][-1]["stage"] != "confirming":
                    continue
                scope = record["approval"]["livePartPlan"]["scope"]
                if scope["edit"]["target"] != target:
                    continue
                if action == "Restore" and scope.get("priorChangeId") != request["params"]["changeId"]:
                    continue
                if action == "Save" and record["request"]["original"]["purpose"] != request["params"]["purpose"]:
                    continue
                matches.append(record["id"])
            require(len(matches) <= 1, "More than one matching cleanup confirmation is pending.")
            return matches[0] if matches else None

        change = wait_for(pending, 30, f'No exact {action} review.')
        answer = invoke_control("approve-dev-write.ps1", ["-Instance", instance, "-SolidWorksProcessId", str(pid),
            "-SolidWorksStartTicks", str(ticks), "-ChangeId", change, "-Action", action, "-Destination", target, "-AsJson"], 30)
        require(answer.returncode == 0, answer.stderr)
        invocation = json.loads(answer.stdout)
        completed = result.result(timeout=125)[-1]
        require(completed['changeId'] == change and completed['planHash'] == invocation['planHash'],f'Wrong {action} receipt')
        evidence[label+'Invocation'] = invocation
        return completed


if not base.is_dir() or not re.match(r"^[A-Za-z]:\\", windows_path(base)):
    parser.error("Put the new evidence file in an existing Windows-local directory.")

try:
    verify_solidworks_generation()
    delay = 90 if args.mode == 'deadline' else 24
    with bridge(delay) as bridge_id:
        initial, = run_plan("initial-inventory", [call("sw_query", code="OpenDocuments()")])
        require(initial.get("ok") and initial["value"] == [], initial)
        prepared, opened, inventory, baseline = run_plan("open", [fixture("prepare", pid=pid, fixtureRun=args.fixture_run),
            fixture("open", fixture="dimension"), call("sw_query", code="OpenDocuments()"), fixture("sampleLiveWritePair", fixture="dimension")])
        require(prepared.get("ok") and baseline.get("ok"), (prepared, baseline))
        before = evidence["before"] = baseline["value"]
        target = before["live"]["path"]
        baseline_metres, requested = 0.02, 0.022
        require(opened.get("ok") and opened["value"]["depthMetres"] == baseline_metres and not opened["value"]["saveFlag"], opened)
        require(len(inventory['value'])==1 and inventory['value'][0]['IsActive'] and inventory['value'][0]['Path']==target,inventory)
        evidence['workerBefore'] = child_worker(bridge_id)
        require(evidence['workerBefore'], 'No unique installed worker')
        purpose = f'Installed input test {tag}'
        with ThreadPoolExecutor(max_workers=1) as pool:
            rpc = pool.submit(run_plan, 'edit', [call('sw_run_snippet', effects='edits-open-document', purpose=purpose, targets=[target],
                     params={'dimension':'D1@Boss-Extrude1','metres':requested}, code=edit_body, timeoutMinutes=1 if args.mode=='deadline' else 2),
                    call('sw_change',id='__previous__',waitSeconds=3)])
            def acting():
                record = record_for(purpose)
                status = read_status()
                if record and record['stages'][-1]['stage']=='acting' and (status.get('writeChange') or {}).get('changeId')==record['id']:
                    require(record['approval']['livePartPlan']['scope']['edit']['target']==target,'Act scope changed target')
                    return {'changeId': record['id'], 'jobId': status['running']['id'], 'bridgePid': bridge_id,
                            'approvedDisk': record['approval']['livePartPlan']['disk']}
            facts = evidence['acting'] = wait_for(acting,70,'The delayed public edit did not enter its act boundary.')
            if args.mode != 'deadline':
                action = 'Release' if args.mode=='release' else 'Stop'
                observed = invoke_control("invoke-dev-input-control.ps1", ["-Action", action, "-Instance", instance,
                    "-SolidWorksProcessId", str(pid), "-SolidWorksStartTicks", str(ticks),
                    "-BridgePid", str(bridge_id), "-JobId", facts["jobId"],
                    "-ChangeId", facts["changeId"]], 35)
                require(observed.returncode==0,observed.stderr)
                evidence['inputAction'] = json.loads(observed.stdout)
            result = evidence['edit'] = rpc.result(timeout=130)[-1]
        require(result.get("changeId") == facts["changeId"], result)
        if args.mode=='release':
            evidence['workerAfter'] = child_worker(bridge_id)
            require(result.get('outcome')=='ok' and evidence['workerAfter']==evidence['workerBefore'],result)
        else:
            def replaced():
                status=read_status()
                if status['solidWorks']['state']=='ready' and status['solidWorks']['pid']==pid:
                    child=child_worker(bridge_id)
                    if child and child!=evidence['workerBefore']:
                        return child
            evidence['workerAfter'] = wait_for(replaced,40,'Stopped or timed-out worker did not return as a new active generation.')
            require(result.get('outcome')=='partial' and result.get('error',{}).get('code')==('cancelled' if args.mode=='stop' else 'timeout'),result)
            replacement, inventory = run_plan('replacement-inventory',[call('sw_status'),call('sw_query',code='OpenDocuments()')])
            require(replacement['solidWorks']['pid']==pid and inventory['ok'] and len(inventory['value'])==1
                    and inventory['value'][0]['Path']==target and inventory['value'][0]['IsActive'],(replacement,inventory))
            evidence['replacementInventory']=inventory['value']

        evidence['holdLogs'] = read_event_rows(facts)
        require(any('holdoff.state' in row and ': on' in row for row in evidence['holdLogs']),'No exact hold start')
        expected_log={'release':'release-input','stop':'worker.stopNow','deadline':'worker.deadlineKill'}[args.mode]
        require(any(expected_log in row for row in evidence['holdLogs']),f'No exact {expected_log} evidence')

    with bridge() as bridge_id:
        action = 'sampleRetainedLiveWritePair' if args.mode=='release' else 'sampleInterruptedLiveEdit'
        extra={'outcome':'ok'} if args.mode=='release' else {'baselineStamp':before['live']['updateStamp']}
        status, pair, inventory = run_plan('independent', [call('sw_status'),fixture(action,changeId=facts['changeId'],**extra),
                        call('sw_query',code='OpenDocuments()')])
        require(status['solidWorks']['pid']==pid ,status)
        require(pair['ok'],pair)
        observed=evidence['after']=pair['value']
        require(len(inventory['value'])==1 and inventory['value'][0]['IsActive'] and inventory['value'][0]['Path']==target,inventory)
        require(observed['savedSha256']==before['savedSha256']==observed['privateDiskCopySha256'] and observed['savedIdentity']==before['savedIdentity'],observed)
        expected=requested if args.mode=='release' else baseline_metres
        require(observed['live']['depthMetres']==expected and observed['live']['saveFlag']==(args.mode=='release'),observed)
        volumes=run_plan('reopen-disk',[call('sw_query',code='MassProperties('+json.dumps(row['privateDiskCopy'])+').VolumeM3') for row in (before, observed)])
        evidence['diskVolumes']=[row.get('value') for row in volumes]
        require(all(isclose(v,0.00011483517687777564,rel_tol=1e-6) for v in evidence['diskVolumes']),volumes)
        if args.mode=='release':
            save = evidence['cleanupSave'] = complete_approval('cleanup-save','Save',target,call('sw_run_snippet', effects='modifies-models',
                       purpose='Guarded disposable cleanup save '+tag,targets=[target],params={'dimension':'D1@Boss-Extrude1','metres':requested},
                       code='Kit.Docs.SaveOpenPart(ctx.Params.GetFiles("targets")[0]);'))
            require(save.get('outcome')=='ok',save)
            restored=evidence['cleanupRestore']=complete_approval('cleanup-restore','Restore',target,call('sw_undo_change', changeId=save['changeId']))
            require(restored.get('outcome')=='restored' and restored.get('resultingDiskSha256')==before['savedSha256'],restored)
            cleanup=fixture('closeRetainedLiveWritePair',changeId=restored['changeId'])
        else:
            cleanup=fixture('closeInterruptedLiveEdit',changeId=facts['changeId'],baselineStamp=before['live']['updateStamp'])
        close, inventory = run_plan('close', [cleanup,call('sw_query',code='OpenDocuments()')])
        evidence['cleanup']=close
        evidence['finalInventory']=inventory['value']
        require(close['ok'] and evidence['finalInventory']==[],(close,inventory))
        evidence['passed']=True
finally:
    args.evidence.write_text(json.dumps(evidence,indent=2)+'\n')
    print(args.evidence,flush=True)
