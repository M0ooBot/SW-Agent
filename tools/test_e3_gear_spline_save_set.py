"""Offline checks for the save-set diagnostic's identity-sensitive stop reasons."""
from copy import deepcopy
import json
from pathlib import Path
from runpy import run_path
from types import SimpleNamespace

import pytest

compare = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["compare_noncopy"]
REF = "document:fixture"


def test_save_set_runner_and_stager_defaults_match_the_calibrated_multiplier():
    tools = Path(__file__).parent
    runner = run_path(str(tools / "e3-gear-spline-save-set.py"))
    stager = run_path(str(tools / "stage-e3-save-set.py"))
    assert runner["DEFAULT_SAVE_STAGE_MULTIPLE"] == 20
    assert stager["stage"].__defaults__ == (20,)


def test_stop_fixture_accepts_fixed_startup_attachment_without_sending_pin(tmp_path, monkeypatch):
    attachment = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["fixed_save_set_attachment"]
    args = SimpleNamespace(pid=56816, ticks=639319790885472060, revision="32.5.0", app=tmp_path / "bin",
                           data_root=tmp_path)
    old_generation = "SwAgent-worker-017bfc28cf7d41c38f46cc8fb8a17833"
    status = {"solidWorks": {"pid": args.pid, "started": "2026-12-04T11:04:48.5472060+00:00",
                             "revision": args.revision}, "pinned": False,
              "writeCapabilities": {"workerGeneration": old_generation}}
    response = {"bridgePid": 83656, "cadPid": args.pid, "cadStartTicks": str(args.ticks),
                "workerGeneration": old_generation, "worker": {"pid": 77120, "startTicks": "639319790893389817",
                "image": str(args.app / "worker" / "SwAgent.Host.exe")}}
    (tmp_path / "status.json").write_text('{"bridge":{"pid":83656}}', encoding="utf-8")
    commands = []

    def command(fixture, text):
        assert fixture is args
        commands.append(text)
        return {"ok": True, "message": json.dumps(response)}

    monkeypatch.setitem(attachment.__globals__, "fixture_bridge_command", command)
    assert attachment(args, status) == response
    assert commands == [f"save-set-attachment {old_generation}"]
    response["cadStartTicks"] = str(args.ticks + 1)
    with pytest.raises(RuntimeError, match="fixed startup generation"):
        attachment(args, status)


def receipt():
    live = {"documentRef": REF, "configuration": "Default"}
    rows = [
        dict(sketch="Tooth Space Sketch", featureId=5, segmentId0=3, segmentId1=7,
             range=source, startBits=0, endBits=123)
        for source in ("equation", "native")
    ]
    return dict(before=live, after=live.copy(), beforeContent="exact", afterContent="exact",
                beforeRanges=rows, afterRanges=deepcopy(rows))


def test_same_curve_endpoint_movement_and_extra_curve_are_both_reported():
    value = receipt()
    value["afterRanges"][0]["endBits"] = 124
    value["afterRanges"].append(dict(value["beforeRanges"][0], segmentId1=8))
    comparison = compare(value, REF)
    assert comparison["issues"] == ["same-curve endpoint movement", "curve identities changed"]
    assert [row["after"]["endBits"] for row in comparison["endpointChanges"]] == [124]
    assert comparison["extraCurves"][0]["segmentId1"] == 8


def test_substitution_and_configuration_change_do_not_make_endpoint_claims():
    for field, bad in (("documentRef", "document:substitution"), ("configuration", "Other")):
        value = receipt()
        value["after"][field] = bad
        value["afterRanges"][0]["endBits"] = 124
        assert compare(value, REF) == {
            "issues": ["live document identity changed" if field == "documentRef" else "active configuration changed"]
        }


def test_swapping_source_identity_is_not_endpoint_movement():
    value = receipt()
    value["afterRanges"][0] = dict(value["afterRanges"][0], featureId=8, endBits=124)
    comparison = compare(value, REF)
    assert comparison["issues"] == ["curve identities changed"]
    assert comparison["endpointChanges"] == []
    assert comparison["missingCurves"][0]["featureId"] == 5
    assert comparison["extraCurves"][0]["featureId"] == 8


def test_exact_only_and_inconclusive_capture_remain_distinct_from_stability():
    value = receipt()
    assert compare(value, REF)["issues"] == []
    value["afterContent"] = "different exact content"
    assert compare(value, REF)["issues"] == ["Exact content changed with unchanged raw endpoints"]
    value["afterRanges"] = None
    assert compare(value, REF)["issues"] == ["inconclusive capture: missing, malformed or duplicate curve ranges"]


def test_save_set_receipt_rejects_mismatched_digests_and_unexpected_native_output(tmp_path):
    from hashlib import sha256

    from unittest import TestCase

    assertions = TestCase()

    assert_files = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["assert_save_set_files"]
    paths = [tmp_path / name for name in ("Layout.sldprt", "Spur.sldprt", "Helical.sldprt")]
    refs = ["document:layout", "document:spur", "document:helical"]
    payload = b"simulated output, not a native CAD document"
    paths[0].write_bytes(payload)
    rows = [dict(previousDocumentRef=ref, destination=str(path), status="not-saved")
            for ref, path in zip(refs, paths, strict=True)]
    rows[0].update(status="saved", verified=True, nativeSha256=sha256(payload).hexdigest(),
                   nativeFile={"length": len(payload), "sha256": sha256(payload).hexdigest(),
                               "identity": {"volume": 1, "low": 2, "high": 0}},
                   document={"documentRef": refs[0], "path": str(paths[0])}, rebasedCurves=0,
                   timings=[dict(callSite="saveAs", milliseconds=12.0)])
    outcome = dict(files=rows)
    assert_files(outcome, refs, paths, 1)
    broken = deepcopy(outcome)
    broken["files"][0]["nativeSha256"] = "0" * 64
    with assertions.assertRaisesRegex(RuntimeError, "checked native artifact"):
        assert_files(broken, refs, paths, 1)
    (tmp_path / "Unapproved.sldprt").write_bytes(payload)
    with assertions.assertRaisesRegex(RuntimeError, "unexpected entry"):
        assert_files(outcome, refs, paths, 1)



def test_real_gear_drift_oracle_requires_same_tooth_model_and_precise_handoff():
    import pytest

    runner = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    original = {"plan": {"kind": "spur", "ops": [{"op": "NewPart"}, {"op": "Rebuild"}]}}
    augmented = json.loads(runner["pinned_spur_with_equation_probe"](original))
    assert [row["op"] for row in augmented["plan"]["ops"]] == [
        "NewPart", "OpenSketch", "EquationCurve", "CloseSketch", "Rebuild"]
    title, reference = "Part1", "artifact:fixture"
    reason = f"'{title}' ({reference}) was left open for you to save or close. Sketch 'U2 Acceptance Equation': equation text differs"
    handoff = runner["require_retained_handoff"]
    assert handoff({"error": {"message": reason}}, title, reference,
                   sketch="U2 Acceptance Equation", field="equation text differs") == reason
    assert handoff({"retainedArtifacts": [{"title": title, "artifactRef": reference, "reason": reason}]},
                   title, reference, sketch="U2 Acceptance Equation", field="equation text differs") == reason
    with pytest.raises(RuntimeError, match="exact native sketch"):
        handoff({"error": {"message": reason}}, title, reference,
                sketch="Different Sketch", field="equation text differs")


def test_assembly_only_approval_binds_two_existing_children_and_their_file_identities():
    import pytest

    driver = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    files = [{"destination": f"C:/scratch/{name}.sldprt", "nativeFile": {"sha256": name * 64}}
             for name in ("a", "b")]
    occurrences = [{"path": item["destination"].upper()} for item in files]
    components = [dict(sourcePath=row["destination"], destination=row["destination"], disk=row["nativeFile"])
                  for row in files]
    approval = {"evidence": {"assemblyComponents": components, "assemblySnapshot": {"components": occurrences}}}
    prepared = [{"document": {"type": 2}}]
    driver["verify_assembly_only_plan"](approval, prepared, files)
    components[0]["setDocumentRef"] = "document:publishes-again"
    with pytest.raises(RuntimeError, match="without resaving"):
        driver["verify_assembly_only_plan"](approval, prepared, files)


def test_assembly_only_readback_verifies_saved_children_and_rejects_any_other_document():
    reader = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["read_member_inventory"]
    fixture = {
        f"document:{title}": dict(ok=True, documentRef=f"document:{title}", title=title,
                                  path=f"C:/scratch/{title}", dirty=False, type=kind,
                                  configuration="Default", visible=True)
        for title, kind in (("Gearbox.sldasm", 2), ("Layout.sldprt", 1), ("Spur.sldprt", 1))
    }
    assembly, first_child, second_child = fixture
    children = [{"document": dict(fixture[ref]), "destination": fixture[ref]["path"]}
                for ref in (first_child, second_child)]
    inventory = [dict(Title=doc["title"], Path=doc["path"], Dirty=doc["dirty"]) for doc in fixture.values()]

    def client(tool, **arguments):
        if tool == "sw_describe_document":
            return fixture[arguments["target"]]
        assert tool == "sw_query" and arguments == {"code": "OpenDocuments()"}
        return {"ok": True, "value": inventory}

    args = (client, [assembly], [fixture[assembly]["path"]], 1)
    assert reader(*args, saved_children=children)["documents"] == list(fixture.values())
    with pytest.raises(RuntimeError, match="exact remaining fixtures"):
        reader(*args)
    inventory.append(dict(Title="Foreign", Path="C:/scratch/Foreign.sldprt", Dirty=False))
    with pytest.raises(RuntimeError, match="exact remaining fixtures"):
        reader(*args, saved_children=children)
    inventory.pop()
    fixture[second_child]["documentRef"] = "document:substitution"
    with pytest.raises(RuntimeError, match="previously saved assembly child"):
        reader(*args, saved_children=children)


def test_cooperative_save_set_stop_rejects_native_worker_termination():
    import pytest

    runner = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    assert runner["SAVE_SET_CONTROLS"]["set_stop_now"] == ("pause-stop", ("Stop",))
    result = dict(ok=False, outcome="partial", requestedWriteCompleted=False, workerTerminated=False,
                  error={"code": "cancelled"}, stopReason="cancelled",
                  stoppedAt={"documentRef": "document:last", "stage": "beforeSaveAs"})
    runner["assert_cooperative_save_stop"](result, "document:last")
    result["workerTerminated"] = True
    with pytest.raises(RuntimeError, match="cooperatively stop"):
        runner["assert_cooperative_save_stop"](result, "document:last")


def test_native_output_metadata_rejects_directory_and_leaf_redirection(tmp_path):
    import stat
    from types import SimpleNamespace

    import pytest

    metadata = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["direct_native_metadata"]
    direct_dir = tmp_path / "real"
    direct_dir.mkdir()
    direct_leaf = direct_dir / "native.sldprt"
    direct_leaf.touch()
    assert metadata(direct_dir, stat.S_ISDIR) is not None
    assert metadata(direct_leaf, stat.S_ISREG) is not None
    assert metadata(direct_dir / "absent.sldprt", stat.S_ISREG) is None
    for mode, kind in ((stat.S_IFDIR, stat.S_ISDIR), (stat.S_IFREG, stat.S_ISREG)):
        for attributes, entry_mode in ((stat.FILE_ATTRIBUTE_REPARSE_POINT, mode), (0, stat.S_IFLNK)):
            observed = SimpleNamespace(st_mode=entry_mode, st_file_attributes=attributes)
            redirect = SimpleNamespace(lstat=lambda: observed)
            with pytest.raises(RuntimeError, match="redirected"):
                metadata(redirect, kind)


def test_symmetric_body_requires_reopened_native_boolean_proof():
    proves = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["reopened_boolean_proof"]
    stages = ("storedMinusCurrent", "currentMinusStored", "storedIntersectCurrent")
    unrelated = [dict(callSite="afterSaveAs.geometry." + stage) for stage in stages]
    assert not proves(dict(timings=unrelated))
    reopened = [dict(callSite="reopenedPart.geometry." + stage) for stage in stages]
    assert not proves(dict(timings=unrelated + reopened[:2]))
    assert proves(dict(timings=unrelated + reopened))


def test_standalone_symmetric_save_requires_actual_rotation_or_unavailable_transform():
    import pytest

    verify = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["standalone_symmetry_evidence"]
    prefix = "reopenedPart.geometry."
    cuts = ("storedMinusCurrent", "currentMinusStored")
    rotated = {"classification": "OtherTransform", "transform": [0, 1, 0, -1, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]}
    payload = {"reopenedCoincidence": rotated,
               "timings": [{"callSite": prefix + stage} for stage in (*cuts, "storedIntersectCurrent")]}
    assert verify(payload)["nativeCoincidence"] == rotated
    payload["reopenedCoincidence"] = {"classification": "NotCoincident"}
    with pytest.raises(RuntimeError, match="Boolean proof"):
        verify(payload)
    payload["timings"] = [{"callSite": prefix + stage}
                          for stage in (*cuts, "storedIntersectCurrentWithTopology", "currentIntersectStoredWithTopology")]
    assert verify(payload)["reopenedBooleanProofObserved"]
    payload["reopenedCoincidence"] = {"classification": "Identity", "transform": rotated["transform"]}
    with pytest.raises(RuntimeError, match="rotated transform"):
        verify(payload)


def test_bevel_timing_audit_requires_routed_phases_and_each_native_call():
    from unittest import TestCase

    check = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["assert_bevel_timings"]
    file = dict(destination="Bevel.sldprt", previousDocumentRef=REF, timings=[dict(callSite=call, milliseconds=5) for call in (
        "readBaselineContent", "captureBaselineGeometry", "captureCheckpoint", "validateCheckpoint",
        "readValidationContent", "beforeSaveAs.readContent", "saveAs", "verifyReopenedCopy",
        "reopenedPart.readReopenedContent", "afterSaveAs.readContent")])
    phases = {
        "preflight": dict(computeDeadlineMs=30_700, complete=True,
                          entries=[dict(callSite=REF + "." + stage) for stage in
                                   ("inspectPart", "readContent", "bodyCount", "captureGeometry")]),
        "act": dict(computeDeadlineMs=55_900, complete=True,
                    entries=[dict(callSite=REF + "." + row["callSite"]) for row in file["timings"]]),
    }
    queue = dict(queueJobs=[dict(changeStage=kind, jobId="j_" + kind, workerDispatched=True) for kind in phases])
    receipt = dict(files=[file], artifactCaptureTimings=phases)
    observed = check(receipt, queue)
    assert observed["timings"]["act"]["computeDeadlineMs"] == 55_900
    with TestCase().assertRaisesRegex(RuntimeError, "actual preflight compute deadline"):
        phases["preflight"]["complete"] = False
        check(receipt, queue)
    with TestCase().assertRaisesRegex(RuntimeError, "Missing native proof timings"):
        file["timings"].pop()
        check(receipt, queue)



def test_cleanup_refusal_is_bound_to_latest_exact_origin_proof(tmp_path):
    from types import SimpleNamespace
    from unittest import TestCase

    inspect = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["read_origin_cleanup_proof"]
    origin = "c_fixture"
    ref = "artifact:target"
    scope = dict(originatingChangeId=origin, artifactRef=ref, document={"documentRef": REF})
    receipt = dict(ok=True, changeId=origin,
                   findings=[dict(kind="artifactCleanupProofRecorded", path=ref)],
                   artifacts=[dict(artifactRef=ref, document={"documentRef": REF})])

    def fetch(tool, **kwargs):
        assert tool == "sw_change" and kwargs == {"id": origin, "waitSeconds": 0}
        return receipt

    inspect(SimpleNamespace(evidence=tmp_path), fetch, scope, "recorded")
    assert (tmp_path / "recorded-origin-receipt.json").is_file()
    receipt["findings"].append(dict(kind="artifactCleanupUnproven", path=ref))
    with TestCase().assertRaisesRegex(RuntimeError, "originating change"):
        inspect(SimpleNamespace(evidence=tmp_path), fetch, scope, "unproven")
    assert (tmp_path / "unproven-origin-receipt.json").is_file()


def test_review_wait_keeps_polling_same_slow_service_job(tmp_path, monkeypatch):
    import json
    from types import SimpleNamespace

    module = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    await_review = module["await_save_set_review"]
    clock = [0.0]
    monkeypatch.setitem(await_review.__globals__, "monotonic", lambda: clock[0])
    monkeypatch.setitem(await_review.__globals__, "sleep", lambda seconds: clock.__setitem__(0, clock[0] + seconds))
    change = "c_" + "1" * 26
    (tmp_path / "changes").mkdir()
    receipt = SimpleNamespace(pending=True, change_id=change, job_id="j_" + "2" * 26)
    status = dict(solidWorks=dict(pid=123, started="2026-12-04T05:11:24.0766711+00:00", revision="32.5.0"),
                  writeCapabilities=dict(workerGeneration="worker-for-acceptance"))
    polled = []

    def poll(id):
        polled.append(id)
        # Simulate the ledger becoming confirmable after the former 90 s cutoff.
        if clock[0] >= 605:
            record = dict(id=change, tool="sw_run_snippet",
                          instance={"pid": 123, "started": "2026-12-04T00:11:24.0766711-05:00"},
                          stages=[{"stage": "confirming"}])
            (tmp_path / "changes" / (change + ".json")).write_text(json.dumps(record))
        return receipt

    found, _ = await_review(SimpleNamespace(poll=poll), receipt, tmp_path, status, lambda **_: status,
                            module["OWNED_PHASE_WAIT_SECONDS"])
    assert found == change and set(polled) == {receipt.job_id} and clock[0] == 605


def test_staged_bevel_horizon_covers_setup_and_both_routed_phases():
    module = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    preflight = act = module["OWNED_PHASE_WAIT_SECONDS"]
    assert act == 600 + module["OBSERVATION_MARGIN_SECONDS"]
    staged_timeout = module["staged_timeout_seconds"]
    assert staged_timeout("set_bevel_pair") >= 2 * preflight + preflight + 40 + act
    assert staged_timeout("set_preflight_expiry") >= preflight + 600 + preflight


def test_review_rejects_late_or_substituted_approval(tmp_path, monkeypatch):
    import json
    from types import SimpleNamespace
    from unittest import TestCase

    await_review = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["await_save_set_review"]
    change = "c_" + "1" * 26
    status = dict(solidWorks=dict(pid=123, started="2026-12-04T05:11:24.0766711Z", revision="32.5.0"),
                  writeCapabilities=dict(workerGeneration="worker-initial"))
    path = tmp_path / "changes" / (change + ".json")
    path.parent.mkdir()
    receipt = SimpleNamespace(pending=True, change_id=change, job_id="j_" + "2" * 26)
    clock = [0.0]
    monkeypatch.setitem(await_review.__globals__, "monotonic", lambda: clock[0])
    monkeypatch.setitem(await_review.__globals__, "sleep", lambda duration: clock.__setitem__(0, clock[0] + duration))

    # A durable confirmation belongs to one exact change and native process start.
    record = dict(id=change, tool="sw_run_snippet", instance={"pid": 123, "started": status["solidWorks"]["started"]},
                  stages=[{"stage": "confirming"}])
    path.write_text(json.dumps(record))

    def late_status(**_):
        clock[0] = 9.0
        return status

    with TestCase().assertRaisesRegex(TimeoutError, "preflight observation ended"):
        await_review(SimpleNamespace(), receipt, tmp_path, status, late_status, 9)
    clock[0] = 0.0

    different = dict(status, writeCapabilities=dict(workerGeneration="replacement-worker"))
    with TestCase().assertRaisesRegex(RuntimeError, "worker generation changed"):
        await_review(SimpleNamespace(), receipt, tmp_path, status, lambda **_: different, 9)

    record["instance"]["started"] = "2026-12-04T05:11:24.0766712Z"
    path.write_text(json.dumps(record))
    with TestCase().assertRaisesRegex(RuntimeError, "exact SolidWorks generation"):
        await_review(SimpleNamespace(), receipt, tmp_path, status, lambda **_: status, 9)

    path.unlink()
    substitute = SimpleNamespace(pending=True, change_id="c_" + "3" * 26, job_id=receipt.job_id)
    with TestCase().assertRaisesRegex(RuntimeError, "changed the submitted save-set change ID"):
        await_review(SimpleNamespace(poll=lambda _: substitute), receipt, tmp_path, status, lambda **_: status, 9)


def test_live_sparse_save_set_gate_refusal_proves_worker_inspection_without_snippet(tmp_path):
    # Projected from SP5 e3saveset4ff326c152ac4c / c_01M904PTJC5DSM5RTYGT8F52NN.
    # The worker ran the act job's gate, but the ledger never entered Acting.
    from unittest import TestCase

    runner = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    change = "c_01M904PTJC5DSM5RTYGT8F52NN"
    digest = "5f3ecfbb5672726c192662d1610bf1c250cb2ececb091f4a63cd2215a933e400"
    refs = ["document:081067b0655c480bbad6b0136d5a4ef7", "document:b4f3d83a1e434850ab95c0daabadfd11",
            "document:fb03af2fdb4948c4a93f400f90a31185"]
    paths = [tmp_path / leaf for leaf in ("Layout.sldprt", "Changed.sldprt", "Helical.sldprt")]
    files = [dict(destination=str(path), previousDocumentRef=ref, status="not-saved", rebasedCurves=0, timings=[])
             for ref, path in zip(refs, paths, strict=True)]
    files[0]["checkpointCopy"] = "private checked copy"
    jobs = [dict(changeStage="preflight", jobId="j_01M904PTJWSFJG2Y69PBNP4672", workerDispatched=True,
                 outcome="succeeded"),
            dict(changeStage="act", jobId="j_01M904QAXPREM8N4PXBFPHE1ZG", workerDispatched=True, outcome="set_refused")]
    approval = dict(changeId=change, planHash=digest)
    ledger = dict(id=change, tool="sw_run_snippet", approval=approval, queueJobs=jobs,
                  stages=[dict(stage=stage) for stage in ("queued", "preflight", "confirming", "backup", "done")])
    detail = ("The reopened native checkpoint does not match the observed live feature, sketch and body evidence: "
              "content mismatch: sketch geometry and relations: Sketch 'U2 Acceptance Equation', "
              "sketch row 4 (position 4) (spline): equation text differs.")
    progress = dict(changeId=change, planHash=digest, files=files, stoppedAt=dict(documentRef=refs[1], stage="prepass"),
                    difference=detail, stopReason="set-refused")
    receipt = dict(ok=False, changeId=change, planHash=digest, route="first-native-save-set", stage="backup",
                   error=dict(code="set_refused", message=f"Save-set member {refs[1]} ('Part2'): {detail}"),
                   outcome="failed", queueReceipt=dict(changeId=change, jobs=jobs),
                   actDispatched=False, requestedWriteCompleted=False, recoveryGuarantee="no-act",
                   files=files, stoppedAt=progress["stoppedAt"], difference=detail, stopReason="set-refused")
    runner["assert_receipt_replay"](receipt, deepcopy(receipt))
    runner["assert_approved_save_set_boundary"](receipt, ledger, approval, prepass_refusal=True)
    runner["assert_mutation_refusal"](receipt, progress, dict(documentRef=refs[1], title="Part2"), "prepass", "equation")
    runner["assert_save_set_files"](receipt, refs, paths, 0)

    boundary = runner["assert_approved_save_set_boundary"]
    checked = TestCase()
    with checked.assertRaisesRegex(RuntimeError, "user snippet started"):
        boundary(receipt, ledger, approval, prepass_refusal=False)
    with checked.assertRaisesRegex(RuntimeError, "before dispatching"):
        bad = {**receipt, "actDispatched": True}
        boundary(bad, ledger, approval, prepass_refusal=True)
    with checked.assertRaisesRegex(RuntimeError, "claimed native save evidence"):
        bad = deepcopy(receipt)
        bad["files"][1]["nativeSha256"] = "f" * 64
        runner["assert_save_set_files"](bad, refs, paths, 0)

    partial = {**receipt, "stage": "acting", "outcome": "partial", "actDispatched": True}
    acting = {**ledger, "stages": [*ledger["stages"][:-1], {"stage": "acting"}, ledger["stages"][-1]]}
    boundary(partial, acting, approval, prepass_refusal=False)
    with checked.assertRaisesRegex(RuntimeError, "before dispatching"):
        boundary(partial, acting, approval, prepass_refusal=True)


def test_sparse_mutation_details_use_exact_durable_member_and_reject_conflicts():
    from unittest import TestCase

    check = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["assert_mutation_refusal"]
    for mutation, detail in (
        ("dimension", "dimensions: value differs"),
        ("relation", "The live document 'Part2' does not match the observed live feature, sketch and body evidence: "
                     "live state changed (stamp 104 to 106, dirty True to True); "
                     "content mismatch: sketch geometry and relations: Sketch 'U2 Acceptance Relation', "
                     "sketch row 5 (position 5) (relation (horizontal)): relation suppression differs."),
        ("substitute", "live state changed (title)"),
    ):
        receipt = dict(changeId="c_fixture", planHash="fixture hash", files=[], stopReason="set-refused",
                       error={"message": f"Save-set member {REF} ('Part2'): {detail}"})
        progress = dict(changeId="c_fixture", planHash="fixture hash", files=[],
                        stoppedAt={"stage": "prepass", "documentRef": REF}, difference=detail, stopReason="set-refused")
        changed = dict(documentRef=REF, title="Part2")
        check(receipt, progress, changed, "prepass", mutation)
        with TestCase().assertRaisesRegex(RuntimeError, "public stoppedAt contradicted"):
            bad = {**receipt, "stoppedAt": {"stage": "prepass", "documentRef": "document:wrong"}}
            check(bad, progress, changed, "prepass", mutation)


def test_relation_refusal_rejects_pending_rebuild_and_nonstructural_details():
    from unittest import TestCase

    check = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["assert_mutation_refusal"]
    changed = dict(documentRef=REF, title="Part2")
    mismatch = "The live document 'Part2' does not match the observed live feature, sketch and body evidence: "
    for detail in (
        "The native checkpoint needs a fully rebuilt part without diagnostics or external references: it needs a rebuild.",
        "live state changed (stamp 104 to 106, dirty True to True)",
        "Sketch 'U2 Acceptance Relation': relation suppression differs",
        "Sketch 'U2 Acceptance Relation', sketch row 5 (position 5) (relation (horizontal)): relation suppression differs.",
        mismatch + "content mismatch: sketch geometry and relations: Sketch 'U2 Acceptance Relation', "
        "sketch row 5 (position 5) (relation (horizontal)): relation type differs.",
        mismatch + "content mismatch: sketch geometry and relations: Sketch 'U2 Acceptance Relation', "
        "sketch row 5 (position 5) (relation (horizontal)): relation suppression differs but was never checked.",
    ):
        progress = dict(changeId="c_fixture", planHash="fixture hash", files=[], stopReason="set-refused",
                        stoppedAt={"stage": "prepass", "documentRef": REF}, difference=detail)
        receipt = {**progress, "error": {"message": f"Save-set member {REF} ('Part2'): {detail}"}}
        with TestCase().assertRaisesRegex(RuntimeError, "did not prove the expected member difference"):
            check(receipt, progress, changed, "prepass", "relation")


def test_normalize_save_set_spill_retains_public_queue_provenance(tmp_path):
    import json

    normalize = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["normalize_result"]
    full_path = tmp_path / "full.json"
    full_path.write_text(json.dumps(dict(ok=True, files=[])))
    queue = dict(jobs=[dict(jobId="job-preflight"), dict(jobId="job-act")])
    assert normalize(dict(truncated=True, fullResultPath=str(full_path), queueReceipt=queue)) == {
        "ok": True, "files": [], "queueReceipt": queue,
    }


def test_partial_mutation_requires_complete_public_stopped_at_and_difference(tmp_path):
    import json
    from unittest import TestCase

    runner = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))
    check = runner["assert_mutation_refusal"]
    detail = ("The live document 'Part3' does not match the observed live feature, sketch and body evidence: "
              "content mismatch: sketch geometry and relations: Sketch 'U2 Acceptance Equation', "
              "sketch row 4 (position 98) (spline): equation text differs.")
    progress = dict(changeId="c_fixture", planHash="fixture hash",
                    files=[dict(status="saved", verified=True), dict(status="saved", verified=True), dict(status="not-saved")],
                    stoppedAt={"stage": "beforeSaveAs", "documentRef": REF}, difference=detail, stopReason="failed")
    receipt = {**progress, "ok": False, "error": {"message": f"Save-set member {REF} ('Part3'): {detail}"}}
    changed = dict(documentRef=REF, title="Part3")
    check(receipt, progress, changed, "beforeSaveAs", "gear-equation")
    # The former product diagnostic named the reference and live document separately,
    # leaving the member label inconsistent with the pre-pass gate.
    unnamed = {**receipt, "error": {"message": f"IOException: Save-set member {REF}: {detail}"}}
    with TestCase().assertRaisesRegex(RuntimeError, "exact changed member and title"):
        check(unnamed, progress, changed, "beforeSaveAs", "gear-equation")
    spill = tmp_path / "partial-full-result.json"
    spill.write_text(json.dumps(receipt), encoding="utf-8")
    replay = runner["normalize_result"](dict(truncated=True, fullResultPath=str(spill)))
    check(replay, progress, changed, "beforeSaveAs", "equation")
    for bad in (
        {**receipt, "stoppedAt": {"stage": "beforeSaveAs"}},
        {**receipt, "stoppedAt": {"stage": "beforeSaveAs", "documentRef": "document:other"}},
        {**receipt, "difference": "another difference"},
        {key: value for key, value in receipt.items() if key != "stoppedAt"},
        {key: value for key, value in receipt.items() if key != "difference"},
    ):
        with TestCase().assertRaisesRegex(RuntimeError, "partial public receipt"):
            check(bad, progress, changed, "beforeSaveAs", "equation")
