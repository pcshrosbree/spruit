#!/usr/bin/env python3
"""Spike A probe: property types. SENDS events.

Usage: python probe_once.py   (settings: see spike_env.py)

1. For every partition of seam and spikes: partition properties (beginning sequence number,
   last enqueued time), printed with the time now, for comparison with Capture's record of
   when that sequence number was enqueued.
2. A one-time batch to quiet partition 0: one event per extra property type and one event with
   the AMQP properties section and a custom message annotation set. Each event carries
   spruit-probe=<name>; a type the SDK cannot encode is printed under failed and skipped.

The decimal128 event cannot be received by azure-eventhub 5.15.1, whose consumer keeps
reconnecting instead (Azure/azure-sdk-for-python#50470); a Python reader of quiet partition 0
must start after it or stop before it (probe_live.py's SKIP-SEQ). The map event makes
Azure.Messaging.EventHubs 5.12.2 throw a SerializationException on receive
(Azure/azure-sdk-for-net#65781).
"""

import datetime
import decimal
import pathlib
import sys

from azure.eventhub import EventData, EventHubProducerClient
from azure.eventhub._pyamqp.types import TYPE, VALUE, AMQPTypes

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

now = datetime.datetime.now(datetime.timezone.utc)
print("now", now.isoformat())
cred = credential()
fq = fqns()
for hub in ("seam", "spikes"):
    with EventHubProducerClient(fq, hub, cred) as c:
        for pid in c.get_partition_ids():
            p = c.get_partition_properties(pid)
            print(
                f"{hub} p{pid} beginning_seq={p['beginning_sequence_number']} "
                f"last_seq={p['last_enqueued_sequence_number']} last_time={p['last_enqueued_time_utc']} "
                f"empty={p['is_empty']}"
            )

RUN = now.isoformat()
cases = {
    "ulong-above-signed-max": {TYPE: AMQPTypes.ulong, VALUE: (1 << 63) + 5},
    "float32": {TYPE: AMQPTypes.float, VALUE: 1.25},
    "decimal128": {TYPE: AMQPTypes.decimal128, VALUE: decimal.Decimal("12.5")},
    "symbol": {TYPE: AMQPTypes.symbol, VALUE: b"sym"},
    "null": None,
    "list": [1, "a"],
    "map": {"k": 1},
    "byte": {TYPE: AMQPTypes.byte, VALUE: -5},
    "ushort": {TYPE: AMQPTypes.ushort, VALUE: 65000},
    "uint": {TYPE: AMQPTypes.uint, VALUE: 4_000_000_000},
}
sent, failed = [], []
with EventHubProducerClient(fq, "quiet", cred) as c:
    for name, value in cases.items():
        e = EventData(f'{{"probe": "{name}"}}'.encode())
        e.properties = {"spruit-probe": name, "spruit-run": RUN, "p-value": value}
        try:
            b = c.create_batch(partition_id="0")
            b.add(e)
            c.send_batch(b)
            sent.append(name)
        except Exception as ex:  # report and go on
            failed.append((name, f"{type(ex).__name__}: {str(ex)[:120]}"))
    e = EventData(b'{"probe": "amqp-properties"}')
    e.properties = {"spruit-probe": "amqp-properties", "spruit-run": RUN}
    e.message_id = "msg-1"
    e.correlation_id = "corr-1"
    e.content_type = "application/json"
    m = e.raw_amqp_message
    m.properties.subject = "subj"
    m.properties.user_id = b"user"
    m.properties.creation_time = int(now.timestamp() * 1000)
    m.properties.reply_to = "reply-here"
    m.annotations = {"x-opt-spruit-custom": "ann-1"}
    try:
        b = c.create_batch(partition_id="0")
        b.add(e)
        c.send_batch(b)
        sent.append("amqp-properties")
    except Exception as ex:
        failed.append(("amqp-properties", f"{type(ex).__name__}: {str(ex)[:160]}"))
print("sent to quiet p0:", sent)
print("failed:", failed)
