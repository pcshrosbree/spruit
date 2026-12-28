"""Reads the bytes of one message as the event model says, for make_live_cases.py and check_pairs.py: an event, one that cannot be read, or
an error that ends the read (spec/event-model.md, EVENT-4 to EVENT-6, EVENT-9 to EVENT-15, EVENT-17, EVENT-20 and
EVENT-21).

It knows the AMQP types and texts that the cases use, and says so if a case needs another one.
"""

import datetime
import uuid

from make_stream_cases import FIELDS, FIRST_TIME, HUB_NAMES, LAST_TIME, need

EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.UTC)
NUMBER, OFFSET, TIME = "x-opt-sequence-number", "x-opt-offset", "x-opt-enqueued-time"
PARTITION_KEY, KAFKA_KEY = "x-opt-partition-key", "x-opt-kafka-key"
# The fields of the properties section, in AMQP's order.
FIELD_ORDER = ["message-id", "user-id", "to", "subject", "reply-to", "correlation-id", "content-type"]
FIELD_ORDER += ["content-encoding", "absolute-expiry-time", "creation-time", "group-id", "group-sequence"]
FIELD_ORDER += ["reply-to-group-id"]
# Each type code with its name. The first digit says how the value's length is given.
TYPES = {0x40: "null", 0x41: "true", 0x42: "false", 0x43: "uint", 0x44: "ulong", 0x45: "list"}
TYPES |= {0x50: "ubyte", 0x51: "byte", 0x52: "uint", 0x53: "ulong", 0x54: "int", 0x55: "long", 0x56: "boolean"}
TYPES |= {0x60: "ushort", 0x61: "short", 0x70: "uint", 0x71: "int", 0x72: "float", 0x73: "char", 0x74: "decimal32"}
TYPES |= {0x80: "ulong", 0x81: "long", 0x82: "double", 0x83: "timestamp", 0x84: "decimal64"}
TYPES |= {0x94: "decimal128", 0x98: "uuid", 0xA0: "binary", 0xB0: "binary", 0xA1: "string", 0xB1: "string"}
TYPES |= {0xA3: "symbol", 0xB3: "symbol", 0xC0: "list", 0xD0: "list", 0xC1: "map", 0xD1: "map"}
TYPES |= {0xE0: "array", 0xF0: "array"}
WIDTHS = {4: 0, 5: 1, 6: 2, 7: 4, 8: 8, 9: 16}
SIGNED = {"byte", "short", "int", "long"}
UNSIGNED = {"ubyte", "ushort", "uint", "ulong"}
HEADER, ANNOTATIONS, PROPERTIES, APPLICATION, DATA, SEQUENCE, VALUE, FOOTER = (
    0x70,
    0x72,
    0x73,
    0x74,
    0x75,
    0x76,
    0x77,
    0x78,
)
WRONG = object()
# Texts that EVENT-9 replaces or drops.
SPECIAL = ("9999-12-31T23:59:59.9999999", "0001-01-01T00:00:00.0000000")
LOST = " cannot be converted to an Avro type"


class Fault(Exception):
    """Nobody can tell how the message goes on from here."""


class Bytes:
    """A part of the message, read from its beginning to its end."""

    def __init__(self, data):
        self.data, self.at = data, 0

    def take(self, count):
        if self.at + count > len(self.data):
            raise Fault("a value runs past the end")
        self.at += count
        return self.data[self.at - count : self.at]

    def left(self):
        return self.at < len(self.data)

    def value(self):
        """The next value: its type, and its bytes without the type and the length."""
        code = self.take(1)[0]
        if code == 0:
            self.value()
            self.value()
            return "described", b""
        if code not in TYPES:
            raise Fault("a type that AMQP does not have")
        width = WIDTHS.get(code >> 4)
        if width is None:
            width = int.from_bytes(self.take(4 if code >> 4 in (0xB, 0xD, 0xF) else 1), "big")
            return TYPES[code], self.take(width) if code >> 4 < 0xC else bytes([code]) + self.take(width)
        return TYPES[code], self.take(width)


def entries(kind, data, most=None):
    """The values inside a list or a map, one at a time, so that those before a fault are read. If there are more than
    `most`, the rest is passed over without a look."""
    if kind == "list" and not data:
        return
    inside = Bytes(data[1:])
    count = int.from_bytes(inside.take(4 if data[0] >> 4 == 0xD else 1), "big")
    for place in range(count):
        if place == most:
            return
        yield inside.value()
    if inside.left():
        raise Fault("bytes are left")


def pairs(data):
    values = entries("map", data)
    for key in values:
        value = next(values, None)
        if value is None:
            raise Fault("a key has no value")
        yield key, value


def text(kind, data):
    try:
        return data.decode("ascii" if kind == "symbol" else "utf-8")
    except UnicodeDecodeError:
        return WRONG


def name_of(key):
    """The key as a text, or WRONG if it cannot be used (EVENT-21)."""
    return text(*key) if key[0] in ("string", "symbol") else WRONG


def moment(data):
    milliseconds = int.from_bytes(data, "big", signed=True)
    need(FIRST_TIME <= milliseconds <= LAST_TIME, "the cases have no rule for a timestamp outside the years 1 to 9999")
    return EPOCH + datetime.timedelta(milliseconds=milliseconds)


def converted(value):
    """The value in the common view, and None or the reason why it is dropped (EVENT-9, EVENT-21)."""
    kind, data = value
    if kind in ("true", "false") or kind == "boolean" and data in (b"\x00", b"\x01"):
        return {"long": int(kind == "true" or data == b"\x01")}, None
    if kind in ("string", "symbol"):
        content = text(kind, data)
        if content is WRONG:
            return None, "wrong"
        need(content not in SPECIAL and not content.endswith(LOST), "the cases have no rule for a text of EVENT-9")
        return {"string": content}, None
    if kind == "char":
        number = int.from_bytes(data, "big")
        return ({"string": chr(number)}, None) if number < 0xD800 or 0xDFFF < number < 0x10000 else (None, "wrong")
    if kind == "boolean":
        return None, "wrong"
    if kind == "null":
        return {"null": None}, None
    if kind in SIGNED | UNSIGNED:
        number = int.from_bytes(data, "big", signed=kind in SIGNED)
        return ({"long": number}, None) if number < 2**63 else (None, "type")
    if kind in ("list", "map", "array", "described", "decimal128"):
        return None, "type"
    if kind == "binary":
        return {"bytes": data}, None
    if kind == "uuid":
        return {"string": str(uuid.UUID(bytes=data))}, None
    if kind == "timestamp":
        return {"string": moment(data).isoformat(timespec="microseconds")[:-6] + "0Z"}, None
    need(False, f"the cases have no rule for a {kind}")
    return None


def hub_values(annotations):
    """The number, the time and the offset, each None if it is missing, there twice, or cannot be used."""
    found = {}
    for key, value in annotations:
        if (name := name_of(key)) in (NUMBER, OFFSET, TIME):
            found.setdefault(name, []).append(value)
    single = {name: values[0] for name, values in found.items() if len(values) == 1}
    number, time, offset = single.get(NUMBER), single.get(TIME), single.get(OFFSET)
    number = int.from_bytes(number[1], "big", signed=True) if number and number[0] == "long" else None
    time = int.from_bytes(time[1], "big", signed=True) if time and time[0] == "timestamp" else None
    offset = text(*offset) if offset and offset[0] == "string" else None
    time = None if time is None or not FIRST_TIME <= time <= LAST_TIME else time
    return number, time, None if offset in (None, WRONG, "") else offset


def sections(data):
    """The sections in the order in which they stand: the code of each, its value, and all its bytes."""
    message, last = Bytes(data), 0
    while message.left():
        start = message.at
        if message.take(1) != b"\x00" or message.take(1) != b"\x53":
            raise Fault("a section begins with its code")
        code = message.take(1)[0]
        again = code == last and code in (DATA, SEQUENCE)
        if not HEADER <= code <= FOOTER or code <= last and not again:
            raise Fault("a section is there twice, or in the wrong order")
        if {code, last} <= {DATA, SEQUENCE, VALUE} and not again:
            raise Fault("a message has one kind of body")
        last = code
        value = message.value()
        yield code, value, data[start : message.at]


def dropped_twice(items):
    """The names that are there more than once (EVENT-15)."""
    names = [name_of(key) for key, _ in items]
    return {name for name in names if name is not WRONG and names.count(name) > 1}


def one_map(items, place, dropped):
    """The entries of the application properties, or of the annotations that are left."""
    twice, kept = dropped_twice(items), {}
    dropped |= {(place, name) for name in twice}
    for key, value in items:
        name = name_of(key)
        if name in twice:
            continue
        content, why = converted(value)
        if name is WRONG or why:
            dropped.add((place, None if name is WRONG else name))
        else:
            kept[name] = content
    return kept


def partition_key(items, dropped):
    """EVENT-17. The key of an event sent through Kafka's endpoint goes first."""
    names = [name_of(key) for key, _ in items]
    kafka = [value for (key, value) in items if name_of(key) == KAFKA_KEY]
    if len(kafka) == 1 and kafka[0][0] == "binary":
        content = text("string", kafka[0][1])
        return None if content is WRONG else content
    if PARTITION_KEY not in names:
        return None
    content, why = converted(items[names.index(PARTITION_KEY)][1])
    if names.count(PARTITION_KEY) > 1 or why or "string" not in content:
        dropped.add(("field", "partition-key"))
        return None
    return content["string"]


def id_of(value):
    """A message id or a correlation id as a string (EVENT-11), or the value as it is."""
    kind, data = value
    if kind in SIGNED | UNSIGNED:
        return "string", str(int.from_bytes(data, "big", signed=kind in SIGNED)).encode()
    need(kind != "uuid", "the cases have no rule for a uuid")
    return ("string", data.hex().upper().encode()) if kind == "binary" else value


def fields_of(values, annotations, dropped):
    """The fields of the properties section. An annotation with a field's name fills one that the section has not set."""
    kept = {}
    own = dict(zip(FIELD_ORDER, values, strict=False))
    own = {name: value for name, value in own.items() if value[0] != "null"}
    named = {name_of(key): value for key, value in annotations if name_of(key) in FIELDS}
    for name, value in {**named, **own}.items():
        if name in ("message-id", "correlation-id") and name in own:
            value = id_of(value)
        content, why = converted(value)
        if FIELDS[name] == "time":
            need(value[0] == "timestamp", "the cases have no rule for a time that is no timestamp")
            content = {"time": moment(value[1]).isoformat(timespec="milliseconds")[:-6] + "Z"}
        elif FIELDS[name] == "long" and not why:
            need(0 <= content.get("long", 0) < 2**32, "the cases have no rule for this group sequence")
        if why or FIELDS[name] not in content:
            dropped.add(("field", name))
        else:
            kept[name] = content
    return kept


def read(data):
    """What the reader makes of these bytes, and what it knows: "event" with the common view; "unreadable" with the
    number, the time and the offset; or the name of an error, with those of the three that can be used."""
    annotations, properties, fields, body, fault = [], [], [], [], False
    try:
        for code, (kind, content), whole in sections(data):
            if code in (SEQUENCE, VALUE):
                if code == SEQUENCE and kind != "list":
                    raise Fault("a section has a value of the wrong type")
                body.append(whole)
                continue
            wanted = {ANNOTATIONS: "map", APPLICATION: "map", FOOTER: "map", PROPERTIES: "list", DATA: "binary"}
            need(code in wanted, "the cases have no rule for this section")
            if kind != wanted[code]:
                raise Fault("a section has a value of the wrong type")
            if code == ANNOTATIONS:
                for pair in pairs(content):
                    annotations.append(pair)
            elif code == APPLICATION:
                properties = list(pairs(content))
            elif code == FOOTER:
                list(pairs(content))
            elif code == DATA:
                body.append(content)
            else:
                fields = list(entries("list", content, len(FIELD_ORDER)))
    except Fault:
        fault = True
    number, time, offset = hub_values(annotations)
    enqueued = time
    if time is not None:
        enqueued = (EPOCH + datetime.timedelta(milliseconds=time)).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"
    hub = {"seq": number, "offset": offset, "enqueued": enqueued}
    # The order of EVENT-5.
    for name, error in (
        ("seq", "sequence-number-unusable"),
        ("enqueued", "enqueued-time-unusable"),
        ("offset", "offset-unusable"),
    ):
        if hub[name] is None:
            return error, hub
    if fault:
        return "unreadable", hub
    dropped = set()
    # EVENT-12: only the three above are looked for among the nulls too.
    annotations = [(key, value) for key, value in annotations if value[0] != "null"]
    rest = [(key, value) for key, value in annotations if name_of(key) not in HUB_NAMES]
    twice = dropped_twice(rest) & set(FIELDS)
    need(not twice, "the cases have no rule for an annotation named so that is there twice")
    others = [(key, value) for key, value in rest if name_of(key) not in FIELDS]
    view = {
        **hub,
        "partition_key": partition_key(annotations, dropped),
        "body": b"".join(body) if body else None,
        "properties": one_map(properties, "property", dropped),
        "annotations": one_map(others, "annotation", dropped),
        "fields": fields_of(fields, rest, dropped),
    }
    order = sorted(dropped, key=lambda entry: (entry[0].encode(), entry[1] is not None, (entry[1] or "").encode()))
    return "event", {**view, "dropped": [{"place": place, "key": key} for place, key in order]}
