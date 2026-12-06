"""Independent owner receipt checks for the pinned Session A replay."""
import base64
import binascii
import json
import re
from stat import FILE_ATTRIBUTE_REPARSE_POINT, S_ISDIR, S_ISREG


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def require_native_metadata(path, kind):
    observed = path.lstat()
    require(kind(observed.st_mode) and not getattr(observed, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT,
            f"The declared Session A path is redirected or has the wrong type: {path}")
    return observed


def path_key(value):
    return str(value).replace("/", "\\").casefold()


WRITE_STAGES = {
    "first-save parts": ("runSnippet", "first-native-save-set", None),
    "place P": ("runExtensionJob", "isolated-assembly-creation", "assembly.build"),
    "place W": ("runExtensionJob", "live-assembly-edit", "assembly.edit"),
    "mesh P and W": ("runExtensionJob", "live-assembly-edit", "assembly.edit"),
    "whole-assembly interference": ("runExtensionJob", "live-assembly-edit", "assembly.edit"),
    "first-save assembly": ("runSnippet", "first-native-save-set", None),
}
READ_STAGES = {
    "describe for W": "describeDocument",
    "describe before mesh": "describeDocument",
    "read before mesh": "runExtensionJob",
    "describe after mesh": "describeDocument",
    "read after mesh": "runExtensionJob",
    "describe for interference": "describeDocument",
    "describe before assembly save": "describeDocument",
    "describe saved assembly": "describeDocument",
    "read saved assembly dependencies": "runQuery",
    "read saved assembly": "runExtensionJob",
    "health": "runQuery",
}


def receipts(events, label, operation, directory, write):
    requests = [event for event in events if event["event"] == "request"]
    done = [event for event in events if event["event"] in ("receipt", "settled")
            and event["receipt"]["state"] == "done"]
    require(len(requests) == len(done) == 1, f"Missing or duplicate terminal driver receipt for {label}.")
    wire = done[0]["receipt"]
    require(wire["requestKey"] == requests[0]["requestKey"] and wire["client"] == "gear-generator" and
            wire["operation"] == operation and wire["ok"] is True and wire["outcome"]["ok"] is True,
            f"Wrong operation, owner, request key or outcome for {label}.")
    write(directory / "driver-stage.json", events)
    return wire


def read_owner_receipt(data, directory, wire, manifest, observed_ticks, tool, write):
    change = wire["changeId"]
    require(re.fullmatch(r"c_[A-Z0-9]{26}", change), "Unrecognized change identity.")
    record = data / "changes" / f"{change}.json"
    require(record.resolve(strict=True) == record, "Redirected durable change ledger.")
    durable = load(record)
    write(directory / "terminal-ledger.json", durable)
    public = tool("sw_change", id=change)
    write(directory / "owner-sw-change.json", public)
    service = durable["owner"]["service"]
    durable_report = durable["report"]
    states = [row["stage"] for row in durable["stages"]]
    expected_session = durable["owner"]["sessionId"]
    jobs = {row["changeStage"]: row for row in durable["queueJobs"]}
    require(all(jobs[step]["workerDispatched"] is True and jobs[step]["outcome"] == "succeeded"
                for step in ("preflight", "act")), f"Worker queue did not verify both phases for {change}.")
    require(durable["id"] == change and durable["outcome"] == "success" and
            durable["instance"]["pid"] == manifest["cadPid"] and
            observed_ticks(durable["instance"]["started"]) == int(manifest["cadTicks"]) and
            durable["request"]["revision"] == manifest["revision"] and
            durable["owner"]["serviceJobId"] == service["bridgeJobId"] == wire["id"] and
            service["initiatingSessionId"] == expected_session and service["sessionOwned"] is True and
            service["clientName"] == wire["client"] and
            states[0] == "queued" and "acting" in states and "verifying" in states and states[-1] == "done",
            f"Durable owner, attachment, operation lifecycle or completion mismatch for {change}.")
    require(not public.get("pending") and public["changeId"] == change,
            f"The same owning shim did not replay {change}.")
    terminal = public
    if public.get("fullResultPath"):
        link = data / "results" / f"{change.replace('c_', 'j_', 1)}.json"
        supplied = type(data)(public["fullResultPath"])
        require(re.fullmatch(r"j_[A-Z0-9]{26}", wire["id"]) and
                link.name == f"{wire['id']}.json" and supplied.resolve(strict=True) == link and
                link.resolve(strict=True) == link and public["fullResultPath"] == durable_report["fullResultPath"],
                "Full result does not belong to the owner job.")
        terminal = load(link)
        write(directory / "owner-sw-change-full.json", terminal)

    approval = durable["approval"]
    common = {"changeId": change, "planHash": approval["planHash"], "stage": "verified",
              "revision": manifest["revision"], "outcome": "success", "actDispatched": True,
              "ok": True, "writeContract": "agent-v1", "recoveryPolicy": "agent-managed",
              "route": approval["plan"]["route"]}
    for source in (wire["outcome"], durable_report, public, terminal):
        require(all(source.get(key) == value for key, value in common.items()),
                f"Terminal driver, durable and owner results disagree for {change}.")
    for source in (wire["outcome"], durable_report, public):
        require(("addedEquations" in source) == ("addedEquations" in terminal) and
                json.dumps(source.get("addedEquations"), sort_keys=True) ==
                json.dumps(terminal.get("addedEquations"), sort_keys=True),
                f"Additive equation proof disagrees for {change}.")
    for key in ("document", "result", "files", "jobHash", "created", "removed", "changed", "moved", "dirtyComponents"):
        require(wire["outcome"].get(key) == terminal.get(key), f"Owner replay differs for {change}: {key}.")
    require(re.fullmatch(r"[a-fA-F0-9]{64}", approval["planHash"]) and
            approval["changeId"] == change and approval["ownerSessionId"] == expected_session,
            f"The plan names a different change or owner: {change}.")
    return terminal, durable, states


def check_added_equations(label, job, terminal):
    if label != "place W":
        require("addedEquations" not in terminal, f"Unexpected additive equation proof for {label}.")
        return
    expected = [
        ("AddGlobal", "W Face Z", "5", True),
        ("LinkDimension", "D1@W along S2", '"W Face Z"', False),
    ]
    ops = job["plan"]["ops"]
    equations = [(op["op"], op["name"] if op["op"] == "AddGlobal" else op["dimension"],
                  op["expression"], op["op"] == "AddGlobal")
                 for op in ops if op["op"] in ("AddGlobal", "LinkDimension")]
    require(equations == expected and
            all(not op.get("radian_expression") for op in ops if op["op"] in ("AddGlobal", "LinkDimension")) and
            sum(op["op"] == "Mate" and op["name"] == "W along S2" and op["kind"] == "point distance"
                for op in ops) == 1,
            "The approved Place W plan did not request the exact local global and mate link.")
    added = terminal.get("addedEquations")
    require(terminal["changed"]["equations"] is True and isinstance(added, list) and len(added) == len(expected),
            "Place W did not return both independently verified additive equation rows.")
    for row, (_, name, expression, is_global) in zip(added, expected, strict=True):
        require(isinstance(row, dict) and set(row) == {"text", "global"} and
                row["global"] is is_global and isinstance(row["text"], str) and
                not any(ord(char) < 32 or ord(char) == 127 for char in row["text"]),
                "A Place W proof row does not match the native equation receipt contract.")
        lhs, assignment, rhs = row["text"].partition("=")
        require(assignment == "=" and lhs.strip() == f'"{name}"' and rhs.strip() == expression,
                "A Place W proof row differs from the planned native equation.")
    created = terminal["created"]["mates"]
    mates = [mate for mate in created if mate["name"].casefold() == "w along s2"]
    require(len(mates) == 1 and mates[0]["name"] == "W along S2" and mates[0]["type"] == "MateDistanceDim",
            "The verified equation does not bind exactly one newly created W distance mate.")
    identity = mates[0]["identity"]
    prefix = f"assembly-object:{terminal['document']['documentRef']}:mate:"
    require(isinstance(identity, str) and len(identity) <= 8192 and identity.startswith(prefix) and
            sum(mate["identity"] == identity for mate in created) == 1,
            "The new W distance mate does not have one scoped native identity.")
    token = identity.removeprefix(prefix)
    try:
        native = base64.b64decode(token, validate=True)
    except (binascii.Error, ValueError):
        native = b""
    require(native and base64.b64encode(native).decode("ascii") == token,
            "The new W distance mate native identity does not have a canonical persistent token.")

def check_write(label, wire, durable, states, terminal, assembly, folder, plan_events):
    operation, route, entry = WRITE_STAGES[label]
    approved = durable["approval"]["plan"]
    request = approved["request"]
    original = durable["request"]["original"]
    require(approved["route"] == route and durable["tool"] == "sw_run_snippet" and
            request["targets"] == original.get("targets", []) and
            request["effect"] == original["effects"] and request["params"] == original.get("params", {}),
            f"Durable write scope differs from the reviewed plan for {label}.")
    needs_review = operation == "runSnippet"
    require(approved["requiresApproval"] is needs_review and ("confirming" in states) is needs_review,
            f"Unexpected review policy or lifecycle for {label}.")
    if needs_review:
        check_added_equations(label, None, terminal)
        require(request["effect"] == "writes-new-files" and path_key(request["outputFolder"]) == path_key(folder),
                f"Wrong first-save scope for {label}.")
        return
    extension = durable["request"]["extension"]
    require(extension["id"] == "gear-generator-m2-dev" and extension["entry"] == entry and
            extension["jobHash"] == terminal["jobHash"] and request["effect"] == "edits-open-document" and
            terminal["document"]["documentRef"] == assembly,
            f"Wrong extension, target document or job identity for {label}.")
    gear_paths = [path_key(folder / name) for name in ("Layout.sldprt", "P.sldprt", "W.sldprt")]
    targets = [path_key(path) for path in request["targets"]]
    if label == "place P":
        require(request["newDocument"] == "assembly" and targets == gear_paths[:2], "Wrong isolated assembly inputs.")
    else:
        wanted = [assembly, gear_paths[2]] if label == "place W" else [assembly]
        require(request["newDocument"] is None and targets == wanted, f"Wrong protected assembly targets for {label}.")
    require(len(plan_events) == 1 and plan_events[0]["job"]["requestKey"] == wire["requestKey"] and
            plan_events[0]["job"] == durable["approval"]["extension"]["job"] and
            plan_events[0]["params"] == request["params"],
            f"Durable plan differs from the original driver event for {label}.")
    check_added_equations(label, plan_events[0]["job"], terminal)
    if label == "whole-assembly interference":
        require(request["params"].get("expectNoNetChange") is True and
                terminal.get("created") == terminal.get("removed") == {"components": [], "mates": []} and
                terminal.get("moved") == [] and terminal.get("dirtyComponents") == [] and
                terminal["changed"]["equations"] is False,
                "The whole-assembly edit did not prove restoration.")
    elif label in ("place W", "mesh P and W"):
        require(request["params"].get("preserveExisting") is True, f"Missing protection for {label}.")


def archive_failure(case, data, tool, write):
    evidence = case / "session-a.jsonl"
    if not evidence.is_file():
        return
    events = []
    for line in evidence.read_text(encoding="utf-8").splitlines():
        try:
            events.append(json.loads(line))
        except json.JSONDecodeError:
            break
    root = case / "stage-receipts"
    root.mkdir(exist_ok=True)
    for label in WRITE_STAGES:
        stage = [event for event in events if event["stage"] == label]
        if not stage:
            continue
        directory = root / label.replace(" ", "-")
        directory.mkdir(exist_ok=True)
        write(directory / "driver-stage.json", stage)
        for event in reversed(stage):
            change = event.get("receipt", {}).get("changeId") or ""
            if re.fullmatch(r"c_[A-Z0-9]{26}", change):
                ledger = data / "changes" / f"{change}.json"
                if ledger.is_file() and ledger.resolve(strict=True) == ledger:
                    write(directory / "terminal-ledger.json", load(ledger))
                if not (directory / "owner-sw-change.json").exists():
                    write(directory / "owner-sw-change.json", tool("sw_change", id=change))
                break


def check_read(label, operation, wire, assembly, folder, revision):
    require(not wire.get("changeId"), f"Unexpected mutation for {label}.")
    outcome = wire["outcome"]
    check_added_equations(label, None, outcome)
    if operation == "describeDocument":
        require(outcome["documentRef"] == assembly and outcome["visible"] is True,
                f"The description did not resolve the driver assembly for {label}.")
    elif operation == "runExtensionJob":
        value = outcome.get("value")
        require(isinstance(value, dict) and value.get("job") == "assembly.read" and
                value.get("requestKey") == wire["requestKey"] and value.get("solidworks", {}).get("revision") == revision,
                f"The extension read did not identify its request and revision for {label}.")
    elif label == "read saved assembly dependencies":
        observed = sorted(path_key(path) for path in outcome["value"])
        expected = sorted(path_key(folder / name) for name in ("Layout.sldprt", "P.sldprt", "W.sldprt"))
        require(observed == expected, "Saved assembly dependency scope changed.")
    else:
        require(outcome["value"] == [], "The driver's health query reported document problems.")

def verify(case, data, folder, reviews, report, manifest, observed_ticks, tool, write):
    require(len(reviews) == 2, "Session A did not reach both distinct first-save reviews.")
    events = [json.loads(line) for line in (case / "session-a.jsonl").read_text(encoding="utf-8").splitlines()]
    stages = [event["stage"] for event in events if event.get("event") == "verified"]
    require(report["driverExit"] == 0 and events[-1].get("event") == "passed" and
            events[-1].get("stage") == "session A" and stages == [
                "build layout", "build P", "build W", "first-save parts", "place P", "place W",
                "place and mesh", "whole-assembly interference", "first-save assembly"],
            "The unmodified driver did not verify every Session A stage.")
    assembly = events[-1]["documentRef"]
    require(re.fullmatch(r"document:[a-f0-9]{32}", assembly), "The driver did not identify its assembly.")
    worker = load(case / "status.json")["writeCapabilities"]["workerGeneration"]
    receipt_root = case / "stage-receipts"
    receipt_root.mkdir()
    records = {}
    sessions = set()
    operations = READ_STAGES | {label: spec[0] for label, spec in WRITE_STAGES.items()}
    for label, operation in operations.items():
        directory = receipt_root / label.replace(" ", "-")
        directory.mkdir()
        selected = [event for event in events if event["stage"] == label and "event" in event]
        wire = receipts(selected, label, operation, directory, write)
        require(wire.get("sessionLabel"), f"Missing service owner label for {label}.")
        sessions.add(wire["sessionLabel"])
        if label not in WRITE_STAGES:
            check_read(label, operation, wire, assembly, folder, manifest["revision"])
            continue
        terminal, durable, states = read_owner_receipt(data, directory, wire, manifest, observed_ticks, tool, write)
        require(durable["approval"]["plan"]["request"]["workerGeneration"] == worker,
                f"Wrong worker generation for {label}.")
        check_write(label, wire, durable, states, terminal, assembly, folder,
                    [event for event in selected if event["event"] == "plan"])
        records[label] = (wire["changeId"], terminal, durable)
    require(len(sessions) == 1 and len({row[0] for row in records.values()}) == len(WRITE_STAGES),
            "The pinned replay mixed service sessions or reused a write identity.")
    verified_changes = {event["stage"]: event.get("changeId") for event in events if event.get("event") == "verified"}
    for label, (change, _, _) in records.items():
        verified_label = "place and mesh" if label == "mesh P and W" else label
        require(verified_changes[verified_label] == change, f"The driver's native judgement names a different {label} change.")
    plans = [
        (case, "first-save parts", ("Layout.sldprt", "P.sldprt", "W.sldprt")),
        (case / "assembly-review", "first-save assembly", ("Session-A.sldasm",)),
    ]
    require_native_metadata(folder, S_ISDIR)
    for change, (directory, stage, names) in zip(reviews, plans, strict=True):
        stage_change, terminal, durable = records[stage]
        require(stage_change == change, "The tray reviewed a different change from the driver.")
        approved = load(directory / "pre-approval.json")["approval"]
        rows = approved["plan"]["evidence"]["saveSet"]["targets"]
        refs = [row["target"] for row in rows]
        driver_change = next(event for event in events if event["stage"] == stage and event.get("event") == "verified")
        files = terminal.get("files", [])
        require(terminal.get("changeId") == driver_change.get("changeId") == change and
                terminal.get("planHash") == approved["planHash"] == durable["approval"]["planHash"] and
                terminal.get("route") == "first-native-save-set" and terminal.get("outcome") == "success" and
                terminal.get("ok") is True and len(files) == len(refs) == len(names),
                f"The owner, approval, and driver receipts disagree for {stage}.")
        if stage == "first-save assembly":
            require(refs == [assembly], "The second review did not bind the driver assembly.")
        progress = load(data / "backups" / change / "agent-first-save-set.json")
        write(directory / "durable-worker-save-progress.json", progress)
        progress_rows = progress["files"]
        require(progress["changeId"] == change and progress["planHash"] == terminal["planHash"] and
                len(progress_rows) == len(files) and all(
                    all(first[key] == final[key] for key in ("previousDocumentRef", "destination", "nativeFile",
                                                            "checkpointCopy", "verified"))
                    for first, final in zip(progress_rows, files, strict=True)),
                f"The worker publication and terminal receipt chose different file identities for {stage}.")
        descriptions = [tool("sw_describe_document", target=ref) for ref in refs]
        write(directory / "retained-document-readback.json", descriptions)
        for row, doc, ref, name in zip(files, descriptions, refs, names):
            destination = folder / name
            native_hash = row.get("nativeSha256") or ""
            native = row["nativeFile"]
            observed = require_native_metadata(destination, S_ISREG)
            require(row.get("status") == "saved" and row.get("verified") is True and
                    re.fullmatch(r"[a-fA-F0-9]{64}", native_hash) and row.get("savedVerificationCopy") and
                    native["length"] == observed.st_size > 0 and native["sha256"].casefold() == native_hash.casefold() and
                    set(native["identity"]) == {"volume", "low", "high"} and
                    all(type(value) is int and value >= 0 for value in native["identity"].values()) and
                    row["previousDocumentRef"] == doc["documentRef"] == ref and
                    row["document"]["documentRef"] == ref and doc.get("visible") is True and
                    path_key(row["destination"]) == path_key(row["document"]["path"]) ==
                    path_key(doc["path"]) == path_key(destination),
                    f"The worker did not verify native file and document identity for {name}.")
    health = tool("sw_query", code="Health().Where(d => d.Problems.Count > 0).ToArray()")
    write(case / "retained-health.json", health)
    require(health.get("ok") and health.get("value") == [], "The retained documents reported health problems.")
