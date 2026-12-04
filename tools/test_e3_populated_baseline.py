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
    def test_only_populated_prepare_gets_extended_budget(self):
        deadline = baseline["fixture_compute_seconds"]
        self.assertEqual(300, deadline(prepare))
        self.assertEqual([90] * 4, [deadline(action) for action in (
            "prepareSeededAssembly", "prepareSavedGearPair", "observeSeededAssemblyFrame", "closeSeededAssembly")])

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
