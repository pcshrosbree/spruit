#!/usr/bin/env python3
"""Spike C: time from starting a receiver to its first event. Read-only.

Usage: python probe_open.py   (settings: see spike_env.py)

At a retained position (the partition's beginning, inclusive): five fresh clients each on seam
partition 0 and spikes partition 0. Each run is timed from just before a new client starts
receiving to its first event: the connection, the authorisation exchange, opening the link and the
first transfer. All runs share one credential, already used by an untimed partition-properties
request before the first run; whether a run fetches a new token is not measured.
"""

import pathlib
import statistics
import sys
import threading
import time

from azure.eventhub import EventHubConsumerClient, EventHubProducerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

FQ = fqns()
CRED = credential()


def once(hub, start):
    first = threading.Event()
    t0 = time.monotonic()
    out = {}

    def on_event(pc, ev):
        if ev is not None and not first.is_set():
            out["t"] = time.monotonic() - t0
            out["seq"] = ev.sequence_number
            first.set()

    client = EventHubConsumerClient(
        fully_qualified_namespace=FQ, eventhub_name=hub, consumer_group="$Default", credential=CRED
    )
    th = threading.Thread(
        target=client.receive,
        daemon=True,
        kwargs=dict(on_event=on_event, partition_id="0", starting_position=start, starting_position_inclusive=True),
    )
    th.start()
    first.wait(60)
    client.close()
    th.join(20)
    return out


for hub in ("seam", "spikes"):
    with EventHubProducerClient(FQ, hub, CRED) as p:
        b = p.get_partition_properties("0")["beginning_sequence_number"]
    times = []
    for i in range(5):
        r = once(hub, b)
        times.append(r.get("t"))
        print(
            f"{hub} p0 run {i + 1}: first event seq {r.get('seq')} after {r['t']:.2f} s"
            if "t" in r
            else f"{hub} p0 run {i + 1}: no event in 60 s",
            flush=True,
        )
    ok = [t for t in times if t is not None]
    if ok:
        print(f"{hub}: median {statistics.median(ok):.2f} s, max {max(ok):.2f} s over {len(ok)} runs", flush=True)
