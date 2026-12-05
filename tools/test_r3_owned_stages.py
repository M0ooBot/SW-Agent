from copy import deepcopy
from math import ceil
import json
from pathlib import Path
from runpy import run_path
from tempfile import TemporaryDirectory
import unittest

STAGES = run_path(str(Path(__file__).with_name("e3-verify-owned-stages.py")))


def synthesize(route, costs, measurement=False):
    output = {}
    for phase, prices in costs.items():
        planned, optional = STAGES["stage_plan"](route, phase, prices)
        rows = []
        total = 0
        for (member, stage), repetitions in planned.items():
            cost = prices[member] if member is not None else (
                sum(prices.values()) if None not in prices.values() else None)
            allowance = 600_000 if measurement or cost is None else min(600_000, ceil(16 * cost + 30_000))
            total += allowance * repetitions
            if (member, stage) in optional:
                continue
            for _ in range(repetitions):
                rows.append(dict(sequence=len(rows) + 1, stage=stage, memberRef=member,
                                 allowanceMs=allowance, milliseconds=900, computeMilliseconds=800))
        output[phase] = {"complete": True, "computeAllowanceTotalMs": total, "guardStages": rows}
    return output


class OwnedStageTests(unittest.TestCase):
    def test_measurement_and_default_plan_prices(self):
        costs = {"preflight": {"target:1": 12_501, "target:2": 25_505},
                 "act": {"document:one": 12_501, "document:two": 25_505}}
        verify = STAGES["verify_owned_stages"]
        default = synthesize("save-set", costs)
        measured = synthesize("save-set", costs, measurement=True)
        normal = verify(default, costs, route="save-set", multiple=16)
        strict_measurement = verify(measured, costs, route="save-set", multiple=16, measurement=True)
        self.assertEqual({row["allowanceMs"] for row in normal}, {230_016, 438_080, 600_000})
        self.assertEqual({row["allowanceMs"] for row in strict_measurement}, {600_000})
        self.assertEqual(sum(row["stage"] == "workspaceBeforeResolve" for row in normal), 2)
        with self.assertRaisesRegex(ValueError, "total allowance"):
            verify(measured, costs, route="save-set", multiple=16)

    def test_normal_headroom_and_measurement_ceiling(self):
        row = dict(phase="act", stage="backup", captureCostMs=10_000, allowanceMs=190_000,
                   milliseconds=110_000, computeMilliseconds=100_000)
        with self.assertRaisesRegex(ValueError, "headroom"):
            STAGES["stage_headroom"]([row], measurement=False, multiple=16)
        self.assertEqual(STAGES["stage_headroom"]([row], measurement=True, multiple=16)["minimumMultiple"], 17)
        row["computeMilliseconds"] = 300_001
        with self.assertRaisesRegex(ValueError, "Stop for review"):
            STAGES["stage_headroom"]([row], measurement=True, multiple=16)

    def test_minimum_multiple_uses_exact_rounded_product_allowance(self):
        row = dict(phase="act", stage="backup", captureCostMs=10_000.03125, allowanceMs=190_001,
                   milliseconds=100_000, computeMilliseconds=95_000.5)
        self.assertEqual(STAGES["stage_headroom"]([row], measurement=False, multiple=16)["minimumMultiple"], 16)
        row["computeMilliseconds"] += 0.00001
        self.assertEqual(STAGES["minimum_multiple"]([row]), 17)

    def test_checkpoint_receipt_archives_worker_attestation_without_opening_model(self):
        with TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            checkpoint = root / "backups" / "c_fixture" / "member"
            checkpoint.mkdir(parents=True)
            evidence = root / "evidence"
            evidence.mkdir()
            native_path = checkpoint / "native.sldprt"
            receipt = {"copyPath": str(native_path), "document": {"documentRef": "doc:1"}, "sha256": "a" * 64,
                       "liveContentSha256": "b" * 64, "verifiedChecks": ["native copy reopened"]}
            (checkpoint / "checkpoint.json").write_text(json.dumps(receipt))
            archive = STAGES["archive_checkpoint_receipts"]
            self.assertEqual(archive(root, evidence, "c_fixture", [str(native_path)], ["doc:1"]), [receipt])
            with self.assertRaisesRegex(ValueError, "approved native member"):
                archive(root, evidence, "c_fixture", [str(native_path)], ["doc:2"])
            (evidence / "owned-checkpoint-1.json").unlink()
            raw = json.dumps({"artifactRef": "artifact:1", **receipt})
            (checkpoint / "checkpoint.json").write_text(raw)
            with self.assertRaisesRegex(ValueError, "exact originating artifact"):
                archive(root, evidence, "c_fixture", [str(native_path)], ["doc:1"], artifact_refs=["artifact:2"])
            self.assertEqual(archive(root, evidence, "c_fixture", [str(native_path)], ["doc:1"],
                                     artifact_refs=["artifact:1"]), [receipt])
            self.assertEqual((evidence / "owned-checkpoint-1.json").read_text(), raw)

    def test_successful_save_set_requires_each_workspace_repeat(self):
        costs = {"preflight": {"target:1": 10_000, "target:2": 10_000},
                 "act": {"document:one": 10_000, "document:two": 10_000}}
        for name in ("workspaceBeforeResolve", "workspaceBeforeSave", "workspaceAfterSave", "snippetAfterMember"):
            sample = synthesize("save-set", costs)
            rows = sample["act"]["guardStages"]
            omitted = next(i for i, row in enumerate(rows) if row["stage"] == name)
            del rows[omitted]
            for i, row in enumerate(rows, 1):
                row["sequence"] = i
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "required repeat"):
                STAGES["verify_owned_stages"](sample, costs, route="save-set", multiple=16)

    def test_unknown_cost_uses_ceiling_for_member_and_job_but_not_other_members(self):
        costs = {"preflight": {"artifact:known": 10_000, "artifact:unknown": None},
                 "act": {"artifact:known": 10_000, "artifact:unknown": None}}
        results = STAGES["verify_owned_stages"](synthesize("cleanup", costs), costs, route="cleanup", multiple=16)
        self.assertEqual({row["allowanceMs"] for row in results if row["memberRef"] == "artifact:known"}, {190_000})
        self.assertEqual({row["allowanceMs"] for row in results if row["memberRef"] != "artifact:known"}, {600_000})

    def test_rejects_incomplete_or_wrong_stage(self):
        costs = {phase: {"artifact:one": 10_000} for phase in ("preflight", "act")}
        receipted = synthesize("cleanup", costs)
        for fault in ("sequence", "scope", "stage", "allowance", "unfinished", "missing", "repeat", "total"):
            sample = deepcopy(receipted)
            rows = sample["act"]["guardStages"]
            if fault == "sequence":
                rows[1]["sequence"] += 1
            elif fault == "scope":
                rows[1]["memberRef"] = "artifact:other"
            elif fault == "stage":
                rows[1]["stage"] = "unrecognized"
            elif fault == "allowance":
                rows[1]["allowanceMs"] -= 1
            elif fault == "unfinished":
                rows[1].pop("milliseconds")
            elif fault == "missing":
                del rows[-1]
            elif fault == "repeat":
                rows.append(dict(rows[1], sequence=len(rows) + 1))
            else:
                sample["act"]["computeAllowanceTotalMs"] -= 1
            with self.subTest(fault=fault), self.assertRaises(ValueError):
                STAGES["verify_owned_stages"](sample, costs, route="cleanup", multiple=16)

    def test_split_guard_and_proof_streams_archive_original_files(self):
        rows = [{"sequence": 1, "stage": "setup", "allowanceMs": 50_000,
                 "milliseconds": 30_000, "computeMilliseconds": 30_002}]
        phases = {phase: {"computeAllowanceTotalMs": 150_000, "guardStages": rows,
                          "ownershipProofReadable": True, "complete": True}
                  for phase in ("preflight", "act")}
        with TemporaryDirectory() as temp:
            root = Path(temp)
            directory = root / "results"
            directory.mkdir()
            out = root / "evidence"
            out.mkdir()
            jobs = []
            for phase, suffix in (("preflight", "A"), ("act", "B")):
                job = "j_" + suffix * 26
                jobs.append(dict(jobId=job, changeStage=phase, workerDispatched=True, workerRunMs=30_010,
                                 outcome="succeeded"))
                fixtures = {
                    "cleanup-timings": [{"computeAllowanceTotalMs": 150_000}, {"complete": True, "journalWriteMs": 0}],
                    "owned-guard": [{"computeAllowanceTotalMs": 150_000, "guardStageLimit": 3},
                                    {"guardStageStart": 1, "stage": "setup"},
                                    {"guardStageAllowance": 1, "allowanceMs": 50_000},
                                    {"guardStageEnd": 1, "milliseconds": 30_000, "computeMilliseconds": 30_002}],
                    "owned-proof": [{"proofRowLimit": 9}],
                    "owned-inventory": [{"workerGeneration": "owned-generation", "artifacts": []}],
                }
                for kind, fixture in fixtures.items():
                    (directory / f"{job}-{kind}.json").write_text(
                        "".join(json.dumps(row) + "\n" for row in fixture), encoding="utf-8")
            files = STAGES["archive_stage_journals"](root, out, jobs, phases)
            self.assertEqual(files["act"]["guardStageLimit"], 3)
            self.assertEqual(set(files["act"]["files"]), {"diagnostics", "guard", "proof", "inventory"})
            for section in files.values():
                for archived in section["files"].values():
                    self.assertTrue((out / archived["path"]).is_file())

    def test_setup_compute_may_include_lead(self):
        costs = {phase: {"artifact:one": 10_000} for phase in ("preflight", "act")}
        measured = synthesize("cleanup", costs)
        measured["act"]["guardStages"][0]["computeMilliseconds"] = 1_500
        STAGES["verify_owned_stages"](measured, costs, route="cleanup", multiple=16)
        measured["act"]["guardStages"][1]["computeMilliseconds"] = 1_500
        with self.assertRaisesRegex(ValueError, "elapsed time"):
            STAGES["verify_owned_stages"](measured, costs, route="cleanup", multiple=16)

    def test_raw_stage_journal_preserves_the_single_unfinished_hang(self):
        raw = [
            {"computeAllowanceTotalMs": 900_000},
            {"guardStageStart": 1, "stage": "setup"},
            {"guardStageAllowance": 1, "allowanceMs": 300_000},
            {"startedCallSite": "initialInventory", "sequence": 1},
            {"sequence": 1, "callSite": "initialInventory", "milliseconds": 20},
            {"guardStageEnd": 1, "milliseconds": 25, "computeMilliseconds": 20},
            {"guardStageStart": 2, "stage": "backup", "memberRef": "artifact:one"},
            {"guardStageAllowance": 2, "allowanceMs": 600_000},
        ]
        def replay(rows):
            body = "".join(json.dumps(row) + "\n" for row in rows).encode()
            return STAGES["replay_raw_stages"](body)
        parsed = replay(raw)
        self.assertFalse(parsed["complete"])
        self.assertEqual(parsed["guardStages"][-1],
                         {"sequence": 2, "stage": "backup", "memberRef": "artifact:one", "allowanceMs": 600_000})
        with self.assertRaisesRegex(ValueError, "overlap"):
            replay(raw + [{"guardStageStart": 3, "stage": "close"}])
        with self.assertRaisesRegex(ValueError, "allowance"):
            replay(raw + [{"guardStageAllowance": 2, "allowanceMs": 700_000}])

    def test_only_kill_may_archive_torn_stage_tail(self):
        raw = (b'{"computeAllowanceTotalMs":900000,"guardStageLimit":2}\n'
               b'{"guardStageStart":1,"stage":"backup","memberRef":"artifact:one"}\n'
               b'{"guardStageAllowance":1,"allowanceMs":600000}\n'
               b'{"guardStageEnd":')
        with self.assertRaisesRegex(ValueError, "partial row"):
            STAGES["replay_raw_stages"](raw)
        raw_result = STAGES["replay_raw_stages"](raw, allow_torn_tail=True)
        self.assertTrue(raw_result["tornTail"])
        self.assertNotIn("milliseconds", raw_result["guardStages"][-1])
        proof = b'{"proofRowLimit":6}\n{"mutatingOwnedDocument":'
        with self.assertRaisesRegex(ValueError, "partial row"):
            STAGES["replay_owned_proof"](proof)
        self.assertEqual(STAGES["replay_owned_proof"](proof, allow_torn_tail=True), (6, [], True))

    def test_hang_binds_exact_cad_birth_and_both_artifact_snapshots(self):
        stop = run_path(str(Path(__file__).with_name("e3-owned-stop.py")))
        marker = {"changeId": "c_origin", "workerPid": 23, "instance": {"pid": 44, "start": "0001-01-01T00:00:00.0000009Z"}}
        stop["verify_hang_marker"](marker, 44, 9, 23, "c_origin")
        for variant in ({"pid": 45}, {"start": "0001-01-01T00:00:00.0000010Z"}):
            with self.assertRaisesRegex(ValueError, "generations"):
                stop["verify_hang_marker"](marker | {"instance": marker["instance"] | variant}, 44, 9, 23, "c_origin")
        artifacts = [{"artifactRef": "artifact:a", "changeId": "c_a", "document": {"documentRef": "document:a"}},
                     {"artifactRef": "artifact:b", "changeId": "c_b", "document": {"documentRef": "document:b"}}]
        inventory = {"workerGeneration": "generation", "artifacts": artifacts}
        journals = {phase: {"ownershipInventory": deepcopy(inventory), "closedArtifacts": []}
                    for phase in ("preflight", "act")}
        stop["verify_hang_inventory"](journals, artifacts)
        for variant in ({"workerGeneration": "different"}, {"artifacts": [artifacts[0], artifacts[0]]},
                        {"artifacts": [artifacts[0] | {"changeId": "foreign"}, artifacts[1]]},
                        {"artifacts": [artifacts[0] | {"document": {"documentRef": "document:other"}}, artifacts[1]]}):
            changed = deepcopy(journals)
            changed["act"]["ownershipInventory"].update(variant)
            with self.assertRaisesRegex(ValueError, "originating artifact tuples"):
                stop["verify_hang_inventory"](changed, artifacts)

    def test_hang_reconciles_the_expired_input_as_uncertain(self):
        stop = run_path(str(Path(__file__).with_name("e3-owned-stop.py")))
        artifact = {"artifactRef": "artifact:one", "changeId": "c_origin", "document": {"title": "Part1"}}
        marker = {"stage": "backup", "sequence": 2, "allowanceMs": 190_000, "memberRef": artifact["artifactRef"]}
        guard = {"jobId": "j_act", "hangGuard": marker}
        timing = {"complete": False, "activeGuardStage": marker,
                  "guardStages": [{"stage": "setup", "sequence": 1, "milliseconds": 13}, marker]}
        captured = {"artifact": artifact, "milliseconds": 10_000}
        persisted = {"jobId": "j_act", "hangGuard": {("name" if key == "stage" else key): value
                                                     for key, value in marker.items()}}
        self.assertEqual(stop["verify_hang_guard"](timing, guard, persisted, marker | {"jobId": "j_act"},
                                                   190_020, artifact, captured), marker)
        with self.assertRaisesRegex(ValueError, "priced stage allowance"):
            stop["verify_hang_guard"](timing, guard, guard, marker | {"jobId": "j_act"}, 45_000, artifact, captured)
        lost = {"artifactRef": artifact["artifactRef"], "changeId": artifact["changeId"], "title": "Part1",
                "disposition": "open-state-unconfirmed", "lastVerifiedOpen": True, "agentDisposition": "left-to-user"}
        receipt = {"ownedArtifactReconciliation": {"inventorySource": "act", "ownershipProofLost": [lost]},
                   "inputHeldAtKill": False, "workerTerminated": True, "solidWorksExited": False}
        self.assertEqual(stop["verify_worker_loss"](receipt, [artifact], cancellation_requested=False)["receiptOpenState"],
                         "open-state-unconfirmed")
        lost["disposition"] = "left-open"
        with self.assertRaisesRegex(ValueError, "incorrect open-state"):
            stop["verify_worker_loss"](receipt, [artifact], cancellation_requested=False)

    def test_stage_calibration_uses_measured_compute_and_stops_above_half_cap(self):
        base = {"phase": "act", "stage": "capture", "milliseconds": 150_006, "computeMilliseconds": 150_001,
                "captureCostMs": 15_000}
        self.assertEqual(STAGES["minimum_multiple"]([base]), 19)
        with self.assertRaisesRegex(ValueError, "Stop for review"):
            STAGES["minimum_multiple"]([base | {"computeMilliseconds": 300_001}])

    def test_file_backed_incomplete_capture_uses_ceiling_but_complete_zero_is_measured(self):
        target = {"originatingChangeId": "c_origin", "artifactRef": "artifact:one",
                  "document": {"documentRef": "document:one"}}
        artifact = {"artifactRef": "artifact:one", "changeId": "c_origin", "document": target["document"]}
        with TemporaryDirectory() as temp:
            path = Path(temp) / "native-creation-owner.json"
            for complete, observed_ms, expected in ((False, 50_000, None), (True, 0, 0)):
                owner = {"changeId": "c_origin", "ok": True, "artifacts": [artifact],
                         "artifactCaptureTimings": {"act": {"complete": complete,
                             "ownedCaptures": {"artifact:one": {"artifact": artifact, "milliseconds": observed_ms}}}}}
                path.write_text(json.dumps(owner), encoding="utf-8")
                loaded, digest = STAGES["archive"](path)
                self.assertEqual(len(digest), 64)
                self.assertEqual(STAGES["settings_from_origins"]([target], {"c_origin": loaded}),
                                 {"preflight": {"target:1": expected}, "act": {"document:one": expected}})

    def test_capture_cost_binds_real_receipt_map_shape(self):
        target = {"originatingChangeId": "c_origin", "artifactRef": "artifact:one",
                  "document": {"documentRef": "document:one"}}
        capture = {"artifact": {"changeId": "c_origin", "artifactRef": "artifact:one",
                                "document": {"documentRef": "document:one"}},
                   "milliseconds": 8_273.355}
        owner = {"ok": True, "changeId": "c_origin", "artifacts": [deepcopy(capture["artifact"])],
                 "artifactCaptureTimings": {"act": {"complete": True, "ownedCaptures": {"artifact:one": capture}}}}
        changes = {"c_origin": owner}
        self.assertEqual(STAGES["settings_from_origins"]([target], changes),
                         {"preflight": {"target:1": 8_273.355}, "act": {"document:one": 8_273.355}})
        capture["artifact"]["changeId"] = "different-origin"
        with self.assertRaises(ValueError):
            STAGES["settings_from_origins"]([target], changes)
        owner.pop("artifactCaptureTimings")
        self.assertEqual(STAGES["settings_from_origins"]([target], changes),
                         {"preflight": {"target:1": None}, "act": {"document:one": None}})


if __name__ == "__main__":
    unittest.main()
