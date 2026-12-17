"""Checks tools/client-chunks.py: it fills the chunk list from the pinned archive and refuses any other file unchanged."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

TOOL = Path(__file__).resolve().parent / "client-chunks.py"
CHUNK = 1 << 20


class ClientChunks(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory(prefix="client-chunks-")
        work = Path(self.folder.name)
        self.data = bytes((i * 7919 + i // 251) % 256 for i in range(2 * CHUNK + 12345))
        self.archive = work / "archive.zip"
        self.archive.write_bytes(self.data)
        self.manifest = work / "client-archive.json"
        self.pinned = {"name": "archive.zip", "bytes": len(self.data), "sha256": hashlib.sha256(self.data).hexdigest().upper(),
                       "sources": ["https://example.invalid/archive.zip"], "chunkBytes": CHUNK, "chunks": []}
        self.manifest.write_text(json.dumps(self.pinned, indent=2) + "\n", encoding="utf-8")

    def tearDown(self):
        self.folder.cleanup()

    def run_tool(self, archive):
        return subprocess.run([sys.executable, TOOL, "--manifest", self.manifest, archive], capture_output=True, text=True)

    def test_fills_the_chunk_list_from_the_pinned_archive(self):
        result = self.run_tool(self.archive)
        self.assertEqual(result.returncode, 0, result.stderr)
        expected = [hashlib.sha256(self.data[at:at + CHUNK]).hexdigest().upper() for at in range(0, len(self.data), CHUNK)]
        self.assertEqual(json.loads(self.manifest.read_text(encoding="utf-8")), {**self.pinned, "chunks": expected})

    def test_refuses_a_file_with_other_contents(self):
        changed = bytearray(self.data)
        changed[CHUNK + 5] ^= 0x5A
        self.archive.write_bytes(changed)
        before = self.manifest.read_bytes()
        result = self.run_tool(self.archive)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("SHA-256", result.stderr)
        self.assertEqual(self.manifest.read_bytes(), before)

    def test_refuses_a_file_of_another_size(self):
        self.archive.write_bytes(self.data[:-1])
        before = self.manifest.read_bytes()
        result = self.run_tool(self.archive)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("bytes", result.stderr)
        self.assertEqual(self.manifest.read_bytes(), before)


if __name__ == "__main__":
    unittest.main()
