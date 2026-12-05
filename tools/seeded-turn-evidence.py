"""Validate the seeded native turn journal before granting either successful disposition."""
from hashlib import sha256
import json
import math
from pathlib import Path, PureWindowsPath
import re
import struct

MUTATIONS = (
    "ordinaryRebuild", "topOnlyRebuild", "addTemporaryDrive", "solveTemporaryDrive",
    "setTurnAngle", "solveTurnAngle", "setOriginalAngle", "solveOriginalAngle",
    "deleteTemporaryDrive", "solveAfterRemoval", "fullDepthRebuild",
)
DEBUG_TEST_JOB_CEILING_SECONDS = 3600
POPULATE_SECONDS = 300
TURN_MAX_SECONDS = 4 * POPULATE_SECONDS
TURN_FRAME_SECONDS = 30
TURN_CLOSE_SECONDS = 90
FIXTURE_REPLY_SECONDS = 20
TURN_OBSERVER_GRACE_SECONDS = 10
# A turn runs in a new cohort; the preceding population proof is sealed in its own launcher receipt.
TURN_COHORT_SECONDS = (POPULATE_SECONDS + FIXTURE_REPLY_SECONDS + TURN_MAX_SECONDS + FIXTURE_REPLY_SECONDS +
                       TURN_OBSERVER_GRACE_SECONDS +
                       4 * (TURN_FRAME_SECONDS + FIXTURE_REPLY_SECONDS + TURN_OBSERVER_GRACE_SECONDS) + TURN_CLOSE_SECONDS +
                       FIXTURE_REPLY_SECONDS + 30 + 6 * 95)


POPULATION_BOUNDARIES = (
    "beforePlacement", "placed fixture occurrences", "before top-only rebuild", "after top-only rebuild",
    "afterSave", "afterCloseBeforeReopen", "afterReopen", "beforePublicEdit",
)
POPULATION_PREPARE = "preparePopulatedSeededAssembly"


def plan_turn_budget(*population_progress, rebuild_only=False):
    require(population_progress, "The qualified population has no protected-read timing receipt.")
    samples = []
    for progress in population_progress:
        require(type(progress) is dict, "The qualified population has no protected-read timing receipt.")
        timings = progress.get("protectedBoundaryMs")
        last = progress.get("lastRecord")
        elapsed = last.get("elapsedMs") if type(last) is dict else None
        require(type(elapsed) is int and 0 <= elapsed <= POPULATE_SECONDS * 1000 and
                last.get("stage") == POPULATION_PREPARE and last.get("state") == "returned" and
                not progress.get("partialTail") and not progress.get("error") and
                type(timings) is dict and tuple(timings) == POPULATION_BOUNDARIES and
                all(type(ms) is int and 0 <= ms <= elapsed for ms in timings.values()) and
                sum(timings.values()) <= elapsed,
                "The qualified population has incomplete or malformed protected-read timings; rerun the populated cohort.")
        samples.extend(timings.values())
    boundaries = 3 if rebuild_only else 2 * len(MUTATIONS) + 2
    # Allow extra Exact evidence and native graph/mutation time over the slowest complete boundary.
    seconds = max(120, math.ceil(max(samples) * boundaries * 1.5 / 1000) + 60)
    require(seconds <= min(TURN_MAX_SECONDS, DEBUG_TEST_JOB_CEILING_SECONDS),
            "The measured protected reads do not fit the bounded diagnostic turn window.")
    cohort = TURN_COHORT_SECONDS - (TURN_MAX_SECONDS - seconds) if rebuild_only else TURN_COHORT_SECONDS
    return {"turnSeconds": seconds, "wholeCohortSeconds": cohort,
            "protectedBoundaries": boundaries, "maxMeasuredBoundaryMs": max(samples)}


GRAPHS = ("baseline", *[stage for stage in MUTATIONS if not stage.startswith(("set", "delete"))])
GEARS = {"Layout.sldprt", "P.sldprt", "W.sldprt"}
RANGE_KEY = ("sketch", "featureId", "segmentId0", "segmentId1", "range")
BITS = ("startBits", "endBits")


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def leaf(path):
    return PureWindowsPath(path.replace("/", "\\")).name


def portable_graph(graph):
    occurrences = []
    for occurrence in graph["occurrences"]:
        occurrences.append({key: occurrence[key] for key in (
            "name", "configuration", "suppression", "fixed", "virtual", "transform", "documentDirty")
        } | {"file": leaf(occurrence["path"])})
    mates = []
    for mate in graph["mates"]:
        portable = {key: value for key, value in mate.items() if key not in {"identity", "endpoints"}}
        portable["endpoints"] = [{key: endpoint[key] for key in ("component", "type", "portableEntity")}
                                 for endpoint in mate["endpoints"]]
        require(all(endpoint["portableEntity"] for endpoint in portable["endpoints"]), "Missing portable mate endpoint.")
        mates.append(portable)
    return sorted(occurrences, key=lambda row: row["name"]), sorted(mates, key=lambda row: row["name"]), graph["context"]


def compare_population(prior, current):
    def evidence(preparation):
        population = preparation["population"]
        require(population["cleanReopenVerified"] is True, "Population did not verify after clean native reopening.")
        parts = sorted((leaf(path), row["configuration"], row["exactContentSha256"], row["rawRanges"])
                       for path, row in population["partMeasurements"]["beforePublicEdit"].items())
        originals = sorted((row["path"], row["state"]["sha256"], row["state"]["length"])
                           for row in preparation["originals"])
        return portable_graph(population), parts, originals

    require(evidence(prior) == evidence(current), "Qualified and current portable geometry or original sources differ.")


def graph_view(snapshot):
    return {"occurrences": snapshot["components"], "mates": snapshot["mates"],
            "context": {key: snapshot[key] for key in
                        ("configuration", "configurations", "equations", "equationSettings", "features", "properties")}}


def raw_key(row):
    return tuple(row[field] for field in RANGE_KEY)


def raw_bits(row, with_numbers=False):
    value = tuple(row[key] for key in BITS)
    require(all(re.fullmatch("[0-9A-F]{16}", bits) for bits in value), "Invalid raw endpoint bits.")
    if with_numbers:
        for endpoint, bits in zip(("start", "end"), value):
            number = struct.unpack(">d", bytes.fromhex(bits))[0]
            saved = row[endpoint]
            if math.isfinite(number):
                require(isinstance(saved, (int, float)) and not isinstance(saved, bool) and
                        struct.pack(">d", saved) == bytes.fromhex(bits), "Numeric endpoint differs from native bits.")
            else:
                require(saved == ("NaN" if math.isnan(number) else "Infinity" if number > 0 else "-Infinity"),
                        "Non-finite endpoint differs from native bits.")
    return value


def validate_rebuild_study(journal, *, instance, revision, pid, ticks, qualification, prepared, measurement):
    data = Path(journal).read_bytes()
    require(len(data) <= 128 * 1024 * 1024 and data.endswith(b"\n"), "Incomplete or oversized study journal.")
    records = [json.loads(line, parse_int=lambda token: -0.0 if token == "-0" else int(token)) for line in data.splitlines()]
    require(records and records[0] == {"kind": "opened", "data": {
        "revision": revision, "instance": instance, "parent": prepared["assembly"],
        "qualifiedPopulationSha256": qualification, "cadPid": pid, "cadStartTicks": str(ticks),
    }}, "The study belongs to another generation or qualification.")
    disposition = measurement.get("rebuildStudyDisposition")
    require(disposition in {"no-change", "observed-drift"} and measurement.get("verified") is False and
            records[-1]["kind"] == "terminal" and
            records[-1]["data"]["disposition"] == "rebuild-study-" + disposition,
            "The study has no matching terminal disposition.")
    boundary = "fullDepthRebuildOnly"
    phases = ("baseline", boundary + "Before", boundary)
    expected = prepared["population"]["partMeasurements"]["beforePublicEdit"]
    inventory = {row["path"]: row["live"] for row in prepared["scratch"]}
    require({leaf(path) for path in expected} == GEARS and set(expected) == set(inventory) - {prepared["assembly"]},
            "Wrong study input inventory.")
    events = [(row["kind"], row["data"]) for row in records[1:-1]]
    cursor = 0
    durable_parts = {}
    durable_ranges = {}
    drift = []
    before_graph = after_graph = None
    final_inventory = None
    native_steps = []
    study = False
    status = None
    for kind, item in events:
        if kind == "study":
            require(not study and cursor == 0 and item == {"arm": "direct-full-depth-rebuild", "schema": 1},
                    "Unexpected rebuild study arm or schema.")
            study = True
        elif kind == "status":
            status = item
        elif kind in {"range", "part", "partBoundary", "partBoundaryFailed"}:
            require(study and cursor < 3 and item["boundary"] == phases[cursor], "Out-of-order study Exact/raw evidence.")
            require((cursor < 2 and not native_steps) or (cursor == 2 and native_steps == ["pending", "call", "returned"]),
                    "Protected evidence was sampled on the wrong side of the native rebuild.")
            if kind == "range":
                part_path = item["path"]
                require(part_path in expected and part_path not in durable_parts and
                        item["document"] == expected[part_path]["document"] and
                        item["configuration"] == expected[part_path]["configuration"],
                        "A native endpoint lost its part identity.")
                durable_ranges.setdefault(part_path, []).append((raw_key(item["range"]), raw_bits(item["range"])))
            elif kind == "part":
                part_path = item["path"]
                require(part_path in expected and part_path not in durable_parts, "Duplicate or foreign part sample.")
                durable_parts[part_path] = item["part"]
            elif kind == "partBoundaryFailed":
                require(cursor == 2 and disposition == "observed-drift" and item["error"] ==
                        "Native raw range drift was observed at 'fullDepthRebuildOnly'.",
                        "Exact sampling failed without a completed raw drift observation.")
            else:
                require(item["rows"] == durable_parts and set(durable_parts) == set(expected),
                        "The sampled phase does not contain all exact protected inputs.")
                for path, row in durable_parts.items():
                    prior = expected[path]
                    digest = sha256(row["exactContent"].encode()).hexdigest()
                    expected_ranges = [(raw_key(raw), raw_bits(raw)) for raw in prior["rawRanges"]]
                    observed = [(raw_key(raw), raw_bits(raw, with_numbers=True)) for raw in row["rawRanges"]]
                    callbacks = durable_ranges.get(path, [])
                    require(all(len({key for key, _ in rows}) == len(rows)
                                for rows in (expected_ranges, observed, callbacks)),
                            "The paired raw range inventory has duplicate native identities.")
                    before, after = dict(expected_ranges), dict(observed)
                    # Raw callbacks follow native traversal. Completed part rows sort the same keys.
                    require(not row.get("exactReadError") and row["document"] == prior["document"] and
                            row["configuration"] == prior["configuration"] and digest == row["exactContentSha256"].lower() and
                            after == dict(callbacks) and
                            tuple(after) == tuple(before) and row["rawRangeInventoryMatches"] is True and
                            (leaf(path) == "Layout.sldprt" or before),
                            "The paired raw range inventory or Exact record is incomplete.")
                    changes = {key for key in before if before[key] != after[key]}
                    require(row["exactContentMatches"] is (digest == prior["exactContentSha256"].lower()),
                            "Recorded Exact flag disagrees with the protected content.")
                    detailed = row.get("rawRangeDifferences", [])
                    require(len(detailed) == len(changes) and {raw_key(pair["before"]) for pair in detailed} == changes,
                            "The native drift witness is missing or inconsistent.")
                    for pair in detailed:
                        key = raw_key(pair["before"])
                        require(raw_key(pair["after"]) == key and raw_bits(pair["before"]) == before[key] and
                                raw_bits(pair["after"]) == after[key], "Drift witness differs from the paired raw samples.")
                        drift.append({"path": path, **pair})
                    if cursor < 2 or disposition == "no-change":
                        require(not changes and row["exactContentMatches"], "Unexpected pre-call or no-change Exact/raw result.")
                cursor += 1
                durable_parts.clear()
                durable_ranges.clear()
        elif kind == "assembly":
            if item["boundary"] == "baseline":
                require(before_graph is None and cursor == 1, "Unexpected baseline assembly graph.")
                before_graph = item["graph"]
            else:
                require(disposition == "no-change" and item["boundary"] == boundary and after_graph is None and cursor == 3,
                        "Unexpected post-rebuild assembly graph.")
                after_graph = item["graph"]
        elif kind == "timingReserve":
            require(item["boundary"] == boundary and cursor == 2 and not native_steps and item["observationsLeft"] == 1 and
                    all(type(item[key]) in (int, float) and math.isfinite(item[key]) for key in
                        ("remainingMs", "minimumMs", "slowestObservationMs")) and
                    item["slowestObservationMs"] >= 0 and
                    math.isclose(item["minimumMs"], max(1000, 1.5 * item["slowestObservationMs"]) + 15000, abs_tol=0.001) and
                    item["minimumMs"] <= item["remainingMs"] <= 1000 * TURN_MAX_SECONDS,
                    "The rebuild was not covered by the bounded observation time.")
            native_steps.append("reserved")
        elif kind in {"mutationPending", "rebuildCall", "mutationReturned"}:
            require(cursor == 2 and item["boundary"] == boundary and before_graph is not None,
                    "Unexpected native mutation in rebuild-only study.")
            if kind == "mutationPending":
                require(native_steps == ["reserved"], "The sole native rebuild did not have one reservation.")
                native_steps[:] = ["pending"]
            elif kind == "rebuildCall":
                require(native_steps == ["pending"] and item["topOnly"] is False and item["returned"] is True and
                        type(item["elapsedMs"]) in (float, int) and math.isfinite(item["elapsedMs"]) and item["elapsedMs"] >= 0,
                        "The native call did not verify as exactly one successful full-depth rebuild.")
                native_steps.append("call")
            else:
                require(native_steps == ["pending", "call"], "Unverified native call return.")
                native_steps.append("returned")
        elif kind == "finalNativeInventory":
            require(cursor == 3 and after_graph is not None and final_inventory is None, "Invalid final native inventory.")
            final_inventory = item
        else:
            raise ValueError(f"Unexpected record in the rebuild-only study: {kind}.")

    require(cursor == 3 and native_steps == ["pending", "call", "returned"] and before_graph is not None and
            portable_graph(graph_view(before_graph)) == portable_graph(prepared["population"]) and
            status is not None and all(status.get(key) == measurement.get(key) for key in
                                      ("rebuildStudyDisposition", "preserveLiveForOperator", "observedRawRangeDrift", "diskVerified")) and
            status.get("verified") is False and status["qualifiedPopulationSha256"] == qualification,
            "Study records do not bind a complete measured call and baseline.")
    terminal = records[-1]["data"]
    retain = measurement.get("preserveLiveForOperator")
    if disposition == "observed-drift":
        require(drift and retain is True and status["observedRawRangeDrift"] is True and not status.get("diskVerified") and
                terminal["failedStage"] == boundary and after_graph is None and final_inventory is None,
                "Raw drift was not immediately retained or is unsupported by paired evidence.")
    else:
        require(not drift and status["diskVerified"] is True and after_graph is not None and final_inventory is not None and
                terminal["qualifiedPopulationSha256"] == qualification and terminal["preserveLiveForOperator"] is retain,
                "Missing no-change graph, disk or disposition evidence.")
        def without_save_flags(snapshot):
            return {**snapshot, "components": [dict(row, documentDirty=None) for row in snapshot["components"]]}
        require(without_save_flags(before_graph) == without_save_flags(after_graph),
                "The rebuild changed native assembly structure, dependencies or poses.")
        actual = {row["path"]: row for row in final_inventory}
        require(len(actual) == len(final_inventory) == 4 and set(actual) == set(inventory) and
                all(all(row[key] == inventory[path][key] for key in ("document", "configuration", "visible", "readOnly")) and
                    row["active"] is (path == prepared["assembly"]) and type(row["dirty"]) is bool
                    for path, row in actual.items()) and retain is any(row["dirty"] for row in actual.values()),
                "Final dirty/scratch inventory differs from the study disposition.")
    return {"verified": True, "disposition": disposition, "sha256": sha256(data).hexdigest().upper(),
            "nativeRebuildElapsedMs": next(item["elapsedMs"] for kind, item in events if kind == "rebuildCall"),
            "pairedBoundaries": list(phases), "rawDifferences": drift, "nativeFinalInventory": final_inventory}


def validate_journal(journal, *, instance, revision, pid, ticks, qualification, prepared, parent_dirty, canonical_exact=False, dirty_children=None):
    data = Path(journal).read_bytes()
    require(len(data) <= 128 * 1024 * 1024 and data.endswith(b"\n"), "Incomplete or oversized turn journal.")
    records = [json.loads(line, parse_int=lambda token: -0.0 if token == "-0" else int(token)) for line in data.splitlines()]
    require(len(records) >= 2 and records[0]["kind"] == "opened" and records[-1]["kind"] == "terminal",
            "The turn journal has no complete begin and terminal attestation.")
    require(records[0]["data"] == {
        "revision": revision, "instance": instance, "parent": prepared["assembly"],
        "qualifiedPopulationSha256": qualification, "cadPid": pid, "cadStartTicks": str(ticks),
    }, "Turn journal belongs to another generation or qualification.")
    expected_parts = prepared["population"]["partMeasurements"]["beforePublicEdit"]
    require({leaf(path) for path in expected_parts} == GEARS, "The protected part inventory differs.")
    require(dirty_children is None or (type(dirty_children) is list and
            all(isinstance(path, str) for path in dirty_children)), "Invalid protected scratch save-flag evidence.")
    qualified_dirty = set() if dirty_children is None else set(dirty_children)
    require(dirty_children is None or (len(dirty_children) == len(qualified_dirty) and qualified_dirty <= set(expected_parts)),
            "Save flags must name only distinct protected scratch parts.")
    dirty_leaves = {leaf(path) for path in qualified_dirty}
    expected_disposition = ("restored-dirty-scratch" if qualified_dirty else
                            "restored-dirty-parent" if parent_dirty else "restored-clean-parent")
    terminal = {"disposition": expected_disposition, "qualifiedPopulationSha256": qualification,
                "parentDirty": parent_dirty, "nativeInventoryCount": 4}
    if dirty_children is not None:
        terminal["dirtyChildren"] = dirty_children
    require(records[-1]["data"] == terminal, "The journal does not attest the reported terminal disposition.")
    expected_inventory = {row["path"]: row["live"] for row in prepared["scratch"]}
    require(len(expected_inventory) == 4 and set(expected_parts) == set(expected_inventory) - {prepared["assembly"]},
            "The expected inventory does not bind the scratch document identities.")
    expected_sequence = [("partBoundary", "baseline")]
    for stage in MUTATIONS:
        expected_sequence.extend((("partBoundary", stage + "Before"), ("mutationPending", stage),
                                  ("mutationReturned", stage), ("partBoundary", stage)))
    expected_sequence.append(("partBoundary", "fullDepthFinal"))
    observed_sequence = []
    graphs = {}
    part_rows = {}
    ranges = {}
    final_inventory = None
    drive_records = []
    reserves = []
    status = None
    raw_drift = False
    boundary_names = {boundary for kind, boundary in expected_sequence if kind == "partBoundary"}
    for record in records[1:-1]:
        kind, item = record["kind"], record["data"]
        if kind in {"part", "range", "partBoundary"}:
            boundary = item["boundary"]
            require(boundary in boundary_names and len(observed_sequence) < len(expected_sequence) and
                    expected_sequence[len(observed_sequence)] == ("partBoundary", boundary),
                    "Late or unexpected protected sample.")
        if kind in {"partBoundary", "mutationPending", "mutationReturned"}:
            observed_sequence.append((kind, item["boundary"]))
        if kind == "part":
            key = (boundary, item["path"])
            require(key not in part_rows, "Duplicate completed gear sample.")
            part_rows[key] = item["part"]
        elif kind == "range":
            key = (boundary, item["path"])
            expected = expected_parts[item["path"]]
            require(key not in part_rows and item["document"] == expected["document"] and
                    item["configuration"] == expected["configuration"], "Raw sample has the wrong part identity.")
            ranges.setdefault(key, []).append((raw_key(item["range"]), raw_bits(item["range"])))
        elif kind == "partBoundary":
            require(set(item["rows"]) == set(expected_parts), "An entire gear observation is missing.")
            for path, row in item["rows"].items():
                expected = expected_parts[path]
                observed = [(raw_key(raw), raw_bits(raw, with_numbers=True)) for raw in row["rawRanges"]]
                before = [(raw_key(raw), raw_bits(raw)) for raw in expected["rawRanges"]]
                before_by_key = dict(before)
                observed_by_key = dict(observed)
                witnesses = ranges.get((boundary, path), ())
                require(part_rows.get((boundary, path)) == row and row["document"] == expected["document"] and
                        row["configuration"] == expected["configuration"] and
                        row["exactContentMatches"] is True and row["rawRangeInventoryMatches"] is True and
                        sha256(row["exactContent"].encode()).hexdigest() == expected["exactContentSha256"].lower() and
                        len(before) == len(before_by_key) and len(observed) == len(observed_by_key) and
                        list(observed_by_key) == list(before_by_key) and
                        len(witnesses) == len(observed_by_key) and dict(witnesses) == observed_by_key,
                        "The independent Exact or raw range evidence is incomplete or changed.")
                differences = row.get("rawRangeDifferences", [])
                raw_drift |= bool(differences)
                changed_keys = {key for key, bits in observed if before_by_key[key] != bits}
                require(len(differences) == len(changed_keys) and
                        {raw_key(pair["before"]) for pair in differences} == changed_keys and
                        all(raw_key(pair["before"]) == raw_key(pair["after"]) and
                            raw_bits(pair["before"]) == before_by_key[raw_key(pair["before"])] and
                            raw_bits(pair["after"]) == observed_by_key[raw_key(pair["after"])] for pair in differences) and
                        (canonical_exact or not differences),
                        "Raw endpoint drift was unrecorded or inconsistent with its paired witnesses.")
                require(leaf(path) == "Layout.sldprt" or before, "A gear has no native raw ranges.")
        elif kind == "assembly":
            require(item["boundary"] not in graphs, "Duplicate native assembly graph.")
            graphs[item["boundary"]] = item["graph"]
        elif kind == "drive":
            require(observed_sequence and observed_sequence[-1] in {
                ("mutationPending", item["boundary"]), ("partBoundary", item["boundary"])
            }, "The drive identity was sampled outside its native boundary.")
            drive_records.append(item)
        elif kind == "finalNativeInventory":
            require(final_inventory is None, "Duplicate final native inventory.")
            final_inventory = item
        elif kind == "status":
            status = item
        elif kind == "timingReserve":
            require(len(observed_sequence) < len(expected_sequence) and
                    expected_sequence[len(observed_sequence)] == ("mutationPending", item["boundary"]) and
                    type(item["observationsLeft"]) is int and
                    item["observationsLeft"] == (2 * len(MUTATIONS) - 2 * len(reserves)) and
                    all(type(item[key]) in (int, float) and math.isfinite(item[key]) for key in
                        ("remainingMs", "minimumMs", "slowestObservationMs")) and
                    item["slowestObservationMs"] >= 0 and
                    math.isclose(item["minimumMs"], item["observationsLeft"] *
                                 max(1000, 1.5 * item["slowestObservationMs"]) + 15000, abs_tol=0.001) and
                    item["minimumMs"] <= item["remainingMs"] <= 1000 * TURN_MAX_SECONDS,
                    "The native operation did not reserve its protected observation time.")
            reserves.append(item["boundary"])
        else:
            require(kind in {"mutationPending", "mutationReturned"}, "The receipt contains a failed or unsupported native boundary.")
    require(observed_sequence == expected_sequence and tuple(graphs) == GRAPHS,
            "The receipt does not contain the complete ordered native mutation and graph evidence.")
    require(status is not None and status["verified"] is True and status["diskVerified"] is True and
            status["turnAndRestorationVerified"] is True and status["parentDirty"] is parent_dirty and
            status["qualifiedPopulationSha256"] == qualification and status.get("dirtyChildren") == dirty_children and
            bool(status.get("observedRawRangeDrift")) == raw_drift,
            "The terminal journal does not attest successful disk, restoration and raw evidence.")
    require(tuple(reserves) == MUTATIONS, "A claimed native mutation has no timing reservation.")
    baseline = graph_view(graphs["baseline"])
    require(portable_graph(baseline) == portable_graph(prepared["population"]),
            "The journal baseline does not match the attested populated native graph.")
    by_name, original_mates, context = portable_graph(baseline)
    for boundary, snapshot in graphs.items():
        occurrences, mates, current_context = portable_graph(graph_view(snapshot))
        extra = [mate for mate in mates if mate["name"] not in {original["name"] for original in original_mates}]
        temporary = boundary in {"addTemporaryDrive", "solveTemporaryDrive", "solveTurnAngle", "solveOriginalAngle"}
        require(len(extra) == int(temporary) and [mate for mate in mates if mate not in extra] == original_mates and
                current_context == context and len(occurrences) == len(by_name), "The native graph or mates changed.")
        for original, actual in zip(by_name, occurrences):
            pose = original["transform"].copy()
            angle = ({"P.sldprt": math.pi / 6, "W.sldprt": -math.pi / 18}.get(original["file"], 0)
                     if boundary == "solveTurnAngle" else 0)
            cosine, sine = math.cos(angle), math.sin(angle)
            for i in range(0, 9, 3):
                pose[i], pose[i + 1] = (cosine * pose[i] - sine * pose[i + 1],
                                          sine * pose[i] + cosine * pose[i + 1])
            dirty_after_depth = boundary == "fullDepthRebuild" and actual["file"] in dirty_leaves
            require(len(actual["transform"]) == len(pose) == 16 and
                    all(math.isclose(a, b, abs_tol=1e-7, rel_tol=0) for a, b in zip(pose, actual["transform"])) and
                    original | {"transform": actual["transform"], "documentDirty": dirty_after_depth} == actual,
                    "Native transform, occurrence state, or child dirtiness differs.")
    require(final_inventory is not None and len(final_inventory) == len(expected_inventory) and
            {row["path"] for row in final_inventory} == set(expected_inventory), "Final native inventory is incomplete.")
    for row in final_inventory:
        original = expected_inventory[row["path"]]
        is_parent = row["path"] == prepared["assembly"]
        require(all(row[field] == original[field] for field in ("document", "configuration", "visible", "readOnly")) and
                row["active"] is is_parent and row["dirty"] is (parent_dirty if is_parent else row["path"] in qualified_dirty),
                "A native document identity or final state differs.")
    require(len(drive_records) >= 4, "The exact drive identities were not attested before set, restore and removal.")
    drive = drive_records[0]
    require({row["boundary"] for row in drive_records} >= {
        "solveTemporaryDrive", "setTurnAngle", "solveTurnAngle", "setOriginalAngle", "deleteTemporaryDrive"
    }, "The temporary drive was not rebound at each required stage.")
    require(all(row["identity"] == drive["identity"] and row["dimension"] == drive["dimension"] and
                row["endpoints"] == drive["endpoints"] and row["configuration"] == drive["configuration"] and
                row["alignment"] == drive["alignment"] and row["flipDimension"] is drive["flipDimension"]
                for row in drive_records), "The temporary mate or dimension changed identity.")
    for boundary in ("addTemporaryDrive", "solveTemporaryDrive", "solveTurnAngle", "solveOriginalAngle"):
        inserted = [mate for mate in graphs[boundary]["mates"] if mate["identity"] == drive["identity"]]
        require(len(inserted) == 1 and inserted[0]["endpoints"] == drive["endpoints"] and
                inserted[0]["alignment"] == drive["alignment"] and len(drive["endpoints"]) == 2,
                "The exact drive endpoints do not match the inserted native graph.")
    return {"verified": True, "sha256": sha256(data).hexdigest().upper(), "disposition": expected_disposition}



def collect_partial(journal, *, instance, revision, pid, ticks, qualification, parent):
    path = Path(journal)
    require(path.is_file() and path.resolve(strict=True) == path.absolute() and path.stat().st_size <= 128 * 1024 * 1024,
            "The turn journal is absent, redirected or oversized.")
    data = path.read_bytes()
    complete = data.split(b"\n")[:-1]
    require(complete, "No complete authority record was persisted.")
    records = [json.loads(line) for line in complete]
    require(records[0] == {"kind": "opened", "data": {
        "revision": revision, "instance": instance, "parent": parent, "qualifiedPopulationSha256": qualification,
        "cadPid": pid, "cadStartTicks": str(ticks),
    }}, "The partial turn journal does not bind the expected source and native generation.")
    pending = None
    current_gear = None
    observed_drift = False
    for record in records[1:]:
        kind, item = record["kind"], record["data"]
        if kind == "mutationPending":
            pending = item["boundary"]
        elif kind in {"mutationReturned", "mutationFailed"}:
            if pending == item["boundary"]:
                pending = None
        elif kind == "range":
            current_gear = {"path": item["path"], "boundary": item["boundary"], "complete": False}
            raw_bits(item["range"])
            observed_drift |= item["range"].get("rawRangeDrift") is True
        elif kind == "part":
            current_gear = {"path": item["path"], "boundary": item["boundary"],
                            "complete": item["part"].get("exactContentSha256") is not None}
            observed_drift |= bool(item["part"].get("rawRangeDifferences"))
    return {"verified": False, "authorityMatches": True, "sha256": sha256(data).hexdigest().upper(),
            "durableRecords": len(records), "partialTail": not data.endswith(b"\n"),
            "pendingMutation": pending, "lastPart": current_gear, "observedRawRangeDrift": observed_drift}


if __name__ == "__main__":
    import sys
    if len(sys.argv) == 3 and sys.argv[1] in {"--plan-budget", "--plan-rebuild-budget"}:
        with Path(sys.argv[2]).open(encoding="utf-8-sig") as proof:
            print(json.dumps(plan_turn_budget(json.load(proof).get("populationProgress"),
                                              rebuild_only=sys.argv[1] == "--plan-rebuild-budget")))
        sys.exit(0)
    journal, instance, revision, pid, ticks, qualification, parent = sys.argv[1:]
    print(json.dumps(collect_partial(journal, instance=instance, revision=revision, pid=int(pid),
                                    ticks=ticks, qualification=qualification, parent=parent)))
