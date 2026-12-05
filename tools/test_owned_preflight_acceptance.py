from copy import deepcopy
from pathlib import Path
from runpy import run_path
import unittest


STOP = run_path(str(Path(__file__).with_name("e3-owned-stop.py")))
ARTIFACT = {"artifactRef": "artifact:1", "changeId": "c_origin", "document": {"title": "Part1"}}
JOB = {"changeStage": "preflight", "jobId": "j_fixture", "workerDispatched": True}
LEDGER = {"id": "c_stop", "approval": None, "queueJobs": [JOB],
          "stages": [{"stage": stage} for stage in ("queued", "preflight", "done")]}
MARKER = {"jobId": "j_fixture", "stage": "inspectMember"}
RECEIPT = {"ok": False, "stage": "preflight", "changeId": "c_stop", "actDispatched": False,
           "error": {"code": "cancelled"}, "queueReceipt": {"jobs": [JOB]}}


class OwnedPreflightAcceptanceTests(unittest.TestCase):
    def test_cooperative_stop_requires_no_act_or_worker_loss(self):
        verify = STOP["verify_preflight_stop"]
        self.assertIsNone(verify(RECEIPT, LEDGER, MARKER, [ARTIFACT], "cooperative", "pid/worker"))
        with self.assertRaisesRegex(ValueError, "without approval"):
            verify(RECEIPT, dict(LEDGER, approval={"plan": "unexpected"}), MARKER, [ARTIFACT],
                   "cooperative", "pid/worker")
        with self.assertRaisesRegex(ValueError, "lost ownership"):
            verify(dict(RECEIPT, workerTerminated=True), LEDGER, MARKER, [ARTIFACT], "cooperative", "pid/worker")

    def test_killed_preflight_checks_exact_source_and_ownership_without_claiming_open_state(self):
        verify = STOP["verify_preflight_stop"]
        lost = {"artifactRef": "artifact:1", "changeId": "c_origin", "title": "Part1",
                "agentDisposition": "left-to-user", "disposition": "open-state-unconfirmed"}
        killed = dict(RECEIPT, workerTerminated=True, solidWorksExited=False, inputHeldAtKill=False,
                      ownedArtifactReconciliation={"inventorySource": "preflight", "ownershipProofLost": [lost]})
        self.assertEqual(verify(killed, LEDGER, MARKER, [ARTIFACT], "timeout", "pid/worker"), "pid/worker")
        with self.assertRaisesRegex(ValueError, "without claiming later open state"):
            changed = deepcopy(killed)
            changed["ownedArtifactReconciliation"]["ownershipProofLost"][0]["disposition"] = "left-open"
            verify(changed, LEDGER, MARKER, [ARTIFACT], "timeout", "pid/worker")
        with self.assertRaisesRegex(ValueError, "without claiming later open state"):
            verify(killed, LEDGER, dict(MARKER, stage="setup"), [ARTIFACT], "force", "pid/worker")
        killed["ownedArtifactReconciliation"]["inventorySource"] = "generation"
        self.assertEqual(verify(killed, LEDGER, dict(MARKER, stage="setup"), [ARTIFACT], "force", "pid/worker"),
                         "pid/worker")

    def test_saved_survivor_checks_independent_fingerprint_without_content_read(self):
        from tempfile import TemporaryDirectory
        with TemporaryDirectory() as temp:
            path = Path(temp) / "first.sldprt"
            path.touch()
            native = {"length": 0, "identity": {"volume": 2, "low": 3, "high": 4}, "sha256": "a" * 64}
            document = {"Path": str(path).upper(), "Type": "Part", "Dirty": False, "Visible": True,
                        "ActiveConfiguration": "Default"}
            saved = {"nativeFile": native, "nativeSha256": "a" * 64, "document": {"configuration": "Default"}}
            verify = STOP["matches_saved_set_survivor"]
            self.assertTrue(verify([document], path, saved, native))
            self.assertFalse(verify([document], path, saved, dict(native, identity={"volume": 2, "low": 0, "high": 0})))

    def test_release_during_backup_does_not_invent_completed_recovery_copy(self):
        verify = STOP["verify_interrupted_cleanup"]
        row = {"artifactRef": "artifact:1", "documentRef": "document:1", "disposition": "not-closed",
               "reason": "input-released", "stage": "backup.saveCopy", "liveOpenVerified": False}
        artifact = dict(ARTIFACT, document={"documentRef": "document:1", "title": "Part1"})
        args = artifact, Path("unused"), "input-released", "backup.saveCopy"
        self.assertEqual(verify({"cleanupInterruptedArtifacts": [row]}, *args, controlled=True,
                                checkpoint_required=False), row)
        with self.assertRaisesRegex(ValueError, "claimed a verified backup"):
            verify({"cleanupInterruptedArtifacts": [dict(row, checkpoint={})]}, *args,
                   controlled=True, checkpoint_required=False)


if __name__ == "__main__":
    unittest.main()
