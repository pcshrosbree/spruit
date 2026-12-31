"""The form of an event as bytes, and its hash, by spec/check.md, CHECK-14.

An event is a dict with the keys of the canonical form (spec/event-model.md), and with the `run` and the `number` that its sender gave it.
"""

import base64
import datetime
import hashlib
import hmac

EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.UTC)
KINDS = {"null": 0, "string": 1, "long": 2, "double": 3, "bytes": 4, "time": 5}


def number(value):
    return value.to_bytes(8, "big", signed=True)


def sized(data):
    return number(len(data)) + data


def text(value):
    return sized(value.encode())


def written_value(value):
    ((kind, given),) = value.items()
    if kind == "null":
        behind = b""
    elif kind == "string":
        behind = text(given)
    elif kind == "long":
        behind = number(given)
    elif kind == "double":
        behind = bytes.fromhex(given)
    elif kind == "bytes":
        behind = sized(base64.b64decode(given, validate=True))
    else:
        since = datetime.datetime.fromisoformat(given) - EPOCH
        behind = number(since // datetime.timedelta(milliseconds=1))
    return bytes([KINDS[kind]]) + behind


def group(entries):
    """A count, and then the entries in the order of their names' bytes."""
    names = sorted(entries, key=str.encode)
    return number(len(names)) + b"".join(text(name) + written_value(entries[name]) for name in names)


def maybe(value, written):
    return b"\0" if value is None else b"\1" + written(value)


def form(event):
    return b"".join(
        (
            bytes.fromhex(event["run"]),
            number(event["number"]),
            maybe(event["partition_key"], text),
            group(event["fields"]),
            group(event["properties"]),
            group(event["annotations"]),
            maybe(event["body"], lambda body: sized(base64.b64decode(body, validate=True))),
        )
    )


def can_be_compared(event):
    """No value was dropped (CHECK-11). A text without UTF-8 has no place in JSON."""
    return not event["dropped"]


def event_hash(key, event):
    return hmac.new(key, form(event), hashlib.sha256).digest()[:16]
