from copy import deepcopy
from hashlib import sha256
import json
import math
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch

VERIFY = runpy.run_path(str(Path(__file__).with_name("seeded-turn-evidence.py")))
IDENTITY = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]
FILES = ["Layout.sldprt", "P.sldprt", "W.sldprt"]
PARENT = "scratch/Populated.sldasm"


def fixture(parent_dirty, multiple_ranges=False):
    configuration = "Default"
    exact = "exact"
    raw = {"sketch": "Tooth Space Sketch", "featureId": 3, "segmentId0": 1, "segmentId1": 2,
           "range": "native", "startBits": "0000000000000000", "endBits": "3FF0000000000000"}
    raw_ranges = [raw, dict(raw, range="equation")] if multiple_ranges else [raw]
    occurrence = [{"name": name, "path": "scratch/" + name, "configuration": configuration,
                   "suppression": 2, "fixed": name == FILES[0], "virtual": False,
                   "transform": IDENTITY.copy(), "documentDirty": False} for name in FILES]
    endpoint = [{"component": "P", "type": 1, "portableEntity": "portable-axis", "entity": "axis"}]
    mates = [{"name": "Gear", "identity": "gear", "endpoints": endpoint, "alignment": 0, "flipped": False}]
    drive_endpoints = [endpoint[0], {"component": "Layout", "type": 2,
                                     "portableEntity": "layout-right", "entity": "selected-plane"}]
    snapshot = {"components": occurrence, "mates": mates, "configuration": configuration,
                "configurations": [configuration], "equations": [], "equationSettings": {}, "features": [], "properties": []}
    context = {key: value for key, value in snapshot.items() if key not in {"components", "mates"}}
    live = [{"path": path, "live": {"document": {"identity": i, "path": path}, "configuration": configuration,
                                  "visible": True, "readOnly": False}}
            for i, path in enumerate([PARENT, *[row["path"] for row in occurrence]])]
    parts = {row["path"]: {"document": row["live"]["document"], "configuration": configuration,
                           "exactContentSha256": sha256(exact.encode()).hexdigest(),
                           "rawRanges": [] if row["path"].endswith(FILES[0]) else raw_ranges.copy()}
             for row in live[1:]}
    preparation = {"assembly": PARENT, "scratch": live, "originals": [],
                   "population": {"context": context, "occurrences": occurrence, "mates": mates,
                                  "cleanReopenVerified": True, "partMeasurements": {"beforePublicEdit": parts}}}
    settings = {"instance": "e3seededturn" + "1" * 14, "revision": "32.5.0", "pid": 4, "ticks": "20",
                "qualification": "a" * 64, "prepared": preparation, "parent_dirty": parent_dirty}
    rows = []
    def event(kind, data):
        rows.append({"kind": kind, "data": data})
    event("opened", {"revision": settings["revision"], "instance": settings["instance"], "parent": PARENT,
                     "qualifiedPopulationSha256": settings["qualification"], "cadPid": 4, "cadStartTicks": "20"})
    def observe(boundary):
        readings = {}
        for path, baseline in parts.items():
            readings[path] = baseline | {"exactContent": exact, "exactContentMatches": True,
                                        "rawRangeInventoryMatches": True, "rawRanges": []}
            for source in baseline["rawRanges"]:
                event("range", {"boundary": boundary, "path": path, "document": baseline["document"],
                                "configuration": configuration, "range": source})
                readings[path]["rawRanges"].append(source | {"start": 0, "end": 1})
            event("part", {"boundary": boundary, "path": path, "part": readings[path]})
        event("partBoundary", {"boundary": boundary, "rows": readings})
    observe("baseline")
    event("assembly", {"boundary": "baseline", "graph": snapshot})
    for index, boundary in enumerate(VERIFY["MUTATIONS"]):
        observe(boundary + "Before")
        event("timingReserve", {"boundary": boundary, "observationsLeft": 22 - 2 * index,
                                "remainingMs": 60000, "minimumMs": (22 - 2 * index) * 1000 + 15000,
                                "slowestObservationMs": 400})
        event("mutationPending", {"boundary": boundary})
        if boundary in {"setTurnAngle", "setOriginalAngle", "deleteTemporaryDrive"}:
            event("drive", {"boundary": boundary, "identity": "drive", "dimension": "D1@Angle",
                            "endpoints": drive_endpoints, "configuration": configuration, "alignment": 0, "flipDimension": False})
        event("mutationReturned", {"boundary": boundary})
        observe(boundary)
        if boundary in VERIFY["GRAPHS"]:
            graph = deepcopy(snapshot)
            if boundary in {"addTemporaryDrive", "solveTemporaryDrive", "solveTurnAngle", "solveOriginalAngle"}:
                graph["mates"].append({"name": "Angle", "identity": "drive", "endpoints": drive_endpoints, "alignment": 0})
            if boundary == "solveTurnAngle":
                for item in graph["components"]:
                    angle = {"P.sldprt": math.pi / 6, "W.sldprt": -math.pi / 18}.get(item["name"], 0)
                    angle_sine, angle_cosine = math.sin(angle), math.cos(angle)
                    item["transform"][:6] = [angle_cosine, angle_sine, 0, -angle_sine, angle_cosine, 0]
            event("assembly", {"boundary": boundary, "graph": graph})
            if boundary in {"solveTemporaryDrive", "solveTurnAngle"}:
                event("drive", {"boundary": boundary, "identity": "drive", "dimension": "D1@Angle",
                                "endpoints": drive_endpoints, "configuration": configuration,
                                "alignment": 0, "flipDimension": False})
    observe("fullDepthFinal")
    event("finalNativeInventory", [row["live"] | {"path": row["path"], "active": row["path"] == PARENT,
                                                 "dirty": parent_dirty and row["path"] == PARENT} for row in live])
    event("status", {"verified": True, "diskVerified": True, "turnAndRestorationVerified": True,
                     "parentDirty": parent_dirty, "qualifiedPopulationSha256": settings["qualification"]})
    event("terminal", {"disposition": "restored-dirty-parent" if parent_dirty else "restored-clean-parent",
                       "qualifiedPopulationSha256": settings["qualification"], "parentDirty": parent_dirty,
                       "nativeInventoryCount": 4})
    return rows, settings


class TurnEvidenceTests(unittest.TestCase):
    def verify(self, rows, settings):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "seeded-turn.ndjson"
            path.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            return VERIFY["validate_journal"](path, **settings)

    def test_range_witnesses_can_stream_in_a_different_order_but_must_be_unique(self):
        rows, settings = fixture(False, multiple_ranges=True)
        index = next(i for i, row in enumerate(rows) if row["kind"] == "range")
        self.assertEqual(rows[index]["data"]["path"], rows[index + 1]["data"]["path"])
        rows[index], rows[index + 1] = rows[index + 1], rows[index]
        self.assertTrue(self.verify(rows, settings)["verified"])
        rows.insert(index + 1, deepcopy(rows[index]))
        with self.assertRaisesRegex(ValueError, "Exact or raw range evidence"):
            self.verify(rows, settings)

    def study(self, *, drift=False, dirty=False):
        rows, settings = fixture(dirty)
        settings.pop("parent_dirty")
        native_stage = "fullDepthRebuildOnly"
        def event(kind, data):
            return {"kind": kind, "data": data}
        def sample(source, target):
            return [dict(row, data=dict(row["data"], boundary=target)) for row in deepcopy(rows)
                    if isinstance(row["data"], dict) and row["data"].get("boundary") == source and
                    row["kind"] in {"range", "part", "partBoundary", "assembly"}]
        observed = sample("fullDepthFinal", native_stage)
        if drift:
            with_p = next(row for row in observed if row["kind"] == "part" and row["data"]["path"].endswith("P.sldprt"))
            path = with_p["data"]["path"]
            raw = with_p["data"]["part"]["rawRanges"][0]
            prior = {key: value for key, value in raw.items() if key not in {"start", "end"}}
            after = dict(prior, endBits="4000000000000000")
            raw.update(after, end=2)
            part = with_p["data"]["part"]
            part.update(rawRangeDifferences=[{"before": prior, "after": after}], exactContent="changed",
                        exactContentSha256=sha256(b"changed").hexdigest(), exactContentMatches=False)
            next(row for row in observed if row["kind"] == "range" and row["data"]["path"] == path)["data"]["range"] = after
            observed[-1]["data"]["rows"][path] = part
            observed.insert(-1, event("partBoundaryFailed", {"boundary": native_stage,
                "error": "Native raw range drift was observed at 'fullDepthRebuildOnly'."}))
        measurement = {"verified": False, "preserveLiveForOperator": drift or dirty,
                       "rebuildStudyDisposition": "observed-drift" if drift else "no-change"}
        if drift:
            measurement["observedRawRangeDrift"] = True
            terminal = event("terminal", {"disposition": "rebuild-study-observed-drift", "failedStage": native_stage})
        else:
            measurement["diskVerified"] = True
            observed += sample("baseline", native_stage)[-1:]
            observed += [next(row for row in rows if row["kind"] == "finalNativeInventory")]
            terminal = event("terminal", {"disposition": "rebuild-study-no-change",
                "qualifiedPopulationSha256": settings["qualification"], "preserveLiveForOperator": dirty})
        settings["measurement"] = measurement
        return [rows[0], event("study", {"arm": "direct-full-depth-rebuild", "schema": 1}),
                *sample("baseline", "baseline"), *sample("ordinaryRebuildBefore", native_stage + "Before"),
                event("timingReserve", {"boundary": native_stage, "observationsLeft": 1, "remainingMs": 60000,
                                        "minimumMs": 16000, "slowestObservationMs": 400}),
                event("mutationPending", {"boundary": native_stage}),
                event("rebuildCall", {"boundary": native_stage, "topOnly": False, "returned": True, "elapsedMs": 10}),
                event("mutationReturned", {"boundary": native_stage}), *observed,
                event("status", measurement | {"qualifiedPopulationSha256": settings["qualification"]}), terminal], settings

    def verify_study(self, rows, settings):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "seeded-turn.ndjson"
            path.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            return VERIFY["validate_rebuild_study"](path, **settings)

    def test_direct_rebuild_distinguishes_exact_no_change_and_native_drift(self):
        for drift, dirty in ((False, False), (False, True), (True, False)):
            rows, settings = self.study(drift=drift, dirty=dirty)
            result = self.verify_study(rows, settings)
            self.assertEqual(result["disposition"], "observed-drift" if drift else "no-change")
            self.assertEqual(len(result["rawDifferences"]), int(drift))
            self.assertFalse(settings["measurement"]["verified"])

    def test_direct_rebuild_joins_range_callbacks_by_identity_not_native_traversal_order(self):
        rows, settings = self.study()
        path = "scratch/P.sldprt"
        expected = settings["prepared"]["population"]["partMeasurements"]["beforePublicEdit"][path]
        second = dict(expected["rawRanges"][0], segmentId0=3, segmentId1=4)
        expected["rawRanges"].append(second)
        for index in range(len(rows) - 1, -1, -1):
            event = rows[index]
            data = event["data"]
            if event["kind"] == "range" and data["path"] == path:
                rows.insert(index, dict(event, data=dict(data, range=second)))
            if event["kind"] == "part" and data["path"] == path:
                data["part"]["rawRanges"].append(second | {"start": 0, "end": 1})
        self.assertEqual(self.verify_study(rows, settings)["disposition"], "no-change")
        callbacks = [row for row in rows if row["kind"] == "range" and row["data"]["path"] == path]
        with self.subTest(tamper="duplicate native identity"), self.assertRaisesRegex(ValueError, "paired raw"):
            altered = deepcopy(rows)
            position = rows.index(callbacks[0])
            altered[position]["data"]["range"] = altered[position + 1]["data"]["range"]
            self.verify_study(altered, settings)
        with self.subTest(tamper="altered endpoint bits"), self.assertRaisesRegex(ValueError, "paired raw"):
            altered = deepcopy(rows)
            altered[rows.index(callbacks[0])]["data"]["range"]["endBits"] = "4000000000000000"
            self.verify_study(altered, settings)

    def test_direct_rebuild_refuses_other_calls_missing_pairs_and_identity_drift(self):
        for kind, tamper in (
            ("rebuildCall", {"topOnly": True}), ("rebuildCall", {"returned": False}), ("opened", {"cadPid": 5}),
            ("study", {"schema": 2}), ("timingReserve", {"observationsLeft": 2}), ("part", None),
            ("mutationReturned", None),
        ):
            with self.subTest(kind=kind, tamper=tamper), self.assertRaises(ValueError):
                rows, settings = self.study(drift=True)
                target = next(row for row in reversed(rows) if row["kind"] == kind)
                if tamper is None:
                    rows.remove(target)
                else:
                    target["data"].update(tamper)
                self.verify_study(rows, settings)

    def test_study_cli_does_not_accept_valid_journal_followed_by_failed_inventory(self):
        runner = runpy.run_path(str(Path(__file__).with_name("e3-saved-gear-pair-baseline.py")))
        main = runner["main"]
        def fails_after_journal(_, report):
            report["rebuildStudyJournal"] = {"verified": True}
            raise RuntimeError("retained inventory did not verify")
        with tempfile.TemporaryDirectory() as temp:
            qualified = Path(temp) / "population.json"
            qualified.touch()
            report = Path(temp) / "report.json"
            argv = ["runner", "--app", temp, "--data-root", temp, "--instance", "e3seededturn" + "1" * 14,
                    "--pid", "4", "--ticks", "20", "--revision", "32.5.0", "--evidence", str(report),
                    "--qualified-population", str(qualified), "--disposable", "--rebuild-only-study"]
            with patch.object(sys, "argv", argv), patch.dict(main.__globals__, {
                "turn_qualification_path": lambda _: qualified, "qualify": fails_after_journal,
            }), self.assertRaisesRegex(RuntimeError, "retained inventory"):
                main()
            saved = json.loads(report.read_text(encoding="utf-8"))
            self.assertTrue(saved["rebuildStudyJournal"]["verified"])
            self.assertIn("failure", saved)
            self.assertFalse(saved["passed"])
            self.assertNotIn("rebuildStudyCompleted", saved)

    def test_direct_rebuild_budget_counts_only_three_protected_boundaries(self):
        plan = VERIFY["plan_turn_budget"](self.timings([29_586] + [1000] * 7), rebuild_only=True)
        self.assertEqual(plan["protectedBoundaries"], 3)
        self.assertEqual(plan["turnSeconds"], 194)

    def test_clean_and_retained_dirty_parent_are_distinct(self):
        for dirty in (False, True):
            with self.subTest(dirty=dirty):
                rows, settings = fixture(dirty)
                self.assertEqual(self.verify(rows, settings)["disposition"],
                                 "restored-dirty-parent" if dirty else "restored-clean-parent")

    def test_full_depth_save_flags_require_exact_graph_inventory_and_terminal_agreement(self):
        rows, settings = fixture(True)
        dirty = "scratch/W.sldprt"
        settings["dirty_children"] = [dirty]
        graph = next(row["data"]["graph"] for row in rows
                     if row["kind"] == "assembly" and row["data"]["boundary"] == "fullDepthRebuild")
        next(child for child in graph["components"] if child["path"] == dirty)["documentDirty"] = True
        next(row for row in rows[-3]["data"] if row["path"] == dirty)["dirty"] = True
        rows[-2]["data"]["dirtyChildren"] = [dirty]
        rows[-1]["data"].update(disposition="restored-dirty-scratch", dirtyChildren=[dirty])
        self.assertEqual(self.verify(rows, settings)["disposition"], "restored-dirty-scratch")
        for tamper in ("earlier", "terminal", "final-inventory", "pose", "external-path"):
            altered, candidate = deepcopy(rows), deepcopy(settings)
            if tamper == "earlier":
                earlier = next(row["data"]["graph"] for row in altered
                               if row["kind"] == "assembly" and row["data"]["boundary"] == "solveAfterRemoval")
                next(child for child in earlier["components"] if child["path"] == dirty)["documentDirty"] = True
            elif tamper == "terminal":
                altered[-1]["data"]["dirtyChildren"] = []
            elif tamper == "final-inventory":
                next(row for row in altered[-3]["data"] if row["path"] == dirty)["dirty"] = False
            elif tamper == "pose":
                after = next(row["data"]["graph"] for row in altered
                             if row["kind"] == "assembly" and row["data"]["boundary"] == "fullDepthRebuild")
                next(child for child in after["components"] if child["path"] == dirty)["transform"][9] = 10
            else:
                candidate["dirty_children"] = ["original/W.sldprt"]
            with self.subTest(tamper=tamper), self.assertRaises(ValueError):
                self.verify(altered, candidate)

    def timings(self, values, elapsed=90_000):
        return {"lastRecord": {"elapsedMs": elapsed, "stage": VERIFY["POPULATION_PREPARE"], "state": "returned"},
                "protectedBoundaryMs": dict(zip(VERIFY["POPULATION_BOUNDARIES"], values))}

    def test_budget_uses_slowest_protected_boundary_without_changing_other_modes(self):
        plan = VERIFY["plan_turn_budget"](
            self.timings([3000] * 8), self.timings([5000] * 8))
        self.assertEqual(plan["turnSeconds"], 240)
        self.assertEqual(plan["protectedBoundaries"], 24)
        self.assertGreater(plan["wholeCohortSeconds"], plan["turnSeconds"] + VERIFY["POPULATE_SECONDS"])
        with self.assertRaisesRegex(ValueError, "no protected-read timing"):
            VERIFY["plan_turn_budget"](None, {})
        runner = runpy.run_path(str(Path(__file__).with_name("e3-saved-gear-pair-baseline.py")))
        compute = runner["fixture_compute_seconds"]
        self.assertEqual(compute("preparePopulatedSeededAssembly"), 300)
        self.assertEqual(compute("observeSeededAssemblyFrame"), 90)
        self.assertEqual(compute("observeSeededAssemblyFrame", turn=True), 30)
        self.assertEqual(compute("measurePopulatedSeededTurn", turn=True, turn_seconds=240), 240)

    def test_private_turn_cap_admits_measured_sp5_budget_only_within_limit(self):
        # All eight protected-read boundaries from qualified 32.5.0 population.
        sealed_sp5 = self.timings([17412, 25259, 22476, 22294, 23450, 29586, 21436, 21091], elapsed=226681)
        plan = VERIFY["plan_turn_budget"]
        with patch.dict(plan.__globals__, {"TURN_MAX_SECONDS": 900}):
            with self.assertRaisesRegex(ValueError, "bounded diagnostic turn window"):
                plan(sealed_sp5)
        self.assertEqual(1126, plan(sealed_sp5)["turnSeconds"])
        self.assertEqual(24, plan(sealed_sp5)["protectedBoundaries"])
        self.assertEqual(1200, plan(self.timings([31666] + [21000] * 7, elapsed=226681))["turnSeconds"])
        with self.assertRaisesRegex(ValueError, "bounded diagnostic turn window"):
            plan(self.timings([31667] + [21000] * 7, elapsed=226681))
        runner = runpy.run_path(str(Path(__file__).with_name("e3-saved-gear-pair-baseline.py")))
        compute = runner["fixture_compute_seconds"]
        self.assertEqual(1200, compute("measurePopulatedSeededTurn", turn=True, turn_seconds=1200))
        with self.assertRaisesRegex(RuntimeError, "bounded qualified timing plan"):
            compute("measurePopulatedSeededTurn", turn=True, turn_seconds=1201)

    def test_budget_declines_bad_or_over_cap_timing(self):
        bad_summaries = [
            self.timings([True] * 8), self.timings([1, 2]), self.timings([32_000] * 8, 270_000),
            self.timings([1000] * 8) | {"partialTail": True},
            self.timings([1000] * 8) | {"lastRecord": {"elapsedMs": 90000, "state": "started"}},
        ]
        for summary in bad_summaries:
            with self.subTest(summary=summary), self.assertRaisesRegex(ValueError, "malformed|bounded"):
                VERIFY["plan_turn_budget"](summary)

    def test_journal_refuses_insufficient_remaining_hold(self):
        rows, settings = fixture(False)
        first = next(row for row in rows if row["kind"] == "timingReserve")
        for field, value in (("remainingMs", 1), ("minimumMs", float("inf")), ("slowestObservationMs", True),
                             ("observationsLeft", 1), ("minimumMs", 1000)):
            with self.subTest(field=field, value=value), self.assertRaisesRegex(ValueError, "observation time"):
                original = first["data"][field]
                first["data"][field] = value
                try:
                    self.verify(rows, settings)
                finally:
                    first["data"][field] = original
        for invalid in ([row for row in rows if row is not first], [first if i == 0 else row for i, row in enumerate(rows)]):
            with self.assertRaises(ValueError):
                self.verify(invalid, settings)
        duplicate = rows.copy()
        duplicate.insert(rows.index(first), first)
        with self.assertRaises(ValueError):
            self.verify(duplicate, settings)

    def test_wrong_generation_or_qualification(self):
        rows, settings = fixture(False)
        for field, value in [("ticks", "21"), ("qualification", "b" * 64)]:
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "another generation or qualification"):
                self.verify(rows, settings | {field: value})

    def test_prior_portable_endpoint_mismatch(self):
        _, settings = fixture(False)
        original = settings["prepared"]
        changed = deepcopy(original)
        changed["population"]["mates"][0]["endpoints"][0]["portableEntity"] = "other axis"
        with self.assertRaisesRegex(ValueError, "geometry"):
            VERIFY["compare_population"](original, changed)

    def test_timeout_in_second_gear_or_pending_mutation(self):
        rows, settings = fixture(False)
        for kind, boundary in [("range", "baseline"), ("mutationPending", "setTurnAngle")]:
            with self.subTest(kind=kind):
                cutoff = next(i for i, row in enumerate(rows) if row["kind"] == kind and
                      row["data"]["boundary"] == boundary and (kind != "range" or row["data"]["path"].endswith("W.sldprt")))
                with self.assertRaisesRegex(ValueError, "no complete"):
                    self.verify(rows[:cutoff + 1], settings)
                with tempfile.TemporaryDirectory() as temp:
                    path = Path(temp) / "partial.ndjson"
                    path.write_text("".join(json.dumps(row) + "\n" for row in rows[:cutoff + 1]) + "{", encoding="utf-8")
                    identity = {key: settings[key] for key in ("instance", "revision", "pid", "ticks", "qualification")}
                    partial = VERIFY["collect_partial"](path, **identity, parent=PARENT)
                    self.assertFalse(partial["verified"])
                    self.assertTrue(partial["partialTail"])
                    if kind == "range":
                        self.assertFalse(partial["lastPart"]["complete"])
                        self.assertTrue(partial["lastPart"]["path"].endswith("W.sldprt"))
                    else:
                        self.assertEqual(partial["pendingMutation"], boundary)

    def test_nonfinite_range_and_part_inventory(self):
        ranges = {"startBits": "7FF0000000000000", "endBits": "7FF8000000000001", "start": "Infinity", "end": "NaN"}
        self.assertEqual(VERIFY["raw_bits"](ranges, with_numbers=True), ("7FF0000000000000", "7FF8000000000001"))
        rows, settings = fixture(False)
        rows.remove(next(row for row in rows if row["kind"] == "part" and row["data"]["path"].endswith("W.sldprt")))
        with self.assertRaisesRegex(ValueError, "incomplete"):
            self.verify(rows, settings)

    def test_dirty_child_blocks_retained_success(self):
        rows, settings = fixture(True)
        rows[-3]["data"][-1]["dirty"] = True
        with self.assertRaisesRegex(ValueError, "final state"):
            self.verify(rows, settings)

    def test_tampered_endpoints_and_numeric_bits(self):
        rows, settings = fixture(False)
        drive = next(row for row in rows if row["kind"] == "drive")
        drive["data"]["endpoints"] = [{"entity": "tampered"}]
        with self.assertRaisesRegex(ValueError, "changed identity"):
            self.verify(rows, settings)
        rows, settings = fixture(False)
        part = next(row for row in rows if row["kind"] == "part" and row["data"]["path"].endswith("P.sldprt"))
        part["data"]["part"]["rawRanges"][0]["start"] = -0.0
        with self.assertRaisesRegex(ValueError, "differs from native bits"):
            self.verify(rows, settings)


if __name__ == "__main__":
    unittest.main()
