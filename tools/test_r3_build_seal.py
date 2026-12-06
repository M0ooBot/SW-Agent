from hashlib import sha256
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from r3_build_seal import DEBUG_SMOKE, verify_build_seal


class BuildSealTests(unittest.TestCase):
    def test_manifest_digest_binary_identity_and_inventory(self):
        with TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            smoke = root / DEBUG_SMOKE
            smoke.mkdir(parents=True)
            files = {}
            for name in ("SwAgent.Smoke.exe", "SwAgent.Bridge.exe", "SwAgent.Host.exe", "SwAgent.Core.dll"):
                (smoke / name).write_bytes(name.encode())
                files[name] = sha256(name.encode()).hexdigest()
            manifest = root / "build-manifest.json"
            raw = json.dumps({"commit": "a" * 40, "files": files}).encode()
            manifest.write_bytes(raw)
            manifest_hash = sha256(raw).hexdigest()
            self.assertEqual(len(verify_build_seal(root, "a" * 40, manifest_hash)), 5)
            with self.assertRaisesRegex(ValueError, "independently supplied"):
                verify_build_seal(root, "a" * 40, "b" * 64)
            with self.assertRaisesRegex(ValueError, "commit"):
                verify_build_seal(root, "b" * 40, manifest_hash)
            (smoke / "rogue.dll").write_bytes(b"unexpected")
            with self.assertRaisesRegex(ValueError, "inventory"):
                verify_build_seal(root, "a" * 40, manifest_hash)
            (smoke / "rogue.dll").unlink()
            (smoke / "SwAgent.Core.dll").write_bytes(b"substituted")
            with self.assertRaisesRegex(ValueError, "differs"):
                verify_build_seal(root, "a" * 40, manifest_hash)


if __name__ == "__main__":
    unittest.main()
