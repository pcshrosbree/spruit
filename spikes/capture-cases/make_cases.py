"""Makes the shared Capture file cases in testdata/capture/, or checks that they are up to date.

Every file outside real/ is built here byte by byte from invented events, so no Avro library and no
Azure is needed. The two in real/ were written by Capture, and --check only compares them. What a case expects is written from the events and the fault put into the file, never read
back through a decoder. The format of a case is described in testdata/capture/README.md.

Usage: python3 make_cases.py [--check]
"""

import base64
import copy
import hashlib
import json
import pathlib
import struct
import sys
import zlib

OUT = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "capture"
REAL = OUT / "real"
# The files that Capture wrote itself: the number of events in each, and its SHA-256.
REAL_FILES = {
    "empty-window": (0, "507bb0023d974af88a787802fccc47a143f88cb865a5e0ed13a6c6bf92c02847"),
    "one-event": (1, "8b4021d3af5b0a381ef6d332c7b94ef125b1d421b43d1eba8474e7ea6b449902"),
}
SYNC = b"spruit-test-sync"
OTHER_SYNC = b"another-sync-16b"
FOUR = ["long", "double", "string", "bytes"]
FIVE = [*FOUR, "null"]
INT64_MIN = -(1 << 63)
INT64_MAX = (1 << 63) - 1


# ---- Avro's binary encoding ----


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


def entry(key, kind, value, union):
    encoded = {
        "long": lambda: long(value),
        "double": lambda: struct.pack("<d", value),
        "string": lambda: text(value),
        "bytes": lambda: raw(value),
        "null": lambda: b"",
    }[kind]()
    return text(key) + long(union.index(kind)) + encoded


def avro_map(entries, union):
    if not entries:
        return long(0)
    return long(len(entries)) + b"".join(entry(*e, union) for e in entries) + long(0)


# ---- The schema, the header and the blocks ----


def schema(properties=None, system=None, extra=(), swap=False, **attributes):
    fields = [
        {"name": "SequenceNumber", "type": "long"},
        {"name": "Offset", "type": "string"},
        {"name": "EnqueuedTimeUtc", "type": "string"},
        {"name": "SystemProperties", "type": {"type": "map", "values": system or FOUR}},
        {"name": "Properties", "type": {"type": "map", "values": properties or FIVE}},
        {"name": "Body", "type": ["null", "bytes"]},
        *extra,
    ]
    if swap:
        fields[1], fields[2] = fields[2], fields[1]
    record = {"type": "record", "name": "EventData", "namespace": "Microsoft.ServiceBus.Messaging"}
    return json.dumps({**record, **attributes, "fields": fields}, separators=(",", ":"))


OBSERVED = schema()
DOCUMENTED = schema(properties=FOUR)


def metadata(writer=OBSERVED, codec=b"null"):
    pairs = [(b"avro.codec", codec)] if codec is not None else []
    return [*pairs, (b"avro.schema", writer.encode() if isinstance(writer, str) else writer)]


def header(writer=OBSERVED, codec=b"null", extra=()):
    pairs = [*metadata(writer, codec), *extra]
    return b"Obj\x01" + long(len(pairs)) + b"".join(raw(k) + raw(v) for k, v in pairs) + long(0) + SYNC


def block(count, data, size=None, sync=SYNC):
    return long(count) + long(len(data) if size is None else size) + data + sync


def stored(data):
    """A raw deflate stream that holds `data` uncompressed: one final stored block."""
    return b"\x01" + struct.pack("<HH", len(data), len(data) ^ 0xFFFF) + data


def zeros_from_before(data):
    """A raw deflate stream of `data`, then ten bytes copied from 257 bytes back, all of them from before the start of the
    stream. Some decompressors give zeros for such bytes."""
    # A last block with fixed codes: the length 10, the distance 257, and the end of the block.
    copy = b"\x43\x04\x00\x00"
    if len(data) > 257 - 10:
        raise ValueError("the copy would reach into the data")
    stream = b"\x00" + struct.pack("<HH", len(data), len(data) ^ 0xFFFF) + data + copy
    # With 257 bytes that all count from here, the copy has to give the first ten of them, and the stream has to end.
    before = bytes(i % 251 for i in range(257 - len(data)))
    check = zlib.decompressobj(-15, zdict=before)
    if check.decompress(stream) != data + before[:10] or not check.eof or check.unused_data:
        raise ValueError("the stream is not what this says")
    return stream


def snappy(data):
    """Avro's snappy block for 61 to 256 bytes: one literal, then the CRC-32 of `data`."""
    if not 61 <= len(data) <= 256:
        raise ValueError("this encoder writes one literal with a one-byte length")
    size = bytes([len(data) & 0x7F | 0x80, 1]) if len(data) >= 0x80 else bytes([len(data)])
    return size + bytes([60 << 2, len(data) - 1]) + data + struct.pack(">I", zlib.crc32(data))


# ---- Events ----


def event(seq, **changes):
    """An invented event. `changes` replaces fields by name."""
    base = {
        "seq": seq,
        "offset": str(seq * 100),
        "enqueued_time_utc": "12/17/2026 10:21:14 PM",
        "system_properties": [("x-opt-enqueued-time", "long", 1_797_546_074_123)],
        "properties": [("kind", "string", "sample")],
        "body": b"hello",
    }
    return {**base, **changes}


def record(e, union=FIVE, system=None, properties=None, offset=None, time=None, body=None):
    """One event as Avro. The named arguments replace a field's encoded bytes, to put a fault in it."""
    if body is None:
        body = long(0) if e["body"] is None else long(1) + raw(e["body"])
    return b"".join(
        [
            long(e["seq"]),
            text(e["offset"]) if offset is None else offset,
            text(e["enqueued_time_utc"]) if time is None else time,
            avro_map(e["system_properties"], FOUR) if system is None else system,
            avro_map(e["properties"], union) if properties is None else properties,
            body,
        ]
    )


def events_block(*events, union=FIVE):
    return block(len(events), b"".join(record(e, union) for e in events))


def json_value(kind, value):
    if kind == "double":
        return {"double": struct.pack(">d", value).hex()}
    if kind == "bytes":
        return {"bytes": value.hex()}
    return {kind: value}


def json_event(e):
    out = copy.copy(e)
    for name in ("system_properties", "properties"):
        out[name] = [[key, json_value(kind, value)] for key, kind, value in e[name]]
    out["body"] = None if e["body"] is None else e["body"].hex()
    return out


# ---- The cases ----

CASES = {}


def case(
    name, about, data, events=(), error=None, form="observed", codec="null", open_question=None, limits=None, limit=None
):
    """Adds a case. `events` are those that come before `error`, or all of them if there is none. `limits` are the limits
    that are not the defaults, and `limit` the one that the file goes over."""
    if name in CASES:
        raise ValueError(f"two cases named {name}")
    expected = {"about": about}
    if open_question:
        expected["open"] = open_question
    expected |= {"schema": form, "codec": codec, "events": [json_event(e) for e in events], "error": error}
    if limits:
        expected |= {"limits": limits}
    if limit:
        expected |= {"error": "limit-exceeded", "limit": limit}
    CASES[name] = (data, expected)


ONE, TWO, THREE = event(1), event(2), event(3)
H = header()
EMPTY = block(0, b"")
KIND = entry("kind", "string", "sample", FIVE)
TEXT = "Whether a property key or value that is not UTF-8 is refused (#20, #16)."
FRAMING = "Whether a block's records may be decoded before the sync marker after it has been checked."
STRICT = "Whether a decoder is strict enough to refuse this (#20)."


def valid_cases():
    def valid(name, about, data, events, **more):
        case(f"valid/{name}", about, data, events, **more)

    def one(name, about, e):
        valid(name, about, H + events_block(e), [e])

    valid(
        "two-blocks",
        "Two blocks, of two records and one.",
        H + events_block(ONE, TWO) + events_block(THREE),
        [ONE, TWO, THREE],
    )
    valid(
        "documented-schema",
        "The schema Microsoft documents: no null in the Properties union.",
        header(DOCUMENTED) + events_block(ONE, TWO, union=FOUR),
        [ONE, TWO],
        form="documented",
    )
    valid("sequence-hole", "Sequence numbers may have holes.", H + events_block(ONE, event(7)), [ONE, event(7)])
    one(
        "every-property-kind",
        "One property of each kind, in both maps where the schema allows it.",
        event(
            1,
            system_properties=[
                ("x-opt-enqueued-time", "long", 1_797_546_074_123),
                ("a-double", "double", 0.5),
                ("a-string", "string", "text"),
                ("some-bytes", "bytes", b"\x00\xff"),
            ],
            properties=[
                ("a-long", "long", -3),
                ("a-double", "double", 2.5),
                ("a-string", "string", "text"),
                ("some-bytes", "bytes", b"\x00\xff"),
                ("a-null", "null", None),
            ],
        ),
    )
    longs = [("min", "long", INT64_MIN), ("max", "long", INT64_MAX), ("past-a-double", "long", 9_007_199_254_740_993)]
    one(
        "extreme-longs",
        "Longs at both ends of the range, and one that a double cannot represent exactly.",
        event(INT64_MAX, properties=longs),
    )
    doubles = [
        ("minus-zero", "double", -0.0),
        ("infinity", "double", float("inf")),
        ("tiny", "double", 5e-324),
        ("nan", "double", float("nan")),
        ("nan-with-payload", "double", struct.unpack(">d", bytes.fromhex("7ff8000000abcdef"))[0]),
    ]
    one(
        "special-doubles",
        "Doubles compared by their bits: -0, infinity, the smallest subnormal and two NaNs.",
        event(1, properties=doubles),
    )
    one("empty-body", "A body of no bytes, which is not a null body.", event(1, body=b""))
    one("null-body", "A null body, which is not an empty body.", event(1, body=None))
    one(
        "smallest-record",
        "A record of six bytes, the fewest that one can take, alone in its block.",
        event(0, offset="", enqueued_time_utc="", system_properties=[], properties=[], body=None),
    )
    one("empty-maps", "Neither map has an entry.", event(1, system_properties=[], properties=[]))
    one(
        "text-beyond-ascii",
        "UTF-8 of two, three and four bytes, in a key and in a value.",
        event(1, properties=[("clé-鍵-🔑", "string", "é-語-🎈")]),
    )
    one(
        "empty-key-and-values",
        "A key, a string and bytes of no length.",
        event(1, properties=[("", "string", ""), ("b", "bytes", b"")]),
    )
    two = event(1, properties=[("a", "long", 1), ("b", "long", 2)])
    a, b = (entry(*e, FIVE) for e in two["properties"])
    valid(
        "map-of-two-blocks",
        "A property map written as two map blocks of one entry each.",
        H + block(1, record(two, properties=long(1) + a + long(1) + b + long(0))),
        [two],
    )
    valid(
        "map-block-with-size",
        "A map block with a negative count, followed by its size in bytes.",
        H + block(1, record(ONE, properties=long(-1) + long(len(KIND)) + KIND + long(0))),
        [ONE],
    )
    system = [("x-opt-enqueued-time", "long", 1_797_546_074_123), ("k", "string", "v")]
    two = event(1, system_properties=system)
    a, b = (entry(*e, FOUR) for e in system)
    valid(
        "system-map-of-two-blocks",
        "The system properties written as two map blocks of one entry each.",
        H + block(1, record(two, system=long(1) + a + long(1) + b + long(0))),
        [two],
    )
    valid(
        "system-map-block-with-size",
        "The system properties as a map block with a negative count, followed by its size in bytes.",
        H + block(1, record(ONE, system=long(-1) + long(len(a)) + a + long(0))),
        [ONE],
    )
    codec, writer = (long(1) + raw(k) + raw(v) for k, v in metadata(codec=b"deflate"))
    valid(
        "header-map-of-two-blocks",
        "The header's metadata as two map blocks, with the codec in the first and the schema in the second.",
        b"Obj\x01" + codec + writer + long(0) + SYNC + block(1, stored(record(ONE))),
        [ONE],
        codec="deflate",
    )
    sized = b"".join(raw(k) + raw(v) for k, v in metadata())
    valid(
        "header-map-with-size",
        "The header's metadata as a map block with a negative count and a size.",
        b"Obj\x01" + long(-2) + long(len(sized)) + sized + long(0) + SYNC + events_block(ONE),
        [ONE],
    )
    valid(
        "no-codec-key",
        "A header with no avro.codec, which Avro defines as the null codec.",
        header(codec=None) + events_block(ONE),
        [ONE],
    )
    valid(
        "empty-window",
        "The layout of an empty window's file seen so far: a header and one block of no records.",
        H + EMPTY,
        [],
    )
    valid(
        "empty-block-first",
        "Records after a block of no records are read.",
        H + EMPTY + events_block(ONE, TWO),
        [ONE, TWO],
    )
    valid(
        "empty-block-between",
        "A block of no records between two others.",
        H + events_block(ONE) + EMPTY + events_block(TWO),
        [ONE, TWO],
    )
    valid("empty-block-last", "A block of no records at the end.", H + events_block(ONE, TWO) + EMPTY, [ONE, TWO])
    deflate_cases(valid)


# Raw deflate streams, made once with zlib 1.3.1 at level 9. Their bytes are fixed here because another zlib may
# compress the same data differently. This one holds the record of `long_body()`.
COMPRESSED = "Y2IzNDDQMTTSNzTXNzIwMlMwNLAyMrQyNFEI8GVSq9DNLyjRTc0rLE0tTU3RLcnMTWWY1nD44YUMBiaO7My8FBae4sTcgpxUBqYNLMUFRaWZJQqjFBoFAA=="

# Three records with the bodies of `uneven_body()`. The stream has one inner block, which brings its own codes.
OWN_CODES = (
    "rZFNSgNBEIXDEAYXHqJXrgyZGUUhdxC8gpABC00s6wdcuvAMXsgLeAVv4leTK6QHuqer61W996rrx2G4HqfteL+dhumujcNuGnfj"
    "bXt86K4+Nm8am/n4nnPO+03IYV59f/78/T6vuosXOe7Xl/500Nd51X11FuIWTVs0ax5W9zARcc+IlFohKmlG1MjzCDKlmZHoUlEC"
    "3EGItwVhYHjO4PTMpQflXEKp0yyi0USF31z309nEON9CGCrVu3ppMYYzx4kJmwSEEKSQJq3IK2LVygYOTXSWYNdiGahftFJRCgBK"
    "sqXTo+Lq4Scf+v7mXGJoUrUT11xzsd0wGAqnnZUJJ7qWsCKLuyhLVawmahD0rDIRygMTZdTgeC7yQFoNtkor6KwxEcQVhDX5Bw=="
)
# The records of `long_body()` and of TWO, in three inner blocks. The one in the middle is empty.
INNER_BLOCKS = (
    "YmIzNDDQMTTSNzTXNzIwMlMwNLAyMrQyNFEI8GVSq9DNLyjRTc0rLE0tTU3RLcnMTWWY1nD44YUMBiaO7My8FBae4sTcgpxUBqYN"
    "LMUFRaWZJQqjFBoFAAAA//9jYTOiThBzZaTm5OQDAA=="
)


def long_body():
    return event(1, body=b"spruit " * 40)


def uneven_body(seed):
    """Letters that are not equally common, so that a compressor makes codes of its own for them."""
    letters = []
    for _ in range(130):
        seed = (seed * 1_103_515_245 + 12_345) & 0x7FFF_FFFF
        letters.append("sssssprrrruuiiiitttt  "[(seed >> 16) % 22])
    return "".join(letters).encode()


def unpacked(stream, data):
    """The bytes of a fixed stream, checked against the data that it has to hold."""
    stream = base64.b64decode(stream)
    if zlib.decompress(stream, -15) != data:
        raise ValueError("a fixed deflate stream does not hold what it should")
    return stream


def deflate_cases(valid):
    d = header(codec=b"deflate")
    first, second = record(ONE) + record(TWO), record(THREE)
    valid(
        "deflate-stored",
        "Deflate blocks that hold their data uncompressed.",
        d + block(2, stored(first)) + block(1, stored(second)),
        [ONE, TWO, THREE],
        codec="deflate",
    )
    valid(
        "deflate-compressed",
        "A deflate block that is compressed, with repeats longer than one symbol.",
        d + block(1, unpacked(COMPRESSED, record(long_body()))),
        [long_body()],
        codec="deflate",
    )
    uneven = [event(seq, body=uneven_body(seq)) for seq in (1, 2, 3)]
    valid(
        "deflate-own-codes",
        "A deflate stream with codes of its own (dynamic Huffman codes).",
        d + block(3, unpacked(OWN_CODES, b"".join(record(e) for e in uneven))),
        uneven,
        codec="deflate",
    )
    valid(
        "deflate-inner-blocks",
        "A deflate stream of three inner blocks. The one in the middle is empty.",
        d + block(2, unpacked(INNER_BLOCKS, record(long_body()) + record(TWO))),
        [long_body(), TWO],
        codec="deflate",
    )
    valid(
        "deflate-documented-schema",
        "The documented schema with the deflate codec.",
        header(DOCUMENTED, codec=b"deflate") + block(1, stored(record(ONE, FOUR))),
        [ONE],
        form="documented",
        codec="deflate",
    )
    longer = event(1, body=b"x" * 300)
    valid(
        "deflate-short-block-after-long",
        "The second block is shorter than the first, so nothing left from the first may show.",
        d + block(1, stored(record(longer))) + block(1, stored(record(TWO))),
        [longer, TWO],
        codec="deflate",
    )


def malformed_cases():
    def bad(name, about, data, error, events=(), **more):
        case(f"malformed/{name}", about, data, events, error, **more)

    header_faults(bad)
    block_faults(bad)
    record_faults(bad)
    map_faults(bad)
    deflate_faults(bad)


def header_faults(bad):
    good = events_block(ONE)

    def head(name, about, data, error, open_question=None):
        bad(name, about, data, error, form=None, codec=None, open_question=open_question)

    head("no-bytes", "A file of no bytes.", b"", "truncated")
    head("bad-magic", "The fourth byte is 2, not 1.", b"Obj\x02" + H[4:] + good, "bad-magic")
    head("header-cut-in-sync-marker", "The file ends inside the header's sync marker.", H[:-3], "truncated")
    head(
        "no-schema",
        "The header has no avro.schema.",
        b"Obj\x01" + long(1) + text("avro.codec") + text("null") + long(0) + SYNC + good,
        "missing-schema",
    )
    head(
        "schema-twice",
        "avro.schema appears twice.",
        header(extra=[(b"avro.schema", OBSERVED.encode())]) + good,
        "duplicate-metadata-key",
    )
    head(
        "codec-twice",
        "avro.codec appears twice.",
        header(extra=[(b"avro.codec", b"null")]) + good,
        "duplicate-metadata-key",
    )
    head(
        "codec-not-utf8",
        "The codec is one byte that is not UTF-8. A decoder compares the bytes with the names it supports.",
        header(codec=b"\xff") + good,
        "unsupported-codec",
    )
    head("schema-not-json", "The schema's text is cut short.", header(OBSERVED[:-1]) + good, "invalid-schema")
    head(
        "schema-not-utf8",
        "A byte of the schema's doc text is not UTF-8.",
        header(schema(doc="?").encode().replace(b'"?"', b'"\xff"')) + good,
        "invalid-utf8",
    )
    head(
        "metadata-key-not-utf8",
        "A metadata key that is not UTF-8.",
        header(extra=[(b"\xc3\x28", b"x")]) + good,
        "invalid-utf8",
    )
    head(
        "order-value-before-duplicate-key",
        "Two faults: avro.schema appears twice, and the second one's length is -1. The value is read first.",
        H[: -len(SYNC) - 1] + long(1) + text("avro.schema") + long(-1) + long(0) + SYNC + good,
        "negative-length",
    )
    head(
        "order-missing-schema-before-sync-marker",
        "Two faults: the header has no avro.schema, and the file ends right after the metadata, before the sync marker. That there is a schema is checked first.",
        b"Obj\x01" + long(1) + text("avro.codec") + text("null") + long(0),
        "missing-schema",
    )
    head(
        "order-codec-before-schema",
        "Two faults: an unsupported codec and an unexpected schema. The codec is checked first.",
        header(OBSERVED.replace('"EventData"', '"Event"'), codec=b"snappy") + block(1, snappy(record(ONE))),
        "unsupported-codec",
    )
    start = b"Obj\x01" + long(1) + text("avro.schema")
    rest = OBSERVED.encode() + long(0) + SYNC + good
    head(
        "metadata-value-length-negative",
        "The schema's length is -1.",
        start + long(-1) + rest,
        "negative-length",
    )
    head(
        "metadata-value-length-past-end",
        "The schema's length runs past the end of the file.",
        start + long(10_000) + rest,
        "length-exceeds-input",
    )
    head(
        "metadata-count-past-end",
        "The metadata's second map block claims 60 entries and holds one.",
        H[: -len(SYNC) - 1] + long(60) + text("key") + text("value") + long(0) + SYNC + EMPTY,
        "map-count-exceeds-data",
    )


def block_faults(bad):
    good, second = events_block(ONE), events_block(TWO)
    data = record(TWO)

    def after_one(name, about, tail, error, open_question=None):
        bad(name, about, H + good + tail, error, [ONE], open_question=open_question)

    after_one("cut-inside-count", "The file ends inside the second block's record count.", b"\x80", "truncated")
    after_one("cut-after-count", "The file ends after the second block's record count.", long(1), "truncated")
    after_one("cut-inside-data", "The file ends inside the second block's data.", second[:-30], "length-exceeds-input")
    after_one(
        "cut-before-sync-marker",
        "The file ends before the second block's sync marker.",
        second[:-16],
        "truncated",
    )
    after_one(
        "cut-inside-sync-marker",
        "The file ends inside the second block's sync marker.",
        second[:-8],
        "truncated",
    )
    after_one(
        "bad-sync-marker",
        "Another sync marker follows the second block.",
        block(1, data, sync=OTHER_SYNC),
        "bad-sync-marker",
    )
    after_one(
        "bad-sync-marker-after-no-records",
        "Another sync marker follows a second block, which has no records.",
        block(0, b"", sync=OTHER_SYNC),
        "bad-sync-marker",
    )
    after_one("block-count-negative", "The second block claims -1 records.", block(-1, data), "negative-block-count")
    after_one("block-size-negative", "The second block's size is -1.", block(1, data, size=-1), "negative-length")
    after_one(
        "block-size-past-end",
        "The second block's size runs past the end of the file.",
        block(1, data, size=5000),
        "length-exceeds-input",
    )
    after_one(
        "block-size-huge",
        "The second block's size is the largest long.",
        block(1, data, size=INT64_MAX),
        "length-exceeds-input",
    )
    after_one(
        "block-count-past-data",
        "The second block claims 1,000 records, more than its data could hold.",
        block(1000, data),
        "block-count-exceeds-data",
    )
    after_one(
        "no-records-but-data",
        "The second block claims no records but holds data.",
        block(0, data),
        "block-trailing-bytes",
        STRICT,
    )
    bad(
        "count-one-more-than-records",
        "The block claims two records and holds one, so the second cannot be read.",
        H + block(2, record(ONE)),
        "truncated",
    )
    after_one(
        "order-sync-marker-before-records",
        "Two faults in the second block: an offset's length is -1, and the sync marker is wrong.",
        block(1, record(TWO, offset=long(-1)), sync=bytes(16)),
        "bad-sync-marker",
        FRAMING,
    )
    bad(
        "bytes-after-last-record",
        "Three bytes follow the block's last record.",
        H + block(2, record(ONE) + data + b"\x00\x00\x00"),
        "block-trailing-bytes",
        open_question=STRICT,
    )
    after_one(
        "varint-too-long",
        "The second block's record count is 1, written in 11 bytes; a long takes at most ten.",
        b"\x82" + b"\x80" * 9 + b"\x00" + second[1:],
        "varint-overflow",
    )
    after_one(
        "varint-past-64-bits",
        "The second block's record count takes ten bytes and more than 64 bits.",
        b"\xff" * 9 + b"\x02" + second[1:],
        "varint-overflow",
    )
    after_one(
        "varint-ten-bytes-then-end",
        "The file ends after ten bytes of the second block's record count, the last of which says that another follows.",
        b"\x80" * 10,
        "varint-overflow",
    )


def record_faults(bad):
    def after_one(name, about, faulty, error):
        bad(name, about, H + block(2, record(ONE) + faulty), error)

    after_one("string-length-negative", "The offset's length is -1.", record(TWO, offset=long(-1)), "negative-length")
    after_one(
        "string-length-past-block",
        "The offset's length runs past the block's data.",
        record(TWO, offset=long(500) + b"200"),
        "length-exceeds-input",
    )
    after_one(
        "order-offset-before-body",
        "Two faults in one record: the offset is not UTF-8, and the body's length is -1. Each field is checked as it is read.",
        record(TWO, offset=raw(b"\xff\xfe"), body=long(1) + long(-1)),
        "invalid-utf8",
    )
    after_one("string-not-utf8", "The offset is not UTF-8.", record(TWO, offset=raw(b"\xff\xfe")), "invalid-utf8")
    for name, about, lax in (
        ("string-overlong", "The offset holds an overlong encoding of NUL (U+0000), in two bytes", b"\xc0\x80"),
        ("string-half-surrogate", "The offset holds half of a surrogate pair, written in three bytes", b"\xed\xa0\x80"),
        ("string-past-last-character", "The offset holds a number past Unicode's last character", b"\xf4\x90\x80\x80"),
    ):
        after_one(
            name,
            f"{about}. That is not UTF-8, but a lax decoder accepts it.",
            record(TWO, offset=raw(lax)),
            "invalid-utf8",
        )
    after_one(
        "body-length-past-block",
        "The body's length runs past the block's data.",
        record(TWO, body=long(1) + long(6) + b"hello"),
        "length-exceeds-input",
    )
    after_one(
        "body-length-negative", "The body's length is -1.", record(TWO, body=long(1) + long(-1)), "negative-length"
    )
    after_one(
        "body-branch-past-union",
        "The body's union index is 2; the union has two branches.",
        record(TWO, body=long(2)),
        "union-index-out-of-range",
    )
    after_one(
        "body-branch-negative", "The body's union index is -1.", record(TWO, body=long(-1)), "union-index-out-of-range"
    )


def map_faults(bad):
    def after_one(name, about, faulty_map, error, body=None, open_question=None):
        faulty = record(TWO, properties=faulty_map, body=body)
        bad(name, about, H + block(2, record(ONE) + faulty), error, open_question=open_question)

    def branch(index):
        return long(1) + text("k") + long(index) + long(0) + long(0)

    after_one(
        "property-branch-past-union",
        "A property's union index is 5; the observed union has five branches.",
        branch(5),
        "union-index-out-of-range",
    )
    after_one("property-branch-negative", "A property's union index is -1.", branch(-1), "union-index-out-of-range")
    after_one(
        "property-branch-past-32-bits",
        "A property's union index is 2^32, which a cast to 32 bits turns into 0.",
        branch(1 << 32),
        "union-index-out-of-range",
    )
    documented = record(TWO, properties=long(1) + text("k") + long(4) + long(0))
    bad(
        "null-property-in-documented-schema",
        "A property's union index is 4, which only the observed schema has.",
        header(DOCUMENTED) + block(2, record(ONE, FOUR) + documented),
        "union-index-out-of-range",
        form="documented",
    )
    system = record(TWO, system=long(1) + text("k") + long(4) + long(0))
    bad(
        "null-system-property",
        "A system property's union index is 4. Neither schema allows null there.",
        H + block(2, record(ONE) + system),
        "union-index-out-of-range",
    )
    after_one(
        "property-key-not-utf8",
        "A property's key is not UTF-8.",
        long(1) + raw(b"\xff") + long(0) + long(0) + long(0),
        "invalid-utf8",
        open_question=TEXT,
    )
    value = text("k") + long(2) + raw(b"\xff")
    after_one(
        "property-string-not-utf8",
        "A string property's value is not UTF-8.",
        long(1) + value + long(0),
        "invalid-utf8",
        open_question=TEXT,
    )
    after_one(
        "order-map-count-before-entries",
        "Two faults in one map: it claims 1,000 entries, and the first one's key has the length -1. The count is checked first.",
        long(1000) + long(-1) + entry("", "string", "sample", FIVE)[1:] + long(0),
        "map-count-exceeds-data",
    )
    after_one(
        "map-count-past-block",
        "A map claims 1,000 entries, more than the block's bytes could hold.",
        long(1000) + KIND + long(0),
        "map-count-exceeds-data",
    )
    nulls = b"".join(entry(key, "null", None, FIVE) for key in "abcdefgh")
    after_one(
        "map-count-past-declared-size",
        "A map block holds the 8 entries it claims, but declares 13 bytes, too few for any 8 entries.",
        long(-8) + long(13) + nulls + long(0),
        "map-count-exceeds-data",
        open_question=STRICT,
    )
    after_one(
        "map-count-lowest-long",
        "A map block's count is the lowest long, whose absolute value does not fit in a long.",
        long(INT64_MIN) + long(len(KIND)) + KIND + long(0),
        "map-count-overflow",
    )
    after_one(
        "map-block-size-too-large",
        "A map block's size is one byte more than its entries take.",
        long(-1) + long(len(KIND) + 1) + KIND + long(0),
        "map-block-size-mismatch",
        open_question=STRICT,
    )
    after_one(
        "map-block-size-too-small",
        "A map block's size is one byte less than its entries take.",
        long(-1) + long(len(KIND) - 1) + KIND + long(0),
        "length-exceeds-input",
        open_question=STRICT,
    )
    after_one(
        "map-block-size-negative", "A map block's size is -1.", long(-1) + long(-1) + KIND + long(0), "negative-length"
    )
    double = text("k") + long(1) + bytes(3)
    after_one("double-cut-short", "The block ends inside a double.", long(1) + double, "truncated", body=b"")


def deflate_faults(bad):
    d = header(codec=b"deflate")
    good = d + block(1, stored(record(ONE)))

    def after_one(name, about, stream, error, open_question=None):
        data = good + block(1, stream)
        bad(name, about, data, error, [ONE], codec="deflate", open_question=open_question)

    stream = stored(record(TWO))
    after_one(
        "deflate-corrupt",
        "The second block's stream starts with a reserved deflate block type.",
        b"\x07" + stream[1:],
        "deflate-corrupt",
    )
    bad(
        "deflate-no-records-but-data",
        "The second block claims no records, but its stream holds one.",
        good + block(0, stream),
        "block-trailing-bytes",
        [ONE],
        codec="deflate",
        open_question=STRICT,
    )
    zeros = event(2, body=b"zeros" + bytes(10))
    after_one(
        "deflate-distance-too-far",
        "The second block's stream copies ten bytes from before its start. A decompressor that gives zeros for them makes an "
        "event that looks sound.",
        zeros_from_before(record(zeros)[:-10]),
        "deflate-corrupt",
    )
    after_one(
        "deflate-cut-short",
        "The second block's stored stream lacks its last four data bytes.",
        stream[:-4],
        "deflate-corrupt",
    )
    after_one(
        "deflate-no-end-code",
        "The second block's stream has a block that defines no code for its end, so it can never end.",
        bytes.fromhex("05208004ffdb"),
        "deflate-corrupt",
    )
    after_one(
        "deflate-no-code-lengths",
        "The second block's stream has a block whose code for the code lengths is empty.",
        bytes.fromhex("05000000"),
        "deflate-corrupt",
    )
    after_one(
        "deflate-repeat-without-length",
        "The second block's stream has a block whose first code length says to repeat the one before it.",
        bytes.fromhex("0560020440"),
        "deflate-corrupt",
    )
    after_one(
        "deflate-bytes-after-stream",
        "Three bytes follow the end of the second block's stream.",
        stream + b"\x00\x00\x00",
        "deflate-trailing-data",
        STRICT,
    )


def departure_cases():
    """Files that are not in the form seen so far. A case that is not valid Avro says so."""

    def departs(name, about, data, question=None, events=(), **more):
        case(f"departures/{name}", about, data, events, open_question=question, **more)

    body = events_block(ONE)
    departs("schema-doc-added", "The schema has a doc attribute.", header(schema(doc="An event.")) + body, events=[ONE])
    departs(
        "schema-spaces",
        "The schema's text has other white space.",
        header(json.dumps(json.loads(OBSERVED), indent=1)) + body,
        events=[ONE],
    )

    def unexpected(name, about, writer, question=None, data=None):
        """`data` is the block's one datum, written with the schema; by default, the usual record."""
        data = header(writer) + block(1, record(ONE) if data is None else data)
        departs(name, about, data, question, error="unexpected-schema", form=None, codec=None)

    unexpected(
        "schema-field-added",
        "The schema has a seventh field.",
        schema(extra=[{"name": "Extra", "type": "long"}]),
        data=record(ONE) + long(7),
    )
    logical = "Whether a logical type that Avro says to ignore leaves the schema expected (#114)."
    plain = '{"name":"SequenceNumber","type":"long"}'

    def number(**attributes):
        return OBSERVED.replace(plain, json.dumps({"name": "SequenceNumber", "type": {"type": "long", **attributes}}))

    departs(
        "schema-type-as-object",
        "SequenceNumber's type is an object that says only long.",
        header(number()) + body,
        events=[ONE],
    )
    unexpected(
        "schema-logical-type",
        "SequenceNumber is a long with the logical type timestamp-millis.",
        number(logicalType="timestamp-millis"),
    )
    departs(
        "schema-logical-type-unknown",
        "SequenceNumber is a long with a logical type that Avro does not define, which Avro says to ignore.",
        header(number(logicalType="made-up")) + body,
        logical,
        [ONE],
    )
    departs(
        "schema-logical-type-misplaced",
        "SequenceNumber is a long with the logical type date, which Avro defines for int only and says to ignore here.",
        header(number(logicalType="date")) + body,
        logical,
        [ONE],
    )
    departs(
        "schema-logical-type-on-field",
        "The attribute logicalType is on the field SequenceNumber, beside its name, and not on its type.",
        header(OBSERVED.replace(plain, plain[:-1] + ',"logicalType":"timestamp-millis"}')) + body,
        events=[ONE],
    )
    unexpected(
        "schema-logical-type-in-map",
        "The long in the SystemProperties union has the logical type timestamp-millis.",
        schema(system=[{"type": "long", "logicalType": "timestamp-millis"}, *FOUR[1:]]),
    )
    departs(
        "long-not-shortest",
        "The sequence number, 1, is written in two bytes; one is enough.",
        H + block(1, b"\x82\x00" + record(ONE)[1:]),
        "Whether a long must be written in as few bytes as it can be (#20).",
        [ONE],
    )
    unexpected(
        "schema-fields-swapped",
        "Offset and EnqueuedTimeUtc have changed places, in the schema and in the record.",
        schema(swap=True),
        data=record(ONE, offset=text(ONE["enqueued_time_utc"]), time=text(ONE["offset"])),
    )
    unexpected("schema-field-renamed", "Offset is named Position.", OBSERVED.replace('"Offset"', '"Position"'))
    unexpected("schema-record-renamed", "The record is named Event.", OBSERVED.replace('"EventData"', '"Event"'))
    unexpected(
        "schema-field-type-changed",
        "EnqueuedTimeUtc is a long.",
        OBSERVED.replace('"EnqueuedTimeUtc","type":"string"', '"EnqueuedTimeUtc","type":"long"'),
        data=record(ONE, time=long(1_797_546_074_123)),
    )
    unexpected(
        "schema-union-reordered",
        "null comes first in the Properties union.",
        schema(properties=["null", *FOUR]),
        data=record(ONE, union=["null", *FOUR]),
    )
    unexpected("schema-null-system-property", "The SystemProperties union has null as well.", schema(system=FIVE))
    unexpected("schema-not-a-record", "The writer schema is one string.", '"string"', data=text("text"))
    departs(
        "codec-snappy",
        "A codec Spruit does not support.",
        header(codec=b"snappy") + block(1, snappy(record(ONE))),
        error="unsupported-codec",
        form=None,
        codec=None,
    )

    as_stored = " A decoder returns the text as stored. The reader never uses it (EVENT-4)."
    for name, about, stored_text in [
        (
            "time-day-first",
            "The enqueued time is day first.",
            "17/12/2026 10:21:14 PM",
        ),
        ("time-iso-8601", "The enqueued time is in ISO 8601.", "2026-12-17T22:21:14.123Z"),
        (
            "times-disagree",
            "The enqueued time is a second later than x-opt-enqueued-time cut to whole seconds.",
            "12/17/2026 10:21:15 PM",
        ),
    ]:
        e = event(1, enqueued_time_utc=stored_text)
        departs(name, about + as_stored, H + events_block(e), events=[e])
    e = event(1, offset="1:100")
    about = "The offset is not only decimal digits. A decoder returns the text as stored. The reader keeps it as it is, and reports a form it has not seen before (EVENT-5)."
    departs("offset-not-digits", about, H + events_block(e), events=[e])
    e = event(1, system_properties=[])
    departs(
        "no-enqueued-milliseconds",
        "The event has no x-opt-enqueued-time. The reader takes the time from nowhere else, and stops with an error (EVENT-4).",
        H + events_block(e),
        events=[e],
    )
    e = event(1, properties=[("k", "long", 1), ("k", "long", 2)])
    departs(
        "property-key-repeated",
        "A key appears twice. A decoder returns both entries, in the order stored. The reader drops every value of that key (EVENT-15).",
        H + events_block(e),
        events=[e],
    )
    e = event(1, system_properties=[*ONE["system_properties"], ("k", "long", 1), ("k", "long", 2)])
    departs(
        "system-property-key-repeated",
        "A system property's key appears twice. A decoder returns both entries, in the order stored. The reader drops every value of that key (EVENT-15).",
        H + events_block(e),
        events=[e],
    )
    e = event(-1, offset="100")
    departs(
        "sequence-number-negative",
        "The sequence number is -1. A decoder returns it as stored.",
        H + events_block(e),
        events=[e],
    )
    departs(
        "header-key-added",
        "The header has a third key.",
        header(extra=[(b"writer", b"test")]) + body,
        events=[ONE],
    )

    departs(
        "header-key-twice",
        "The header has a third key, twice.",
        header(extra=[(b"writer", b"test"), (b"writer", b"other")]) + body,
        "Whether a decoder passes over a header key that it does not know when it is repeated (#114).",
        [ONE],
    )

    empty = " What an empty window's file looks like with deflate is not known (#20)."
    d = header(codec=b"deflate")
    departs(
        "empty-header-only",
        "A header and no block, which Avro does not allow. A file cut after its header looks the same. No real file seen "
        "so far has this layout.",
        H,
        "Whether a decoder refuses it (#20).",
        error="truncated",
    )
    departs(
        "empty-two-blocks",
        "A header and two blocks of no records. No real file seen so far has this layout.",
        H + EMPTY + EMPTY,
    )
    departs(
        "empty-deflate-empty-stream",
        "Deflate: a block of no records, whose stream decompresses to nothing." + empty,
        d + block(0, stored(b"")),
        codec="deflate",
    )
    departs(
        "empty-deflate-then-events",
        "Deflate: a block of no records, whose stream decompresses to nothing, and then a block of one record.",
        d + block(0, stored(b"")) + block(1, stored(record(ONE))),
        events=[ONE],
        codec="deflate",
    )
    departs(
        "empty-deflate-no-bytes",
        "Deflate: a block of no records and no stored bytes, so not even a deflate stream. Not valid Avro." + empty,
        d + EMPTY,
        "Whether a decoder takes a block of no records and no stored bytes as empty (#20).",
        codec="deflate",
        error="deflate-corrupt",
    )


def with_attribute(name, value):
    """The observed schema with one more attribute of the record, whose value is given as JSON text."""
    return f'{OBSERVED[:-1]},"{name}":{value}}}'


def schema_cases():
    """Schemas that the prototypes do not read by the specification's rules, since they leave them to Avro libraries."""

    def judged(name, about, writer, error=None, data=None, question=None):
        """`data` is the block's one datum, written with the schema; by default, the usual record."""
        file = header(writer) + block(1, record(ONE) if data is None else data)
        if error is None:
            case(f"schemas/{name}", about, file, [ONE], open_question=question)
        else:
            case(f"schemas/{name}", about, file, error=error, form=None, codec=None, open_question=question)

    schemas_not_readable(judged)
    schemas_by_name_and_type(judged)
    schemas_with_logical_types(judged)
    schemas_with_unchecked_attributes(judged)
    order_member_twice_before_name()
    order_schema_before_block()


def schemas_not_readable(judged):
    def bad(name, about, writer):
        judged(name, about, writer, "invalid-schema")

    name = '"name":"EventData"'
    bad(
        "member-twice",
        "The record has the member name twice, with the same value.",
        OBSERVED.replace(name, f"{name},{name}"),
    )
    bad(
        "member-twice-by-escape",
        "The record has the member name twice, once with its first letter written as an escape.",
        OBSERVED.replace(name, name + ',"\\u006eame":"EventData"'),
    )
    bad(
        "member-twice-in-attribute",
        "An attribute that a decoder passes over holds, in a list, an object with a member twice.",
        with_attribute("sample", '[{"a":1,"a":2}]'),
    )
    judged(
        "members-alike",
        "An attribute that a decoder passes over holds an object with two members whose names look alike: \u00e9 as one character, "
        "and as an e with an accent after it. They are two names.",
        with_attribute("sample", '{"\\u00e9":1,"e\\u0301":2}'),
    )
    bad(
        "levels-65",
        "Objects and arrays are nested 65 deep, in an attribute that a decoder passes over.",
        with_attribute("sample", "[" * 64 + "]" * 64),
    )
    judged(
        "levels-64",
        "Objects and arrays are nested 64 deep, the record's own object included. That is as deep as is allowed.",
        with_attribute("sample", "[" * 63 + "]" * 63),
    )
    bad(
        "half-surrogate-pair",
        "The record's doc has an escape that is half of a surrogate pair.",
        with_attribute("doc", '"\\ud800"'),
    )
    bad(
        "half-surrogate-pair-in-list",
        "An attribute that a decoder passes over holds a list with a text that is half of a surrogate pair.",
        with_attribute("sample", '["\\ud800"]'),
    )
    judged(
        "surrogate-pair",
        "The record's doc has a character written as two escapes, which are the two halves of a surrogate pair.",
        with_attribute("doc", '"\\ud83d\\ude00"'),
    )
    judged(
        "number-too-large",
        "An attribute that a decoder passes over holds a number that is too large for 64 bits of floating point.",
        with_attribute("sample", "1e400"),
    )
    bad("tab-in-text", "The record's doc has a tab that is not written as an escape.", with_attribute("doc", '"a\tb"'))
    bad("byte-order-mark", "The schema's text starts with a byte order mark.", "\ufeff" + OBSERVED)
    bad("comma-at-end", "A comma follows the last field.", OBSERVED[:-2] + ",]}")
    bad("text-after-end", "Two brackets follow the schema.", OBSERVED + "{}")


def schemas_by_name_and_type(judged):
    def unexpected(name, about, writer, data=None):
        judged(name, about, writer, "unexpected-schema", data)

    names = '"name":"EventData","namespace":"Microsoft.ServiceBus.Messaging"'
    judged(
        "full-name-in-name",
        "The record's name is its full name. The namespace beside it is another one, and Avro ignores it.",
        OBSERVED.replace(names, '"name":"Microsoft.ServiceBus.Messaging.EventData","namespace":"another"'),
    )
    judged(
        "name-with-escape",
        "The first letter of the field name Offset is written as an escape.",
        OBSERVED.replace('"Offset"', '"\\u004fffset"'),
    )
    judged(
        "member-with-escape",
        "The first letter of the record's member type is written as an escape.",
        OBSERVED.replace('"type":"record"', '"\\u0074ype":"record"'),
    )
    unexpected(
        "record-type-as-object",
        "The type of the schema itself is an object whose type is record.",
        OBSERVED.replace('"type":"record"', '"type":{"type":"record"}'),
    )
    unexpected("namespace-changed", "The record has another namespace.", OBSERVED.replace("ServiceBus", "Other"))
    unexpected(
        "namespace-missing",
        "The record has no namespace.",
        OBSERVED.replace(',"namespace":"Microsoft.ServiceBus.Messaging"', ""),
    )
    unexpected(
        "namespace-not-text",
        "The record's namespace is a number.",
        OBSERVED.replace('"Microsoft.ServiceBus.Messaging"', "5"),
    )
    unexpected(
        "field-name-not-allowed",
        "A field's name, Off-set, is not one that Avro allows. The text is JSON all the same.",
        OBSERVED.replace('"Offset"', '"Off-set"'),
    )
    body = ',{"name":"Body","type":["null","bytes"]}'
    unexpected(
        "field-missing",
        "The schema has no field Body, and neither has the record.",
        OBSERVED.replace(body, ""),
        data=record(ONE, body=b""),
    )
    unexpected(
        "field-twice",
        "The schema has the field Body twice, which Avro does not allow, and so has the record.",
        OBSERVED.replace(body, body + body),
        data=record(ONE) + long(1) + raw(ONE["body"]),
    )
    unexpected(
        "body-union-reversed",
        "In the union of Body, bytes comes before null.",
        OBSERVED.replace('["null","bytes"]}]', '["bytes","null"]}]'),
        data=record(ONE, body=long(0) + raw(ONE["body"])),
    )
    unexpected(
        "type-two-objects-deep",
        "A member of the SystemProperties union is an object whose type is an object, which Avro does not allow.",
        schema(system=[{"type": {"type": "long"}}, *FOUR[1:]]),
    )


def order_member_twice_before_name():
    name = '"name":"Event"'
    case(
        "schemas/order-member-twice-before-name",
        "Two faults: the record has the member name twice, and it is not the expected one. That the text can be read is "
        "checked first.",
        header(OBSERVED.replace('"name":"EventData"', f"{name},{name}")) + block(1, record(ONE)),
        error="invalid-schema",
        form=None,
        codec=None,
    )


def order_schema_before_block():
    case(
        "schemas/order-schema-before-block",
        "Two faults: an unexpected schema, and a first block whose record count is -1. The schema is checked first.",
        header(OBSERVED.replace('"EventData"', '"Event"')) + block(-1, b""),
        error="unexpected-schema",
        form=None,
        codec=None,
    )


def schemas_with_logical_types(judged):
    offset = '"Offset","type":"string"'
    body = '["null","bytes"]'

    def with_type(old, name, **attributes):
        kind = json.dumps({"type": name, **attributes}, separators=(",", ":"))
        return OBSERVED.replace(old, old.replace(f'"{name}"', kind))

    logical = "Whether a logical type that Avro says to ignore leaves the schema expected (#114)."
    small = record(ONE, body=long(1) + raw(b"\x05"))
    judged(
        "logical-uuid",
        "Offset is a string with the logical type uuid.",
        with_type(offset, "string", logicalType="uuid"),
        "unexpected-schema",
        data=record(ONE, offset=text("01234567-89ab-4def-8123-456789abcdef")),
    )
    judged(
        "logical-decimal",
        "The bytes of Body have the logical type decimal.",
        with_type(body, "bytes", logicalType="decimal", precision=9, scale=2),
        "unexpected-schema",
        data=small,
    )
    judged(
        "logical-decimal-unsound",
        "The bytes of Body have the logical type decimal, with a scale greater than its precision. Avro says that a reader "
        "should ignore that. A decoder refuses it all the same.",
        with_type(body, "bytes", logicalType="decimal", precision=2, scale=9),
        "unexpected-schema",
        data=small,
        question="Whether a decimal whose precision and scale make no sense is refused, or ignored as Avro says (#114).",
    )
    judged(
        "logical-type-not-text",
        "Offset is a string whose logicalType is a number.",
        with_type(offset, "string", logicalType=5),
        question=logical,
    )


def schemas_with_unchecked_attributes(judged):
    """Each has one attribute whose value Avro does not allow. It decides nothing about the stored bytes, so the schema is
    still the observed one."""
    number = '{"name":"SequenceNumber","type":"long"'
    passed = " Avro does not allow that, and a decoder passes over it."
    judged("doc-not-text", "The record's doc is a number." + passed, with_attribute("doc", "5"))
    judged("aliases-not-texts", "The record's aliases hold a number." + passed, with_attribute("aliases", "[5]"))
    judged(
        "unknown-order",
        "The order of the field SequenceNumber is sideways." + passed,
        OBSERVED.replace(number, number + ',"order":"sideways"'),
    )
    judged(
        "default-of-other-type",
        "The default of the field SequenceNumber, a long, is a string." + passed,
        OBSERVED.replace(number, number + ',"default":"x"'),
    )


def batch_count(*events):
    """What events count towards `batch-bytes` (CAP-31)."""
    total = 0
    for e in events:
        total += 96 + len(e["offset"].encode()) + len(e["enqueued_time_utc"].encode()) + len(e["body"] or b"")
        for key, kind, value in [*e["system_properties"], *e["properties"]]:
            data = {"string": lambda: value.encode(), "bytes": lambda: value}.get(kind, bytes)()
            total += 40 + len(key.encode()) + len(data)
    return total


def limit_cases():
    """For each limit, one file that reaches it and is read, and the same file with a limit of one less."""

    def both(limit, value, about, data, before, events, **more):
        case(f"limits/{limit}-reached", f"{about} The limit is as many.", data, events, limits={limit: value}, **more)
        if before is None:
            more = {"form": None, "codec": None}
        about = f"{about} The limit is one less."
        case(f"limits/{limit}-exceeded", about, data, before or (), limits={limit: value - 1}, limit=limit, **more)

    two, d = record(ONE) + record(TWO), header(codec=b"deflate")
    good = H + events_block(ONE, TWO)
    schema_bytes = len(OBSERVED.encode())
    both(
        "metadata-entries",
        3,
        "A header with three entries.",
        header(extra=[(b"k", b"v")]) + events_block(ONE),
        None,
        [ONE],
    )
    both(
        "metadata-entry-bytes",
        schema_bytes,
        f"A header whose longest value, the schema, has {schema_bytes} bytes.",
        H + events_block(ONE),
        None,
        [ONE],
    )
    both("block-records", 2, "A block of two records.", good, [], [ONE, TWO])
    both("block-bytes", len(two), f"A block of {len(two)} bytes.", good, [], [ONE, TWO])
    both(
        "decompressed-block-bytes",
        len(two),
        f"A deflate block that holds {len(two)} bytes.",
        d + block(2, stored(two)),
        [],
        [ONE, TWO],
        codec="deflate",
    )
    both(
        "decompressed-file-bytes",
        3 * len(record(ONE)),
        "Three deflate blocks that hold as many bytes each. All of them count, the third one too.",
        d + b"".join(block(1, stored(record(e))) for e in (ONE, TWO, THREE)),
        [ONE, TWO],
        [ONE, TWO, THREE],
        codec="deflate",
    )
    three = event(2, properties=[("a", "long", 1), ("b", "long", 2), ("c", "long", 3)])
    both(
        "map-entries",
        3,
        "The second event has three properties.",
        H + events_block(ONE, three),
        [],
        [ONE, three],
    )
    kinds = event(
        2,
        system_properties=[("a", "long", 1), ("b", "bytes", b"four")],
        properties=[("c", "string", "é"), ("d", "null", None), ("e", "double", 0.5)],
    )
    count = batch_count(ONE, kinds)
    both(
        "batch-bytes",
        count,
        f"Two events that count {count}: 96 for each, 40 for each property, and the bytes of their texts, keys, byte "
        "strings and bodies.",
        H + events_block(ONE, kinds),
        [],
        [ONE, kinds],
    )
    limit_order_cases(d, two)


def limit_order_cases(d, two):
    """What comes first when a file goes over a limit and has another fault, or goes over two limits (CAP-32)."""

    def order(name, about, data, limits, **more):
        case(f"limits/{name}", about, data, limits=limits, **more)

    order(
        "order-length-before-its-limit",
        "The block's size is past the end of the file, and over its limit.",
        H + long(2) + long(len(two) + 1) + two,
        {"block-bytes": 1},
        error="length-exceeds-input",
    )
    order(
        "order-block-records-before-size",
        "The block's record count is over its limit, and its size is negative.",
        H + block(2, two, size=-1),
        {"block-records": 1},
        limit="block-records",
    )
    order(
        "order-block-bytes-before-sync-marker",
        "The block's data is over its limit, and its sync marker differs from the header's.",
        H + block(2, two, sync=OTHER_SYNC),
        {"block-bytes": len(two) - 1},
        limit="block-bytes",
    )
    over = record(ONE, properties=long(3) + b"\x00\x00" + long(0), body=b"")
    order(
        "order-map-entries-before-bytes",
        "A property map claims more entries than its limit, and more than the block's bytes can hold.",
        H + block(1, over),
        {"map-entries": 2},
        limit="map-entries",
    )
    order(
        "order-map-size-before-entries",
        "A property map's block claims more entries than their limit, and its size is negative.",
        H + block(1, record(ONE, properties=long(-3) + long(-1) + KIND + long(0))),
        {"map-entries": 2},
        error="negative-length",
    )
    split = long(1) + KIND + long(1) + KIND + long(0)
    order(
        "map-entries-of-all-blocks",
        "The two blocks of a property map have one entry each. They count together.",
        H + block(1, record(ONE, properties=split)),
        {"map-entries": 1},
        limit="map-entries",
    )
    size = len(two)
    order(
        "order-decompressed-limits-equal",
        "The deflate block goes over two limits that are equal: its own names the error.",
        d + block(2, stored(two)),
        {"decompressed-block-bytes": size - 1, "decompressed-file-bytes": size - 1},
        limit="decompressed-block-bytes",
        codec="deflate",
    )
    order(
        "order-smaller-decompressed-limit",
        "The deflate block goes over two limits: the smaller one, the file's, names the error.",
        d + block(2, stored(two)),
        {"decompressed-block-bytes": size - 1, "decompressed-file-bytes": size - 2},
        limit="decompressed-file-bytes",
        codec="deflate",
    )
    order(
        "order-decompressed-limit-before-trailing-data",
        "The deflate stream goes over the limit, and three bytes follow its end.",
        d + block(2, stored(two) + bytes(3)),
        {"decompressed-block-bytes": size - 1},
        limit="decompressed-block-bytes",
        codec="deflate",
    )
    order(
        "decompressed-limits-without-deflate",
        "The limits on decompressed bytes are for the codec deflate. This file has the codec null.",
        H + block(2, two),
        {"decompressed-block-bytes": 1, "decompressed-file-bytes": 1},
        events=[ONE, TWO],
    )


def more_limit_cases():
    """What a limit counts over more than one block, and the smaller limit in a later block."""
    d, one = header(codec=b"deflate"), record(ONE)
    pairs = [raw(k) + raw(v) for k, v in metadata()]
    split = b"Obj\x01" + long(1) + pairs[0] + long(1) + pairs[1] + long(0) + SYNC
    case(
        "limits/metadata-entries-of-all-blocks",
        "The two blocks of the header's metadata have one entry each. They count together.",
        split + events_block(ONE),
        form=None,
        codec=None,
        limits={"metadata-entries": 1},
        limit="metadata-entries",
    )
    case(
        "limits/block-bytes-with-deflate",
        "The limit on a block's stored bytes is for a deflate block too, and comes before its stream is looked at.",
        d + block(1, b"\x07" + stored(one)),
        codec="deflate",
        limits={"block-bytes": len(one)},
        limit="block-bytes",
    )
    two = record(ONE) + record(TWO)
    case(
        "limits/order-decompressed-limits-equal-later",
        "The first deflate block leaves the file as much as the block's own limit. The second block goes over both, and its "
        "own names the error.",
        d + block(1, stored(one)) + block(2, stored(two)),
        [ONE],
        codec="deflate",
        limits={"decompressed-block-bytes": len(two) - 1, "decompressed-file-bytes": len(one) + len(two) - 1},
        limit="decompressed-block-bytes",
    )


def batch_order_cases():
    """An event counts towards `batch-bytes` as it is read, so each part of it can come before a fault in what follows."""

    def order(name, about, record_bytes, count, records=1):
        limits = {"batch-bytes": count - 1}
        case(f"limits/{name}", about, H + block(records, record_bytes), limits=limits, limit="batch-bytes")

    first_fields = batch_count(event(1, system_properties=[], properties=[], body=None))
    order(
        "order-batch-bytes-after-first-fields",
        "The event's first three fields take it over the limit. Its first property map has a faulty count.",
        record(ONE, system=long(INT64_MIN)),
        first_fields,
    )
    key, kind, value = ONE["system_properties"][0]
    two_entries = long(2) + entry(key, kind, value, FOUR) + text("k") + long(9) + long(1) + long(0)
    order(
        "order-batch-bytes-after-property",
        "The event's first property takes it over the limit. Its second one has a type outside the union.",
        record(ONE, system=two_entries),
        batch_count(event(1, properties=[], body=None)),
    )
    case(
        "limits/order-property-type-before-batch-bytes",
        "The event's second property would take it over the limit, but its type is outside the union.",
        H + block(1, record(ONE, system=two_entries)),
        error="union-index-out-of-range",
        limits={"batch-bytes": batch_count(event(1, properties=[], body=None))},
    )
    two_entries = long(2) + KIND + text("k") + long(9) + long(0)
    in_second_map = batch_count(event(1, body=None))
    order(
        "order-batch-bytes-in-second-map",
        "The first entry of the event's second property map takes it over the limit. The next one has a type outside the "
        "union.",
        record(ONE, properties=two_entries),
        in_second_map,
    )
    case(
        "limits/order-property-type-in-second-map",
        "The second entry of the event's second property map would take it over the limit, but its type is outside the union.",
        H + block(1, record(ONE, properties=two_entries)),
        error="union-index-out-of-range",
        limits={"batch-bytes": in_second_map},
    )
    order(
        "order-batch-bytes-after-body",
        "The first event's body takes it over the limit. The second event starts with a number that is too long.",
        record(ONE) + b"\xff" * 11 + record(TWO),
        batch_count(ONE),
        records=2,
    )


def real_problems():
    """What is wrong in the folder of the real files. Each has its hash, so that no made file can take its place."""
    wanted = {f"{name}.{kind}" for name in REAL_FILES for kind in ("avro", "json")}
    present = {p.name for p in REAL.iterdir()}
    problems = [f"missing real case: real/{name}" for name in sorted(wanted - present)]
    problems += [f"unexpected file: real/{name}" for name in sorted(present - wanted)]
    if problems:
        return problems
    for name, (count, sha256) in REAL_FILES.items():
        path = REAL / f"{name}.avro"
        expected = json.loads(path.with_suffix(".json").read_text())
        result = (expected["schema"], expected["codec"], expected["error"], len(expected["events"]))
        if result != ("observed", "null", None, count):
            problems.append(f"another schema, codec, error or number of events: real/{name}.json")
        if hashlib.sha256(path.read_bytes()).hexdigest() != sha256:
            problems.append(f"not the file that Capture wrote: real/{name}.avro")
        elif made_again(path, expected["events"]) != path.read_bytes():
            problems.append(f"the events of real/{name}.json give other bytes than real/{name}.avro has")
    return problems


def made_again(path, events):
    """A real file, made by this script from the events that it should give, with the file's own sync marker."""
    blocks = [events_block(*(made_event(e) for e in events))] if events else [block(0, b"")]
    return (header() + b"".join(blocks)).replace(SYNC, path.read_bytes()[-len(SYNC) :])


def made_event(stored):
    def pairs(key):
        return [(name, kind, value) for name, typed in stored[key] for kind, value in typed.items()]

    return stored | {
        "system_properties": pairs("system_properties"),
        "properties": pairs("properties"),
        "body": bytes.fromhex(stored["body"]),
    }


def main():
    valid_cases()
    malformed_cases()
    departure_cases()
    schema_cases()
    limit_cases()
    more_limit_cases()
    batch_order_cases()
    wanted = {}
    for name, (data, expected) in CASES.items():
        wanted[OUT / f"{name}.avro"] = data
        wanted[OUT / f"{name}.json"] = (json.dumps(expected, indent=2, ensure_ascii=False) + "\n").encode()
    present = {p for p in OUT.rglob("*") if p.suffix in (".avro", ".json") and p.parent != REAL}
    if sys.argv[1:] == ["--check"]:
        stale = [p for p, data in wanted.items() if p not in present or p.read_bytes() != data]
        problems = sorted({*stale, *(present - set(wanted))})
        for path in problems:
            print(f"out of date: {path.relative_to(OUT)}")
        real = real_problems()
        for problem in real:
            print(problem)
        return 1 if problems or real else 0
    if sys.argv[1:]:
        print(__doc__)
        return 2
    for path, data in wanted.items():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)
    for path in present - set(wanted):
        print(f"not made by this script, left alone: {path.relative_to(OUT)}")
    print(f"{len(CASES)} cases, {sum(len(d) for d in wanted.values())} bytes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
