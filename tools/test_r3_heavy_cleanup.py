from copy import deepcopy
from dataclasses import dataclass
from math import acos, atan2, cos, degrees, radians, sin
from pathlib import Path
from runpy import run_path
from types import SimpleNamespace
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
    def test_both_crown_designs_use_their_own_90_degree_pitch_cone(self):
        @dataclass
        class Spec:
            teeth: str
            mate_teeth: str
            shaft_angle: str

        fixtures = {"bevel": Spec("20", "40", "90"), "crown": Spec("40", "20", "120")}
        designs = VERIFY["heavy_designs"](lambda kind: SimpleNamespace(spec=fixtures[kind]),
                                         lambda teeth, mate: degrees(acos(-mate / teeth)))
        self.assertEqual([(item.teeth, item.mate_teeth) for item in designs],
                         [("20", "35"), ("35", "20"), ("40", "20"), ("55", "20")])
        self.assertEqual(designs[2], fixtures["crown"])
        for item in designs[2:]:
            with self.subTest(teeth=item.teeth):
                shaft = radians(float(item.shaft_angle))
                pitch = degrees(atan2(sin(shaft), int(item.mate_teeth) / int(item.teeth) + cos(shaft)))
                self.assertAlmostEqual(pitch, 90)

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
