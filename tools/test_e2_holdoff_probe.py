"""Offline checks for E2 capture evidence and cleanup selection."""

from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
from unittest import TestCase


spec = spec_from_file_location("e2_holdoff_probe", Path(__file__).with_name("e2-holdoff-probe.py"))
probe = module_from_spec(spec)
spec.loader.exec_module(probe)


class CaptureEvidenceTests(TestCase):
    def setUp(self):
        self.evidence = {
            "failures": {},
            "capture": {
                "saved": True,
                "saveErrors": 0,
                "saveWarnings": 0,
                "copyExists": True,
                "sameSourceState": True,
                "sameSourceDisk": True,
            },
            "copyVolumeM3": 0.00011483517687777564,
            "liveVolumeM3": 0.00011483517687777564,
            "disk": {"depthMetres": 0.025},
            "diskVolumeM3": 0.00013989579662823846,
            "openDocuments": 0,
        }

    def test_full_attended_evidence_passes(self):
        self.assertTrue(probe.capture_fixture_passed(self.evidence))

    def test_needs_rebuild_warning_keeps_the_capture_unverified(self):
        self.evidence["capture"]["saveWarnings"] = 2
        self.assertFalse(probe.capture_fixture_passed(self.evidence))

    def test_changed_source_state_keeps_the_capture_unverified(self):
        self.evidence["capture"]["sameSourceState"] = False
        self.assertFalse(probe.capture_fixture_passed(self.evidence))

    def test_clean_control_without_the_divergent_disk_state_fails(self):
        self.evidence["disk"]["depthMetres"] = 0.020
        self.evidence["diskVolumeM3"] = self.evidence["liveVolumeM3"]
        self.assertFalse(probe.capture_fixture_passed(self.evidence))

    def test_failed_or_missing_observations_keep_capture_unverified(self):
        self.evidence["failures"]["openDocuments"] = "Worker lost"
        self.assertFalse(probe.capture_fixture_passed(self.evidence))
        self.evidence["failures"].clear()
        del self.evidence["diskVolumeM3"]
        self.assertFalse(probe.capture_fixture_passed(self.evidence))

    def test_generated_evidence_requires_host_origin_and_matching_clean_undo(self):
        capture = self.evidence["capture"]
        saved = {"depthMetres": 0.025, "saveFlag": False, "updateStamp": 148, "configuration": "Default"}
        undone = {**saved, "depthMetres": 0.020}
        capture.update(
            openedByInvocation=True, stage="capture-collected", afterRecordedSave=saved,
            afterRecordedUndo=undone, before=undone.copy(),
        )
        self.assertFalse(probe.generated_capture_passed(self.evidence))
        capture["fixtureOrigin"] = "recorded-api-undo"
        self.assertTrue(probe.generated_capture_passed(self.evidence))
        saved["updateStamp"] += 1
        self.assertFalse(probe.generated_capture_passed(self.evidence))

    def test_generated_refusal_does_not_reopen_another_probe_window(self):
        capture = {"openedByInvocation": False, "cleanupToken": "unowned"}
        self.assertIsNone(probe.capture_reopen_request(capture, generated=True))
        self.assertEqual(probe.capture_reopen_request(capture, generated=False),
                         ("reopen", {"fixture": "dimension"}))

    def test_generated_open_without_verified_cleanup_leaves_window_in_place(self):
        capture = {"openedByInvocation": True, "stage": "verify-recorded-save-identity"}
        self.assertIsNone(probe.capture_reopen_request(capture, generated=True))
        capture["cleanupToken"] = "owned"
        self.assertEqual(probe.capture_reopen_request(capture, generated=True),
                         ("reopenRecordedCapture", {"fixture": "dimension", "cleanupToken": "owned"}))

    def test_private_disk_measurement_does_not_replace_reopen_or_empty_inventory(self):
        self.evidence["privateDiskVolumeM3"] = self.evidence.pop("diskVolumeM3")
        del self.evidence["disk"]
        self.assertFalse(probe.capture_fixture_passed(self.evidence))

    def test_private_rebuild_control_requires_exact_warning_and_preserved_source_through_cleanup(self):
        before = {"path": "fixture", "depthMetres": 0.02, "configuration": "Default",
                  "saveFlag": False, "updateStamp": 148}
        capture = self.evidence["capture"]
        capture.update(fixtureOrigin="recorded-api-undo", openedByInvocation=True,
                       stage="capture-collected", saveWarnings=2, before=before,
                       afterRecordedSave={**before, "depthMetres": 0.025}, afterRecordedUndo=before.copy(),
                       privateRebuild={"passed": True, "stage": "private-rebuild-verified",
                                       "sourceDiskUnchanged": True, "sourceAfterPrivateWork": before.copy()})
        self.evidence.update(fixtureOrigin="recorded-api-undo",
                             disk={**before, "depthMetres": 0.025, "diskFingerprintPreserved": True})
        del self.evidence["liveVolumeM3"]
        self.assertTrue(probe.private_rebuild_passed(self.evidence))
        self.assertFalse(probe.capture_fixture_passed(self.evidence))
        capture["saveWarnings"] = 6
        self.assertFalse(probe.private_rebuild_passed(self.evidence))
        capture["saveWarnings"] = 2
        capture["privateRebuild"]["sourceAfterPrivateWork"]["saveFlag"] = True
        self.assertFalse(probe.private_rebuild_passed(self.evidence))
        capture["privateRebuild"]["sourceAfterPrivateWork"]["saveFlag"] = False
        self.evidence["disk"]["diskFingerprintPreserved"] = False
        self.assertFalse(probe.private_rebuild_passed(self.evidence))

    def test_truncated_private_rebuild_evidence_cannot_pass_or_authorize_cleanup(self):
        envelope = {"truncated": True, "fullResultPath": "opaque"}
        self.evidence.update(fixtureOrigin="recorded-api-undo", capture=envelope)
        self.assertFalse(probe.private_rebuild_passed(self.evidence))
        for generated in (True, False):
            self.assertIsNone(probe.capture_reopen_request(envelope, generated=generated, private_rebuild=True))

    def test_failed_attended_rebuild_cannot_authorize_cleanup_even_with_token(self):
        capture = {"fixtureOrigin": "hand-undo", "cleanupToken": "owned", "stage": "private-rebuild-refused"}
        self.assertIsNone(probe.capture_reopen_request(capture, generated=False, private_rebuild=True))
        capture["privateRebuild"] = {"passed": False, "stage": "reopen-rebuilt-copy"}
        self.assertIsNone(probe.capture_reopen_request(capture, generated=False, private_rebuild=True))
        capture["privateRebuild"] = {"passed": True, "stage": "private-rebuild-verified"}
        self.assertIsNone(probe.capture_reopen_request(capture, generated=False, private_rebuild=True))
        capture["stage"] = "capture-collected"
        self.assertEqual(probe.capture_reopen_request(capture, generated=False, private_rebuild=True),
                         ("reopenRecordedCapture", {"fixture": "dimension", "cleanupToken": "owned"}))
