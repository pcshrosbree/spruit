#!/usr/bin/env python3
"""Checks on an avro_dump.py report.json, with full precision from the blobs themselves.
Usage: capture_findings.py FOLDER. Prints each finding with its count of supporting blobs."""

import collections
import datetime
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402

folder = pathlib.Path(sys.argv[1])
report = json.loads((folder / "report.json").read_text())
UTC = datetime.timezone.utc


def ts(s):
    return datetime.datetime.fromisoformat(s.replace("Z", "+00:00"))


rows = [r for r in report if "error" not in r]
print(f"blobs {len(report)}, decoded {len(rows)}, errors {len(report) - len(rows)}")
print("codecs", collections.Counter(r["codec"] for r in rows), "| fields", rows[0]["fields"])
raw_formats = collections.Counter()
inside, before, after_end, lag = 0, [], [], []
by_part = collections.defaultdict(list)
for r in rows:
    name_t = ts(r["name_time"])
    lag.append((ts(r["created"]) - name_t).total_seconds())
    _, _, _, recs = avro_dump.read_file(avro_dump.blob_path(folder / "blobs", r["name"]).read_bytes())
    for rec in recs:
        raw = rec["EnqueuedTimeUtc"]
        raw_formats["has AM/PM" if raw.endswith("M") else "other"] += 1
        t = avro_dump.parse_time(raw)
        if t < name_t:
            before.append((r["name"], raw))
        elif t >= name_t + datetime.timedelta(seconds=300):
            after_end.append((r["name"], raw))
        else:
            inside += 1
    by_part[(r["hub"], r["partition"])].append(
        (name_t, r, [x["SequenceNumber"] for x in recs], [x["Offset"] for x in recs])
    )
print("EnqueuedTimeUtc raw formats:", dict(raw_formats), "| sample:", rows[0].get("enq_raw_first"))
print(
    f"events inside [name, name+300 s): {inside}; before name: {len(before)}; at or after name+300 s: {len(after_end)}"
)
for x in (before + after_end)[:5]:
    print("   outside:", x)
print(f"created - name: min {min(lag):.0f} s, max {max(lag):.0f} s")
overl = gaps = adj = 0
names_gap = []
for key, items in sorted(by_part.items()):
    items.sort(key=lambda x: x[0])
    # Name spacing over every blob, empty ones included.
    for (t0, r0, _, _), (t1, r1, _, _) in zip(items, items[1:]):
        if (t1 - t0).total_seconds() != 300:
            names_gap.append((key, r0["name_time"], r1["name_time"]))
    # Sequence continuity over the non-empty blobs, so an empty window between two is skipped over.
    full = [x for x in items if x[2]]
    for (_, _, s0, _), (_, _, s1, _) in zip(full, full[1:]):
        adj += 1
        if min(s1) <= max(s0):
            overl += 1
        elif min(s1) != max(s0) + 1:
            gaps += 1
print(f"consecutive non-empty blob pairs {adj}: sequence overlap {overl}, sequence gap {gaps}")
print(f"name steps other than 300 s: {len(names_gap)}; the first {min(6, len(names_gap))} as a sample: {names_gap[:6]}")
seq_holes = 0
for key, items in by_part.items():
    for _, _, s, _ in items:
        seq_holes += sum(1 for a, b in zip(s, s[1:]) if b != a + 1)
print("sequence holes inside blobs:", seq_holes)
offs = [o for items in by_part.values() for _, _, _, os_ in items for o in os_]
print("Offset: type", collections.Counter(type(o).__name__ for o in offs), "| samples", offs[:3], offs[-1:])
empties = [r for r in rows if r["records"] == 0]
print("empty blobs:", [(r["name"], r["size"], r["blocks"]) for r in empties])
types = collections.defaultdict(set)
stypes = collections.defaultdict(set)
for r in rows:
    for k, v in (r.get("prop_types") or {}).items():
        types[k] |= set(v)
    for k, v in (r.get("sys_types") or {}).items():
        stypes[k] |= set(v)
print("Properties map value types:", {k: sorted(v) for k, v in sorted(types.items())})
print("SystemProperties value types:", {k: sorted(v) for k, v in sorted(stypes.items())})
samp = {}
for r in rows:
    for k, v in (r.get("prop_samples") or {}).items():
        samp.setdefault(k, v)
print("property samples:", samp)
bodies = collections.Counter()
for r in rows:
    bodies.update((r.get("bodies") or {}).keys())
print("body shapes (blobs containing each):", dict(bodies))
