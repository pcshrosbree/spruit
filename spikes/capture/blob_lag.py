#!/usr/bin/env python3
"""How long after an event is enqueued is the Capture blob holding it created?
For every event: blob creation time minus the event's enqueued time (ms precision); when a
reader can first list or read the blob is not measured. Prints the
distribution per hub: minimum, median (the mean of the two middle values when the count is even),
90th and 99th percentiles (nearest rank: the value at rank ceil(p * n / 100) of n sorted values),
and maximum. Usage: blob_lag.py FOLDER"""

import collections
import datetime
import json
import pathlib
import statistics
import sys

sys.path.insert(0, str(pathlib.Path(__file__).parent))
import avro_dump  # noqa: E402

folder = pathlib.Path(sys.argv[1])
listing = {b["name"]: b for b in json.loads((folder / "list.json").read_text())}
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc)
lags = collections.defaultdict(list)
for name, meta in listing.items():
    created = datetime.datetime.fromisoformat(meta["created"].replace("Z", "+00:00"))
    _, _, _, recs = avro_dump.read_file(avro_dump.blob_path(folder / "blobs", name).read_bytes())
    hub = name.split("/")[1]
    for r in recs:
        x = r["SystemProperties"]["x-opt-enqueued-time"]
        t = EPOCH + datetime.timedelta(milliseconds=x["v"] if isinstance(x, dict) else x)
        lags[hub].append((created - t).total_seconds())


def pct(v, p):
    """Nearest rank: the value at 1-based rank ceil(p * n / 100), in integer arithmetic."""
    v = sorted(v)
    return v[max(-(-p * len(v) // 100) - 1, 0)]


for hub, v in sorted(lags.items()):
    print(
        f"{hub:6} events {len(v):6}  min {min(v):6.1f} s  median {statistics.median(v):6.1f}  p90 {pct(v, 90):6.1f}  "
        f"p99 {pct(v, 99):6.1f}  max {max(v):6.1f} s"
    )
