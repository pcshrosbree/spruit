#!/usr/bin/env python3
"""Spruit spike phase 1: the slow producer (v2).

Sends a steady, varied stream to the three phase-1 event hubs. It signs in as the service principal
(certificate credential) when SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT are all set, as in its
container, or as the Azure CLI's active account when none is; no keys exist. It runs until
stopped: `docker stop` on its container,
or Ctrl-C when run directly. The spike planned a 7-day run; nothing in the program ends it.
What it varies is what spike A must learn
from real Capture files and spike C from the short-retention hub:

- body kinds: binary (the usual), an AMQP value (a string), an AMQP sequence, an empty body;
- application properties of several AMQP types (string, 32-bit int, 64-bit long, double,
  bool, binary, timestamp, uuid). The SDK encodes a plain Python int as a 32-bit AMQP int, so
  the long is passed as an explicitly typed value, which its encoder writes as an AMQP long;
- routing: round robin, a partition key (five keys), and an explicit partition id;
- sizes: mostly under 1 KB, one 200 KB event every 1,000 (billed as 4 ingress events);
- batches: every 50th send is a batch of 10.

Every event carries `spruit-seq`, a correlation counter per hub, and `spruit-run` (this process's
start time), so a reader can match events across sources and look for gaps. A retry reuses the
counter of the send that failed, so if the service accepted a send whose acknowledgement the
producer did not get, two delivered events can carry the same `spruit-seq`.
Rates: `spikes` about 1 event a second; `seam` one event every 5 seconds. `quiet`, whose
Capture keeps empty windows: one event every 10 seconds to partition 0 only, and partition 1
gets nothing except a batch of 20 at start and then every 3 hours, so it shows long runs of
empty windows beside a busy neighbour.
Logs one line a minute. Never exits on a send error. A failed send is not kept: the hub's
counter stays where it was, so the hub's next turn sends from the same `spruit-seq`, with that
turn's batch size and routing (for spikes and seam the routing follows from the counter, so it
repeats; quiet's steady events and its bursts share one counter and one failure count). After 5
failures in a row on a hub, the sequence numbers of the send that failed the fifth time are
skipped and logged. After each turn the producer sleeps about 1 s, or, while any hub has failures
in a row, 5 s for each failure of the hub with the most; that count is reset at the fifth failure,
so the longest sleep is 20 s, and it slows every hub, not just the failing one.
Docker's restart policy covers a crash.
"""

import datetime
import json
import os
import random
import time
import uuid

from azure.eventhub import EventData, EventHubProducerClient
from azure.eventhub.amqp import AmqpAnnotatedMessage
from azure.eventhub._pyamqp.types import TYPE, VALUE, AMQPTypes
from azure.identity import AzureCliCredential, CertificateCredential

RUN = datetime.datetime.now(datetime.timezone.utc).isoformat()
KEYS = [f"key-{i}" for i in range(5)]
HUBS = ("spikes", "seam", "quiet")
LONG_BASE = 1 << 40  # every p-long is above 2**32, so it cannot be a 32-bit int
QUIET_BURST = 20
QUIET_BURST_EVERY = 3 * 3600  # seconds


def props(seq):
    return {
        "spruit-seq": seq,
        "spruit-run": RUN,
        "p-string": f"s{seq}",
        "p-int": seq % 1000,
        "p-long": {TYPE: AMQPTypes.long, VALUE: LONG_BASE + seq},
        "p-double": seq / 7,
        "p-bool": seq % 2 == 0,
        "p-binary": seq.to_bytes(8, "big"),
        "p-time": datetime.datetime.now(datetime.timezone.utc),
        "p-uuid": uuid.UUID(int=seq),
    }


def event(seq, hub):
    kind = seq % 10
    body = json.dumps({"hub": hub, "seq": seq, "sent": time.time()})
    if hub == "spikes" and seq % 1000 == 999:
        e = EventData(b"x" * 200_000)  # large binary
    # An annotated message is given an empty annotations map.
    elif kind == 7:
        e = AmqpAnnotatedMessage(value_body=f"value body {seq}", annotations={})  # AMQP value (string)
    elif kind == 8:
        e = AmqpAnnotatedMessage(sequence_body=[[seq, "a", 1.5]], annotations={})  # AMQP sequence
    elif kind == 9 and hub == "spikes":
        e = EventData(b"")  # empty data body
    else:
        e = EventData(body.encode())  # binary (data) body
    if isinstance(e, AmqpAnnotatedMessage):
        e.application_properties = props(seq)
    else:
        e.properties = props(seq)
    return e


PARTITIONS = {}


def routing(client, hub, seq):
    """spikes and seam rotate through the three routings; quiet always names partition 0."""
    if hub == "quiet":
        return {"partition_id": "0"}
    route = seq % 3
    if route == 1:
        return {"partition_key": KEYS[seq % len(KEYS)]}
    if route == 2:
        if hub not in PARTITIONS:
            PARTITIONS[hub] = len(client.get_partition_ids())
        return {"partition_id": str(seq % PARTITIONS[hub])}
    return {}


def send(client, hub, seq, count=1, **kw):
    batch = client.create_batch(**(kw or routing(client, hub, seq)))
    for i in range(count):
        batch.add(event(seq + i, hub))
    client.send_batch(batch)
    return count


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat()


CERT_VARIABLES = ("SPRUIT_TENANT", "SPRUIT_CLIENT", "SPRUIT_CERT")


def credential():
    # The same rule as live/spike_env.py, copied because the image holds only this file.
    present = [name for name in CERT_VARIABLES if os.environ.get(name)]
    if len(present) == len(CERT_VARIABLES):
        return CertificateCredential(
            os.environ["SPRUIT_TENANT"], os.environ["SPRUIT_CLIENT"], os.environ["SPRUIT_CERT"]
        )
    if present:
        raise SystemExit(
            "set all of SPRUIT_TENANT, SPRUIT_CLIENT and SPRUIT_CERT, or none to sign in with the Azure CLI"
        )
    return AzureCliCredential()


def main():
    cred = credential()
    clients = {h: EventHubProducerClient(os.environ["SPRUIT_FQNS"], h, cred) for h in HUBS}
    seq = dict.fromkeys(HUBS, 0)
    sent = dict.fromkeys(HUBS, 0)
    errors = dict.fromkeys(HUBS, 0)
    last_burst = None
    last_log = time.monotonic()
    tick = 0
    # A restart (planned, or Docker's after a crash) starts a new run and sends a start-up burst
    # to quiet partition 1; this line and the burst's label tell it from the 3-hourly one.
    print(f"{now()} producer start, run {RUN}", flush=True)

    def attempt(hub, count, **kw):
        """One send for one hub. On failure the hub's counter stays, so its next turn sends from
        the same seq with that turn's count and routing; after 5 failures in a row the failing
        send's seqs are skipped and logged."""
        try:
            n = send(clients[hub], hub, seq[hub], count, **kw)
        except Exception as e:  # keep going
            errors[hub] += 1
            print(f"{now()} error {hub} {type(e).__name__}: {str(e)[:200]}", flush=True)
            if errors[hub] >= 5:
                print(f"{now()} skipped {hub} seq {seq[hub]}..{seq[hub] + count - 1}", flush=True)
                seq[hub] += count
                errors[hub] = 0
            return False
        errors[hub] = 0
        seq[hub] += n
        sent[hub] += n
        return True

    while True:
        attempt("spikes", 10 if tick % 50 == 49 else 1)
        if tick % 5 == 0:
            attempt("seam", 1)
        if tick % 10 == 0:
            attempt("quiet", 1)
        if last_burst is None or time.monotonic() - last_burst >= QUIET_BURST_EVERY:
            first = seq["quiet"]
            if attempt("quiet", QUIET_BURST, partition_id="1"):
                why = "start-up" if last_burst is None else "scheduled"
                print(
                    f"{now()} quiet {why} burst of {QUIET_BURST} to partition 1, seq {first}..{seq['quiet'] - 1}",
                    flush=True,
                )
                last_burst = time.monotonic()
        tick += 1
        if time.monotonic() - last_log >= 60:
            print(
                f"{now()} sent "
                + " ".join(f"{h}={sent[h]}" for h in HUBS)
                + " next "
                + " ".join(f"{h}={seq[h]}" for h in HUBS),
                flush=True,
            )
            last_log = time.monotonic()
        worst = max(errors.values())
        time.sleep(min(60, 5 * worst) if worst else 1 + random.uniform(-0.1, 0.1))


if __name__ == "__main__":
    main()
