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
