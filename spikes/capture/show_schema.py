#!/usr/bin/env python3
"""Print the distinct writer schemas found in a fetch_capture.py folder, with a count of files.

Usage: python show_schema.py FOLDER

Takes the blobs from FOLDER/list.json, checks each file's container magic, and decodes only its
header (the metadata map holding avro.schema) and sync marker, never the blocks. It reads a prefix
of the file to do so: the first 4,096 bytes, then four times as much until the header decodes, so
for a small file the prefix can hold record blocks, or the whole file. Groups the files by
schema, so a change of schema anywhere in the folder shows as a second entry. A listed blob that is
missing, is not an Avro container, or has an unreadable header is printed and makes the run exit 1.
"""

import collections
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402

FIRST_READ = 4096


def header(path):
    """The metadata map of the Avro container at PATH, decoded from the shortest prefix tried
    (4,096 bytes, then four times as much) that holds the whole header."""
    with open(path, "rb") as f:
        if f.read(4) != b"Obj\x01":
            raise ValueError("not an Avro object container")
        size = FIRST_READ
        while True:
            f.seek(0)
            data = f.read(size)
            r = avro_dump.Reader(data)
            r.read(4)
            try:
                meta = avro_dump.decode(r, {"type": "map", "values": "bytes"}, {})
                r.read(16)  # the sync marker ends the header
                return meta
            except ValueError:
                if len(data) < size or size > avro_dump.MAX_LEN:
                    raise  # the whole file, or the size limit, is read and the header is still incomplete
                size *= 4


folder = pathlib.Path(sys.argv[1])
seen = collections.Counter()
failed = 0
for name in sorted(b["name"] for b in json.loads((folder / "list.json").read_text())):
    try:
        meta = header(avro_dump.blob_path(folder / "blobs", name))
        seen[json.dumps(json.loads(meta["avro.schema"]), sort_keys=True)] += 1
    except Exception as e:  # report every bad blob, then fail the run
        failed += 1
        print("UNREADABLE", name, f"{type(e).__name__}: {str(e)[:120]}")
for schema, n in seen.items():
    print(n, "files:")
    print(json.dumps(json.loads(schema), indent=1))
sys.exit(1 if failed else 0)
