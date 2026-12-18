#!/usr/bin/env python3
"""Spike A: receive a window of quiet partition 0 live, with every message section. Read-only.

Usage: python probe_live.py OUT-FOLDER START END [SKIP-SEQ]
  START, END  ISO 8601 UTC times, such as 2026-12-17T22:38:00Z 2026-12-17T22:45:00Z
  SKIP-SEQ    a sequence number to leave out of the read: read up to it, then after it

Writes OUT-FOLDER/live-quiet0.jsonl (one event per line) and OUT-FOLDER/sdk.log (the SDK's own
log). Values are tagged with the Python type the SDK decoded them to; the SDK does not expose the
AMQP wire type, so integer widths are not visible. Settings: see spike_env.py.
"""

import base64
import datetime
import decimal
import json
import logging
import pathlib
import sys
import threading
import uuid

from azure.eventhub import EventHubConsumerClient

sys.path.insert(0, str(pathlib.Path(__file__).parent))
from spike_env import credential, fqns  # noqa: E402

OUT = pathlib.Path(sys.argv[1])
START = datetime.datetime.fromisoformat(sys.argv[2].replace("Z", "+00:00"))
END = datetime.datetime.fromisoformat(sys.argv[3].replace("Z", "+00:00"))
SKIP = int(sys.argv[4]) if len(sys.argv) > 4 else None
OUT.mkdir(parents=True, exist_ok=True)
logging.basicConfig(
    filename=OUT / "sdk.log", filemode="w", level=logging.INFO, format="%(asctime)s %(name)s %(levelname)s %(message)s"
)
FQ = fqns()
CRED = credential()


def tag(v):
    """A JSON-safe value with its decoded Python type."""
    if v is None:
        return ["None", None]
    if isinstance(v, bool):
        return ["bool", v]
    if isinstance(v, int):
        return ["int", str(v)]
    if isinstance(v, float):
        return ["float", repr(v)]
    if isinstance(v, decimal.Decimal):
        return ["Decimal", str(v)]
    if isinstance(v, (bytes, bytearray, memoryview)):
        return ["bytes", base64.b16encode(bytes(v)).decode()]
    if isinstance(v, str):
        return ["str", v]
    if isinstance(v, uuid.UUID):
        return ["UUID", str(v)]
    if isinstance(v, datetime.datetime):
        return ["datetime", v.isoformat()]
    if isinstance(v, (list, tuple)):
        return ["list", [tag(x) for x in v]]
    if isinstance(v, dict):
        return ["dict", [[tag(k), tag(x)] for k, x in v.items()]]
    return [type(v).__name__, repr(v)]


def section(obj, names):
    if obj is None:
        return None
    return {n: tag(getattr(obj, n, None)) for n in names}


rows = []
errors = []
seen = set()
done = threading.Event()


def on_error(pc, err):
    errors.append(f"{type(err).__name__}: {str(err)[:300]}")
    if len(errors) >= 3:
        done.set()


def on_event(pc, ev):
    try:
        record(ev)
    except Exception as e:  # record, do not let the SDK restart silently
        errors.append(f"on_event seq {getattr(ev, 'sequence_number', '?')}: {type(e).__name__}: {str(e)[:300]}")
        done.set()


def record(ev):
    if ev is None:
        return
    if ev.enqueued_time > END:
        done.set()
        return
    if ev.sequence_number in seen:
        return
    seen.add(ev.sequence_number)
    m = ev.raw_amqp_message
    rows.append(
        {
            "seq": ev.sequence_number,
            "offset": ev.offset,
            "enqueued": ev.enqueued_time.isoformat(timespec="milliseconds"),
            "body_type": str(m.body_type),
            "body": tag(
                m.body
                if str(m.body_type).endswith("VALUE")
                else (list(m.body) if not str(m.body_type).endswith("DATA") else b"".join(m.body))
            ),
            "application_properties": [[tag(k), tag(v)] for k, v in (m.application_properties or {}).items()],
            "annotations": [[tag(k), tag(v)] for k, v in (m.annotations or {}).items()],
            "delivery_annotations": [[tag(k), tag(v)] for k, v in (m.delivery_annotations or {}).items()],
            "footer": [[tag(k), tag(v)] for k, v in (m.footer or {}).items()],
            "header": section(m.header, ["delivery_count", "time_to_live", "first_acquirer", "durable", "priority"]),
            "properties": section(
                m.properties,
                [
                    "message_id",
                    "user_id",
                    "to",
                    "subject",
                    "reply_to",
                    "correlation_id",
                    "content_type",
                    "content_encoding",
                    "absolute_expiry_time",
                    "creation_time",
                    "group_id",
                    "group_sequence",
                    "reply_to_group_id",
                ],
            ),
        }
    )


def receive_from(start, inclusive, stop_before):
    """Receive until stop_before (a sequence number) is reached or END passes, then close."""
    global done
    done = threading.Event()
    client = EventHubConsumerClient(
        fully_qualified_namespace=FQ, eventhub_name="quiet", consumer_group="$Default", credential=CRED
    )

    def guard(pc, ev):
        if ev is not None and stop_before is not None and ev.sequence_number >= stop_before:
            done.set()
            return
        on_event(pc, ev)

    t = threading.Thread(
        target=client.receive,
        daemon=True,
        kwargs=dict(
            on_event=guard,
            on_error=on_error,
            partition_id="0",
            starting_position=start,
            starting_position_inclusive=inclusive,
            max_wait_time=20,
        ),
    )
    t.start()
    # The first leg ends once every event before stop_before has been seen, or after 90 s.
    for _ in range(90):
        if done.is_set() or (stop_before is not None and (stop_before - 1) in seen):
            break
        threading.Event().wait(1)
    client.close()
    t.join(20)


if SKIP is None:
    receive_from(START, True, None)
else:
    receive_from(START, True, SKIP)
    receive_from(SKIP + 1, True, None)
with open(OUT / "live-quiet0.jsonl", "w") as f:
    for r in rows:
        f.write(json.dumps(r) + "\n")
print(
    f"{len(rows)} events, seq {rows[0]['seq'] if rows else '-'}..{rows[-1]['seq'] if rows else '-'}; "
    f"reached end or stopped: {done.is_set()}"
)
for e in errors:
    print("ERROR", e)
