#!/usr/bin/env python3
"""From a fetch_capture.py folder, write the positions table probe_expired.py reads.

Usage: python seam_positions.py CAPTURE-FOLDER OUT.json

For seam partition 0: every captured sequence number mapped to [offset, enqueued milliseconds].
"""

import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent.parent / "capture"))
import avro_dump  # noqa: E402

folder, out = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
pos = {}
for p in sorted((folder / "blobs").glob("*/seam/0/**/*.avro")):
    _, _, _, recs = avro_dump.read_file(p.read_bytes())
    for r in recs:
        x = r["SystemProperties"]["x-opt-enqueued-time"]
        pos[r["SequenceNumber"]] = [r["Offset"], x["v"] if isinstance(x, dict) else x]
out.write_text(json.dumps(pos))
print(f"{len(pos)} positions, seq {min(pos)}..{max(pos)} -> {out}")
