"""Replay the owned spline save-set baseline and measure disposable non-copy saves.

Run on Windows against a private, pinned Debug bridge from the same desktop.
Uses the pinned Gear Generator M2 development bundle, with no shared install.
"""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, redirect_stdout
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
from runpy import run_path
from secrets import token_hex
from subprocess import run
import sys
from time import monotonic

TOOLS = Path(__file__).resolve().parent
FIRST_SAVE = "first-native-save-set"
SPLINE_REFUSAL = "includes a spline segment whose live geometry cannot be verified"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write(path, value):
    with path.open("x", encoding="utf-8") as output:
        json.dump(value, output, indent=2)


def normalize_result(payload):
    if payload.get("truncated"):
        complete = read(Path(payload["fullResultPath"]))
        if isinstance(complete, dict) and "ok" in complete:
            return complete
        return {**payload, "value": complete}
    return payload


def compare_noncopy(value, expected_ref):
    """Compare only captured endpoints that identify the same live curve and parameter source."""
    before, after = value.get("before"), value.get("after")
    if not isinstance(before, dict) or not isinstance(after, dict):
        return {"issues": ["inconclusive capture: missing live document state"]}
    if (before.get("documentRef"), after.get("documentRef")) != (expected_ref, expected_ref):
        return {"issues": ["live document identity changed"]}
    configuration = before.get("configuration")
    if not configuration or not after.get("configuration"):
        return {"issues": ["inconclusive capture: missing active configuration"]}
    if configuration != after["configuration"]:
        return {"issues": ["active configuration changed"]}

    def index(rows):
        if not isinstance(rows, list) or not rows:
            return None
        result = {}
        for row in rows:
            if not isinstance(row, dict):
                return None
            sketch, source = row.get("sketch"), row.get("range")
            feature, segment0, segment1, start, end = (
                row.get(field) for field in ("featureId", "segmentId0", "segmentId1", "startBits", "endBits"))
            if not isinstance(sketch, str) or not sketch or source not in ("equation", "native") or any(
                    type(number) is not int for number in (feature, segment0, segment1, start, end)):
                return None
            identity = (sketch, feature, segment0, segment1, source)
            if identity in result:
                return None
            result[identity] = row
        return result

    before_ranges = index(value.get("beforeRanges"))
    after_ranges = index(value.get("afterRanges"))
    if before_ranges is None or after_ranges is None:
        return {"issues": ["inconclusive capture: missing, malformed or duplicate curve ranges"]}

    missing = before_ranges.keys() - after_ranges.keys()
    extra = after_ranges.keys() - before_ranges.keys()
    changed = []
    for identity in sorted(before_ranges.keys() & after_ranges.keys()):
        prior, current = before_ranges[identity], after_ranges[identity]
        if (prior["startBits"], prior["endBits"]) != (current["startBits"], current["endBits"]):
            changed.append({"before": prior, "after": current})
    issues = []
    if changed:
        issues.append("same-curve endpoint movement")
    if missing or extra:
        issues.append("curve identities changed")
    before_content, after_content = value.get("beforeContent"), value.get("afterContent")
    if not isinstance(before_content, str) or not before_content or not isinstance(after_content, str) or not after_content:
        issues.append("inconclusive capture: missing Exact content")
    elif before_content != after_content and not changed and not missing and not extra:
        issues.append("Exact content changed with unchanged raw endpoints")
    return {"issues": issues, "missingCurves": [before_ranges[key] for key in sorted(missing)],
            "extraCurves": [after_ranges[key] for key in sorted(extra)], "endpointChanges": changed}


def first_save(args, driver, client, app, status, folder, refs, names, expected_refusal):
    paths = [str(folder / leaf) for leaf in names]
    code = "\n".join(
        f"Kit.Docs.FirstSaveOwned({json.dumps(ref)}, SwPath.FromString({json.dumps(path)}));"
        for ref, path in zip(refs, paths, strict=True))
    request = dict(purpose="U2 acceptance: save exact owned fixture parts", effects="writes-new-files",
                   targets=refs, outputFolder=str(folder), params={"fileNames": names, "overwrite": False},
                   writeContract="agent-v1", recoveryPolicy="agent-managed", code=code)
    key = app["new_request_key"]()

    def submit_and_settle():
        initial = driver.transport.submit_operation("runSnippet", request, request_key=key)
        driver.log("first-save", event="initial", receipt=app["receipt_of"](initial))
        return driver.transport.settle(initial.job_id, wait_seconds=240) if initial.pending else initial

    pending_probe = run_path(str(TOOLS / "e2-dev-write-approval.py"))["read_pending"]
    root = Path(args.data_root)
    with ThreadPoolExecutor(max_workers=1) as pool:
        pending = pool.submit(submit_and_settle)
        change = pending_probe(root / "changes", pending, "sw_run_snippet", status["solidWorks"]["pid"])
        ledger = read(root / "changes" / (change + ".json"))
        approval = ledger["approval"]
        plan = approval["plan"]
        prepared = plan["evidence"]["saveSet"]["targets"]
        require(plan["route"] == FIRST_SAVE and plan["requiresApproval"] and
                [item["destination"].casefold() for item in prepared] == [path.casefold() for path in paths] and
                [item["document"]["documentRef"] for item in prepared] == refs,
                "The WPF plan did not bind all ordered fixture paths and document references.")
        command = ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(TOOLS / "approve-dev-write.ps1"),
                   "-Instance", args.instance, "-SolidWorksProcessId", str(status["solidWorks"]["pid"]),
                   "-SolidWorksStartTicks", str(args.ticks), "-ChangeId", change, "-Action", "Save",
                   "-Destination", paths[0], "-AsJson", "-AllowUnavailableInputDesktop"]
        approved = run(command, capture_output=True, encoding="utf-8", timeout=40, check=True)
        decision = json.loads(approved.stdout)
        write(args.evidence / "save-set-approval.json", decision)
        require(decision["planHash"] == approval["planHash"], "The confirmation changed the save-set plan.")
        answer = pending.result(timeout=240)
    outcome = normalize_result(client("sw_change", id=change, waitSeconds=0))
    terminal = read(root / "changes" / (change + ".json"))
    write(args.evidence / "save-set-owner-receipt.json", outcome)
    require(answer.change_id == change and sum(row["stage"] == "confirming" for row in terminal["stages"]) == 1,
            "The fixture did not report the approved change and one review.")
    require(outcome["planHash"] == approval["planHash"] and outcome.get("actDispatched") is True,
            "The terminal receipt could not be tied to the approved act.")
    rows = outcome["files"]
    require([row["previousDocumentRef"] for row in rows] == refs and
            [row["destination"].casefold() for row in rows] == [path.casefold() for path in paths],
            "The receipt did not account for every ordered target.")
    expected = ["saved", "not-saved", "not-saved"] if expected_refusal else ["saved"] * len(refs)
    require([row["status"] for row in rows] == expected, "Unexpected save dispositions.")
    for row, path in zip(rows, paths, strict=True):
        saved = row["status"] == "saved"
        require(Path(path).is_file() == saved and (not saved or row.get("verified") is True),
                f"The filesystem and verification disagree for {path}.")
    if expected_refusal:
        require(outcome.get("stage") == "acting" and outcome.get("outcome") == "partial" and
                outcome.get("requestedWriteCompleted") is False and
                outcome.get("error", {}).get("code") == "query_failed" and
                SPLINE_REFUSAL in outcome["error"]["message"], "The set did not reproduce the #22 spline refusal.")
    else:
        require(outcome.get("ok") is True and outcome.get("stage") == "verified" and
                outcome.get("outcome") == "success" and outcome.get("requestedWriteCompleted") is not False,
                "The ordinary fixture save did not verify.")
    return outcome


def qualify(args):
    sys.path.insert(0, str(args.gear / "probe" / "csharp"))
    app = run_path(str(args.gear / "probe" / "csharp" / "m2_session_a.py"))
    shim = run_path(str(TOOLS / "e2-holdoff-probe.py"))["open_shim"]
    fixture_folder = Path(r"C:\SwAgentSpikes") / (args.instance + "-output")
    args.evidence.mkdir(exist_ok=False)
    fixture_folder.mkdir(exist_ok=False)
    report = {"mode": args.mode, "instance": args.instance, "output": str(fixture_folder), "passed": False,
              "diagnosticSaves": []}
    try:
        with ExitStack() as stack:
            stream = stack.enter_context((args.evidence / "shim.log").open("x", encoding="utf-8"))
            stack.enter_context(redirect_stdout(stream))
            rpc, client = shim(args, stack, args.instance, monotonic() + 45, client_name="U2 save-set fixture owner")
            status = client("sw_status")
            solidworks = status["solidWorks"]
            revision = solidworks["revision"]
            started = re.fullmatch(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?\+00:00",
                                   solidworks["started"])
            require(started is not None, "The pinned bridge did not report its UTC start.")
            elapsed = datetime.fromisoformat(started[1]).replace(tzinfo=timezone.utc) - datetime(1, 1, 1, tzinfo=timezone.utc)
            ticks = (elapsed.days * 86400 + elapsed.seconds) * 10_000_000 + int((started[2] or "").ljust(7, "0"))
            require(status.get("state") == "ready" and status.get("connection") == "attached" and
                    solidworks["pid"] == args.pid and revision == args.revision and ticks == args.ticks,
                    "The shim did not attach to the exact disposable revision, PID and generation.")
            creation = status["writeCapabilities"]["isolatedPartCreation"]
            require(creation.get("batch") is True and "swInputDimValOnCreate" in creation.get("preferences", []),
                    "The installed bridge does not grant the gear worker's required scopes.")
            if args.mode != "measure":
                capability = status["writeCapabilities"]["firstSaveSet"]
                require(capability.get("state") == "conditional" and capability.get("approvalPolicy") == "tray-confirmation"
                        and capability.get("qualification", {}).get("revision") == revision
                        and capability["qualification"]["state"] in {"verified", "unverified-revision"},
                        "The installed bridge did not advertise a reviewable first-save set on this revision.")
            inv = client("sw_query", code="OpenDocuments()")
            require(inv.get("ok") and inv.get("value") == [], "The fixture needs an empty private CAD generation.")
            write(args.evidence / "initial-status.json", status)
            service = app["service"]
            transport = stack.enter_context(service.ServiceTransport(instance=args.instance, service_name="gear-generator",
                owner_token=token_hex(32), operations=app["OPERATIONS"]))
            result = rpc("tools/call", {"name": "sw_grant_service",
                         "arguments": {"service": "gear-generator", "effects": "modifies-models", "minutes": 20}},
                         deadline=monotonic() + 30)
            grant = json.loads(result["content"][0]["text"])
            require(grant.get("ok") and re.fullmatch("[0-9a-fA-F]{64}", grant.get("grant", "")),
                    "The owning shim could not grant the already connected fixture service.")
            transport.set_grant(grant["grant"])
            stream_job = stack.enter_context((args.evidence / "service.jsonl").open("x", encoding="utf-8"))
            driver = app["Run"](transport, stream_job, 240, revision)
            live_state = app["live_state"].LiveState()
            box, gears = app["fixture"]()
            pq = run_path(str(args.gear / "probe" / "csharp" / "parts_qualification.py"))

            def layout():
                plan = app["ap"].layout_part_plan(box.spec)
                layout_tools = app["live_assembly"]
                geometry = layout_tools.layout_geometry(plan)
                return driver.part(live_state, "Layout", layout_tools.layout_job(plan, app["new_request_key"]()),
                                   verify=lambda built, expect: layout_tools.layout_problems(built, expect, geometry))

            def gear(label, fixture):
                pinned = pq["load_fixture"](fixture)
                job = pq["job_for"](pinned, app["new_request_key"]())
                return driver.part(live_state, label, json.dumps(job, ensure_ascii=True))

            def diagnostic(label, ref):
                path = fixture_folder / (label + ".sldprt")
                wire = client("test_job", what="phaseEFixture", timeoutSeconds=150, deadline=monotonic() + 180,
                              args=dict(action="measureOwnedSplineSave", pid=args.pid,
                                        started=status["solidWorks"]["started"], path=str(path), feature=ref))
                if wire.get("truncated"):
                    write(args.evidence / (label + "-noncopy-inline.json"), wire)
                result = normalize_result(wire)
                write(args.evidence / (label + "-noncopy.json"), result)
                value = result.get("value") or {}
                audit_errors = value.get("auditErrors", [])
                if (result.get("error") or {}).get("message"):
                    audit_errors = [*audit_errors, result["error"]["message"]]
                comparison = compare_noncopy(value, ref)
                report["diagnosticSaves"].append(dict(label=label, documentRef=ref, destination=str(path),
                    sha256=value.get("sha256"), contentUnchanged=value.get("contentUnchanged"),
                    rawRangesUnchanged=value.get("rawRangesUnchanged"), difference=value.get("difference"),
                    saveAttempted=value.get("saveAttempted"), auditPassed=value.get("auditPassed"),
                    auditErrors=audit_errors, comparison=comparison))
                if comparison["issues"]:
                    details = ", ".join(comparison["issues"])
                    if value.get("difference"):
                        details += f" ({value['difference']})"
                    context = " / ".join(audit_errors)
                    raise RuntimeError(f"{label}: {details} after attempted non-copy SaveAs."
                                       + (f" Audit also failed: {context}." if context else ""))
                require(result.get("ok") and value.get("passed") is True and value.get("auditPassed") is True and
                        value.get("contentUnchanged") is True and value.get("rawRangesUnchanged") is True and
                        value.get("beforeRanges") and value.get("afterRanges") and path.is_file(),
                        f"{label} diagnostic did not verify. {' '.join(audit_errors)}")

            if args.mode == "baseline":
                refs = [layout(), gear("Spur", "spur_involute"), gear("Helical", "helical")]
                names = ["Layout.sldprt", "Spur.sldprt", "Helical.sldprt"]
                first_save(args, driver, client, app, status, fixture_folder, refs, names, expected_refusal=True)
            elif args.mode == "measure":
                for label, fixture in (("Spur", "spur_involute"), ("Helical", "helical")):
                    diagnostic(label, gear(label, fixture))
            else:
                first_save(args, driver, client, app, status, fixture_folder, [layout()], ["Layout.sldprt"],
                           expected_refusal=False)
                for label, design in gears.items():
                    job = app["parts"].part_build_job(app["tools"].gear_spec(design), app["new_request_key"]())
                    diagnostic(label, driver.part(live_state, label, job))
            report["inventory"] = client("sw_query", code="OpenDocuments()")
            report["health"] = client("sw_query", code="Health()")
            require(report["inventory"].get("ok") and report["health"].get("ok") and
                    all(not row["Problems"] for row in report["health"]["value"]), "Final fixture health failed.")
            report["passed"] = True
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        write(args.evidence / "summary.json", report)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("baseline", "measure", "assembly-inputs"), required=True)
    parser.add_argument("--app", type=Path, required=True, help="The private Windows app bin containing the production shim")
    parser.add_argument("--instance", required=True, help="An isolated e3saveset instance with fourteen hex digits")
    parser.add_argument("--data-root", type=Path, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--ticks", type=int, required=True, help="Exact launcher UTC start ticks")
    parser.add_argument("--revision", choices=("32.5.0", "34.0.0"), required=True)
    parser.add_argument("--gear", type=Path, required=True, help="The exact LF archive of Gear Generator 8a2558d")
    parser.add_argument("--evidence", type=Path, required=True, help="New directory under the private cohort")
    parser.add_argument("--disposable", action="store_true", required=True)
    args = parser.parse_args()
    require(os.name == "nt" and args.pid > 0 and args.ticks > 0 and
            re.fullmatch(r"e3saveset[0-9a-f]{14}", args.instance) and
            args.data_root.name == "SwAgentData-" + args.instance and
            args.app.is_absolute() and args.evidence.is_absolute() and args.data_root.is_absolute(),
            "An exact, isolated Windows save-set fixture is required.")
    qualify(args)
