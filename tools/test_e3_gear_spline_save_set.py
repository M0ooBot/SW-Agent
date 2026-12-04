"""Offline checks for the save-set diagnostic's identity-sensitive stop reasons."""
from copy import deepcopy
from pathlib import Path
from runpy import run_path

compare = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["compare_noncopy"]
REF = "document:fixture"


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
                   nativeFile={"length": len(payload)}, rebasedCurves=0,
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



def test_symmetric_body_requires_reopened_native_boolean_proof():
    proves = run_path(str(Path(__file__).with_name("e3-gear-spline-save-set.py")))["reopened_boolean_proof"]
    stages = ("storedMinusCurrent", "currentMinusStored", "storedIntersectCurrent")
    unrelated = [dict(callSite="afterSaveAs.geometry." + stage) for stage in stages]
    assert not proves(dict(timings=unrelated))
    reopened = [dict(callSite="reopenedPart.geometry." + stage) for stage in stages]
    assert not proves(dict(timings=unrelated + reopened[:2]))
    assert proves(dict(timings=unrelated + reopened))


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
