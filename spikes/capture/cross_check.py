#!/usr/bin/env python3
"""Cross-check avro_dump.py against fastavro on every blob of a fetch_capture.py folder.

Usage: python cross_check.py FOLDER

Every blob listed in FOLDER/list.json is checked; a listed blob that is missing or cannot be
read counts as a mismatch.
Compares, record by record: SequenceNumber, Offset, EnqueuedTimeUtc, SystemProperties and
Properties (values with the union branch dropped), and Body. Prints PASS or FAIL and exits 1 on
FAIL, including when the folder holds no blobs.
"""

import json
import pathlib
import sys

import fastavro

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402


def plain(v):
    if isinstance(v, dict) and "__branch" in v:
        return plain(v["v"])
    if isinstance(v, dict):
        return {k: plain(x) for k, x in v.items()}
    if isinstance(v, list):
        return [plain(x) for x in v]
    return v


def main():
    print("fastavro", fastavro.__version__)
    folder = pathlib.Path(sys.argv[1])
    files = sorted(b["name"] for b in json.loads((folder / "list.json").read_text()))
    recs_total = mismatches = 0
    for name in files:
        p = folder / "blobs" / name
        try:
            _, _, _, mine = avro_dump.read_file(p.read_bytes())
            with p.open("rb") as f:
                theirs = list(fastavro.reader(f))
        except Exception as e:  # a listed blob that is missing or cannot be read fails the check
            print("UNREADABLE", name, f"{type(e).__name__}: {str(e)[:120]}")
            mismatches += 1
            continue
        if len(mine) != len(theirs):
            print("COUNT", name, len(mine), len(theirs))
            mismatches += 1
            continue
        for a, b in zip(mine, theirs):
            recs_total += 1
            a = plain(a)
            for k in ("SequenceNumber", "Offset", "EnqueuedTimeUtc", "SystemProperties", "Properties", "Body"):
                if a.get(k) != b.get(k):
                    mismatches += 1
                    if mismatches <= 5:
                        print("DIFF", name, k, repr(a.get(k))[:120], repr(b.get(k))[:120])
    print(f"files {len(files)}, records {recs_total}, mismatches {mismatches}")
    ok = mismatches == 0 and bool(files)
    print("cross-check:", "PASS" if ok else "FAIL")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
