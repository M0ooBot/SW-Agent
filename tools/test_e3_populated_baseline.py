from copy import deepcopy
import json
from pathlib import Path
from runpy import run_path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

baseline = run_path(str(Path(__file__).with_name("e3-saved-gear-pair-baseline.py")))
verify_closure = baseline["verify_seeded_closure"]
record_progress = baseline["record_population_progress"]
prepare = baseline["POPULATED_PREPARE"]


class PopulatedBaselineTests(unittest.TestCase):
    def test_worker_selection_matches_archived_sp0_birth_without_rounding(self):
        verify = baseline["verify_worker_selection"]
        cad_pid = 52000
        cad_ticks = 639320089931985230
        observed = "2026-12-04T19:23:13.1985230+00:00"
        allowlist = {"seq": 0, "excluded": [], "allowedOnly": [{"pid": cad_pid, "start": observed}]}
        verify(json.dumps(allowlist), cad_pid, cad_ticks)
        allowlist["allowedOnly"][0]["start"] = "2026-12-04T19:23:13.198523+00:00"
        verify(json.dumps(allowlist), cad_pid, cad_ticks)

        for start in ("2026-12-04T19:23:13.1985231+00:00",
                      "2026-12-04T19:23:13.19852300+00:00",
                      "2026-12-04T19:23:13.198523\u0660+00:00", observed[:-6], 1, None):
            with self.subTest(start=start), self.assertRaises((RuntimeError, ValueError)):
                allowlist["allowedOnly"][0]["start"] = start
                verify(json.dumps(allowlist), cad_pid, cad_ticks)

    def test_worker_selection_refuses_other_shapes(self):
        verify = baseline["verify_worker_selection"]
        cad = {"pid": 52000, "start": "2026-12-04T19:23:13.198523+00:00"}
        allowed = {"seq": 0, "excluded": [], "allowedOnly": [cad]}
        for selection in (
            {**allowed, "seq": False}, {**allowed, "seq": 0.0}, {**allowed, "excluded": [cad]},
            {**allowed, "allowedOnly": [cad, cad]}, {**allowed, "allowedOnly": {0: cad}},
            {**allowed, "allowedOnly": [{**cad, "pid": 52000.0}]},
            {**allowed, "allowedOnly": [{**cad, "pid": 52001}]},
            {**allowed, "allowedOnly": [{**cad, "extra": 0}]},
            {**allowed, "pinned": cad},
        ):
            with self.subTest(selection=selection), self.assertRaises(RuntimeError):
                verify(json.dumps(selection), 52000, 639320089931985230)
        duplicate = json.dumps(allowed).replace('"seq": 0', '"seq": 1, "seq": 0')
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            verify(duplicate, 52000, 639320089931985230)

    def test_only_populated_prepare_gets_extended_budget(self):
        deadline = baseline["fixture_compute_seconds"]
        self.assertEqual(300, deadline(prepare))
        self.assertEqual([90] * 4, [deadline(action) for action in (
            "prepareSeededAssembly", "prepareSavedGearPair", "observeSeededAssemblyFrame", "closeSeededAssembly")])

    def test_published_observation_requires_exact_overlapping_handoff(self):
        check = baseline["verify_published_observation"]
        destination = "private/Populated.sldasm"
        fingerprint = {"identity": {"volume": 4, "file": 7}, "sha256": "checked", "length": 1024}
        prepared = {"assembly": destination, "scratch": [{"path": destination, "fingerprint": fingerprint}],
                    "population": {"destination": destination, "publishedObservationReopenVerified": True}}
        observations = []
        for stage, modes in baseline["PUBLISHED_OBSERVATION"]:
            if stage == "writableReopen":
                state = "authorized"
                detail = {"path": destination, "operation": "OpenDoc6", "allowDiskWrites": False,
                          "published": fingerprint}
            else:
                state = "verified"
                detail = {"path": destination, "fingerprint": fingerprint} | {mode: [] for mode in modes}
            observations.append({"stage": "publishedObservation/" + stage, "state": state, "detail": detail})
        self.assertEqual(len(observations), len(check(prepared, observations)))
        before = next(i for i, row in enumerate(observations) if row["stage"].endswith("/beforeNativeReopen"))
        after = next(i for i, row in enumerate(observations) if row["stage"].endswith("/restoreReadHandleCoverage"))
        for mutation in ("omit", "reorder", "write", "original"):
            with self.subTest(mutation=mutation), self.assertRaises(RuntimeError):
                altered = deepcopy(observations)
                if mutation == "omit":
                    del altered[after]
                elif mutation == "reorder":
                    altered[before], altered[after] = altered[after], altered[before]
                elif mutation == "write":
                    altered[after]["detail"]["read"] = [{"kind": "oplockBroken"}]
                else:
                    altered[after]["detail"]["originalScratch"] = [{"kind": "oplockBroken"}]
                check(prepared, altered)

    def test_timed_out_prepare_and_replacement_not_staged_do_not_prove_closure(self):
        report = {prepare: {"ok": False, "error": {"code": "timeout"}},
                  "closeSeededAssembly": {"ok": True, "value": {"disposition": "not-staged"}}}
        with self.assertRaises(RuntimeError):
            verify_closure(report, None, report["closeSeededAssembly"]["value"], True,
                           lambda: self.fail("a replacement receipt cannot prove closure"))
        self.assertNotIn("scratchClosureVerified", report)

    def test_archived_timeout_rechecks_inventory_without_dispatching_close(self):
        qualify = baseline["qualify_seeded"]
        report = {}
        actions = []
        inventory_sampled = []

        def fixture(action):
            actions.append(action)
            raise RuntimeError({"ok": False, "queueReceipt": {"executionMs": 90303, "outcome": "timeout"},
                                "error": {"code": "timeout"}})

        def read_inventory():
            inventory_sampled.append(True)
            report["inventoryAfter"] = {"ok": True, "value": [
                {"Path": "Layout.sldprt", "Dirty": False}, {"Path": "P.sldprt", "Dirty": False},
                {"Path": "W.sldprt", "Dirty": False}, {"Path": "U2Drive.sldasm", "Dirty": True}]}
            raise RuntimeError("worker replaced and inventory nonempty")

        with patch.dict(qualify.__globals__, {"record_population_progress": lambda *_: None}):
            with self.assertRaisesRegex(RuntimeError, "timeout"):
                qualify(SimpleNamespace(instance="e3populatedasmaeb62cc616374e", pid=2, ticks=3),
                        report, None, fixture, None, read_inventory)

        self.assertEqual([prepare], actions)
        self.assertEqual([True], inventory_sampled)
        self.assertEqual("retained-unverified", report["populationDisposition"])
        self.assertIs(report["preserveLiveForOperator"], True)
        self.assertNotIn("rawRangeDriftObserved", report)
        self.assertNotIn("scratchClosureVerified", report)

    def test_match_requires_empty_inventory_and_same_generation(self):
        prepared = {"verified": True, "assembly": "Seed.sldasm", "scratch": [{"nativeId": 1}]}
        closed = {**prepared, "closed": True, "scratchWriteObservationVerified": True}
        report = {}

        def generation_lost():
            raise RuntimeError("The worker is different or the inventory is nonempty.")

        with self.assertRaises(RuntimeError):
            verify_closure(report, prepared, closed, False, generation_lost)
        self.assertNotIn("scratchClosureVerified", report)
        with self.assertRaises(RuntimeError):
            verify_closure(report, prepared, {**closed, "scratch": [{"nativeId": 2}]}, False,
                           lambda: self.fail("a different document cannot prove closure"))
        verify_closure(report, prepared, closed, False, lambda: None)
        self.assertIs(report["scratchClosureVerified"], True)

    def test_partial_journal_retains_exact_worker_drift_before_missing_reply(self):
        report = {"processProofBefore": {"worker": {"pid": 42, "startTicks": "390"}}}
        authority = {"instance": "instance", "cadPid": 31, "cadStartTicks": "295",
                     "workerPid": 42, "workerStartTicks": "390"}
        rows = [
            {"stage": prepare, "state": "authority", "elapsedMs": 0, "detail": authority},
            {"stage": "measureProtectedParts/afterSave/P.sldprt", "state": "rawRange", "elapsedMs": 4,
             "detail": {"rawRangeDrift": True, "startBits": "7FF8000000000001"}}
        ]
        with TemporaryDirectory() as folder:
            path = Path(folder).resolve() / "worker.jsonl"
            path.write_text("".join(json.dumps(row) + "\n" for row in rows) + '{"stage":', encoding="utf-8")
            record_progress(path, report, None, "instance", 31, 295)
            self.assertEqual(2, report["populationProgress"]["records"])
            self.assertIs(report["populationProgress"]["partialTail"], True)
            self.assertIs(report["preserveLiveForOperator"], True)

            report = {"processProofBefore": {"worker": {"pid": 43, "startTicks": "391"}}}
            record_progress(path, report, None, "instance", 31, 295)
            self.assertIn("exact private worker", report["populationProgress"]["error"])
            self.assertNotIn("preserveLiveForOperator", report)


if __name__ == "__main__":
    unittest.main()
