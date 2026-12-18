#!/usr/bin/env python3
"""Spike A probe: message sections. SENDS events.

Usage: python probe_header.py   (settings: see spike_env.py)

To quiet partition 0: the AMQP header (durable, priority, time to live), a footer, delivery
annotations, message annotations with non-string values, and the remaining properties-section
fields. spruit-probe names each event.
"""

import datetime
import pathlib
import sys

from azure.eventhub import EventData, EventHubProducerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

now = datetime.datetime.now(datetime.timezone.utc)
RUN = now.isoformat()
print("now", RUN)
cred = credential()


def ev(name):
    e = EventData(f'{{"probe": "{name}"}}'.encode())
    e.properties = {"spruit-probe": name, "spruit-run": RUN}
    return e, e.raw_amqp_message


cases = []
e, m = ev("header")
m.header.durable = True
m.header.priority = 7
m.header.time_to_live = 3_600_000
cases.append(("header", e))
e, m = ev("footer")
m.footer = {"x-opt-spruit-footer": "foot-1"}
cases.append(("footer", e))
e, m = ev("delivery-annotations")
m.delivery_annotations = {"x-opt-spruit-delivery": "deliv-1"}
cases.append(("delivery-annotations", e))
e, m = ev("annotation-types")
m.annotations = {
    "x-opt-spruit-int": 42,
    "x-opt-spruit-bool": True,
    "x-opt-spruit-time": now,
    "x-opt-spruit-bytes": b"\x01\x02",
}
cases.append(("annotation-types", e))
e, m = ev("properties-rest")
m.properties.to = "to-here"
m.properties.content_encoding = "gzip"
m.properties.absolute_expiry_time = int(now.timestamp() * 1000) + 86_400_000
m.properties.group_id = "group-1"
m.properties.group_sequence = 3
m.properties.reply_to_group_id = "rgroup-1"
cases.append(("properties-rest", e))

sent, failed = [], []
with EventHubProducerClient(fqns(), "quiet", cred) as c:
    for name, e in cases:
        try:
            b = c.create_batch(partition_id="0")
            b.add(e)
            c.send_batch(b)
            sent.append(name)
        except Exception as ex:  # report and go on
            failed.append((name, f"{type(ex).__name__}: {str(ex)[:160]}"))
print("sent to quiet p0:", sent)
print("failed:", failed)
