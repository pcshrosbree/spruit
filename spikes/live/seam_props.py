#!/usr/bin/env python3
"""Spike C: one line per partition of a hub: the time now, then the beginning and last sequence
numbers. Read-only.

Usage: python seam_props.py [HUB]   (default seam; settings: see spike_env.py)

Run every 10 minutes, the lines show when the hub drops events whose retention has passed.
"""

import datetime
import pathlib
import sys

from azure.eventhub import EventHubProducerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

hub = sys.argv[1] if len(sys.argv) > 1 else "seam"
with EventHubProducerClient(fqns(), hub, credential()) as c:
    for pid in c.get_partition_ids():
        p = c.get_partition_properties(pid)
        now = datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")
        print(
            f"{now} {hub} p{pid} beginning_seq={p['beginning_sequence_number']} "
            f"last_seq={p['last_enqueued_sequence_number']}",
            flush=True,
        )
