#!/usr/bin/env python3
"""Cross-check avro_dump.py against fastavro on every blob of a fetch_capture.py folder.

Usage: python cross_check.py FOLDER

Every blob listed in FOLDER/list.json is checked; a listed blob that is missing or cannot be
read counts as a mismatch.
Compares, record by record: SequenceNumber, Offset, EnqueuedTimeUtc, SystemProperties and
Properties (values with the union branch dropped), and Body. Prints PASS or FAIL and exits 1 on
FAIL, including when the folder holds no blobs.

avro_dump wraps each union value as {"__branch": ..., "v": ...}. The wrapper is removed by walking
the file's own schema, so only values at union positions are unwrapped: a map that happens to
hold a key named "__branch" is compared as it is.
"""

import json
import pathlib
import sys

import fastavro

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402


def plain(v, schema, names):
    """v as decoded by avro_dump under schema, with the union wrappers removed."""
    if isinstance(schema, str):
        return plain(v, names[schema], names) if schema in names else v
    if isinstance(schema, list):
        tags = [b if isinstance(b, str) else b.get("type") for b in schema]
        if tags.count(v["__branch"]) != 1:
            raise ValueError(f"union branch {v['__branch']!r} not found once in {tags}")
        return plain(v["v"], schema[tags.index(v["__branch"])], names)
    t = schema["type"]
    if t == "record":
        names[schema["name"]] = schema
        return {f["name"]: plain(v[f["name"]], f["type"], names) for f in schema["fields"]}
    if t == "map":
        return {k: plain(x, schema["values"], names) for k, x in v.items()}
    if t == "array":
        return [plain(x, schema["items"], names) for x in v]
    if t in ("enum", "fixed"):
        return v
    return plain(v, t, names)


def main():
    print("fastavro", fastavro.__version__)
    folder = pathlib.Path(sys.argv[1])
    files = sorted(b["name"] for b in json.loads((folder / "list.json").read_text()))
    recs_total = mismatches = 0
    for name in files:
        try:
            p = avro_dump.blob_path(folder / "blobs", name)
            schema, _, _, mine = avro_dump.read_file(p.read_bytes())
            with p.open("rb") as f:
                theirs = list(fastavro.reader(f))
        except Exception as e:  # a listed blob that is missing, unreadable or outside blobs/ fails the check
            print("UNREADABLE", name, f"{type(e).__name__}: {str(e)[:120]}")
            mismatches += 1
            continue
        if len(mine) != len(theirs):
            print("COUNT", name, len(mine), len(theirs))
            mismatches += 1
            continue
        for a, b in zip(mine, theirs):
            recs_total += 1
            a = plain(a, schema, {})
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
