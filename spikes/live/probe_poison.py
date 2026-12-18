#!/usr/bin/env python3
"""Spike A: does azure-eventhub stall on one event? Read-only.

Usage: python probe_poison.py SEQ [SEQ...]   (settings: see spike_env.py)

For each start (quiet partition 0, inclusive sequence number), receive for 30 s and report the
sequence numbers delivered, errors surfaced to on_error, and how many times the receiving link
attached (counted from the SDK's own log records). Give the suspect event's sequence number and
its neighbours.

What the spike saw with azure-eventhub 5.15.1 on quiet partition 0: an event it cannot decode makes
the consumer reconnect again and again, re-deliver the event before it, never deliver that event,
and report nothing to on_error; a start at that event delivers nothing. That happened for the
decimal128 property the Python SDK sent and for the char property the .NET SDK sent; the decimal128
the .NET SDK sent (12.5) decoded. Upstream: Azure/azure-sdk-for-python#50470, with a fix proposed
in #50471.

The delivered list shows the first 20 callbacks only, but the read and the attach count run for the
whole 30 s, so a start well before a later undecodable event also counts the reconnects at that
event. A clean 30 s read attached 7 times.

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


def run(start):
    h = Count()
    root = logging.getLogger("azure.eventhub")
    root.setLevel(logging.INFO)
    root.addHandler(h)
    seqs, errs = [], []
    client = EventHubConsumerClient(
        fully_qualified_namespace=FQ, eventhub_name="quiet", consumer_group="$Default", credential=CRED
    )
    t = threading.Thread(
        target=client.receive,
        daemon=True,
        kwargs=dict(
            on_event=lambda pc, ev: ev is not None and len(seqs) < 20 and seqs.append(ev.sequence_number),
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
    uniq = sorted(set(seqs))
    print(
        f"start {start}: delivered {uniq[:12]}{' ...' if len(uniq) > 12 else ''} "
        f"(callbacks {len(seqs)}); link attached {h.attached} times; on_error {errs[:2]}; "
        f"warnings {h.other[:2]}",
        flush=True,
    )


for s in sys.argv[1:]:
    run(int(s))
