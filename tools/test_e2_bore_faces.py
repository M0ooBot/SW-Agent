import json
from pathlib import Path
from runpy import run_path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch


driver = run_path(str(Path(__file__).with_name("e2-bore-faces.py")))
fixture = {
    "part": r"C:\Proof\Gear.sldprt",
    "assembly": r"C:\Proof\Top.sldasm",
    "configuration": "AsLoaded",
    "name": "Gear-1",
    "bores": {
        "round": {"center": [0, 0, 0.005], "axis": [0, 0, 1], "radiusMetres": 0.004},
        "d": {"center": [0.02, 0, 0.005], "axis": [0, 0, 1], "radiusMetres": 0.005, "flatDistanceMetres": 0.003},
    },
}


class BoreAcceptanceTests(unittest.TestCase):
    def run_case(self, state, *, refusal=False, change_selection=False, mismeasure=False, partial=False):
        args = SimpleNamespace(state=state, revision="34.0.0", pid=42)
        driver["validate_fixture"](fixture, state)
        assemblies = 0
        faces = iter(fixture["bores"].items())

        def call(name, **arguments):
            nonlocal assemblies
            if name == "sw_status":
                return {"state": "ready", "connection": "attached", "pinned": True,
                        "solidWorks": {"pid": 42, "revision": "34.0.0", "started": "fixture"}}
            if name == "test_job":
                self.assertEqual("assemblyReadBaseline", arguments["what"])
                self.assertEqual(fixture["assembly"], arguments["args"]["path"])
                assemblies += 1
                source = {"name": fixture["name"], "path": fixture["part"], "depth": 0, "parent": None,
                          "suppressed": False, "virtual": False, "backingFileExists": True,
                          "referencedConfiguration": fixture["configuration"]}
                if state == "lightweight":
                    source.update(suppression=1, modelIdentity=None)
                elif state in driver["ASSEMBLY_STATES"]:
                    source.update(suppression=3, modelIdentity=f"per-observation-{assemblies}", modelPath=fixture["part"],
                                  modelInGetDocuments=True, modelActiveConfiguration=fixture["configuration"],
                                  referencedConfiguration="Occurrence" if state.endswith("mismatch") else fixture["configuration"])
                else:
                    source = None
                if source and partial:
                    del source["modelIdentity"]
                return {"ok": True, "value": {
                    "occurrences": {"rootAvailable": True, "rows": [source] if source else []},
                    "activeSelection": {"path": fixture["part"] if state == "visible" else fixture["assembly"],
                                        "title": "Active",
                                        "picks": [{"type": 2, "mark": 0,
                                                   "persistentRef": "bmV3" if change_selection and assemblies == 2 else "cGljaw=="}]},
                }}
            self.assertEqual("sw_query", name)
            code = arguments["code"]
            if code.startswith("OpenDocuments"):
                part = {"Visible": state == "visible", "Path": fixture["part"], "IsActive": state == "visible",
                        "ActiveConfiguration": fixture["configuration"], "Dirty": False}
                assembly = {"Visible": True, "Path": fixture["assembly"], "IsActive": not part["IsActive"], "Dirty": True}
                docs = [part, assembly] if state not in ("closed", "lightweight") else [assembly]
                return {"ok": True, "value": docs}
            shape, bore = next(faces)
            self.assertIn(json.dumps(fixture["part"]), code)
            self.assertIn("new FaceAxis(", code)
            if refusal:
                return {"ok": False, "error": {"code": "sw_busy",
                        "message": f"'{fixture['part']}' is loaded lightweight in '{fixture['assembly']}'."}}
            cylinder = {"Concave": True, "AxisAngleDegrees": 0, "AxisOffsetMetres": 0,
                        "RadiusMetres": bore["radiusMetres"],
                        "AngularExtentDegrees": 360 if shape == "round" else 270}
            flat = {"Normal": {"X": 1, "Y": 0, "Z": 0}, "SignedDistanceMetres": 0.023,
                    "AxisDistanceMetres": 0.0031 if mismeasure else 0.003,
                    "MinMetres": {"X": 0.023, "Y": -0.004, "Z": 0},
                    "MaxMetres": {"X": 0.023, "Y": 0.004, "Z": 0.01}}
            return {"ok": True, "value": {
                "Path": fixture["part"], "Configuration": fixture["configuration"], "Truncated": False,
                "Bodies": [{"Planes": [flat] if shape == "d" else [], "Cylinders": [cylinder]}],
            }}

        evidence = {}
        driver["exercise"](call, args, fixture, evidence)
        self.assertEqual(2, assemblies)
        return evidence

    def test_both_bores_in_each_loading_state(self):
        for state in ("visible", "closed", *driver["ASSEMBLY_STATES"]):
            with self.subTest(state=state):
                evidence = self.run_case(state)
                self.assertEqual("round", evidence["outcomes"]["round"]["shape"])
                self.assertEqual(0.003, evidence["outcomes"]["d"]["flatDistanceMetres"])

    def test_accepts_only_a_specific_refusal_for_the_lightweight_fixture(self):
        self.assertEqual("lightweight-refused", self.run_case("lightweight", refusal=True)["outcomes"]["round"]["state"])
        with self.assertRaisesRegex(RuntimeError, "without a specific lightweight refusal"):
            self.run_case("invisible-resolved", refusal=True)

    def test_truncated_result_reads_the_full_mcp_envelope(self):
        value = {"Configuration": "AsLoaded"}
        with TemporaryDirectory() as directory:
            full = Path(directory) / "full.json"
            full.write_text(json.dumps({"ok": True, "value": value}), encoding="utf-8")
            with patch.dict(driver["payload"].__globals__, check_output=lambda *a, **kw: str(full)):
                actual = driver["payload"]({"ok": True, "truncated": True, "fullResultPath": str(full)})
        self.assertEqual(value, actual)

    def test_partial_occurrence_cannot_prove_unchanged_assembly(self):
        with self.assertRaisesRegex(RuntimeError, "could not fully describe an occurrence"):
            self.run_case("lightweight", partial=True)

    def test_mutated_selection_and_wrong_distance_fail(self):
        with self.assertRaisesRegex(RuntimeError, "assembly state changed"):
            self.run_case("invisible-resolved", change_selection=True)
        with self.assertRaisesRegex(RuntimeError, "D-flat distance differs"):
            self.run_case("visible", mismeasure=True)


if __name__ == "__main__":
    unittest.main()
