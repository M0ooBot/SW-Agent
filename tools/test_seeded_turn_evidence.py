from copy import deepcopy
from hashlib import sha256
import json
import math
from pathlib import Path
import runpy
import tempfile
import unittest

VERIFY = runpy.run_path(str(Path(__file__).with_name("seeded-turn-evidence.py")))
IDENTITY = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]
FILES = ["Layout.sldprt", "P.sldprt", "W.sldprt"]
PARENT = "scratch/Populated.sldasm"


def fixture(parent_dirty):
    configuration = "Default"
    exact = "exact"
    raw = {"sketch": "Tooth Space Sketch", "featureId": 3, "segmentId0": 1, "segmentId1": 2,
           "range": "native", "startBits": "0000000000000000", "endBits": "3FF0000000000000"}
    occurrence = [{"name": name, "path": "scratch/" + name, "configuration": configuration,
                   "suppression": 2, "fixed": name == FILES[0], "virtual": False,
                   "transform": IDENTITY.copy(), "documentDirty": False} for name in FILES]
    endpoint = [{"component": "P", "type": 1, "portableEntity": "portable-axis", "entity": "axis"}]
    mates = [{"name": "Gear", "identity": "gear", "endpoints": endpoint, "alignment": 0, "flipped": False}]
    drive_endpoints = [endpoint[0], {"component": "Layout", "type": 2,
                                     "portableEntity": "layout-right", "entity": "selected-plane"}]
    snapshot = {"components": occurrence, "mates": mates, "configuration": configuration,
                "configurations": [configuration], "equations": [], "equationSettings": {}, "features": [], "properties": []}
    context = {key: value for key, value in snapshot.items() if key not in {"components", "mates"}}
    live = [{"path": path, "live": {"document": {"identity": i, "path": path}, "configuration": configuration,
                                  "visible": True, "readOnly": False}}
            for i, path in enumerate([PARENT, *[row["path"] for row in occurrence]])]
    parts = {row["path"]: {"document": row["live"]["document"], "configuration": configuration,
                           "exactContentSha256": sha256(exact.encode()).hexdigest(),
                           "rawRanges": [] if row["path"].endswith(FILES[0]) else [raw]}
             for row in live[1:]}
    preparation = {"assembly": PARENT, "scratch": live, "originals": [],
                   "population": {"context": context, "occurrences": occurrence, "mates": mates,
                                  "cleanReopenVerified": True, "partMeasurements": {"beforePublicEdit": parts}}}
    settings = {"instance": "e3seededturn" + "1" * 14, "revision": "32.5.0", "pid": 4, "ticks": "20",
                "qualification": "a" * 64, "prepared": preparation, "parent_dirty": parent_dirty}
    rows = []
    def event(kind, data):
        rows.append({"kind": kind, "data": data})
    event("opened", {"revision": settings["revision"], "instance": settings["instance"], "parent": PARENT,
                     "qualifiedPopulationSha256": settings["qualification"], "cadPid": 4, "cadStartTicks": "20"})
    def observe(boundary):
        readings = {}
        for path, baseline in parts.items():
            readings[path] = baseline | {"exactContent": exact, "exactContentMatches": True,
                                        "rawRangeInventoryMatches": True, "rawRanges": []}
            for source in baseline["rawRanges"]:
                event("range", {"boundary": boundary, "path": path, "document": baseline["document"],
                                "configuration": configuration, "range": source})
                readings[path]["rawRanges"].append(source | {"start": 0, "end": 1})
            event("part", {"boundary": boundary, "path": path, "part": readings[path]})
        event("partBoundary", {"boundary": boundary, "rows": readings})
    observe("baseline")
    event("assembly", {"boundary": "baseline", "graph": snapshot})
    for boundary in VERIFY["MUTATIONS"]:
        observe(boundary + "Before")
        event("mutationPending", {"boundary": boundary})
        if boundary in {"setTurnAngle", "setOriginalAngle", "deleteTemporaryDrive"}:
            event("drive", {"boundary": boundary, "identity": "drive", "dimension": "D1@Angle",
                            "endpoints": drive_endpoints, "configuration": configuration, "alignment": 0, "flipDimension": False})
        event("mutationReturned", {"boundary": boundary})
        observe(boundary)
        if boundary in VERIFY["GRAPHS"]:
            graph = deepcopy(snapshot)
            if boundary in {"addTemporaryDrive", "solveTemporaryDrive", "solveTurnAngle", "solveOriginalAngle"}:
                graph["mates"].append({"name": "Angle", "identity": "drive", "endpoints": drive_endpoints, "alignment": 0})
            if boundary == "solveTurnAngle":
                for item in graph["components"]:
                    angle = {"P.sldprt": math.pi / 6, "W.sldprt": -math.pi / 18}.get(item["name"], 0)
                    angle_sine, angle_cosine = math.sin(angle), math.cos(angle)
                    item["transform"][:6] = [angle_cosine, angle_sine, 0, -angle_sine, angle_cosine, 0]
            event("assembly", {"boundary": boundary, "graph": graph})
            if boundary in {"solveTemporaryDrive", "solveTurnAngle"}:
                event("drive", {"boundary": boundary, "identity": "drive", "dimension": "D1@Angle",
                                "endpoints": drive_endpoints, "configuration": configuration,
                                "alignment": 0, "flipDimension": False})
    observe("fullDepthFinal")
    event("finalNativeInventory", [row["live"] | {"path": row["path"], "active": row["path"] == PARENT,
                                                 "dirty": parent_dirty and row["path"] == PARENT} for row in live])
    event("status", {"verified": True, "diskVerified": True, "turnAndRestorationVerified": True,
                     "parentDirty": parent_dirty, "qualifiedPopulationSha256": settings["qualification"]})
    event("terminal", {"disposition": "restored-dirty-parent" if parent_dirty else "restored-clean-parent",
                       "qualifiedPopulationSha256": settings["qualification"], "parentDirty": parent_dirty,
                       "nativeInventoryCount": 4})
    return rows, settings


class TurnEvidenceTests(unittest.TestCase):
    def verify(self, rows, settings):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "seeded-turn.ndjson"
            path.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            return VERIFY["validate_journal"](path, **settings)

    def test_clean_and_retained_dirty_parent_are_distinct(self):
        for dirty in (False, True):
            with self.subTest(dirty=dirty):
                rows, settings = fixture(dirty)
                self.assertEqual(self.verify(rows, settings)["disposition"],
                                 "restored-dirty-parent" if dirty else "restored-clean-parent")

    def test_wrong_generation_or_qualification(self):
        rows, settings = fixture(False)
        for field, value in [("ticks", "21"), ("qualification", "b" * 64)]:
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "another generation or qualification"):
                self.verify(rows, settings | {field: value})

    def test_prior_portable_endpoint_mismatch(self):
        _, settings = fixture(False)
        original = settings["prepared"]
        changed = deepcopy(original)
        changed["population"]["mates"][0]["endpoints"][0]["portableEntity"] = "other axis"
        with self.assertRaisesRegex(ValueError, "geometry"):
            VERIFY["compare_population"](original, changed)

    def test_timeout_in_second_gear_or_pending_mutation(self):
        rows, settings = fixture(False)
        for kind, boundary in [("range", "baseline"), ("mutationPending", "setTurnAngle")]:
            with self.subTest(kind=kind):
                cutoff = next(i for i, row in enumerate(rows) if row["kind"] == kind and
                      row["data"]["boundary"] == boundary and (kind != "range" or row["data"]["path"].endswith("W.sldprt")))
                with self.assertRaisesRegex(ValueError, "no complete"):
                    self.verify(rows[:cutoff + 1], settings)
                with tempfile.TemporaryDirectory() as temp:
                    path = Path(temp) / "partial.ndjson"
                    path.write_text("".join(json.dumps(row) + "\n" for row in rows[:cutoff + 1]) + "{", encoding="utf-8")
                    identity = {key: settings[key] for key in ("instance", "revision", "pid", "ticks", "qualification")}
                    partial = VERIFY["collect_partial"](path, **identity, parent=PARENT)
                    self.assertFalse(partial["verified"])
                    self.assertTrue(partial["partialTail"])
                    if kind == "range":
                        self.assertFalse(partial["lastPart"]["complete"])
                        self.assertTrue(partial["lastPart"]["path"].endswith("W.sldprt"))
                    else:
                        self.assertEqual(partial["pendingMutation"], boundary)

    def test_nonfinite_range_and_part_inventory(self):
        ranges = {"startBits": "7FF0000000000000", "endBits": "7FF8000000000001", "start": "Infinity", "end": "NaN"}
        self.assertEqual(VERIFY["raw_bits"](ranges, with_numbers=True), ("7FF0000000000000", "7FF8000000000001"))
        rows, settings = fixture(False)
        rows.remove(next(row for row in rows if row["kind"] == "part" and row["data"]["path"].endswith("W.sldprt")))
        with self.assertRaisesRegex(ValueError, "incomplete"):
            self.verify(rows, settings)

    def test_dirty_child_blocks_retained_success(self):
        rows, settings = fixture(True)
        rows[-3]["data"][-1]["dirty"] = True
        with self.assertRaisesRegex(ValueError, "final state"):
            self.verify(rows, settings)

    def test_tampered_endpoints_and_numeric_bits(self):
        rows, settings = fixture(False)
        drive = next(row for row in rows if row["kind"] == "drive")
        drive["data"]["endpoints"] = [{"entity": "tampered"}]
        with self.assertRaisesRegex(ValueError, "changed identity"):
            self.verify(rows, settings)
        rows, settings = fixture(False)
        part = next(row for row in rows if row["kind"] == "part" and row["data"]["path"].endswith("P.sldprt"))
        part["data"]["part"]["rawRanges"][0]["start"] = -0.0
        with self.assertRaisesRegex(ValueError, "differs from native bits"):
            self.verify(rows, settings)


if __name__ == "__main__":
    unittest.main()
