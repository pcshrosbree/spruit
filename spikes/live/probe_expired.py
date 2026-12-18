#!/usr/bin/env python3
"""Spike C: what the hub returns for a start position it no longer keeps. Read-only.

Usage: python probe_expired.py POSITIONS.json   (settings: see spike_env.py)

seam partition 0, consumer group $Default. POSITIONS.json comes from seam_positions.py and maps
each sequence number Capture holds to [offset, enqueued milliseconds]. For each case (by sequence
number, offset and enqueued time; expired and retained; inclusive and exclusive), receive and
report the first event (sequence number, offset, enqueued time) or the error.
"""

import datetime
import json
import pathlib
import sys
import threading

from azure.eventhub import EventHubConsumerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

POS = {int(k): v for k, v in json.loads(pathlib.Path(sys.argv[1]).read_text()).items()}
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc)
FQ = fqns()
CRED = credential()


def ms_to_dt(ms):
    return EPOCH + datetime.timedelta(milliseconds=ms)


def first_event(start, inclusive):
    result = {}
    done = threading.Event()

    def on_event(pc, ev):
        if ev is not None and not done.is_set():
            result["r"] = (
                "event",
                ev.sequence_number,
                ev.offset,
                ev.enqueued_time.isoformat(timespec="milliseconds"),
            )
            done.set()

    def on_error(pc, err):
        if not done.is_set():
            result["r"] = ("error", type(err).__name__, str(err)[:200])
            done.set()

    client = EventHubConsumerClient(
        fully_qualified_namespace=FQ, eventhub_name="seam", consumer_group="$Default", credential=CRED
    )
    t = threading.Thread(
        target=client.receive,
        kwargs=dict(
            on_event=on_event,
            on_error=on_error,
            partition_id="0",
            starting_position=start,
            starting_position_inclusive=inclusive,
            max_wait_time=15,
        ),
        daemon=True,
    )
    t.start()
    done.wait(40)
    client.close()
    t.join(20)
    return result.get("r", ("timeout",))


c = EventHubConsumerClient(
    fully_qualified_namespace=FQ, eventhub_name="seam", consumer_group="$Default", credential=CRED
)
props = c.get_partition_properties("0")
c.close()
b = props["beginning_sequence_number"]
print(
    "now",
    datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds"),
    "| beginning",
    b,
    "| last",
    props["last_enqueued_sequence_number"],
    flush=True,
)
old = b - 10
if old not in POS or b not in POS:
    raise SystemExit(f"positions not in the Capture table: {old} {b}")
cases = [
    ("seq expired (B-10), inclusive", old, True),
    ("seq 0 (long expired), inclusive", 0, True),
    ("seq B, inclusive", b, True),
    ("seq B, exclusive", b, False),
    ("offset of B-10 (expired), inclusive", POS[old][0], True),
    ("offset of B, inclusive", POS[b][0], True),
    ("enqueued time of B-10 (expired), inclusive", ms_to_dt(POS[old][1]), True),
    ("enqueued time of B, inclusive", ms_to_dt(POS[b][1]), True),
]
for name, start, inc in cases:
    r = first_event(start, inc)
    print(f"{name:45} start={start!s:32} -> {r}", flush=True)
