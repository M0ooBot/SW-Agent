"""Independent owner receipt checks for the pinned Session A replay."""
import json
import re


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def path_key(value):
    return str(value).replace("/", "\\").casefold()


def verify(case, data, folder, reviews, report, tool, write):
    require(len(reviews) == 2, "Session A did not reach both distinct first-save reviews.")
    events = [json.loads(line) for line in (case / "session-a.jsonl").read_text(encoding="utf-8").splitlines()]
    stages = [event["stage"] for event in events if event.get("event") == "verified"]
    require(report["driverExit"] == 0 and events[-1].get("event") == "passed" and
            events[-1].get("stage") == "session A" and stages == [
                "build layout", "build P", "build W", "first-save parts", "place P", "place W",
                "place and mesh", "whole-assembly interference", "first-save assembly"],
            "The unmodified driver did not verify every Session A stage.")
    inspection = next(event for event in events if event["stage"] == "whole-assembly interference"
                      and event.get("event") == "plan")
    require(inspection["params"].get("expectNoNetChange") is True,
            "The assembly inspection did not request the guarded restoring scope.")
    plans = [
        (case, "first-save parts", ("Layout.sldprt", "P.sldprt", "W.sldprt")),
        (case / "assembly-review", "first-save assembly", ("Session-A.sldasm",)),
    ]
    for change, (directory, stage, names) in zip(reviews, plans):
        terminal = tool("sw_change", id=change)
        write(directory / "owner-sw-change.json", terminal)
        if terminal.get("fullResultPath"):
            link = data / "results" / f"{change.replace('c_', 'j_', 1)}.json"
            supplied = type(case)(terminal["fullResultPath"])
            require(supplied.resolve(strict=True) == link.resolve(strict=True) and
                    link.resolve(strict=True).parent == (data / "results").resolve(strict=True),
                    "Full result does not belong to the owner job.")
            terminal = load(link)
            write(directory / "owner-sw-change-full.json", terminal)
        durable = load(data / "changes" / f"{change}.json")
        write(directory / "terminal-ledger.json", durable)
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
        descriptions = [tool("sw_describe_document", target=ref) for ref in refs]
        write(directory / "retained-document-readback.json", descriptions)
        for row, doc, ref, name in zip(files, descriptions, refs, names):
            destination = folder / name
            native_hash = row.get("nativeSha256") or ""
            require(row.get("status") == "saved" and row.get("verified") is True and
                    re.fullmatch(r"[a-fA-F0-9]{64}", native_hash) and row.get("savedVerificationCopy") and
                    row["previousDocumentRef"] == doc["documentRef"] == ref and
                    row["document"]["documentRef"] == ref and doc.get("visible") is True and
                    path_key(row["destination"]) == path_key(row["document"]["path"]) ==
                    path_key(doc["path"]) == path_key(destination) and destination.is_file(),
                    f"The worker did not verify native file and document identity for {name}.")
    health = tool("sw_query", code="Health().Where(d => d.Problems.Count > 0).ToArray()")
    write(case / "retained-health.json", health)
    require(health.get("ok") and health.get("value") == [], "The retained documents reported health problems.")
