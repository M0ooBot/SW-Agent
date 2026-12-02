"""Offline checks of the exact artifact witness used by X3.1 cleanup approval."""

from pathlib import Path
from runpy import run_path
import unittest


cleanup_subject = run_path(str(Path(__file__).with_name("e3-assembly-create.py")))["cleanup_subject"]
ARTIFACT = "artifact:" + "1" * 32
DOCUMENT = "document:" + "2" * 32
OTHER_DOCUMENT = "document:" + "3" * 32


class CleanupWitnessTests(unittest.TestCase):
    def test_cleanup_proof_finding_following_artifact_does_not_hide_older_witness(self):
        findings = [
            {"kind": "artifactRetained", "path": ARTIFACT, "detail": f"{DOCUMENT} Assem3 (stamp 102, dirty False)"},
            {"kind": "artifactCleanupProofRecorded", "path": ARTIFACT, "detail": "The originating proof was recorded."},
        ]
        self.assertEqual(cleanup_subject({"findings": findings}), (ARTIFACT, DOCUMENT))

    def test_retained_artifact_record_supplies_the_witness_when_findings_are_cut(self):
        receipt = {"retainedArtifacts": [{"artifactRef": ARTIFACT, "detail": f"{DOCUMENT} Assem3"}]}
        self.assertEqual(cleanup_subject(receipt), (ARTIFACT, DOCUMENT))

    def test_successful_artifact_contains_structured_document_identity(self):
        receipt = {
            "artifacts": [{"artifactRef": ARTIFACT, "document": {"documentRef": DOCUMENT, "title": "Assem3"}}],
            "findings": [{"kind": "artifactRetained", "path": ARTIFACT, "detail": "The retained document was recorded."}],
        }
        self.assertEqual(cleanup_subject(receipt), (ARTIFACT, DOCUMENT))

    def test_conflicting_typed_witnesses_are_refused(self):
        receipt = {"findings": [
            {"kind": "artifactRetained", "path": ARTIFACT, "detail": f"{token} Assem3"}
            for token in (DOCUMENT, OTHER_DOCUMENT)
        ]}
        with self.assertRaises(RuntimeError):
            cleanup_subject(receipt)


    def test_conflict_between_retained_record_and_typed_finding_is_refused(self):
        receipt = {
            "retainedArtifacts": [{"artifactRef": ARTIFACT, "detail": f"{DOCUMENT} Assem3"}],
            "findings": [{"kind": "artifactRetained", "path": ARTIFACT, "detail": f"{OTHER_DOCUMENT} Assem3"}],
        }
        with self.assertRaises(RuntimeError):
            cleanup_subject(receipt)

    def test_conflict_between_structured_document_and_retained_record_is_refused(self):
        receipt = {
            "document": {"documentRef": DOCUMENT},
            "retainedArtifacts": [{"artifactRef": ARTIFACT, "detail": f"{OTHER_DOCUMENT} Assem3"}],
        }
        with self.assertRaises(RuntimeError):
            cleanup_subject(receipt)

    def test_missing_or_unknown_artifact_is_refused(self):
        for receipt in ({"document": {"documentRef": DOCUMENT}}, {"artifacts": [{"artifactRef": "part:unknown"}]}):
            with self.subTest(receipt=receipt), self.assertRaises(RuntimeError):
                cleanup_subject(receipt)

    def test_missing_or_unknown_document_token_is_refused(self):
        for record in ({"artifactRef": ARTIFACT}, {"artifactRef": ARTIFACT, "documentRef": "document:unknown"}):
            with self.subTest(record=record), self.assertRaises(RuntimeError):
                cleanup_subject({"retainedArtifacts": [record]})
