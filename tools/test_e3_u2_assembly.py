"""Check that the style assembly oracle requires the exact public no-act boundary."""

from copy import deepcopy
import json
from pathlib import Path
from runpy import run_path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import patch
import unittest

RUNNER = run_path(str(Path(__file__).with_name("e3-u2-assembly.py")))
CHANGE = "c_" + "A" * 26
TITLE = "U2StyleSpline.SLDPRT"


class RebuildQualificationTests(unittest.TestCase):
    def test_native_measurement_does_not_rebuild_the_dirty_fixture_through_the_public_route(self):
        args = SimpleNamespace(phase="edit_rebuild_stable", pid=42)
        files = {name: {"sha256": "a" * 64} for name in (*RUNNER["NAMES"], "U2Drive.sldasm")}
        before = [{"occurrenceId": f"occurrence-{index}", "contentSha256": "b" * 64,
                   "document": {"path": f"/fixture/{name}", "documentRef": f"document-{index}",
                                "dirty": False, "stamp": 138}}
                  for index, name in enumerate(RUNNER["NAMES"])]
        dirty = deepcopy(before)
        for row in dirty:
            row["document"].update(dirty=True, stamp=158)
        fields = ("measurementCompleted", "rebuildStable", "turnStable", "turnVerified",
                  "restorationStable", "restored", "fullDepthStable", "stableDriveAxes")
        value = dict.fromkeys(fields, True)
        value.update(errors=[], files=files, diskVerified=True, fullDepthRebuildTopOnly=False, before=before, afterRebuild=before,
                     afterTurn=before, afterRestoration=before, afterFullDepthRebuild=dirty)

        def tool(name, **kwargs):
            self.assertEqual("test_job", name)
            self.assertEqual("measureProtectedAssembly", kwargs["args"]["action"])
            return {"ok": True, "value": value, "queueReceipt": {"jobId": "j_" + "B" * 26}}

        report = {}
        RUNNER["qualify_protected_edit"](args, report, tool, Path("/private"), "fixture-start",
                                        Path("/fixture/U2Drive.sldasm"), files, {})
        self.assertEqual("edit_with_spline_components", report["requiredCompanion"])
        self.assertNotIn("restoringFullDepthRebuild", report)

    def test_pair_requires_same_revision_build_and_seed_receipts(self):
        phases = ("edit_rebuild_stable", "edit_with_spline_components")
        with TemporaryDirectory() as root:
            folders = [Path(root) / f"e3saveset{index:014x}" for index in (1, 2)]
            for index, (phase, folder) in enumerate(zip(phases, folders), 1):
                folder.mkdir()
                verified_seeds = {name: {"sha256": "d" * 64} for name in RUNNER["NAMES"]}
                assembly_file = {"sha256": "f" * 64}
                files = {**verified_seeds, "U2Drive.sldasm": assembly_file}
                rows = [{"occurrenceId": f"occurrence-{part}", "contentSha256": "e" * 64,
                         "document": {"path": rf"C:\fixture\{name}", "documentRef": f"document-{part}",
                                      "dirty": False}}
                        for part, name in enumerate(RUNNER["NAMES"])]
                readback = {"value": {"files": files, "errors": [], "diskVerified": True, "observed": rows},
                            "ok": True, "queueReceipt": {"jobId": "j_" + "D" * 26}}
                native_value = {**readback["value"], "fullDepthRebuildTopOnly": False}
                native_value.update(dict.fromkeys(("measurementCompleted", "rebuildStable", "stableDriveAxes",
                    "turnStable", "turnVerified", "restorationStable", "restored", "fullDepthStable"), True))
                native_value.update(dict.fromkeys(("before", "afterRebuild", "afterTurn", "afterRestoration",
                                                    "afterFullDepthRebuild"), rows))
                rebuilt = {"ok": True, "changeId": CHANGE, "planHash": "a" * 64, "unprotected": [], "moved": [],
                           "created": {}, "removed": {}, "changed": {}, "nativeRebuildSamples": 1,
                           "result": "full-depth-rebuild-returned", "route": "live-assembly-edit",
                           "actDispatched": True, "stage": "verified", "outcome": "success",
                           "queueReceipt": {"changeId": CHANGE, "slot": "user", "resource": "solidworks",
                               "workerDispatched": True, "outcome": "success", "jobs": [
                                   {"jobId": "j_" + token * 26, "workerDispatched": True, "outcome": "succeeded",
                                    "changeStage": stage} for token, stage in (("B", "preflight"), ("C", "act"))]}}
                document = {
                    "manifest": {"suite": phase, "instance": folder.name, "revision": "32.5.0",
                                 "cadPid": index, "cadTicks": str(index)},
                    "assembly-proofs": {"phase": phase, "passed": True, "instance": folder.name, "revision": "32.5.0",
                                        "pid": index, "ticks": str(index),
                                        "seedFiles": {"ok": True, "value": {"verified": True, "files": verified_seeds}},
                                        "requiredCompanion": phases[1],
                                        "preparation": {"value": {"assemblyFile": assembly_file}},
                                        "measurement": {**readback, "value": native_value},
                                        "beforePublicEdit": readback, "afterPublicEdit": readback,
                                        "restoringFullDepthRebuild": rebuilt,
                                        "restoringFullDepthRebuildDurable": deepcopy(rebuilt)},
                    "source-sha256": {"commit": "a" * 40, "tools": {"build-manifest.json": "b" * 64,
                                                                  "tools/e3-u2-assembly.py": "c" * 64}},
                    "isolation": {"exit": 0, "cadSlotEmptyBefore": True, "cadSlotEmptyAfter": True,
                                  "ownedProcessesGone": True, "inputBefore": "Default", "inputAfter": "Default"},
                    "proofs-summary": {"instance": folder.name, "revision": "32.5.0",
                                       "stages": [{"exit": 0, "driver": "e3-u2-assembly.py", "sha256": "c" * 64}]},
                }
                for filename, value in document.items():
                    (folder / f"{filename}.json").write_text(json.dumps(value), encoding="utf-8")
            verify = RUNNER["verify_rebuild_pair"]
            self.assertEqual(CHANGE, verify(*folders)["publicRebuildChangeId"])

            native_source, public_source = [folder / "source-sha256.json" for folder in folders]

            def write_seal(path, seal):
                source = json.loads(path.read_text(encoding="utf-8"))
                source["tools"]["build-manifest.json"] = seal
                path.write_text(json.dumps(source), encoding="utf-8")

            seal = "aB12" * 16
            write_seal(native_source, seal.upper())
            write_seal(public_source, seal)
            self.assertEqual(seal.lower(), verify(*folders)["buildManifestSha256"])
            for invalid, diagnostic in (
                    ("0" + seal[1:], "identical build"),
                    (seal[:-1], "invalid candidate build seal"),
                    (seal + " ", "invalid candidate build seal"),
                    ("g" + seal[1:], "invalid candidate build seal"),
                    (None, "invalid candidate build seal")):
                with self.subTest(seal=invalid):
                    write_seal(public_source, invalid)
                    with self.assertRaisesRegex(RuntimeError, diagnostic):
                        verify(*folders)
            write_seal(public_source, seal.lower())

            for index, path, replacement in (
                    (0, ("measurement", "value"), {}),
                    (0, ("measurement", "value", "afterTurn"), []),
                    (1, ("restoringFullDepthRebuildDurable", "ok"), False),
                    (1, ("restoringFullDepthRebuildDurable", "unprotected"), ["Layout-1"]),
                    (1, ("afterPublicEdit", "value", "observed"), []),
                    (1, ("seedFiles", "value", "files", "Layout.sldprt", "sha256"), "0" * 64)):
                with self.subTest(path=path, bad=replacement):
                    evidence = folders[index] / "assembly-proofs.json"
                    original = evidence.read_text(encoding="utf-8")
                    modified = json.loads(original)
                    member = modified
                    for name in path[:-1]:
                        member = member[name]
                    member[path[-1]] = replacement
                    evidence.write_text(json.dumps(modified), encoding="utf-8")
                    with self.assertRaises(RuntimeError):
                        verify(*folders)
                    evidence.write_text(original, encoding="utf-8")



class StyleRefusalTests(unittest.TestCase):
    def setUp(self):
        jobs = [
            dict(jobId="j_" + token * 26, changeStage=stage, slot="user", resource="solidworks",
                 workerDispatched=True, outcome=outcome, queueWaitMs=7, executionMs=100, workerRunMs=80)
            for token, stage, outcome in (("B", "preflight", "succeeded"), ("C", "act", "preflight_failed"))
        ]
        self.direct = {
            "ok": False, "outcome": "failed", "changeId": CHANGE, "planHash": "d" * 64,
            "route": "live-assembly-edit", "writeContract": "agent-v1", "recoveryPolicy": "agent-managed",
            "stage": "backup", "actDispatched": False, "requestedWriteCompleted": False,
            "recoveryGuarantee": "no-act",
            "queueReceipt": {"changeId": CHANGE, "jobs": jobs, "slot": "user", "resource": "solidworks",
                             "outcome": "failed", "workerDispatched": True},
            "error": {
                "code": "preflight_failed",
                "message": (f"The assembly component part '{TITLE}' could not be verified. "
                            f"Sketch '{RUNNER['STYLE_SKETCH']}' includes a spline that is not an Equation Driven Curve. "
                            "Only an equation-driven spline has a definition that can be verified."),
            },
        }
        self.ledger = {
            "id": CHANGE, "tool": "sw_run_snippet", "outcome": "failed", "queueSlot": "user",
            "report": {key: deepcopy(value) for key, value in self.direct.items() if key != "queueReceipt"},
            "reportError": "preflight_failed", "undoAvailable": False, "interruption": None, "recovery": None,
            "queueJobs": [{**{key: value for key, value in job.items() if key != "resource"}, "blockedBy": None}
                          for job in jobs],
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

    def test_contradictory_direct_and_durable_fields_are_rejected(self):
        contradictions = (
            {"ok": True},
            {"outcome": "partial"},
            {"result": None},
            {"checkpoint": {}},
            {"checkpointId": "checkpoint-contradiction"},
            {"findings": [{"kind": "checkpointRetained"}]},
            {"findings": [{"kind": "inputHoldOff", "detail": RUNNER["ACT_MARKER"]}]},
            {"findings": [{"kind": "assemblyDifference"}]},
            {"pending": True},
            {"retainedArtifacts": [{"artifactRef": "checkpoint-contradiction"}]},
        )
        for side in ("direct", "durable"):
            for fields in contradictions:
                with self.subTest(side=side, fields=fields):
                    direct, replay = deepcopy(self.direct), deepcopy(self.direct)
                    (direct if side == "direct" else replay).update(fields)
                    with self.assertRaises(RuntimeError):
                        RUNNER["assert_style_refusal"](direct, replay, self.ledger, TITLE)

    def test_old_query_failure_code_is_rejected(self):
        self.direct["error"]["code"] = "query_failed"
        with self.assertRaises(RuntimeError):
            self.verify()

    def test_wrong_gate_job_outcome_is_rejected_even_if_ledger_matches(self):
        self.direct["queueReceipt"]["jobs"][1]["outcome"] = "query_failed"
        self.ledger["queueJobs"][1]["outcome"] = "query_failed"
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

    def test_public_resource_must_exist_on_both_receipts(self):
        for index in (0, 1):
            with self.subTest(public_receipt=index):
                public = [deepcopy(self.direct), deepcopy(self.direct)]
                public[index]["queueReceipt"]["jobs"][0].pop("resource")
                with self.assertRaises(RuntimeError):
                    RUNNER["assert_style_refusal"](*public, self.ledger, TITLE)

    def test_contrary_queue_ledger_is_rejected(self):
        for fields in ({"workerDispatched": False}, {"slot": "system"}, {"outcome": "query_failed"},
                       {"resource": "elsewhere"}, {"workerRunMs": 81}, {"blockedBy": {"slot": "external"}}):
            with self.subTest(fields=fields):
                ledger = deepcopy(self.ledger)
                ledger["queueJobs"][1].update(fields)
                with self.assertRaises(RuntimeError):
                    RUNNER["assert_style_refusal"](self.direct, deepcopy(self.direct), ledger, TITLE)

    def test_contrary_persisted_report_or_recovery_is_rejected(self):
        for fields in ({"actDispatched": True}, {"requestedWriteCompleted": True}, {"checkpoint": {}}):
            with self.subTest(fields=fields):
                ledger = deepcopy(self.ledger)
                ledger["report"].update(fields)
                with self.assertRaises(RuntimeError):
                    RUNNER["assert_style_refusal"](self.direct, deepcopy(self.direct), ledger, TITLE)
        for key, value in (("undoAvailable", True), ("recovery", {"available": True})):
            with self.subTest(key=key):
                ledger = deepcopy(self.ledger)
                ledger[key] = value
                with self.assertRaises(RuntimeError):
                    RUNNER["assert_style_refusal"](self.direct, deepcopy(self.direct), ledger, TITLE)

    def test_durable_act_transition_is_rejected(self):
        self.ledger["stages"].insert(-1, {"stage": "acting"})
        with self.assertRaises(RuntimeError):
            self.verify()


class AssemblyRunnerPhaseTests(unittest.TestCase):
    def test_current_measurement_is_default_and_explicit_modes_remain_available(self):
        main = RUNNER["main"]
        for supplied, expected in (([], "edit_rebuild_stable"),
                                   (["--phase", "edit_with_spline_components"], "edit_with_spline_components"),
                                   (["--phase", "edit_with_style_spline_component"], "edit_with_style_spline_component")):
            with self.subTest(phase=expected), TemporaryDirectory() as folder:
                evidence = Path(folder) / "evidence.json"
                argv = ["--app", folder, "--instance", "fixture", "--data-root", folder, "--pid", "41",
                        "--ticks", "42", "--revision", "32.5.0", "--fixture-root", folder,
                        "--evidence", str(evidence), "--disposable", *supplied]
                with patch.dict(main.__globals__, {"qualify": lambda args, report: self.assertEqual(expected, args.phase)}):
                    self.assertEqual(0, main(argv))
                self.assertEqual(expected, json.loads(evidence.read_text(encoding="utf-8"))["phase"])


class StyleInventoryVerificationTests(unittest.TestCase):
    def setUp(self):
        self.before = {"nativeStyleGeometrySha256": "a" * 64, "reopened": True, "backup": {}}
        self.after = {"nativeStyleGeometrySha256": "a" * 64, "backup": {}}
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


class StyleRetainedFailureTests(unittest.TestCase):
    def setUp(self):
        self.args = SimpleNamespace(fixture_root=Path("/private/fixture"), app=Path("/private/bin"),
            pid=41, revision="32.5.0")
        self.part = self.args.fixture_root / RUNNER["STYLE_PART"]
        self.report = {
            "styleLastOperation": "preparation", "bridgePid": 42,
            "preparation": {"ok": False, "queueReceipt": {"jobId": "j_" + "A" * 26}},
        }
        self.status = {
            "state": "ready", "connection": "attached", "notResponding": False, "health": {"state": "ok"},
            "solidWorks": {"pid": 41, "revision": "32.5.0", "started": "same-birth"},
            "queue": [{"running": None, "waitingCount": 0}],
        }
        self.inventory = [{"Path": str(self.part), "Dirty": True}]
        self.calls = []

    def inspect(self, name, **arguments):
        self.calls.append((name, arguments))
        if name == "sw_status":
            return self.status
        if arguments.get("code") == "OpenDocuments().ToArray()":
            return {"ok": True, "value": self.inventory}
        return {"ok": True, "value": []}

    def capture(self):
        capture = RUNNER["capture_style_failure"]
        with patch.dict(capture.__globals__, {"style_failure_files": lambda *args: None,
                "style_failure_windows": lambda *args: None}):
            capture(self.args, self.report, self.inspect, "same-birth")
        return self.report["styleFailureEvidence"]

    def test_exact_idle_failure_records_dirty_part_without_reopening_unverified_files(self):
        evidence = self.capture()
        self.assertEqual(self.inventory, evidence["inventory"]["value"])
        self.assertEqual("j_" + "A" * 26, evidence["jobId"])
        self.assertEqual(["sw_status", "sw_query", "sw_query"], [name for name, _ in self.calls])
        self.assertNotIn("references", evidence)

    def test_unknown_document_blocks_health_and_dependency_reads(self):
        self.inventory.append({"Path": "/outside/unknown", "Dirty": True})
        evidence = self.capture()
        self.assertIn("nativeReadsSkipped", evidence)
        self.assertNotIn("health", evidence)
        self.assertEqual(["sw_status", "sw_query"], [name for name, _ in self.calls])

    def test_no_native_reads_without_terminal_reply(self):
        self.report.pop("preparation")
        evidence = self.capture()
        self.assertIn("nativeReadsSkipped", evidence)
        self.assertEqual(["sw_status"], [name for name, _ in self.calls])

    def test_no_native_reads_after_process_birth_changed(self):
        self.status["solidWorks"]["started"] = "other-birth"
        evidence = self.capture()
        self.assertIn("nativeReadsSkipped", evidence)
        self.assertEqual(["sw_status"], [name for name, _ in self.calls])

    def test_no_native_reads_while_worker_is_busy(self):
        self.status["queue"][0]["running"] = {"jobId": "j_held"}
        evidence = self.capture()
        self.assertIn("nativeReadsSkipped", evidence)
        self.assertEqual(["sw_status"], [name for name, _ in self.calls])


if __name__ == "__main__":
    unittest.main()
