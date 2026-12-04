"""Offline regression tests for Session A staging and archived owner receipts."""
import json
from pathlib import Path
from runpy import run_path
from shutil import copytree
from subprocess import check_output
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import replay_evidence


TOOLS = Path(__file__).resolve().parent
STAGE = run_path(str(TOOLS / "stage-e3-session-a.py"))["stage"]
ENV = STAGE.__globals__
BUILD = ENV["BUILD"]


class SessionAReplayTests(unittest.TestCase):
    def test_generated_launcher_keeps_literal_review_and_receipt_paths(self):
        if not (ENV["BASELINE"] / "launch-session-a.ps1").is_file():
            self.skipTest("Archived private Session A launcher is unavailable.")
        with TemporaryDirectory() as temp:
            root = Path(temp)
            candidate = root / "candidate"
            stage_root = root / "archive"
            source = root / "approved-build"
            (source / "worker").mkdir(parents=True)
            for leaf in ("SwAgent.Bridge.exe", "SwAgent.Shim.exe", "worker/SwAgent.Host.exe"):
                (source / leaf).write_text(leaf)
            app = candidate / "src/SwAgent.Smoke/bin/Debug/net10.0-windows/win-x64"
            copytree(source, app)
            commit = check_output(["git", "-C", str(TOOLS.parent), "rev-parse", "HEAD"], text=True).strip()
            (candidate / "tools").mkdir()
            for leaf in ("approve-dev-write.ps1", "e2-holdoff-probe.py"):
                (candidate / "tools" / leaf).write_bytes(check_output(
                    ["git", "-C", str(TOOLS.parent), "show", f"{commit}:tools/{leaf}"]))
            gear = root / "gear"
            driver = gear / "probe/csharp/m2_session_a.py"
            driver.parent.mkdir(parents=True)
            driver.write_text("# Stand-in driver input for staging only.\n")
            python = root / "python.exe"
            python.write_bytes(b"stand-in")
            digest = ENV["digest"]
            manifest = root / "independent-build.json"
            manifest.write_text(json.dumps({"commit": commit, "files": {
                path.relative_to(source).as_posix(): digest(path)
                for path in source.rglob("*") if path.is_file()}}))
            with patch.dict(ENV, {"BUILD": root, "DRIVER_SHA": digest(driver)}), patch.object(
                    ENV["shared"], "windows_path", side_effect=str):
                with self.assertRaisesRegex(RuntimeError, "independently supplied pin"):
                    STAGE(candidate, stage_root, commit, gear, python, manifest, "0" * 64)
                STAGE(candidate, stage_root, commit, gear, python, manifest, digest(manifest))
                (app / "extra").touch()
                with self.assertRaisesRegex(RuntimeError, "inventory differs"):
                    STAGE(candidate, root / "extra-archive", commit, gear, python, manifest, digest(manifest))

            launcher = (stage_root / "launch-session-a.ps1").read_bytes()
            self.assertEqual(launcher.count(br"$case\assembly-review"), 2)
            self.assertEqual(launcher.count(br"$case\stage-receipts"), 2)
            self.assertNotIn(b"\x07", launcher)
            self.assertIn(b"$ExpectedBuildManifestSha256", launcher)

    def test_authentic_sp0_save_owner_receipt_and_durable_plan(self):
        archive = BUILD / "spec10-save-set-run-4369c35339d7/e3saveseta06ee643090c45"
        if not (archive / "save-proofs/save-set-owner-receipt.json").is_file():
            self.skipTest("Archived private SP0 save-set receipt is unavailable.")
        load = replay_evidence.load
        durable = load(archive / "save-proofs/save-set-durable.json")
        public = load(archive / "save-proofs/save-set-owner-receipt.json")
        manifest = load(archive / "manifest.json")
        # Session A stopped earlier. The owner/public bodies are authentic U2.1
        # receipts, while this minimal service envelope is a test double.
        wire = {"changeId": public["changeId"], "id": durable["owner"]["serviceJobId"],
                "client": "gear-generator", "outcome": public}
        writes = {}
        with TemporaryDirectory() as temp:
            data = Path(temp).resolve()
            (data / "changes").mkdir()
            (data / "changes" / f"{public['changeId']}.json").write_text(json.dumps(durable))

            def replay(name, *, id):
                self.assertEqual(name, "sw_change")
                self.assertEqual(id, wire["changeId"])
                return public

            def ticks(timestamp):
                self.assertEqual(timestamp, durable["instance"]["started"])
                return int(manifest["cadTicks"])

            terminal, sealed, states = replay_evidence.read_owner_receipt(
                data, data, wire, manifest, ticks, replay, writes.__setitem__)
            folder = sealed["approval"]["plan"]["request"]["outputFolder"]
            replay_evidence.check_write("first-save parts", wire, sealed, states, terminal, None, folder, [])
            self.assertEqual(terminal, public)
            self.assertEqual(len(writes), 2)

            altered = wire | {"outcome": public | {"planHash": "0" * 64}}
            with self.assertRaisesRegex(RuntimeError, "results disagree"):
                replay_evidence.read_owner_receipt(data, data, altered, manifest, ticks, replay, writes.__setitem__)


if __name__ == "__main__":
    unittest.main()
