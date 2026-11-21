"""Offline checks for the attended E2 capture evidence classifier."""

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
