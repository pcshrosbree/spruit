#!/usr/bin/env python3
"""Spike A: does azure-eventhub stall on one event? Read-only.

Usage: python probe_poison.py SEQ [SEQ...]   (settings: see spike_env.py)

For each start (quiet partition 0, inclusive sequence number), receive for 30 s and report how
many events were delivered, the highest and the last sequence number delivered, a sample of the
distinct sequence numbers, errors surfaced to on_error, and how many AMQP links the SDK logged as
attached. That count covers every link the client opens, including the ones that carry the
token, not only the receiving link; a clean 30 s read logged 7.

What the spike saw with azure-eventhub 5.15.1 on quiet partition 0, at 109 (a Python-sent
decimal128 property) and at 1950 (a .NET-sent AMQP char property) alike: a read started before
the event delivered the event just before it over and over and nothing after it; a start at the
event delivered nothing; a start just after it read normally. Each stalled read logged 85 to 88
link attachments in 30 s, and nothing reached on_error in any run. The .NET-sent decimal128
(1949, 12.5) decoded. Upstream: Azure/azure-sdk-for-python#50470, with a fix proposed in
Azure/azure-sdk-for-python#50471.

A start well before an undecodable event reads up to it within the 30 s, so its counts include
the stall there: a start at 110 stalled at 1950. The highest sequence number shows where a read
stopped.
"""

import logging
import pathlib
import sys
import threading

from azure.eventhub import EventHubConsumerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

FQ = fqns()
CRED = credential()
SAMPLE = 12


class Count(logging.Handler):
    def __init__(self):
        super().__init__()
        self.attached = 0
        self.other = []

    def emit(self, rec):
        msg = rec.getMessage()
        if rec.name.endswith("_pyamqp.link") and "-> <LinkState.ATTACHED" in msg:
            self.attached += 1
        if rec.levelno >= logging.WARNING and len(self.other) < 5:
            self.other.append(f"{rec.name} {rec.levelname} {msg[:200]}")


class Deliveries:
    def __init__(self):
        self.count = 0
        self.highest = None
        self.last = None
        self.distinct = set()

    def add(self, pc, ev):
        if ev is None:
            return
        seq = ev.sequence_number
        self.count += 1
        self.last = seq
        self.highest = seq if self.highest is None else max(self.highest, seq)
        if len(self.distinct) < SAMPLE:
            self.distinct.add(seq)


def run(start):
    h = Count()
    root = logging.getLogger("azure.eventhub")
    root.setLevel(logging.INFO)
    root.addHandler(h)
    got, errs = Deliveries(), []
    client = EventHubConsumerClient(
        fully_qualified_namespace=FQ, eventhub_name="quiet", consumer_group="$Default", credential=CRED
    )
    t = threading.Thread(
        target=client.receive,
        daemon=True,
        kwargs=dict(
            on_event=got.add,
            on_error=lambda pc, e: errs.append(f"{type(e).__name__}: {str(e)[:200]}"),
            partition_id="0",
            starting_position=start,
            starting_position_inclusive=True,
        ),
    )
    t.start()
    threading.Event().wait(30)
    client.close()
    t.join(20)
    root.removeHandler(h)
    print(
        f"start {start}: delivered {got.count} events, highest {got.highest}, last {got.last}; "
        f"first {SAMPLE} distinct {sorted(got.distinct)}; links attached {h.attached}; "
        f"on_error {errs[:2]}; warnings {h.other[:2]}",
        flush=True,
    )


for s in sys.argv[1:]:
    run(int(s))
