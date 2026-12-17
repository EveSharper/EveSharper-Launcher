"""Fill the pinned per-chunk SHA-256 list in App/client-archive.json from a verified copy of the EVE client archive.

The launcher checks each chunk of the client archive against this list as it downloads, so a chunk a source sends
damaged is found at once and only that chunk is downloaded again. The archive is refused, and nothing is written,
unless its size and SHA-256 are the pinned ones.

    python tools/client-chunks.py "<verified EVE Online - 3724492.zip>"
"""
import argparse
import hashlib
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
READ = 8 << 20


def chunk_hashes(archive, pinned):
    size = archive.stat().st_size
    if size != pinned["bytes"]:
        raise SystemExit(f"{archive} has {size} bytes; the pinned {pinned['name']} has {pinned['bytes']}. Nothing was written.")
    chunk_bytes = pinned["chunkBytes"]
    whole = hashlib.sha256()
    chunks = []
    with archive.open("rb") as file:
        for start in range(0, size, chunk_bytes):
            chunk = hashlib.sha256()
            left = min(chunk_bytes, size - start)
            while left:
                block = file.read(min(READ, left))
                if not block:
                    raise SystemExit(f"{archive} ended early. Nothing was written.")
                whole.update(block)
                chunk.update(block)
                left -= len(block)
            chunks.append(chunk.hexdigest().upper())
            print(f"Chunk {len(chunks)} of {(size + chunk_bytes - 1) // chunk_bytes}", file=sys.stderr)
    if whole.hexdigest().upper() != pinned["sha256"].upper():
        raise SystemExit(f"{archive} has SHA-256 {whole.hexdigest().upper()}; the pinned {pinned['name']} has {pinned['sha256'].upper()}. Nothing was written.")
    return chunks


def main():
    cli = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    cli.add_argument("archive", type=Path, help="a copy of the client archive, checked against the pinned size and SHA-256")
    cli.add_argument("--manifest", type=Path, default=ROOT / "App/client-archive.json", help=argparse.SUPPRESS)
    options = cli.parse_args()
    pinned = json.loads(options.manifest.read_text(encoding="utf-8"))
    pinned["chunks"] = chunk_hashes(options.archive, pinned)
    options.manifest.write_text(json.dumps(pinned, indent=2) + "\n", encoding="utf-8", newline="\n")
    print(f"Wrote {len(pinned['chunks'])} chunk checksums to {options.manifest}")


if __name__ == "__main__":
    main()
