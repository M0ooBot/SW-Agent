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
