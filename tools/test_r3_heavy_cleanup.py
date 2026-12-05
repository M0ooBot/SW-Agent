from copy import deepcopy
from pathlib import Path
from runpy import run_path
import unittest

VERIFY = run_path(str(Path(__file__).with_name("e3-r3-heavy-cleanup.py")))


def receipt():
    origin = "c_origin"
    artifacts = [dict(artifactRef=f"artifact:{i}", changeId=origin, document=dict(documentRef=f"document:{i}", path=""))
                 for i in range(4)]
    handler = dict(route="owned-untitled-document-close", requiresApproval=True, artifact=artifacts[0],
                   additionalArtifacts=artifacts[1:],
                   request=dict(priorChangeId=origin, artifactRefs=[row["artifactRef"] for row in artifacts]))
    ledger = dict(id="c_cleanup", approval=dict(planHash="approve", plan=handler), stages=[dict(stage="done")], outcome="success")
    result = dict(ok=True, stage="verified", outcome="success", actDispatched=True, route=handler["route"],
                  changeId=ledger["id"], planHash="approve",
                  artifacts=[dict(artifactRef=row["artifactRef"], document=row["document"], disposition="closed")
                             for row in artifacts],
                  checkpoints=[dict(copyPath=f"backup-{i}.sldprt", document=row["document"], sha256="a" * 64)
                               for i, row in enumerate(artifacts)])
    return artifacts, ledger, result


class HeavyCleanupTests(unittest.TestCase):
    def test_normal_review_binds_order_and_one_origin(self):
        artifacts, ledger, _ = receipt()
        plan = ledger["approval"]["plan"]
        VERIFY["confirm_group"](plan, artifacts[0]["changeId"], artifacts)
        for key in ("request", "additionalArtifacts", "retainedArtifacts"):
            different = deepcopy(plan)
            if key == "request":
                different[key]["priorChangeId"] = "foreign"
            elif key == "additionalArtifacts":
                different[key].reverse()
            else:
                different[key] = [{"artifactRef": "artifact:other"}]
            with self.subTest(key=key), self.assertRaises(RuntimeError):
                VERIFY["confirm_group"](different, artifacts[0]["changeId"], artifacts)

    def test_verified_cleanup_requires_the_exact_native_checkpoint_per_member(self):
        artifacts, ledger, result = receipt()
        check = VERIFY["verify_closed_group"]
        check(result, deepcopy(result), ledger, artifacts)
        for key in ("artifact", "checkpoint", "plan", "replay"):
            changed = deepcopy(result)
            if key == "artifact":
                changed["artifacts"][-1]["disposition"] = "retained"
            elif key == "checkpoint":
                changed["checkpoints"][-1]["copyPath"] = "BACKUP-0.sldprt"
            elif key == "plan":
                changed["planHash"] = "different"
            with self.subTest(key=key), self.assertRaises(RuntimeError):
                check(changed, deepcopy(changed) if key != "replay" else {}, ledger, artifacts)


if __name__ == "__main__":
    unittest.main()
