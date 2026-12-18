#!/usr/bin/env python3
"""Show how Capture stored every probe event in a fetch_capture.py folder.

Usage: python probe_results.py FOLDER

For every captured event on quiet partition 0 that carries a spruit-probe property (sent by
live/probe_once.py, live/probe_header.py or dotnet-probe/probe.cs): its other Properties and its
SystemProperties, each value shown with its Avro union branch.
"""

import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402


def show(v):
    # Map values sit at a union position, so avro_dump always wraps them.
    if isinstance(v, dict) and "__branch" in v:
        inner = v["v"]
        return f"{v['__branch']}:{inner.hex() if isinstance(inner, bytes) else repr(inner)}"
    return repr(v)


folder = pathlib.Path(sys.argv[1])
found = 0
for p in sorted((folder / "blobs").glob("*/quiet/0/**/*.avro")):
    _, _, _, recs = avro_dump.read_file(p.read_bytes())
    for rec in recs:
        props = rec.get("Properties") or {}
        if "spruit-probe" not in props:
            continue
        found += 1
        name = props["spruit-probe"]["v"] if isinstance(props["spruit-probe"], dict) else props["spruit-probe"]
        rest = {k: show(v) for k, v in props.items() if k not in ("spruit-probe", "spruit-run")}
        sysp = {k: show(v) for k, v in (rec.get("SystemProperties") or {}).items()}
        print(f"{name:24} props={rest}")
        print(f"{'':24} sys={sysp}")
print("probe events found:", found)
