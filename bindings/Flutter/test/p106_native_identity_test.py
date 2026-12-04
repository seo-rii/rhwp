"""The archived DLL and fresh pinned-source Windows reviews have distinct provenance."""
import importlib.util
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

TOOL = Path(__file__).resolve().parents[1] / "tool" / "review_p106_windows.py"
SPEC = importlib.util.spec_from_file_location("review_p106_windows", TOOL)
review = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(review)


class NativeIdentityTest(unittest.TestCase):
    def test_fresh_build_requires_clean_pinned_source_receipt_and_exact_binary(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            checkout = root / "source"
            subprocess.run(["git", "init", "-q", str(checkout)], check=True)
            subprocess.run(["git", "-c", "user.name=Example", "-c", "user.email=example@example.invalid",
                            "commit", "-qm", "fixture", "--allow-empty"], cwd=checkout, check=True)
            head, tree = subprocess.check_output(
                ["git", "rev-parse", "HEAD", "HEAD^{tree}"], cwd=checkout, text=True).splitlines()
            dll = root / "test.dll"
            dll.write_bytes(b"new Windows build")
            receipt = {"source_head": head, "source_tree": tree, "platform": "windows",
                       "target": "x86_64-pc-windows-msvc", "features": ["native-skia-d3d"],
                       "build": "passed", "toolchain": "1.93.1", "profile": "release",
                       "artifacts": {"rhwp_native_ffi.dll": review.digest(dll)}}
            with patch.object(review, "NATIVE_HEAD", head):
                self.assertTrue(review.fresh_native_identity(dll, receipt, checkout)["nativeRebuilt"])
                with self.assertRaises(ValueError):
                    review.native_identity(dll, receipt)
                for key in ("source_head", "source_tree", "toolchain", "profile", "target", "features"):
                    with self.subTest(key=key), self.assertRaises(ValueError):
                        review.fresh_native_identity(dll, {**receipt, key: "incorrect"}, checkout)
                dll.write_bytes(b"changed")
                with self.assertRaises(ValueError):
                    review.fresh_native_identity(dll, receipt, checkout)
                dll.write_bytes(b"new Windows build")
                (checkout / "unexpected").touch()
                with self.assertRaises(ValueError):
                    review.fresh_native_identity(dll, receipt, checkout)


if __name__ == "__main__":
    unittest.main()
