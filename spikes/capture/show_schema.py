#!/usr/bin/env python3
"""Print the distinct writer schemas found in a fetch_capture.py folder, with a count of files.

Usage: python show_schema.py FOLDER

Reads only each blob's header (the avro.schema metadata) and groups the files by schema, so a
change of schema anywhere in the folder shows as a second entry.
"""

import collections
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402

seen = collections.Counter()
for p in sorted((pathlib.Path(sys.argv[1]) / "blobs").rglob("*.avro")):
    r = avro_dump.Reader(p.read_bytes())
    r.read(4)
    meta = avro_dump.decode(r, {"type": "map", "values": "bytes"}, {})
    seen[json.dumps(json.loads(meta["avro.schema"]), sort_keys=True)] += 1
for schema, n in seen.items():
    print(n, "files:")
    print(json.dumps(json.loads(schema), indent=1))
