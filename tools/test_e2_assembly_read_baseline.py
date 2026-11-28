from pathlib import Path
from runpy import run_path
from types import SimpleNamespace
import unittest


folder = Path(__file__).parent
baseline = run_path(str(folder / "e2-assembly-read-baseline.py"))
shared = run_path(str(folder / "e2-bore-faces.py"))
assembly = r"C:\Fixture\Top.sldasm"
reason = "The occurrence 'Link' in 'Top' has incomplete reference evidence."


class AssemblyBaselineTests(unittest.TestCase):
    def run_case(self, *, instrumented=True, error=None, change=False, incomplete=False):
        args = SimpleNamespace(worker_probe=instrumented, revision="34.0.0", pid=42, assembly=assembly,
            **{role: rf"C:\Fixture\{role}.sldprt" for role in baseline["ROLES"] if role != "assembly"})
        calls = self.calls = []
        evidence = self.evidence = {}
        assembly_probes = 0

        def call(name, **arguments):
            nonlocal assembly_probes
            calls.append(name)
            if name == "sw_status":
                return {"state": "ready", "connection": "attached", "pinned": True,
                        "solidWorks": {"pid": 42, "revision": "34.0.0", "started": "fixture"}}
            if name == "sw_query":
                return {"ok": True, "value": [{"Path": assembly, "Title": "Top", "Visible": True, "IsActive": True}]}
            if name == "sw_references":
                return {"ok": True, "rows": [], "total": 0}
            if name == "sw_run_snippet":
                if arguments["targets"] != [assembly]:
                    return {"ok": True, "value": 3}
                if error is not None:
                    return error
                return {"ok": False, "error": {"code": "preflight_failed", "message": reason},
                        "findings": [{"kind": "preflight", "detail": reason}]}
            self.assertEqual("test_job", name)
            self.assertEqual({"pid": 42, "started": "fixture"}, {
                key: arguments["args"][key] for key in ("pid", "started")})
            if arguments["args"]["path"] != assembly:
                return {"ok": True, "value": {"externalReferences": []}}
            assembly_probes += 1
            row = {"name": "Link", "parent": None, "depth": 0, "path": "", "referencedConfiguration": "",
                   "suppression": 1, "suppressed": False, "virtual": False, "modelIdentity": None}
            if incomplete:
                row["path"] = {"error": "unavailable"}
            picks = [{"type": 2, "mark": 0, "persistentRef": "cGljaw=="}]
            if change and assembly_probes == 2:
                picks = []
            return {"ok": True, "value": {
                "occurrences": {"rootAvailable": True, "rows": [row]},
                "activeSelection": {"path": assembly, "title": "Top", "picks": picks}}}

        baseline["collection"](call, args, evidence, shared["whole_reply"], shared["active_selection"])
        return evidence

    def test_instrumented_probe_brackets_reads_and_preserves_semantic_result(self):
        result = self.run_case()
        reads = [index for index, call in enumerate(self.calls) if call in ("sw_run_snippet", "sw_references")]
        probes = [index for index, call in enumerate(self.calls) if call == "test_job"]
        self.assertLess(probes[0], min(reads))
        self.assertGreater(probes[1], max(reads))
        self.assertEqual("scope-refusal", result["targets"]["assembly"]["snippetDisposition"])
        self.assertEqual("verified", result["targets"]["gear"]["snippetDisposition"])

    def test_public_only_rejects_broken_requests(self):
        for code in ("compile_error", "invalid_argument", "bridge_unavailable", "preflight_failed"):
            with self.subTest(code=code):
                error = {"ok": False, "error": {"code": code, "message": reason}}
                with self.assertRaisesRegex(RuntimeError, "recognized verified-read scope refusal"):
                    self.run_case(instrumented=False, error=error)
                self.assertNotIn("test_job", self.calls)
        self.assertEqual("scope-refusal", self.run_case(instrumented=False)["targets"]["assembly"]["snippetDisposition"])

    def test_changed_selection_and_incomplete_evidence_fail_after_collecting_samples(self):
        for flags, message in (({"change": True}, "tree or selection changed"),
                               ({"incomplete": True}, "could not compare occurrence evidence")):
            with self.subTest(flags=flags):
                with self.assertRaisesRegex(RuntimeError, message):
                    self.run_case(**flags)
                self.assertEqual(5, self.calls.count("sw_run_snippet"))
                self.assertIn("workerEvidence", self.evidence["targets"]["derived"])


if __name__ == "__main__":
    unittest.main()
