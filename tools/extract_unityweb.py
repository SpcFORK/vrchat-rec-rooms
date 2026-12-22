#!/usr/bin/env python3
"""Extract the inner files of a Unity WebGL `data.unityweb` container.

The archived Rec Room build in `bins/` reassembles (see tools/README.md) into
`public.data.unityweb`, a gzip-compressed UnityWebData1.0 container:

    UnityWebData1.0\\0 | uint32 header_size | entries...
    entry = uint32 data_offset | uint32 data_length | uint32 path_length | path

This script decompresses (gzip detected by magic bytes) and writes every inner
file (data.unity3d bundle, global-metadata.dat, .resource files, ...) to an
output directory, preserving paths.

Usage:
    python tools/extract_unityweb.py public.data.unityweb OUT_DIR
"""
from __future__ import annotations

import argparse
import gzip
import io
import struct
import sys
from pathlib import Path

MAGIC = b"UnityWebData1.0\x00"


def read_container(stream: io.BufferedReader) -> list[tuple[str, int, int]]:
    """Return [(path, offset, length), ...] from a UnityWebData1.0 stream."""
    header = stream.read(16)
    if header != MAGIC:
        raise SystemExit(f"not a UnityWebData1.0 container (magic={header!r})")
    (header_size,) = struct.unpack("<I", stream.read(4))
    entries: list[tuple[str, int, int]] = []
    pos = 20
    while pos < header_size:
        offset, length, path_len = struct.unpack("<III", stream.read(12))
        pos += 12
        path = stream.read(path_len).decode("utf-8")
        pos += path_len
        entries.append((path, offset, length))
    return entries


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("container", type=Path, help="public.data.unityweb (gzip or raw)")
    ap.add_argument("out_dir", type=Path, help="output directory")
    args = ap.parse_args()

    with open(args.container, "rb") as f:
        magic = f.read(2)
        f.seek(0)
        stream: io.BufferedReader = f
        gz = None
        if magic == b"\x1f\x8b":
            gz = gzip.GzipFile(fileobj=f)
            stream = gz  # type: ignore[assignment]
        entries = read_container(stream)  # type: ignore[arg-type]

        total = 0
        for path, offset, length in entries:
            dest = args.out_dir / path
            dest.parent.mkdir(parents=True, exist_ok=True)
            # inner data starts right after the header in the *uncompressed* stream
            stream.seek(offset)  # type: ignore[attr-defined]
            remaining = length
            with open(dest, "wb") as out:
                while remaining:
                    chunk = stream.read(min(1 << 20, remaining))  # type: ignore[attr-defined]
                    if not chunk:
                        raise SystemExit(f"short read extracting {path}")
                    out.write(chunk)
                    remaining -= len(chunk)
            total += length
            print(f"{length:>12}  {path}")
        if gz:
            gz.close()
    print(f"extracted {len(entries)} files, {total} bytes -> {args.out_dir}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
