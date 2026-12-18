#!/usr/bin/env python3
"""Follow-up on capture_findings.py. Usage: capture_boundary.py FOLDER
1. Compare EnqueuedTimeUtc (string) with SystemProperties x-opt-enqueued-time (long) per event.
2. For events whose whole-second time equals or passes name+300 s, show the precise time and how
   far it lies past name+300 s. This is a fixed-window check: it does not look up the next blob's
   name. capture_findings.py prints how many steps between consecutive names are not 300 s, with
   the first six as a sample.
3. Show how each producer body kind (spruit-seq % 10: 7 AMQP value, 8 AMQP sequence, 9 empty on
   spikes) was stored."""

import collections
import datetime
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402

folder = pathlib.Path(sys.argv[1])
report = json.loads((folder / "report.json").read_text())
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc)
diffs = collections.Counter()
boundary = []
kinds = {}
ms_inside = ms_before = ms_after = 0
for r in report:
    name_t = datetime.datetime.fromisoformat(r["name_time"].replace("Z", "+00:00"))
    _, _, _, recs = avro_dump.read_file(avro_dump.blob_path(folder / "blobs", r["name"]).read_bytes())
    for rec in recs:
        s = avro_dump.parse_time(rec["EnqueuedTimeUtc"])
        x = (rec["SystemProperties"] or {}).get("x-opt-enqueued-time")
        xv = x["v"] if isinstance(x, dict) else x
        precise = EPOCH + datetime.timedelta(milliseconds=xv) if xv is not None else None
        if precise:
            diffs[round((precise - s).total_seconds(), 3) >= 0 and (precise - s).total_seconds() < 1] += 1
            d = (precise - name_t).total_seconds()
            if d < 0:
                ms_before += 1
            elif d >= 300:
                ms_after += 1
            else:
                ms_inside += 1
        if s >= name_t + datetime.timedelta(seconds=300):
            boundary.append(
                (
                    r["name"].split("/", 1)[1],
                    rec["EnqueuedTimeUtc"],
                    precise.isoformat(timespec="milliseconds") if precise else None,
                )
            )
        props = rec.get("Properties") or {}
        sq = props.get("spruit-seq")
        sq = sq["v"] if isinstance(sq, dict) else sq
        if sq is None:
            continue
        hub = r["hub"]
        kind = {7: "amqp value", 8: "amqp sequence", 9: "empty" if hub == "spikes" else "data"}.get(sq % 10, "data")
        if hub == "spikes" and sq % 1000 == 999:
            kind = "large"
        body = rec["Body"]["v"] if isinstance(rec["Body"], dict) else rec["Body"]
        key = (hub, kind)
        if key not in kinds:
            kinds[key] = (
                len(body) if body is not None else None,
                body[:48].hex() if isinstance(body, bytes) else None,
                sorted((rec["SystemProperties"] or {}).keys()),
            )
print("x-opt-enqueued-time is the string's second plus a sub-second part (0 <= d < 1 s):", dict(diffs))
print(f"by x-opt-enqueued-time: inside [name, name+300 s) {ms_inside}, before {ms_before}, after {ms_after}")
print(f"events whose whole-second string equals or passes name+300 s: {len(boundary)}")
late = [
    (
        datetime.datetime.fromisoformat(p)
        - datetime.datetime.fromisoformat("{}-{}-{}T{}:{}:{}+00:00".format(*n.split("/")[2:7], n.split("/")[7][:2]))
    ).total_seconds()
    - 300
    for n, _, p in boundary
    if p
]
if late:
    print(f"their delay past name+300 s: min {min(late):.3f} s, max {max(late):.3f} s")
else:
    print("their delay past name+300 s: none")
for b in boundary[:6]:
    print("  ", b)
for (hub, kind), (n, hexs, sysk) in sorted(kinds.items()):
    print(f"{hub:6} {kind:13} body bytes {n}: {hexs} | sys props {sysk}")
