#!/usr/bin/env python3
"""Registered Windows Codex first-save title collision control on exact disposable windows."""
from argparse import ArgumentParser, Namespace
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from hashlib import sha256
from pathlib import Path
from runpy import run_path
from shutil import copyfile
from subprocess import run
from tempfile import TemporaryDirectory
from time import monotonic
from uuid import uuid4
import json
import re
import tomllib

parser = ArgumentParser(description=__doc__)
parser.add_argument("app", type=Path, help="Debug relay with the first-save and hold-off fixtures enabled")
parser.add_argument("codex_home", type=Path, help="Isolated Windows Codex registration for this exact named instance")
parser.add_argument("codex_exe", type=Path)
parser.add_argument("evidence", type=Path)
parser.add_argument("pid", type=int)
parser.add_argument("utc_start_ticks", type=int)
parser.add_argument("instance")
options = parser.parse_args()
if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,31}", options.instance):
    parser.error("Use an exact isolated instance name.")
relay, profile, codex, evidence = options.app, options.codex_home, options.codex_exe, options.evidence
instance, pid, ticks = options.instance, options.pid, options.utc_start_ticks
tools = Path(__file__).resolve().parent
connect = run_path(str(tools / "e2-holdoff-probe.py"))["connect"]
pending = run_path(str(tools / "e2-dev-write-approval.py"))["read_pending"]
registered = run_path(str(tools / "e2-registered-client.py"))["registered_tool"]
local = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
             "[Environment]::GetFolderPath('LocalApplicationData')"],
            capture_output=True, text=True, check=True).stdout.strip()
data = Path(run(["wslpath", "-u", local], check=True, capture_output=True, text=True).stdout.strip()) / f"SwAgentData-{instance}"
report = {"instance": instance, "pid": pid, "startTicks": ticks, "passed": False,
          "client": "registered Windows Codex plus exact Debug fixture controller"}
root = Path("/mnt/c/SwAgentSpikes/first-save-title-collision")
folder = root / ("disposable-output-" + uuid4().hex)
leaf = "title-collision-part" + "." + "SLDPRT"
CODE = 'Kit.Docs.FirstSaveOpenPart(ctx.Params.GetString("untitledTitle"), ctx.Params.GetFile("destination"));'

def require(condition, reason):
    if not condition:
        raise RuntimeError(reason)

def windows(path):
    return run(["wslpath", "-w", str(path)], check=True, capture_output=True, text=True).stdout.strip()

marketplace = f"sw-agent-codex-{instance}"
config = tomllib.loads((profile / "config.toml").read_text(encoding="utf-8-sig"))
require(config.get("plugins") == {f"sw-agent@{marketplace}": {"enabled": True}} and not config.get("mcp_servers"),
        "The Codex profile must contain only the exact isolated SW-Agent registration.")
launchers = list((profile / "plugins" / "cache" / marketplace / "sw-agent").glob("*/.mcp.json"))
require(len(launchers) == 1, "The registered launcher is ambiguous.")
server = json.loads(launchers[0].read_text(encoding="utf-8-sig"))["mcpServers"]
shim = data / "bin" / "SwAgent.Shim.exe"
require(set(server) == {"swagent"} and server["swagent"]["args"] == ["--caller", "windows", "--instance", instance] and
        server["swagent"]["command"].casefold() == windows(shim).casefold(),
        "The Windows launcher does not bind the exact disposable instance.")

def public(name, **fields):
    return registered(codex, profile, evidence.parent, name, fields, monotonic() + 180)

try:
    root.mkdir(exist_ok=True)
    folder.mkdir()
    destination = windows(folder / leaf)
    with ExitStack() as stack:
        args = Namespace(app=relay, shim_exe=data / "bin/SwAgent.Shim.exe", pid=pid, utc_start_ticks=ticks, tray=True)
        tool = connect(args, stack, instance=instance, expected_documents=0,
                       bridge_options=("--test-commands", "--test-approve-writes"))
        helper = Path(stack.enter_context(TemporaryDirectory(dir=relay))) / "approve-dev-write.ps1"
        copyfile(tools / helper.name, helper)

        def fixture(label, **fields):
            result = tool("test_job", what="createdPartProbe", args=fields, timeoutSeconds=75, deadline=monotonic() + 95)
            report[label] = result
            require(result.get("ok"), f"{label}: {result}")
            return result["value"]

        def new_part(label, kind):
            created = public("sw_run_snippet", code="ctx.SetResult(ctx.Document is not null);", effects="edits-open-document",
                             newDocument="part", targets=[], purpose="Create the exact disposable title collision fixture")
            report[label] = created
            require(created.get("ok") and created.get("lease"), created)
            sample = fixture(label + "Sample", fixture=kind, changeId=created["changeId"], lease=created["lease"])
            require(sample["dirty"], sample)
            return created, sample

        def approve(label, method, action, **fields):
            with ThreadPoolExecutor(max_workers=1) as pool:
                outcome = pool.submit(public, method, **fields)
                change = pending(data / "changes", outcome, method, pid)
                if action == "Close part":
                    print(f"VISIBLE APPROVAL Close part exact disposable change {change}, prior {fields['changeId']}", flush=True)
                else:
                    result = run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File", windows(helper), "-Instance", instance,
                                  "-SolidWorksProcessId", str(pid), "-SolidWorksStartTicks", str(ticks), "-ChangeId", change,
                                  "-Action", action, "-Destination", destination, "-AsJson"], capture_output=True, text=True, timeout=40)
                    require(result.returncode == 0, result.stderr)
                    report[label + "Approval"] = json.loads(result.stdout)
                receipt = report[label] = outcome.result(timeout=160)
            require(receipt.get("ok") and receipt["changeId"] == change and receipt.get("manifestSha256"), receipt)
            if action == "Close part":
                return receipt, None
            require(receipt.get("lease"), "The first-save receipt did not identify its exact returned window.")
            manifest = (data / "backups" / change / "first-save-manifest.json").read_bytes()
            require(sha256(manifest).hexdigest().upper() == receipt["manifestSha256"], "The exact first-save manifest seal changed.")
            return receipt, json.loads(manifest)

        original, source = new_part("original", "edit")
        origin = fixture("originalNativeIdentity", firstSaveTitleCollision="origin", creationChangeId=original["changeId"],
                         creationLease=original["lease"])
        old = source["title"]
        require(origin["title"] == old and origin["path"] == "" and origin["state"]["dirty"], origin)
        saved, initial = approve("firstSave", "sw_run_snippet", "First save", code=CODE, effects="writes-new-files",
                    purpose="First save the exact disposable sketch part", targets=["doc:" + old], outputFolder=windows(folder),
                    params={"fileName": leaf})
        require(saved["sameWindow"] and initial["originalContent"] == source["sketchStateSha256"], saved)
        decoy, decoy_before = new_part("decoy", "decoy")
        require(decoy_before["firstSketchMetres"] == .011 and decoy_before["title"] != old, decoy_before)

        def observe(label, action, active):
            return fixture(label, firstSaveTitleCollision=action, originalChangeId=saved["changeId"],
                targetChangeId=active["changeId"], targetLease=active["lease"], decoyChangeId=decoy["changeId"], decoyLease=decoy["lease"])

        before = observe("collision", "reuse", saved)
        require(before["bystander"]["title"] == old and before["bystander"]["state"]["dirty"] and
                before["bystander"]["state"]["content"] == decoy_before["sketchStateSha256"] and
                before["bystander"]["path"] == "" and before["target"]["disk"] == initial["savedDisk"] and
                before["target"]["iUnknown"] == origin["iUnknown"] and before["target"]["view"] == origin["view"], before)

        unsaved, withdrawn = approve("restoreUntitled", "sw_undo_change", "Restore untitled", changeId=saved["changeId"])
        after = observe("afterUntitled", "sample", unsaved)
        require(not any(folder.iterdir()) and withdrawn["savedDisk"] == initial["savedDisk"] and
                after["target"]["title"] != old and after["target"]["path"] == "" and after["target"]["state"]["dirty"] and
                after["target"]["state"]["content"] == initial["originalContent"] and
                after["target"]["iUnknown"] != before["target"]["iUnknown"] and after["bystander"] == before["bystander"], after)

        again, republished = approve("restoreSaved", "sw_undo_change", "Restore saved", changeId=unsaved["changeId"])
        final = observe("afterSaved", "sample", again)
        require(final["bystander"] == before["bystander"] and final["target"]["path"] == destination and
                not final["target"]["state"]["dirty"] and final["target"]["disk"] == initial["savedDisk"] == republished["savedDisk"],
                "The inverse changed the titled decoy or did not restore the exact saved object.")
        observe("activeDecoy", "focus-decoy", again)
        approve("closeDecoy", "sw_undo_change", "Close part", changeId=decoy["changeId"])
        observe("cleanup", "close-saved", again)
        tree = report["independentSavedTree"] = tool("sw_feature_tree", file=destination)
        require(tree.get("ok") and all(any(row[0] == key for row in tree["rows"]) for key in ("FirstSketch", "LaterSketch")), tree)
        report["inventory"] = tool("sw_query", code="OpenDocuments()")
        require(report["inventory"].get("value") == [], report["inventory"])
        report["passed"] = True
finally:
    evidence.write_text(json.dumps(report, indent=2))
