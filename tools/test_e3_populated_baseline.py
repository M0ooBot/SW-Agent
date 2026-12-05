from copy import deepcopy
import json
from pathlib import Path, PureWindowsPath
from runpy import run_path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

baseline = run_path(str(Path(__file__).with_name("e3-saved-gear-pair-baseline.py")))
verify_closure = baseline["verify_seeded_closure"]
record_progress = baseline["record_population_progress"]
prepare = baseline["POPULATED_PREPARE"]


class PopulatedBaselineTests(unittest.TestCase):
    def test_worker_selection_matches_archived_sp0_birth_without_rounding(self):
        verify = baseline["verify_worker_selection"]
        cad_pid = 52000
        cad_ticks = 639320089931985230
        observed = "2026-12-04T19:23:13.1985230+00:00"
        allowlist = {"seq": 0, "excluded": [], "allowedOnly": [{"pid": cad_pid, "start": observed}]}
        verify(json.dumps(allowlist), cad_pid, cad_ticks)
        allowlist["allowedOnly"][0]["start"] = "2026-12-04T19:23:13.198523+00:00"
        verify(json.dumps(allowlist), cad_pid, cad_ticks)

        for start in ("2026-12-04T19:23:13.1985231+00:00",
                      "2026-12-04T19:23:13.19852300+00:00",
                      "2026-12-04T19:23:13.198523\u0660+00:00", observed[:-6], 1, None):
            with self.subTest(start=start), self.assertRaises((RuntimeError, ValueError)):
                allowlist["allowedOnly"][0]["start"] = start
                verify(json.dumps(allowlist), cad_pid, cad_ticks)

    def test_sp0_archived_seeded_turn_runner_vector_binds_exact_qualification(self):
        # Token order and cohort-specific arguments from the actual SP0 launcher receipt.
        instance = "e3seededturnad823bf44e6244"
        private = PureWindowsPath(r"C:\SwAgentSpikes") / instance
        python = r"C:\Users\M0obo\anaconda3\python.exe"
        script = r"C:\SwAgentSpikes\e3seededturnad823bf44e6244\tools\e3-saved-gear-pair-baseline.py"
        app = r"C:\SwAgentSpikes\e3seededturnad823bf44e6244\bin"
        data = r"C:\SwAgentSpikes\e3seededturnad823bf44e6244\p\AppData\Local\SwAgentData-e3seededturnad823bf44e6244"
        report = r"C:\SwAgentSpikes\e3seededturnad823bf44e6244\evidence\baseline.json"
        qualification = r"C:\SwAgentSpikes\e3seededturnad823bf44e6244\evidence\qualified-population.json"
        actual = [python, "-B", "-u", script, "--app", app, "--instance", instance, "--data-root", data,
                  "--pid", "18136", "--ticks", "639320173939502034", "--revision", "34.0.0",
                  "--evidence", report, "--disposable", "--qualified-population", qualification]
        args = SimpleNamespace(instance=instance, app=PureWindowsPath(app), data_root=PureWindowsPath(data),
                               pid=18136, ticks=639320173939502034, revision="34.0.0",
                               evidence=PureWindowsPath(report), qualified_population=PureWindowsPath(qualification))
        expectations = baseline["seeded_expectations"]
        record = baseline["record_seeded_processes"]
        with patch.dict(expectations.__globals__, {"Path": PureWindowsPath, "TOOLS": private / "tools"}), \
                patch.object(expectations.__globals__["sys"], "executable", python):
            expected = expectations(args, 65200, 8324)
            self.assertEqual(actual, expected["roles"]["runner"][3])
            vector = {role: cmd for role, (_, _, _, cmd) in expected["roles"].items()}
            vector["worker"] = [
                str(expected["roles"]["worker"][2]), "--pipe", "SwAgent-worker-" + "a" * 32,
                "--slot", "user", "--selection", json.dumps({"seq": 0, "excluded": [], "allowedOnly": [
                    {"pid": args.pid, "start": "2026-12-04T21:43:13.9502034+00:00"}]}),
                "--instance", instance, "--sw-pid", str(args.pid),
            ]
            raw = {role: {"pid": pid or 85112, "parent": parent, "image": str(image),
                          "startTicks": str(args.ticks), "commandLine": role}
                   for role, (pid, parent, image, _) in expected["roles"].items()}
            raw["commandLine"] = "bridge"
            vector["runner"] = actual
            with patch.dict(record.__globals__, {
                "windows_argv": vector.__getitem__,
                "native_process_proof": lambda *_: {"processMachine": 0, "nativeMachine": 0x8664},
            }):
                proof = {}
                record(proof, raw, expected)
                self.assertIn("runner", proof)
                for tampered in (actual[:-2], actual[:-1] + [report], actual[:-1] + [qualification.upper()],
                                 actual + actual[-2:], actual[:-3] + actual[-2:] + ["--disposable"],
                                 actual[:-1] + [qualification.replace(instance, "e3seededturn" + "5" * 14)]):
                    vector["runner"] = tampered
                    with self.subTest(tampered=tampered[-4:]), self.assertRaisesRegex(RuntimeError, "runner-command-line"):
                        record({}, raw, expected)

            for wrong in (None, PureWindowsPath(report), PureWindowsPath(qualification.upper())):
                with self.subTest(qualification=wrong), self.assertRaisesRegex(RuntimeError, "exact private"):
                    expectations(SimpleNamespace(**(vars(args) | {"qualified_population": wrong})), 65200, 8324)
            population = SimpleNamespace(**(vars(args) | {"instance": "e3populatedasm" + "5" * 14}))
            with self.assertRaisesRegex(RuntimeError, "only in the seeded turn cohort"):
                expectations(population, 65200, 8324)
            population.qualified_population = None
            self.assertEqual("--disposable", expectations(population, 65200, 8324)["roles"]["runner"][3][-1])
            population.spline_edit = True
            self.assertEqual(["--disposable", "--spline-edit"],
                             expectations(population, 65200, 8324)["roles"]["runner"][3][-2:])

    def test_spline_edit_keeps_its_verified_retained_inventory(self):
        qualify = baseline["qualify_seeded"]
        args = SimpleNamespace(instance="e3populatedasm" + "a" * 14, revision="32.5.0", pid=4, ticks=5,
                               spline_edit=True)
        scratch = PureWindowsPath(r"C:\SwAgentSpikes") / (args.instance + "-output")
        paths = [str(scratch / leaf) for leaf in ("Layout.sldprt", "P.sldprt", "W.sldprt")]
        prepared = {"verified": True, "assembly": str(scratch / "Populated.sldasm"), "declaredInputs": paths,
                    "blankOccurrences": 0, "blankMates": 0, "revision": args.revision,
                    "population": {"cleanReopenVerified": True,
                                   "save": {"returned": True, "errors": 0, "warnings": 0},
                                   "occurrences": [None] * 3, "mates": [None] * 4,
                                   "closedDependencies": {"stored": paths, "searched": paths},
                                   "strictPartReads": {path: {"verified": i == 0} for i, path in enumerate(paths)}}}
        report = {}
        sampled = []
        def fixture(action):
            self.assertEqual(action, baseline["SPLINE_EDIT_PREPARE"])
            return prepared
        def check_inventory(**kwargs):
            sampled.append(kwargs)
            report["inventoryAfter"] = "verified-retained-inventory"
        def edit(tool, fixture, report, prepared, inventory):
            inventory(retained=prepared)
            report["splineAssemblyEditVerified"] = True
        with patch.dict(qualify.__globals__, {"Path": PureWindowsPath, "edit_spline_assembly": edit,
                                              "record_population_progress": lambda *args: None}):
            self.assertTrue(qualify(args, report, None, fixture, lambda _case: None, check_inventory))
        self.assertEqual(sampled, [{"retained": prepared}])
        self.assertNotIn("finalGenerationFailure", report)

    def test_retained_inventory_binds_native_path_case_and_exact_dirty_state(self):
        verify = baseline["verify_retained_live_inventory"]
        parent = r"C:\SwAgentSpikes\scratch\Populated.sldasm"
        child = r"C:\SwAgentSpikes\scratch\W.sldprt"
        live = {"configuration": "Default", "visible": True}
        prepared = {"assembly": parent, "scratch": [{"path": path, "live": live} for path in (parent, child)]}
        observed = [{"Path": path, "ActiveConfiguration": "Default", "Dirty": True, "Visible": True,
                     "IsActive": index == 0} for index, path in enumerate((parent.upper(), child))]
        verify(prepared, observed, {parent, child})
        for unrelated in ({parent}, {parent, child, r"C:\real\Other.sldprt"}):
            with self.subTest(unrelated=unrelated), self.assertRaises(RuntimeError):
                verify(prepared, observed, unrelated)
        for wrong in ([observed[0], dict(observed[1], Path=r"C:\real\W.sldprt")],
                      [dict(observed[0], IsActive=False), dict(observed[1], IsActive=True)],
                      [observed[0], dict(observed[0], Path=parent)], observed + [observed[0]]):
            with self.assertRaises(RuntimeError):
                verify(prepared, wrong, {parent, child})

    def test_worker_selection_refuses_other_shapes(self):
        verify = baseline["verify_worker_selection"]
        cad = {"pid": 52000, "start": "2026-12-04T19:23:13.198523+00:00"}
        allowed = {"seq": 0, "excluded": [], "allowedOnly": [cad]}
        for selection in (
            {**allowed, "seq": False}, {**allowed, "seq": 0.0}, {**allowed, "excluded": [cad]},
            {**allowed, "allowedOnly": [cad, cad]}, {**allowed, "allowedOnly": {0: cad}},
            {**allowed, "allowedOnly": [{**cad, "pid": 52000.0}]},
            {**allowed, "allowedOnly": [{**cad, "pid": 52001}]},
            {**allowed, "allowedOnly": [{**cad, "extra": 0}]},
            {**allowed, "pinned": cad},
        ):
            with self.subTest(selection=selection), self.assertRaises(RuntimeError):
                verify(json.dumps(selection), 52000, 639320089931985230)
        duplicate = json.dumps(allowed).replace('"seq": 0', '"seq": 1, "seq": 0')
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            verify(duplicate, 52000, 639320089931985230)

    def test_only_populated_prepare_gets_extended_budget(self):
        deadline = baseline["fixture_compute_seconds"]
        self.assertEqual(300, deadline(prepare))
        self.assertEqual([90] * 4, [deadline(action) for action in (
            "prepareSeededAssembly", "prepareSavedGearPair", "observeSeededAssemblyFrame", "closeSeededAssembly")])

    def test_published_observation_requires_exact_overlapping_handoff(self):
        check = baseline["verify_published_observation"]
        destination = "private/Populated.sldasm"
        fingerprint = {"identity": {"volume": 4, "file": 7}, "sha256": "checked", "length": 1024}
        prepared = {"assembly": destination, "scratch": [{"path": destination, "fingerprint": fingerprint}],
                    "population": {"destination": destination, "publishedObservationReopenVerified": True}}
        observations = []
        for stage, modes in baseline["PUBLISHED_OBSERVATION"]:
            if stage == "writableReopen":
                state = "authorized"
                detail = {"path": destination, "operation": "OpenDoc6", "allowDiskWrites": False,
                          "published": fingerprint}
            else:
                state = "verified"
                detail = {"path": destination, "fingerprint": fingerprint} | {mode: [] for mode in modes}
            observations.append({"stage": "publishedObservation/" + stage, "state": state, "detail": detail})
        self.assertEqual(len(observations), len(check(prepared, observations)))
        before = next(i for i, row in enumerate(observations) if row["stage"].endswith("/beforeNativeReopen"))
        after = next(i for i, row in enumerate(observations) if row["stage"].endswith("/restoreReadHandleCoverage"))
        for mutation in ("omit", "reorder", "write", "original"):
            with self.subTest(mutation=mutation), self.assertRaises(RuntimeError):
                altered = deepcopy(observations)
                if mutation == "omit":
                    del altered[after]
                elif mutation == "reorder":
                    altered[before], altered[after] = altered[after], altered[before]
                elif mutation == "write":
                    altered[after]["detail"]["read"] = [{"kind": "oplockBroken"}]
                else:
                    altered[after]["detail"]["originalScratch"] = [{"kind": "oplockBroken"}]
                check(prepared, altered)

    def populated_strict_case(self):
        assembly = r"C:\SwAgentSpikes\private-output\Populated.sldasm"
        children = [rf"C:\SwAgentSpikes\private-output\{name}.sldprt" for name in ("Layout", "P", "W")]
        refusal = baseline["PROTECTED_SPLINE_REFUSAL"]
        prepared = {"assembly": assembly, "declaredInputs": children, "revision": "32.5.0",
                    "population": {"strictPartReads": {
                        children[0]: {"verified": True}, children[1]: {"verified": False, "error": refusal},
                        children[2]: {"verified": False, "error": refusal},
                    }}}
        change_id = "c_" + "1" * 26
        jobs = [{"slot": "user", "resource": "solidworks", "workerDispatched": True,
                 "changeStage": stage, "outcome": outcome, "jobId": "j_" + ident * 26}
                for stage, outcome, ident in (("preflight", "succeeded", "2"), ("act", "preflight_failed", "3"))]
        direct = {"ok": False, "route": "live-assembly-edit", "stage": "backup", "outcome": "failed",
                  "changeId": change_id, "planHash": "f" * 64, "actDispatched": False,
                  "requestedWriteCompleted": False, "recoveryGuarantee": "no-act",
                  "writeContract": "agent-v1", "recoveryPolicy": "agent-managed",
                  "findings": [{"kind": "backupRetained"}],
                  "error": {"code": "preflight_failed", "message": refusal},
                  "diagnostic": {"revision": prepared["revision"], "affectedScope": [assembly],
                                 "attemptedRoute": "live-assembly-edit", "kind": "request",
                                 "failingPrerequisite": refusal, "approvalCouldProceed": False},
                  "queueReceipt": {"changeId": change_id, "slot": "user", "resource": "solidworks",
                                   "workerDispatched": True, "outcome": "failed", "jobs": jobs}}
        return prepared, {"targets": [assembly], "publicEdit": direct, "publicEditDurable": deepcopy(direct)}

    def test_spline_public_edit_success_uses_observed_bridge_receipt_contract(self):
        check = baseline["verify_successful_spline_edit"]
        change = "c_" + "A" * 26
        jobs = [{"jobId": "j_" + digit * 26, "outcome": "succeeded", "workerDispatched": True,
                 "changeStage": stage} for digit, stage in (("B", "preflight"), ("C", "act"))]
        direct = {"ok": True, "route": "live-assembly-edit", "actDispatched": True,
                  "stage": "verified", "outcome": "success", "changeId": change, "planHash": "a" * 64,
                  "result": "gear-mate-added", "checkpointId": "checkpoint-scrubbed",
                  "created": {"components": [], "mates": [{"name": "GearMate1"}]},
                  "removed": {"components": [], "mates": []}, "changed": {"mates": []},
                  "moved": [], "dirtyComponents": [], "nativeRebuildSamples": 0,
                  "queueReceipt": {"resource": "solidworks", "slot": "user", "workerDispatched": True,
                                   "outcome": "success", "changeId": change, "jobs": jobs}}
        # The completed native no-op omitted requestedWriteCompleted in both result and durable report.
        check(direct, deepcopy(direct), "gear-mate-added")
        tampering = {
            "failed-flag": lambda row: row.update(requestedWriteCompleted=False),
            "missing-stage": lambda row: row.pop("stage"),
            "failed-queue": lambda row: row["queueReceipt"]["jobs"][1].update(outcome="failed"),
            "different-job": lambda row: row["queueReceipt"]["jobs"][1].update(jobId="j_" + "D" * 26),
            "different-plan": lambda row: row.update(planHash="e" * 64),
            "result-wrapper": lambda row: row.update(result={"value": "gear-mate-added"}),
            "missing-delta": lambda row: row.pop("created"),
        }
        for label, tamper in tampering.items():
            replay = deepcopy(direct)
            tamper(replay)
            with self.subTest(label=label), self.assertRaises(RuntimeError):
                check(direct, replay, "gear-mate-added")

    def test_populated_backup_refusal_requires_exact_public_and_durable_evidence(self):
        check = baseline["verify_populated_refusal"]
        prepared, observed = self.populated_strict_case()
        check(observed, prepared)
        substitutions = [
            ("stage", "acting"), ("actDispatched", True), ("actDispatched", None),
            ("requestedWriteCompleted", True), ("requestedWriteCompleted", None),
            ("error", {"code": "preflight_failed", "message": "Something else failed."}),
            ("error", {"code": "query_failed", "message": baseline["PROTECTED_SPLINE_REFUSAL"]}),
            ("recoveryGuarantee", "manual-assembly-copy"),
            ("findings", [{"kind": "checkpointRetained"}]), ("checkpointId", "checkpoint"),
        ]
        for field, value in substitutions:
            with self.subTest(field=field, value=value), self.assertRaises(RuntimeError):
                case = deepcopy(observed)
                for reply in (case["publicEdit"], case["publicEditDurable"]):
                    if value is None:
                        del reply[field]
                    else:
                        reply[field] = value
                check(case, prepared)
        for changed in ("target", "scope", "source", "job", "plan"):
            with self.subTest(changed=changed), self.assertRaises(RuntimeError):
                case = deepcopy(observed)
                snapshot = deepcopy(prepared)
                if changed == "target":
                    case["targets"] = prepared["declaredInputs"][1:]
                elif changed == "scope":
                    case["publicEditDurable"]["diagnostic"]["affectedScope"] = prepared["declaredInputs"][1:]
                elif changed == "source":
                    snapshot["population"]["strictPartReads"][prepared["declaredInputs"][0]]["verified"] = False
                elif changed == "job":
                    case["publicEditDurable"]["queueReceipt"]["jobs"][1]["jobId"] = "j_" + "8" * 26
                else:
                    case["publicEditDurable"]["planHash"] = "e" * 64
                check(case, snapshot)

    def test_turn_prerequisite_requires_terminal_population_with_no_public_edit(self):
        verify = baseline["verify_qualified_population"]
        prepared, _ = self.populated_strict_case()
        parts = {path: {"exactContentSha256": "a" * 64} for path in prepared["declaredInputs"]}
        prepared.update(verified=True, population={"partMeasurements": {"beforePublicEdit": parts}})
        closed = dict(prepared, closed=True, scratchWriteObservationVerified=True, postPublicPartMeasurements=parts)
        def receipt(value, digit):
            return {"ok": True, "value": value, "queueReceipt": {"outcome": "succeeded", "workerDispatched": True,
                                                                 "jobId": "j_" + digit * 26, "workerRunMs": 20}}
        verdict = baseline["TURN_EVIDENCE"]
        timing = {name: 1000 for name in verdict["POPULATION_BOUNDARIES"]}
        prior = {"passed": True, "revision": prepared["revision"], "populationForTurnVerified": True,
                 "scratchClosureVerified": True, "processProofAfterVerified": True,
                 "declaredInputCases": {},
                 "inventoryBefore": {"ok": True, "value": []}, "inventoryAfter": {"ok": True, "value": []},
                 prepare: receipt(prepared, "A"), "closeSeededAssembly": receipt(closed, "B"),
                 "populationProgress": {"protectedBoundaryMs": timing, "lastRecord": {"state": "returned"}}}
        with TemporaryDirectory() as directory:
            evidence = Path(directory) / "baseline.json"
            args = SimpleNamespace(revision=prepared["revision"], qualified_population=evidence)
            with patch.dict(verdict, {"compare_population": lambda first, current: None}):
                evidence.write_text(json.dumps(prior), encoding="utf-8")
                self.assertEqual(prior["populationProgress"], verify(args, prepared))
                for mutation in ("old-failed-report", "unqualified", "failed-stage", "dirty-closure", "incomplete-journal",
                                 "reused-job", "public-edit"):
                    changed = deepcopy(prior)
                    if mutation == "old-failed-report":
                        changed["passed"] = False
                    elif mutation == "unqualified":
                        changed.pop("populationForTurnVerified")
                    elif mutation == "failed-stage":
                        changed[prepare]["queueReceipt"]["outcome"] = "failed"
                    elif mutation == "dirty-closure":
                        changed["inventoryAfter"]["value"] = [prepared["assembly"]]
                    elif mutation == "reused-job":
                        changed["closeSeededAssembly"]["queueReceipt"]["jobId"] = changed[prepare]["queueReceipt"]["jobId"]
                    elif mutation == "public-edit":
                        changed["declaredInputCases"] = {"unexpected": {}}
                    else:
                        changed["populationProgress"]["partialTail"] = True
                    with self.subTest(mutation=mutation), self.assertRaises(RuntimeError):
                        evidence.write_text(json.dumps(changed), encoding="utf-8")
                        verify(args, prepared)

    def test_declared_and_historical_oracle_keeps_acting_contract(self):
        legacy = baseline["verify_refusal"]
        prepared, case = self.populated_strict_case()
        observed = case["publicEdit"]
        later = deepcopy(observed)
        later.update({"stage": "acting", "actDispatched": True,
                      "error": later["error"] | {"code": "query_failed"}})
        replies = []
        def durable(name, **arguments):
            replies.append((name, arguments["id"]))
            return deepcopy(later)
        legacy(durable, {}, later)
        self.assertEqual(replies, [("sw_change", observed["changeId"])])
        with self.assertRaises(RuntimeError):
            legacy(durable, {}, observed)
        with self.assertRaises(RuntimeError):
            baseline["verify_populated_refusal"](case | {"publicEdit": later, "publicEditDurable": later}, prepared)

    def test_timed_out_prepare_and_replacement_not_staged_do_not_prove_closure(self):
        report = {prepare: {"ok": False, "error": {"code": "timeout"}},
                  "closeSeededAssembly": {"ok": True, "value": {"disposition": "not-staged"}}}
        with self.assertRaises(RuntimeError):
            verify_closure(report, None, report["closeSeededAssembly"]["value"], True,
                           lambda: self.fail("a replacement receipt cannot prove closure"))
        self.assertNotIn("scratchClosureVerified", report)

    def test_archived_timeout_rechecks_inventory_without_dispatching_close(self):
        qualify = baseline["qualify_seeded"]
        report = {}
        actions = []
        inventory_sampled = []

        def fixture(action):
            actions.append(action)
            raise RuntimeError({"ok": False, "queueReceipt": {"executionMs": 90303, "outcome": "timeout"},
                                "error": {"code": "timeout"}})

        def read_inventory():
            inventory_sampled.append(True)
            report["inventoryAfter"] = {"ok": True, "value": [
                {"Path": "Layout.sldprt", "Dirty": False}, {"Path": "P.sldprt", "Dirty": False},
                {"Path": "W.sldprt", "Dirty": False}, {"Path": "U2Drive.sldasm", "Dirty": True}]}
            raise RuntimeError("worker replaced and inventory nonempty")

        with patch.dict(qualify.__globals__, {"record_population_progress": lambda *_: None}):
            with self.assertRaisesRegex(RuntimeError, "timeout"):
                qualify(SimpleNamespace(instance="e3populatedasmaeb62cc616374e", pid=2, ticks=3),
                        report, None, fixture, None, read_inventory)

        self.assertEqual([prepare], actions)
        self.assertEqual([True], inventory_sampled)
        self.assertEqual("retained-unverified", report["populationDisposition"])
        self.assertIs(report["preserveLiveForOperator"], True)
        self.assertNotIn("rawRangeDriftObserved", report)
        self.assertNotIn("scratchClosureVerified", report)

    def test_match_requires_empty_inventory_and_same_generation(self):
        prepared = {"verified": True, "assembly": "Seed.sldasm", "scratch": [{"nativeId": 1}]}
        closed = {**prepared, "closed": True, "scratchWriteObservationVerified": True}
        report = {}

        def generation_lost():
            raise RuntimeError("The worker is different or the inventory is nonempty.")

        with self.assertRaises(RuntimeError):
            verify_closure(report, prepared, closed, False, generation_lost)
        self.assertNotIn("scratchClosureVerified", report)
        with self.assertRaises(RuntimeError):
            verify_closure(report, prepared, {**closed, "scratch": [{"nativeId": 2}]}, False,
                           lambda: self.fail("a different document cannot prove closure"))
        verify_closure(report, prepared, closed, False, lambda: None)
        self.assertIs(report["scratchClosureVerified"], True)

    def test_partial_journal_retains_exact_worker_drift_before_missing_reply(self):
        report = {"processProofBefore": {"worker": {"pid": 42, "startTicks": "390"}}}
        authority = {"instance": "instance", "cadPid": 31, "cadStartTicks": "295",
                     "workerPid": 42, "workerStartTicks": "390"}
        rows = [
            {"stage": prepare, "state": "authority", "elapsedMs": 0, "detail": authority},
            {"stage": "measureProtectedParts/afterSave/P.sldprt", "state": "rawRange", "elapsedMs": 4,
             "detail": {"rawRangeDrift": True, "startBits": "7FF8000000000001"}}
        ]
        with TemporaryDirectory() as folder:
            path = Path(folder).resolve() / "worker.jsonl"
            path.write_text("".join(json.dumps(row) + "\n" for row in rows) + '{"stage":', encoding="utf-8")
            record_progress(path, report, None, "instance", 31, 295)
            self.assertEqual(2, report["populationProgress"]["records"])
            self.assertIs(report["populationProgress"]["partialTail"], True)
            self.assertIs(report["preserveLiveForOperator"], True)

            report = {"processProofBefore": {"worker": {"pid": 43, "startTicks": "391"}}}
            record_progress(path, report, None, "instance", 31, 295)
            self.assertIn("exact private worker", report["populationProgress"]["error"])
            self.assertNotIn("preserveLiveForOperator", report)


if __name__ == "__main__":
    unittest.main()
