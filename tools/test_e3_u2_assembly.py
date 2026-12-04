"""Check that the style assembly oracle requires the exact public no-act boundary."""

from copy import deepcopy
from pathlib import Path
from runpy import run_path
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


if __name__ == "__main__":
    unittest.main()
