"""Check that the style assembly oracle requires the exact public no-act boundary."""

from copy import deepcopy
import json
from pathlib import Path
from runpy import run_path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

RUNNER = run_path(str(Path(__file__).with_name("e3-u2-assembly.py")))
CHANGE = "c_" + "A" * 26
TITLE = "U2StyleSpline.SLDPRT"


class StyleRefusalTests(unittest.TestCase):
    def setUp(self):
        jobs = [
            dict(jobId="j_" + token * 26, changeStage=stage, workerDispatched=True, outcome=outcome)
            for token, stage, outcome in (("B", "preflight", "succeeded"), ("C", "act", "query_failed"))
        ]
        self.direct = {
            "ok": False, "changeId": CHANGE, "planHash": "d" * 64, "route": "live-assembly-edit",
            "stage": "backup", "actDispatched": False, "requestedWriteCompleted": False,
            "recoveryGuarantee": "no-act",
            "queueReceipt": {"changeId": CHANGE, "jobs": jobs},
            "error": {
                "code": "query_failed",
                "message": (f"The assembly component part '{TITLE}' could not be verified. "
                            f"Sketch '{RUNNER['STYLE_SKETCH']}' includes a spline that is not an Equation Driven Curve."),
            },
        }
        self.ledger = {
            "id": CHANGE, "tool": "sw_run_snippet", "queueJobs": deepcopy(jobs),
            "stages": [{"stage": stage} for stage in ("queued", "preflight", "backup", "done")],
        }

    def verify(self):
        RUNNER["assert_style_refusal"](self.direct, deepcopy(self.direct), self.ledger, TITLE)

    def test_dispatching_worker_gate_does_not_start_callback(self):
        self.verify()

    def test_public_act_flag_is_rejected(self):
        self.direct["actDispatched"] = True
        with self.assertRaises(RuntimeError):
            self.verify()

    def test_missing_component_name_is_rejected(self):
        self.direct["error"]["message"] = self.direct["error"]["message"].replace(TITLE, "SomePart")
        with self.assertRaises(RuntimeError):
            self.verify()

    def test_missing_sketch_name_is_rejected(self):
        self.direct["error"]["message"] = self.direct["error"]["message"].replace(RUNNER["STYLE_SKETCH"], "Sketch1")
        with self.assertRaises(RuntimeError):
            self.verify()

    def test_different_worker_job_is_rejected(self):
        self.ledger["queueJobs"][1]["jobId"] = "j_" + "E" * 26
        with self.assertRaises(RuntimeError):
            self.verify()

    def test_durable_act_transition_is_rejected(self):
        self.ledger["stages"].insert(-1, {"stage": "acting"})
        with self.assertRaises(RuntimeError):
            self.verify()


class StyleInventoryVerificationTests(unittest.TestCase):
    def setUp(self):
        self.before = {"nativeStyleGeometrySha256": "a" * 64, "reopened": True, "backup": {}}
        self.after = {"nativeStyleGeometrySha256": "a" * 64}
        self.files = {"part": {"sha256": "b" * 64, "writeNs": 1}}
        self.report = {"fileWitnessAfter": deepcopy(self.files), "healthAfter": {"ok": True, "value": []}}

    def verify(self):
        RUNNER["require_clean_style_fixture"](self.report, self.before, self.after, self.files)

    def test_clean_geometry_and_files_allow_disposable_teardown(self):
        self.verify()
        self.assertIs(self.report["cleanFixtureRetained"], True)

    def test_even_same_style_class_geometry_drift_prevents_teardown(self):
        self.after["nativeStyleGeometrySha256"] = "c" * 64
        with self.assertRaises(RuntimeError):
            self.verify()
        self.assertNotIn("cleanFixtureRetained", self.report)

    def test_identical_bytes_rewritten_prevents_teardown(self):
        self.report["fileWitnessAfter"]["part"]["writeNs"] = 2
        with self.assertRaises(RuntimeError):
            self.verify()
        self.assertNotIn("cleanFixtureRetained", self.report)

    def test_unavailable_health_prevents_teardown(self):
        self.report["healthAfter"] = {"ok": False}
        with self.assertRaises(RuntimeError):
            self.verify()
        self.assertNotIn("cleanFixtureRetained", self.report)


class StyleSketchDiagnosticsTests(unittest.TestCase):
    def test_failed_preparation_retains_exact_native_diagnostics(self):
        native = [{"stage": "reading-native-segments", "evidence": {"segments": [{"nativeType": 3}]}}]
        receipt = {"ok": False, "error": {"code": "query_failed", "message": "Unexpected native segment count."}}
        with TemporaryDirectory() as folder:
            root = Path(folder).resolve()
            (root / "style-sketch-evidence.json").write_text(json.dumps(native), encoding="utf-8")
            report = {}
            args = SimpleNamespace(fixture_root=root, pid=100)
            with self.assertRaises(RuntimeError):
                RUNNER["style_measurement"](report, lambda *args, **kwargs: receipt, root,
                    args, "fixture-start", "preparation", "prepareU2StyleAssembly")
        self.assertEqual(native, report["styleSketchEvidence"])
        self.assertEqual(receipt, report["preparation"])


if __name__ == "__main__":
    unittest.main()
