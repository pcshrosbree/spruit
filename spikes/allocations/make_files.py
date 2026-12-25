"""Makes Capture files with invented events, to measure what reading them allocates.

Each file has blocks of about the size that real files under load had. Its name says what is in it: the body's size, few or
many properties, and the codec. The same arguments always give the same bytes.

Usage: python3 make_files.py OUT_FOLDER
"""

import datetime
import json
import pathlib
import random
import struct
import sys
import zlib

SYNC = b"spruit-alloc-syn"
KINDS = ["long", "double", "string", "bytes", "null"]
BLOCKS = 24
FIRST_MS = 1_797_546_074_123

# The body's bytes, and how many events a block has.
BODIES = {"200b": (200, 2000), "64k": (64 * 1024, 32), "200k": (200 * 1024, 10)}
# The files called `mixed`: how many events a block can have, and a body's size as a power of two.
MIXED_EVENTS = (10, 300)
MIXED_BODY = (4, 16.5)


def long(value):
    rest = ((value << 1) ^ (value >> 63)) & 0xFFFF_FFFF_FFFF_FFFF
    out = bytearray()
    while rest >= 0x80:
        out.append(rest & 0x7F | 0x80)
        rest >>= 7
    return bytes([*out, rest])


def raw(data):
    return long(len(data)) + data


def text(value):
    return raw(value.encode())


def value_of(value):
    if isinstance(value, int):
        return long(KINDS.index("long")) + long(value)
    if isinstance(value, float):
        return long(KINDS.index("double")) + struct.pack("<d", value)
    if isinstance(value, str):
        return long(KINDS.index("string")) + text(value)
    return long(KINDS.index("bytes")) + raw(value)


def avro_map(entries):
    if not entries:
        return long(0)
    return long(len(entries)) + b"".join(text(k) + value_of(v) for k, v in entries) + long(0)


def schema():
    fields = [
        {"name": "SequenceNumber", "type": "long"},
        {"name": "Offset", "type": "string"},
        {"name": "EnqueuedTimeUtc", "type": "string"},
        {"name": "SystemProperties", "type": {"type": "map", "values": KINDS[:4]}},
        {"name": "Properties", "type": {"type": "map", "values": KINDS}},
        {"name": "Body", "type": ["null", "bytes"]},
    ]
    record = {"type": "record", "name": "EventData", "namespace": "Microsoft.ServiceBus.Messaging"}
    return json.dumps({**record, "fields": fields}, separators=(",", ":"))


def properties(count, seq, rng):
    """`few` is two entries. `many` is twenty: twelve texts, four longs, two doubles and two byte strings."""
    few = [("kind", "reading"), ("attempt", seq % 3)]
    if count == "few":
        return few
    texts = [(f"text-property-{i:02}", f"value-{rng.randrange(10**8):08}") for i in range(11)]
    longs = [(f"long-property-{i:02}", rng.randrange(10**9)) for i in range(3)]
    doubles = [(f"double-property-{i:02}", rng.random()) for i in range(2)]
    raws = [(f"bytes-property-{i:02}", rng.randbytes(16)) for i in range(2)]
    return [*few, *texts, *longs, *doubles, *raws]


def system_properties(count, seq, ms):
    entries = [("x-opt-enqueued-time", ms), ("x-opt-partition-key", f"device-{seq % 500:04}")]
    if count == "many":
        entries += [
            ("message-id", f"message-{seq:012}"),
            ("content-type", "application/json"),
            ("correlation-id", f"correlation-{seq % 1000:06}"),
            ("x-opt-source-region", "region-a"),
        ]
    return entries


def body(size, rng):
    """Text that looks like JSON, so that deflate has something to do."""
    parts = []
    length = 0
    while length < size:
        part = f'{{"sensor":{rng.randrange(1000)},"value":{rng.random():.6f}}},'.encode()
        parts.append(part)
        length += len(part)
    return b"".join(parts)[:size]


def record(seq, size, count, rng):
    ms = FIRST_MS + seq * 7
    stored = datetime.datetime.fromtimestamp(ms // 1000, datetime.UTC)
    hour = stored.hour % 12 or 12
    half = "AM" if stored.hour < 12 else "PM"
    when = f"{stored.month}/{stored.day}/{stored.year} {hour}:{stored:%M:%S} {half}"
    return b"".join(
        [
            long(seq),
            text(str(10**11 + seq * 400)),
            text(when),
            avro_map(system_properties(count, seq, ms)),
            avro_map(properties(count, seq, rng)),
            long(1),
            raw(body(size, rng)),
        ]
    )


def mixed_block(seq, rng):
    """A block with any number of events, each of any size and with few or many properties."""
    events = rng.randrange(*MIXED_EVENTS)
    return [
        record(seq + i, int(2 ** rng.uniform(*MIXED_BODY)), rng.choice(["few", "many"]), rng) for i in range(events)
    ]


def file(size, events, count, codec):
    """A file, and how many events it has. Without a size, its blocks are mixed."""
    rng = random.Random(f"{size}-{count}")
    metadata = {"avro.codec": codec, "avro.schema": schema()}
    out = [b"Obj\x01", long(len(metadata))]
    out += [text(key) + text(value) for key, value in metadata.items()]
    out += [long(0), SYNC]
    seq = 1
    for _ in range(BLOCKS):
        if size is None:
            records = mixed_block(seq, rng)
        else:
            records = [record(seq + i, size, count, rng) for i in range(events)]
        data = b"".join(records)
        seq += len(records)
        if codec == "deflate":
            packer = zlib.compressobj(6, zlib.DEFLATED, -15)
            data = packer.compress(data) + packer.flush()
        out += [long(len(records)), long(len(data)), data, SYNC]
    return b"".join(out), seq - 1


def main():
    folder = pathlib.Path(sys.argv[1])
    folder.mkdir(parents=True, exist_ok=True)
    shapes = [(f"{name}-{count}", *body, count) for name, body in BODIES.items() for count in ("few", "many")]
    for name, size, events, count in [*shapes, ("mixed", None, None, None)]:
        for codec in ("null", "deflate"):
            path = folder / f"{name}-{codec}.avro"
            data, total = file(size, events, count, codec)
            path.write_bytes(data)
            print(path.name, len(data), "bytes,", total, "events")


if __name__ == "__main__":
    main()
