"""Offline regression tests for Session A staging and archived owner receipts."""
import json
import os
from pathlib import Path, PureWindowsPath
from runpy import run_path
from shutil import copyfile, copytree
from subprocess import check_output, run
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import replay_evidence


TOOLS = Path(__file__).resolve().parent
STAGE = run_path(str(TOOLS / "stage-e3-session-a.py"))["stage"]
ENV = STAGE.__globals__
ARCHIVES = Path("C:/SwAgentBuild") if os.name == "nt" else ENV["BUILD"]
BASELINE = ARCHIVES / "spec10-u2-baseline"


class SessionAReplayTests(unittest.TestCase):
    def test_generated_launcher_keeps_literal_review_and_receipt_paths(self):
        if not (BASELINE / "launch-session-a.ps1").is_file():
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
            # Exercise the real Git input check even from a source-only Windows mirror.
            fixture_tools = root / "fixture-repo" / "tools"
            fixture_tools.mkdir(parents=True)
            for leaf in ("approve-dev-write.ps1", "e2-holdoff-probe.py", "replay_evidence.py"):
                copyfile(TOOLS / leaf, fixture_tools / leaf)
            copytree(fixture_tools, candidate / "tools")
            git = ["git", "-C", str(fixture_tools.parent)]
            run([*git, "init", "-q"], check=True)
            run([*git, "-c", "core.autocrlf=false", "add", "tools"], check=True)
            run([*git, "-c", "user.name=Replay fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "-qm", "Pin test helpers"], check=True)
            commit = check_output([*git, "rev-parse", "HEAD"], text=True).strip()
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
            with patch.dict(ENV, {"BUILD": root, "BASELINE": BASELINE, "TOOLS": fixture_tools,
                                  "DRIVER_SHA": digest(driver)}), patch.object(
                    ENV["shared"], "windows_path", side_effect=str):
                with self.assertRaisesRegex(RuntimeError, "independently supplied pin"):
                    STAGE(candidate, stage_root, commit, gear, python, manifest, "0" * 64)
                STAGE(candidate, stage_root, commit, gear, python, manifest, digest(manifest))
                (app / "extra").touch()
                with self.assertRaisesRegex(RuntimeError, "inventory differs"):
                    STAGE(candidate, root / "extra-archive", commit, gear, python, manifest, digest(manifest))

                (app / "extra").unlink()
                bundle = root / "gear-worker"
                original_bundle = PureWindowsPath(r"C:\SwAgentBuild\spec10-u2-baseline\dev")
                baseline = json.loads((BASELINE / "input-sha256.json").read_text(encoding="utf-8-sig"))
                hashes = {}
                for row in baseline:
                    path = PureWindowsPath(row["Path"])
                    if path.is_relative_to(original_bundle):
                        leaf = path.relative_to(original_bundle).as_posix()
                        file = bundle / leaf
                        file.parent.mkdir(parents=True, exist_ok=True)
                        file.write_text(leaf)
                        hashes[leaf] = digest(file)
                bundle_manifest = root / "gear-build.json"
                bundle_commit = "a" * 40
                bundle_manifest.write_text(json.dumps({"commit": bundle_commit, "files": hashes}))
                repinned = root / "repinned"

                def fixture_windows_path(path):
                    return str(original_bundle) if path == BASELINE / "dev" else str(path)

                with patch.object(ENV["shared"], "windows_path", side_effect=fixture_windows_path):
                    with self.assertRaisesRegex(RuntimeError, "independent pin"):
                        STAGE(candidate, repinned, commit, gear, python, manifest, digest(manifest),
                              bundle, bundle_manifest, "0" * 64, bundle_commit)
                    with self.assertRaisesRegex(RuntimeError, "different commit"):
                        STAGE(candidate, repinned, commit, gear, python, manifest, digest(manifest),
                              bundle, bundle_manifest, digest(bundle_manifest), "b" * 40)
                    extra_worker = bundle / "extra.dll"
                    extra_worker.touch()
                    with self.assertRaisesRegex(RuntimeError, "worker inventory"):
                        STAGE(candidate, repinned, commit, gear, python, manifest, digest(manifest),
                              bundle, bundle_manifest, digest(bundle_manifest), bundle_commit)
                    extra_worker.unlink()
                    STAGE(candidate, repinned, commit, gear, python, manifest, digest(manifest),
                          bundle, bundle_manifest, digest(bundle_manifest), bundle_commit)
                binding = json.loads((repinned / "replay-inputs.json").read_text())
                self.assertEqual(binding["gearRevision"], bundle_commit)
                self.assertEqual(binding["gearDriverRevision"], ENV["DRIVER_COMMIT"])
                self.assertEqual(binding["driverSha256"], digest(driver))
                self.assertEqual(binding["gearBundleManifestSha256"], digest(bundle_manifest))
                self.assertEqual(digest(repinned / "gear-bundle-manifest.json"), digest(bundle_manifest))
                pinned = json.loads((repinned / "input-sha256.json").read_text())
                self.assertFalse(any(PureWindowsPath(p["Path"]).is_relative_to(original_bundle) for p in pinned))
                self.assertIn(str(repinned / "gear-bundle-manifest.json"), {p["Path"] for p in pinned})
            launcher = (stage_root / "launch-session-a.ps1").read_bytes()
            self.assertEqual(launcher.count(br"$case\assembly-review"), 2)
            self.assertEqual(launcher.count(br"$case\stage-receipts"), 2)
            self.assertNotIn(b"\x07", launcher)
            self.assertIn(b"$ExpectedBuildManifestSha256", launcher)
            self.assertIn(b"$visibleControlStart=$Revision -cin @('32.5.0','34.0.0')", launcher)
            self.assertIn(b"Suspend", launcher)
            self.assertIn(b"CreateVisible", launcher)
            self.assertIn(b"normalShowRequested=$visibleControlStart;revision=$Revision", launcher)
            self.assertIn(b"'durable-worker-save-progress.json'", launcher)
            verifier = (stage_root / "verify-desktop.ps1").read_bytes()
            self.assertIn(b"'32.5.0'=@('SOLIDWORKS (2)','32.5.0.0048')", verifier)
            self.assertIn(b"'34.0.0'=@('SOLIDWORKS (3)','34.0.0.5070')", verifier)
            self.assertIn(b"$m.cadImage -cne $expectedCad", verifier)
            self.assertIn(b"$process.Path -cne $expectedImage", verifier)
            self.assertIn(b"$process.MainModule.FileVersionInfo.FileVersion -cne $cadVersion[1]", verifier)

    def test_authentic_sp0_save_owner_receipt_and_durable_plan(self):
        archive = ARCHIVES / "spec10-save-set-run-4369c35339d7/e3saveseta06ee643090c45"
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
