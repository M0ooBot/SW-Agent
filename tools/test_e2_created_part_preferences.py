"""Offline checks of X3.4 acceptance failure handling."""

from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from runpy import run_path
import unittest


harness = run_path(str(Path(__file__).with_name("e2-created-part-preferences.py")))
follow_through = harness["follow_through"]
owned_artifact_refs = harness["owned_artifact_refs"]


class FailureHandlingTests(unittest.TestCase):
    def test_fixture_assertion_still_finalizes_using_returned_ownership(self):
        evidence = {}
        closed = []
        prior = {"retainedArtifacts": [
            {"artifactRef": "doc:sample"},
            {"artifactRef": "artifact:sample"},
            {"artifactRef": "artifact:sample"},
        ]}

        with self.assertRaisesRegex(RuntimeError, "wrong outcome"):
            with follow_through(lambda: closed.extend(owned_artifact_refs(evidence["creation"])), evidence, "creation"):
                evidence["creation"] = prior
                raise RuntimeError("wrong outcome")

        self.assertEqual(closed, ["artifact:sample"])
        self.assertIn("wrong outcome", evidence["creationPrimaryError"])

    def test_failure_after_job_submission_joins_before_replaying_and_preserves_both_errors(self):
        evidence = {}
        steps = []

        def replay():
            steps.append("replay attempted")
            raise TimeoutError("settings still pending")

        with self.assertRaisesRegex(RuntimeError, "missing witness") as failure:
            with follow_through(replay, evidence, "deadline"):
                with ThreadPoolExecutor(max_workers=1) as pool:
                    pool.submit(steps.append, "submission finished")
                    raise RuntimeError("missing witness")

        self.assertEqual(steps, ["submission finished", "replay attempted"])
        self.assertIn("missing witness", evidence["deadlinePrimaryError"])
        self.assertIn("settings still pending", evidence["deadlineFinalizationError"])
        self.assertIn("settings still pending", failure.exception.__notes__[0])

    def test_failed_finalization_fails_an_otherwise_passing_case(self):
        evidence = {}

        def cleanup():
            raise RuntimeError("fixture still open")

        with self.assertRaisesRegex(RuntimeError, "fixture still open"):
            with follow_through(cleanup, evidence, "fixture"):
                pass

        self.assertIn("fixture still open", evidence["fixtureFinalizationError"])
        self.assertNotIn("fixturePrimaryError", evidence)

    def test_no_owned_artifact_without_a_receipt(self):
        self.assertEqual(owned_artifact_refs({}), [])
        self.assertEqual(owned_artifact_refs({"retainedArtifacts": [{"artifactRef": "doc:sample"}]}), [])
