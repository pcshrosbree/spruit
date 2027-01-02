"""Makes the messages and the Capture files of the shared cases in testdata/live/, or checks that they are up to date.
Both also check the form of each case, and work out its stream again.

What a case expects is written by hand from the specification. The model of a reader here knows the rules of these
cases alone, and says so if a case needs another one. It gets each event of the hub from the finished message, through
read_messages.py, and not from events.json. The files' events come from events.json.
testdata/live/README.md describes the cases.

Usage: python3 make_live_cases.py [--check]
"""

import base64
import datetime
import itertools
import json
import pathlib
import re
import sys

import read_messages
from make_stream_cases import RULE, Wrong, capture_file, is_long, need, parse, parse_file, same, unhex
from partition_starts import is_offset

ROOT = pathlib.Path(__file__).resolve().parents[2]
OUT = ROOT / "testdata" / "live"
KEYS = {
    "about",
    "rules",
    "wrong_reader",
    "read",
    "include_offset",
    "start",
    "first_checkpoint",
    "hub",
    "steps",
    "lines_at_rest",
}
EVENT_KEYS = ["note", "seq", "offset", "enqueued", "properties", "body"]
# What an event can have besides, if its message is not an ordinary one, and what "message" can hold.
MESSAGE_KEYS = {"annotations", "fields", "properties", "damage", "number"}
# What an event can lack in the files alone, and the error for that.
LACKS = {"no-time": ("enqueued", "enqueued-time-unusable"), "no-offset": ("offset", "offset-unusable")}
TIME = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z")
STARTS = {"at_sequence_number", "after_sequence_number", "at_offset", "after_offset", "after_event", "at_event"}
STARTS |= {"after_undelivered_event", "at_time"}
# Texts that EVENT-9 replaces or drops. No case here has one.
SPECIAL = ("9999-12-31T23:59:59.9999999", "0001-01-01T00:00:00.0000000")
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.UTC)
# An event with a lower number that is later by more than this shows another history (decisions 0097 and 0162).
ANOTHER_HISTORY = datetime.timedelta(seconds=10)


def moment(text):
    need(isinstance(text, str) and TIME.fullmatch(text) is not None, "a time is in UTC, with three digits")
    return datetime.datetime.fromisoformat(text)


# ---- The bytes ----


def sized(small, large, data):
    """A value of variable size, in its short form if that is enough."""
    if len(data) <= 255:
        return bytes([small, len(data)]) + data
    return bytes([large]) + len(data).to_bytes(4, "big") + data


def string(value):
    return sized(0xA1, 0xB1, value.encode())


def symbol(value):
    return sized(0xA3, 0xB3, value.encode("ascii"))


def long(value):
    """As the hub writes a number: in one byte from -128 to 127, and else in eight."""
    if -128 <= value <= 127:
        return b"\x55" + value.to_bytes(1, "big", signed=True)
    return b"\x81" + value.to_bytes(8, "big", signed=True)


def section(code, value):
    return b"\x00\x53" + bytes([code]) + value


def mapped(pairs):
    """A map: its size, which includes the count, then the count of its keys and values, both in one byte or in four."""
    data, count = b"".join(key + value for key, value in pairs), 2 * len(pairs)
    if len(data) + 1 <= 255 and count <= 255:
        return bytes([0xC1, len(data) + 1, count]) + data
    return b"\xd1" + (len(data) + 4).to_bytes(4, "big") + count.to_bytes(4, "big") + data


def milliseconds(event):
    return (moment(event["enqueued"]) - EPOCH) // datetime.timedelta(milliseconds=1)


def typed(value):
    """A value as events.json writes it, for people: an object with one key, its AMQP type."""
    need(isinstance(value, dict) and len(value) == 1, "a value is an object with one key, its type")
    kind, content = next(iter(value.items()))
    if kind in ("string_hex", "symbol_hex"):
        return sized(*((0xA1, 0xB1) if kind == "string_hex" else (0xA3, 0xB3)), unhex(content))
    makers = {
        "string": string,
        "symbol": symbol,
        "long": long,
        "null": lambda _: b"\x40",
        "boolean": lambda number: b"\x56" + bytes([number]),
        "char": lambda number: b"\x73" + number.to_bytes(4, "big"),
        "binary": lambda digits: sized(0xA0, 0xB0, unhex(digits)),
        "raw": unhex,
    }
    need(kind in makers, "a type is one that the README names")
    return makers[kind](content)


def listed(values):
    data = b"".join(values)
    return b"\xd0" + (len(data) + 4).to_bytes(4, "big") + len(values).to_bytes(4, "big") + data


def counted(pairs, count):
    """A map whose count is not that of its entries."""
    data = mapped(pairs)
    need(data[0] == 0xC1, "such a map is a small one")
    return data[:2] + bytes([count]) + data[3:]


# A text that claims 200 bytes and has two.
PAST_THE_END = b"\xa1\xc8ab"


def damaged(kind, annotations, plain, body):
    """The message with one fault. README.md says what each of them is."""
    name = (symbol("x-opt-more"), string("more"))
    key = string("kind")
    made = section(0x72, mapped(annotations))
    number, offset = annotations[1:3]
    return {
        "value-past-the-end": lambda: made + section(0x74, mapped([(key, PAST_THE_END)])) + body,
        "unknown-type": lambda: made + section(0x74, mapped([(key, b"\x3f")])) + body,
        "second-annotations": lambda: made + made + plain + body,
        "sections-out-of-order": lambda: (
            made + section(0x74, mapped([(key, string("sample"))])) + section(0x73, listed([])) + body
        ),
        "section-of-the-wrong-type": lambda: made + section(0x74, listed([key, string("sample")])) + body,
        "key-without-a-value": lambda: (
            made + section(0x74, counted([(key, string("sample")), (string("more"), b"")], 3)) + body
        ),
        "bytes-left-over": lambda: (
            made + section(0x74, counted([(key, string("sample")), (string("more"), b"")], 2)) + body
        ),
        "fault-in-the-annotations": lambda: (
            section(0x72, mapped([*annotations, (name[0], PAST_THE_END)])) + plain + body
        ),
        "count-too-high-in-the-annotations": lambda: section(0x72, counted(annotations, 10)) + plain + body,
        "count-too-low-in-the-annotations": lambda: section(0x72, counted([*annotations, name], 8)) + plain + body,
        "fault-in-the-footer": lambda: made + plain + body + section(0x78, mapped([(name[0], PAST_THE_END)])),
        "fault-before-the-number": lambda: section(0x73, listed([])) + made + plain + body,
        "fault-before-the-time": lambda: (
            section(0x72, mapped([number, offset, (name[0], PAST_THE_END), annotations[3]])) + plain + body
        ),
        "offset-twice-before-the-fault": lambda: (
            section(0x72, mapped([*annotations, offset, (name[0], PAST_THE_END)])) + plain + body
        ),
        "offset-not-utf8": lambda: (
            section(0x72, mapped([number, (offset[0], b"\xa1\x02\xff4"), annotations[3]])) + plain + body
        ),
        "no-time": lambda: section(0x72, mapped([number, offset])) + plain + body,
        "number-twice": lambda: section(0x72, mapped([*annotations, number])) + plain + body,
        "time-and-offset-twice": lambda: section(0x72, mapped([*annotations, offset, annotations[3]])) + plain + body,
    }[kind]()


DAMAGE = {
    "value-past-the-end",
    "unknown-type",
    "second-annotations",
    "sections-out-of-order",
    "section-of-the-wrong-type",
    "key-without-a-value",
    "bytes-left-over",
    "fault-in-the-annotations",
    "count-too-high-in-the-annotations",
    "fault-before-the-number",
    "fault-before-the-time",
    "offset-twice-before-the-fault",
    "offset-not-utf8",
    "count-too-low-in-the-annotations",
    "fault-in-the-footer",
    "no-time",
    "number-twice",
    "time-and-offset-twice",
}


def message(event):
    """The event as the hub sends it: the annotations, the application properties if there are any, and the body.
    The types and their order are those of real messages of a hub without a second region. If the event has a
    "message", that says what is different."""
    special = event.get("message", {})
    annotations = [
        (symbol("x-opt-sequence-number-epoch"), b"\x54\xff"),
        (symbol("x-opt-sequence-number"), long(special.get("number", event["seq"]))),
        (symbol("x-opt-offset"), string(event["offset"])),
        (symbol("x-opt-enqueued-time"), b"\x83" + milliseconds(event).to_bytes(8, "big", signed=True)),
    ]
    pairs = [(string(key), string(value)) for key, value in event["properties"].items()]
    pairs += [(typed(key), typed(value)) for key, value in special.get("properties", [])]
    plain = section(0x74, mapped(pairs)) if pairs else b""
    body = section(0x75, sized(0xA0, 0xB0, unhex(event["body"])))
    if "damage" in special:
        return damaged(special["damage"], annotations, plain, body)
    annotations += [(typed(key), typed(value)) for key, value in special.get("annotations", [])]
    fields = section(0x73, listed([typed(value) for value in special["fields"]])) if "fields" in special else b""
    return section(0x72, mapped(annotations)) + fields + plain + body


def record(event):
    """The same event in the form from which a Capture file is made."""
    lacks = event.get("in_files")
    return {
        "note": event["note"],
        "seq": event["seq"],
        "offset": "" if lacks == "no-offset" else event["offset"],
        "enqueued_time_utc": moment(event["enqueued"]).strftime("%-m/%-d/%Y %-I:%M:%S %p"),
        "system_properties": [] if lacks == "no-time" else [["x-opt-enqueued-time", {"long": milliseconds(event)}]],
        "properties": [[key, {"string": value}] for key, value in event["properties"].items()],
        "body": event["body"],
    }


# ---- What has to come out ----


def in_the_files(event):
    """The event as a reader finds it in a file: a field that it cannot use is None."""
    return {**event, LACKS[event["in_files"]][0]: None} if "in_files" in event else event


def fault_in_the_files(event):
    """The error for an event of a file, if its time or its offset cannot be used."""
    return LACKS[event["in_files"]][1] if "in_files" in event else None


def need_steps_of_one(ends):
    """The first and the last number of each file, one behind the other."""
    need(
        all(b[0] == a[1] + 1 for a, b in zip(ends, ends[1:], strict=False)),
        "the model has no rule for a step between files",
    )


class Model:
    """The hub, the files and a reader that has the rules of these cases, and no others."""

    def __init__(self, case, events, others, files, whole):
        self.case, self.start = case, case["start"]
        self.hub = {**events, **others}
        self.blobs = {
            name: [in_the_files(events[seq]) for block in blocks for seq in block] for name, blocks in files.items()
        }
        self.ends = {seq: block[-1] for blocks in files.values() for block in blocks for seq in block}
        # Those that are there at the beginning. A step can bring another one.
        self.files = [event for name in case.get("files", []) for event in self.blobs[name]]
        ends = [[event["seq"] for event in self.blobs[name]] for name in case.get("files", [])]
        ends = [(numbers[0], numbers[-1]) for numbers in ends if numbers]
        for numbers in ([event["seq"] for event in events] for events in self.blobs.values()):
            need(numbers == sorted(set(numbers)), "the numbers in a file rise")
        need(len({e["seq"] for e in self.files}) == len(self.files), "no number is in two files")
        # At a start at a time, the files can have begun again before that time. So it looks only at the files from there on (decision 0193).
        # If a request for a file fails at a start at a number, the numbers can fall from one file to the next (decision 0201).
        if "at_time" not in self.start and "requests_fail" not in case:
            need_steps_of_one(ends)
        # What the hub holds until the stream has its first event, if that is something else (decision 0192).
        self.later = case["hub"] if "at_first" in case["hub"] else None
        self.hub_has(case["hub"].get("at_first", case["hub"]))
        # Whether a receiver hands over all that it has, or one event at a time. One answer serves all that is in hand.
        self.whole, self.has_asked = whole, False
        self.brings = case["hub"].get("brings")  # No receiver gets a later event yet. None: there is no such limit.
        self.lines, self.merge, self.reference, self.first = [], None, None, None
        # Before the first event: the number that it has to have at least, and the gap item that is due.
        self.least, self.gap, self.over = None, None, False
        self.other, self.rests = None, []
        self.search = {}  # What the error for an offset that is not found has to say.
        # An event that a check that failed has found in the hub, and one that the search for an offset has (decision 0172).
        self.remembered, self.searched = None, None
        # Events that the other origin has shown at the start, and those that the hub has only named (decisions 0187 and 0191).
        self.seen, self.names = [], []
        self.disagrees = (
            None  # The hub's event under the number of the reference, as long as no check has found the reference.
        )
        self.covered = (
            False  # Whether an item without a next event has just covered what lies in front of the next one.
        )
        self.new_from_files = False  # The read has come from the files, and the hub has given nothing since.
        self.stays = False  # The files have run out, and the read waits for the next one.
        self.checks = False  # A check by choice is under way, and its receiver has brought nothing so far.
        # What the reader makes of each message, and the last event that it has reported as unreadable.
        self.read = {seq: read_messages.read(message(event)) for seq, event in self.hub.items()}
        self.reported, self.had = None, None
        # A gap item without a next event covers everything up to the next one. And a place to confirm.
        self.covers, self.unproven = False, False
        # At a start at a time: that time, as long as no event has come that is not before it. And the newest event before it.
        self.time, self.before = None, None
        # Whether the event at which a resume goes on still has to come out.
        self.awaits = False
        # The number of the message before, from the same receiver.
        self.passed = None
        self.asks = False  # No answer of the hub has come as far as the files.
        self.wanted = 0  # At a start at a number: that number. No event in front of it belongs to the stream.
        self.told = set()  # Every number that the hub has named, also if the reader has forgotten it since.
        self.silent = 0  # The receivers that have brought nothing at the switch after a stall, the open one included.

    def hub_has(self, state):
        """What the hub holds from now on, and the last number that its answers name."""
        self.last, holds = state["last_given"], state["holds"]
        self.held = [
            seq for seq in self.hub if holds and holds[0] <= seq <= holds[1] and seq not in state.get("lacks", [])
        ]
        need(not self.held or max(self.held) == self.last, "the hub holds the last event that it gave out, or none")

    def named(self, event):
        return {key: event[key] for key in ("seq", "offset", "enqueued")}

    def bound(self, event):
        return {"seq": event["seq"], "enqueued": event["enqueued"]}

    def due(self, event):
        """The gap item that comes before this event, if there is one."""
        if self.gap:
            reason, last_known, requested = self.gap
            self.gap_item(reason, last_known, event, requested)
            self.gap = None
            return True
        return False

    def take(self, seq):
        """The next message of the hub: an event, a gap item in its place, or the end of the read."""
        kind, found = self.found(seq)
        if kind in ("event", "unreadable"):
            if self.passed is not None and found["seq"] <= self.passed:
                self.due(found)
                self.end("sequence-number-not-rising")
                return
            self.passed = found["seq"]
        if kind == "event":
            self.give(found, "live")
            return
        if kind != "unreadable":
            # A gap item that is due comes first, also before an error (EVENT-5).
            self.due(found)
            self.end(kind)
            return
        # An unreadable event (ITEM-18). A gap item stands before the first event now, so the checkpoint is the start.
        if self.first is None:
            self.first = "earliest" if self.start == "newest" else self.start
        if self.reported and seq <= self.reported["seq"] and found["enqueued"] <= self.reported["enqueued"]:
            self.due(found)
            return
        self.comes_to(found)
        self.new_from_files = False
        self.reported = found
        self.gap_item("event-unreadable", self.had, None)
        self.lines[-1]["gap"]["unreadable_event"] = self.bound(found)

    def found(self, seq):
        """What the reader makes of the message, whose three fields are those of its event if they can be used."""
        kind, found = self.read[seq]
        written = self.named(self.hub[seq])
        written["seq"] = self.hub[seq].get("message", {}).get("number", seq)
        same = all(found[key] in (None, value) for key, value in written.items())
        need(same, "the message has the number, the offset and the time of its event")
        return kind, found

    def end(self, error):
        self.lines.append({"end": {"error": error}})
        self.over = True

    def comes_to(self, event):
        """The reader is at this event. The gap items that are due come first: the one for a break, and then one for the
        events that the reader remembers and that the read passes, unless the first has covered them (ITEM-18).
        Says whether there was one for a break."""
        was_due, covered = self.due(event), self.covered
        self.covered = False
        if self.reference is None and self.reported is None:
            # What can be missing in front of the first event is for the rules of the start to say (ITEM-19).
            need(
                not self.searched or self.searched["seq"] >= event["seq"], "the model has no rule for this first event"
            )
        elif self.missed(event, covered or was_due):
            need(self.had, "the model has no rule for a remembered event before the first one")
            self.gap_item("known-event-missing", self.had, event)
        if self.remembered and self.remembered["seq"] <= event["seq"]:
            self.remembered = None
        if self.searched and self.searched["seq"] <= event["seq"]:
            self.searched = None
        self.seen = [known for known in self.seen if known["seq"] > event["seq"]]
        # Now it is known which of them count, so there are two of them at most.
        self.names = self.most([known for known in self.names if known["seq"] > event["seq"]], 2)
        return was_due

    def missed(self, event, covered=False):
        """The remembered events that the read passes with this one: a lower number, or this number and another time.
        A gap item for the break covers those with a lower number, and not another event under this one."""
        known = [e for e in (self.remembered, self.searched, *self.seen, *self.names) if e]
        others = [e for e in known if e["seq"] == event["seq"] and None not in (e["enqueued"], event["enqueued"])]
        others = [e for e in others if e["enqueued"] != event["enqueued"]]
        return others + [e for e in known if e["seq"] < event["seq"] and not covered]

    def most(self, names, count):
        """So many of these at most: the lowest, and those with the highest numbers."""
        return [names[0], *names[len(names) - count + 1 :]] if len(names) > count else names

    def hub_names(self):
        """An answer of the hub names its oldest and its newest event. The reader keeps two: the lowest that is still to
        come, and the one with the highest number. Before the stream has begun and without a reference, it keeps sixteen,
        since it can't tell yet which of them will count. Of the oldest, an answer gives no time."""
        if self.last < 0 or self.disagrees:
            return
        need(
            not self.held or self.held[-1] == self.last,
            "the model has no rule for a hub that has lost its newest event alone",
        )
        newest = {"seq": self.last, "enqueued": self.hub[self.last]["enqueued"], "in_files": False}
        oldest = {"seq": self.held[0] if self.held else self.last, "enqueued": None, "in_files": False}
        for event in (newest, oldest):
            is_known = event["seq"] in [known["seq"] for known in self.names]
            self.told.add(event["seq"])
            passed = [one["seq"] + 1 for one in (self.reference, self.reported) if one]
            if not is_known and event["seq"] >= max([self.wanted, *passed]):
                self.names.append(event)
        self.names.sort(key=lambda event: event["seq"])
        self.names = self.most(self.names, 2 if self.reference or self.reported else 16)

    def brought(self, seq=0):
        """The numbers that a receiver gets from this one on."""
        return [n for n in self.held if n >= seq and (self.brings is None or n <= self.brings)]

    def give(self, event, origin):
        if not self.comes_to(event) and self.first is None:
            self.first = {"at_event": self.named(event)}
        self.new_from_files = self.new_from_files and origin == "files"
        self.had, self.awaits = event, False
        self.merge = max(self.merge or event["enqueued"], event["enqueued"])
        self.reference = event
        line = {
            "seq": event["seq"],
            "enqueued": event["enqueued"],
            "merge_time": self.merge,
            "origin": origin,
            "partition_key": event.get("partition_key"),
            "offset": event["offset"] if self.case["include_offset"] else None,
            "body": base64.b64encode(event["body"]).decode(),
            "properties": self.shown(event["properties"]),
            "annotations": self.shown(event.get("annotations", {})),
            "fields": event.get("fields", {}),
            "dropped": event.get("dropped", []),
        }
        self.lines.append({"event": line})
        if self.later:
            self.hub_has(self.later)
            self.later = None

    def shown(self, values):
        """A map of the common view in the canonical form, where bytes are written in base64."""
        return {
            key: {"bytes": base64.b64encode(value["bytes"]).decode()} if "bytes" in value else value
            for key, value in values.items()
        }

    def gap_item(self, reason, last_known, next_found, requested=None):
        if next_found and None in (next_found["seq"], next_found["enqueued"]):
            next_found = None  # Its number or its time cannot be used (ITEM-16).
        bounds = [event and self.bound(event) for event in (last_known, next_found)]
        self.lines.append(
            {"gap": {"last_known": bounds[0], "next_found": bounds[1], "reason": reason, "requested": requested}}
        )

    def confirm(self, reference, yielded=True):
        """The hub's first event from the reference on is the reference (invariant 4). Otherwise the rule that holds.
        An event that the program has not had is no last event known (ITEM-16)."""
        known = reference if yielded else None
        place = next((seq for seq in self.held if seq >= reference["seq"]), None)
        if place is None:
            # The receiver opens and waits. The silence time says what follows (decision 0166).
            need(self.last == reference["seq"], "the model has no rule for a resume behind which events have gone")
            return True
        kind, first = self.found(place)
        if kind not in ("event", "unreadable") and (first["seq"] is None or first["seq"] == reference["seq"]):
            # Without all three fields, nothing can be compared.
            self.end(kind)
            return False
        if self.named(first) == self.named(reference):
            return True
        if first["seq"] > reference["seq"]:
            self.gap = ("live-position-missing", known, None)
            return False
        if first["enqueued"] == reference["enqueued"]:
            # A probable match. Later events of the hub don't count for the item (ITEM-18).
            self.gap_item("position-unproven", known, None if yielded else first)
            return True
        self.gap_item("position-mismatch", known, None)
        self.other = self.named(first)
        self.end("position-mismatch")
        return False

    def begin(self):
        """Where the reader starts, and the first look at the files."""
        kind, value = (self.start, None) if isinstance(self.start, str) else next(iter(self.start.items()))
        self.after = -1
        brings_first = self.held and self.held[0] <= (self.brings or 0)
        seen = self.brings is None or (brings_first if "files" in self.case else kind == "earliest")
        need(
            seen,
            "the model has a rule for a slow receiver at the start only if there are files and it brings the first event, or at the earliest event",
        )
        seen = self.brings is None or kind in ("earliest", "at_sequence_number", "at_time")
        need(seen, "the model has no rule for a slow receiver at this start")
        if kind == "newest":
            # The hub gives its newest event once more, and the reader passes over it. So it changes nothing here (decision 0161).
            self.after, self.least = self.last, self.last + 1
            # Without such an event, it is a start at the earliest one, until the reader has found that (decision 0066, point 6).
            if self.last >= 0:
                self.first = {"after_undelivered_event": self.named(self.hub[self.last])}
        elif kind in ("at_sequence_number", "after_sequence_number"):
            self.least = self.wanted = value + (kind == "after_sequence_number")
            self.after = min(self.least - 1, self.last)
            if self.held and self.held[0] > self.least:
                self.gap = ("start-unavailable", None, self.least)
        elif kind == "at_time":
            self.time = value
            if "files" not in self.case:
                self.begin_at_the_time()
        elif kind in ("at_offset", "after_offset"):
            offset, number = (value["offset"], value["seq"]) if isinstance(value, dict) else (value, None)
            what, event = self.found(self.first_from(offset))
            need(event["offset"], "the model has no rule for a first event whose offset cannot be used")
            if event["seq"] is None:
                # Whatever its offset is, the reader could not remember it (decision 0182).
                self.end(what)
                return
            is_other = number not in (None, event["seq"])
            if event["offset"] != offset or is_other:
                self.look_in_files(offset, number, kind == "at_offset", event)
                return
            if what not in ("event", "unreadable"):
                # The event with the offset needs a number and a time too, also if the read starts behind it (ITEM-19).
                self.end(what)
                return
            self.after = event["seq"] - (kind == "at_offset")
            if kind == "after_offset":
                self.first = {"after_undelivered_event": self.named(event)}
            if self.files:
                self.begin_where_both_hold(event, kind == "at_offset")
                return
        elif kind in ("after_event", "at_event", "after_undelivered_event"):
            self.first = self.start
            self.reference, self.had = value, value if kind == "after_event" else None
            self.merge, self.awaits = value.get("merge_time"), kind == "at_event"
            if self.case["read"] == "live-first":
                if self.confirm(value, kind != "at_event"):
                    self.after = value["seq"] - (kind == "at_event")
                elif not self.over:
                    self.after = value["seq"]
        if self.gap and self.first is None:
            self.first = self.start
        if self.case["read"] == "files-first":
            self.read_files(kind, value)
        elif "files" in self.case:
            self.try_the_hub_first(kind)

    def begin_at_the_time(self):
        """The place of a start at a time, by the hub's first answer (decision 0165)."""
        self.hub_names()
        # A finer time is rounded up to a whole millisecond. As text, the finer one stands behind the millisecond that it lies in.
        if self.last < 0:
            self.least = 0
        elif self.is_before(self.last):
            self.after, self.least = self.last, self.last + 1
        else:
            need(self.held, "the model has no rule for a time when the hub holds nothing")
            self.least = self.held[0]
            # The hub begins with the first event of that time or later, so the reader never meets those before it.
            self.after = next(seq for seq in self.held if not self.is_before(seq)) - 1

    def is_before(self, seq, origin=None):
        """Whether this event, of the hub if nothing else is said, is before the time of the start."""
        return (origin or self.hub)[seq]["enqueued"].removesuffix("Z") < self.time.removesuffix("Z")

    def shows_another_history(self, first):
        """Whether the hub's first event at the time or later cannot follow the newest one before it (decision 0165)."""
        if not self.before or first["seq"] > self.before["seq"]:
            return False
        later = moment(first["enqueued"]) - moment(self.before["enqueued"])
        return first["seq"] == self.before["seq"] or later > datetime.timedelta(seconds=10)

    def ends_by_the_one_before(self, seq):
        """Whether the read ends here, since this first event of the hub cannot follow the one from before the time."""
        if not self.shows_another_history(self.hub[seq]):
            return False
        # Without one of its fields, it depends on which source has shown the event from before (decision 0182).
        need(
            self.is_whole(seq),
            "the model has no rule for a first event at a time with such a fault and another history",
        )
        self.another_history(self.hub[seq])
        return True

    def is_whole(self, seq):
        """Whether the number, the time and the offset of this message of the hub can be used."""
        return self.found(seq)[0] in ("event", "unreadable")

    def another_history(self, other):
        """The end of a read whose origins hold different histories."""
        self.gap_item("position-mismatch", None, None)
        self.first, self.other = self.start, self.named(other)
        self.end("position-mismatch")

    def files_from_a_time(self):
        """A start at a time, if there are files (decision 0165)."""
        need(self.files, "the model has a rule for a time only if the files hold an event")
        files = {event["seq"]: event for event in self.files}
        # The first event that is not before the time, or of which nobody can tell.
        found = next((e for e in self.files if e["enqueued"] is None or not self.is_before(e["seq"], files)), None)
        if self.ends_with_the_files_fault(found):
            return
        ahead = [event for event in self.files if not self.is_before(event["seq"], files)]
        ahead = self.files[self.files.index(ahead[0]) :] if ahead else []
        passed = self.files[: len(self.files) - len(ahead)]
        parts = [[event["seq"] for event in self.blobs[name] if event in ahead] for name in self.case["files"]]
        need_steps_of_one([(part[0], part[-1]) for part in parts if part])
        if ahead and passed and passed[-1]["seq"] == ahead[0]["seq"] - 1:
            # Nothing can lie between the two, so the hub is not asked.
            self.remember_from_before(passed, [], ahead[0])
            self.give_files(ahead)
            return
        late = self.last >= 0 and not self.is_before(self.last)
        # The reader has the whole block of its first event in hand, as at a number. The hub has to reach its end, whatever the times are.
        compared = files[self.ends[ahead[0]["seq"]]] if ahead else self.files[-1]
        if self.last < compared["seq"]:
            self.asks = True
            return
        newest = self.hub[self.last]
        if self.last == compared["seq"] and newest["enqueued"] != compared["enqueued"]:
            self.another_history(newest)
            return
        need(self.held, "the model has no rule for a time when the hub holds nothing")
        self.hub_names()
        # Of the files' events, only the last one before the time says what can be missing. If the first one from then on has no
        # higher number, the files have begun again there, and none of them does (decision 0193).
        begins_again = ahead and passed and passed[-1]["seq"] >= ahead[0]["seq"]
        of_hub = [] if ahead or late else [newest]
        before = [*([] if begins_again else passed[-1:]), *of_hub]
        self.before = max(before, key=lambda event: event["seq"]) if before else None
        self.least = self.before["seq"] + 1 if before else self.held[0]
        if begins_again:
            self.least = 0  # Nobody knows where the new history begins.
        if ahead and self.held[0] >= ahead[0]["seq"]:
            self.remember_from_before(passed, of_hub, ahead[0])
            self.give_files(ahead)
            return
        # Where the hub opens: at the first event of that time or later. Or behind the newest one, if no source has such an event yet.
        at_the_time = [seq for seq in self.held if not self.is_before(seq)]
        need(at_the_time or not ahead, "the model has no rule for a hub that brings nothing at the time")
        first = at_the_time[0] if late or ahead else self.last + 1
        early = self.case["hub"].get("begins_early")
        if early is not None:
            # The receiver can begin a little before the time. The reader passes over that, and has met it all the same.
            need(
                ahead and early in self.held and self.is_before(early),
                "a receiver begins early only in front of the time",
            )
            of_hub = [self.hub[seq] for seq in self.held if early <= seq < first]
            need(early > ahead[0]["seq"], "the model has no rule for an early event in front of the files' first one")
        self.remember_from_before(
            passed, of_hub, self.hub.get(first) if not ahead or first < ahead[0]["seq"] else ahead[0]
        )
        if not ahead or first < ahead[0]["seq"]:
            # The check against the event from before the time goes first, and only whole events are compared with the files'
            # first one (decision 0162, points 4 and 5).
            if ahead and self.ends_by_the_one_before(first):
                return
            if ahead and self.is_whole(first) and self.starts_in_two_histories(self.hub[first], ahead[0]):
                return
            # With two events in the files, a reader that is far enough behind could go back to them (ITEM-12, fell-behind).
            need(not ahead or len(ahead) == 1, "the model has no rule for the way back to the files")
            self.seen += ahead[:1]
            self.after = first - 1
            return
        kind, event = self.found(first)
        if event["enqueued"] is None:
            # Nobody can tell whether it is before the time (ITEM-19).
            self.end(kind)
            return
        if event["seq"] == ahead[0]["seq"] and event["enqueued"] != ahead[0]["enqueued"]:
            # The hub still holds an event in front of it, so no item for the start is due.
            self.two_events(event)
            return
        same = event["seq"] > ahead[0]["seq"] or event["offset"] in (None, ahead[0]["offset"])
        need(same, "the model has no rule for a probable match at a start at a time")
        self.seen.append(self.hub[first])
        # The hub still holds an event in front of this one, and has not given it: it is before the time. So nothing is missing.
        self.give_files(ahead)

    def remember_from_before(self, in_files, of_hub, first):
        """Of each source, the event with the greatest number from before the time counts too, if its number is higher than that of
        the first one, and if it is not more than ten seconds older (decisions 0191 and 0193). It can stand in front of the place
        where the files begin again. Those with no higher number go when the first event comes out (`comes_to`)."""
        self.seen = []
        for source in (in_files, of_hub):
            known = max(source, key=lambda event: event["seq"], default=None)
            old = datetime.timedelta(seconds=10)
            if known and not (first and moment(first["enqueued"]) - moment(known["enqueued"]) > old):
                self.seen.append(known)

    def try_the_hub_first(self, kind):
        """The start of a read that is live first and has files (ITEM-18, "A start with live first")."""
        if kind == "earliest" and self.held and not self.files:
            return  # Only the hub holds the first event.
        need(
            kind == "earliest" and self.files and self.held, "the model has a rule only for the earliest event of both"
        )
        selected, (what, first) = self.files[0], self.found(self.held[0])
        need(what in ("event", "unreadable"), "the model has no rule for a check that meets such a fault")
        if self.named(first) == self.named(selected):
            return
        need(first["seq"] > selected["seq"], "the model has no rule for a start that the files lack")
        self.remembered = first
        self.give_files(self.files)

    def first_from(self, offset):
        """The first event that a receiver gives from this offset on, by the table in the README."""
        having = [seq for seq in self.held if self.hub[seq]["offset"] == offset]
        if having:
            return having[0]
        gone = [seq for seq, event in self.hub.items() if event["offset"] == offset and seq <= self.last]
        need(len(gone) == 1, "the model has no rule for an offset that belongs to no event")
        behind = [seq for seq in self.held if seq >= gone[0]]
        need(behind, "the model has no rule for an offset behind which the hub holds nothing")
        return behind[0]

    def begin_where_both_hold(self, event, at):
        """The hub has the event with the offset. If the files have it too, a read that is files first begins there (decision 0055, point 11)."""
        need(self.case["read"] == "files-first", "the model has a rule for an offset only if the read is files first")
        own = [i for i, one in enumerate(self.files) if one["seq"] == event["seq"]]
        need(
            own and self.named(self.files[own[0]]) == self.named(event),
            "the model has a rule only if the files hold the same event",
        )
        ahead = self.files[own[0] + (not at) :]
        need(ahead, "the model has no rule for files that end with the event")
        self.give_files(ahead)

    def look_in_files(self, offset, number, at, other):
        """The hub gave another event than the one that is meant (ITEM-19, decision 0119)."""
        having = [event for event in self.files if event["offset"] == offset]
        fits = [event for event in having if number in (None, event["seq"])]
        if not fits:
            self.search = {"unread": []}
            if number is not None:
                met = [event["seq"] for event in [other, *having] if event["offset"] == offset]
                self.search["other_number"] = met[0] if met else None
            self.end("offset-not-found")
            return
        event = fits[0]
        if at and other["seq"] < event["seq"] and self.starts_in_two_histories(other, event):
            return
        need(event["seq"] < other["seq"], "the model has a rule only if the hub gave a later event")
        same = all(self.named(e) == self.named(other) for e in self.files if e["seq"] == other["seq"])
        need(same, "the model has no rule for another event under the number of the hub's")
        self.searched = other
        if not at:
            self.first = {"after_undelivered_event": self.named(event)}
        self.give_files(self.files[self.files.index(event) + (not at) :])

    def read_files(self, kind, value):
        if kind == "newest":
            # The end is the hub's, so nothing of the files comes out (ITEM-19).
            need(self.files and self.files[-1]["seq"] <= self.last, "the files end no later than the hub")
            return
        if kind == "at_time":
            self.files_from_a_time()
            return
        if self.least is not None:
            self.files_from_a_number()
            return
        if kind == "after_event":
            self.files_from_a_checkpoint(value)
            return
        if kind == "at_event":
            self.files_from_an_event_to_come(value)
            return
        need(kind == "earliest", "the model has no rule for this start in the files")
        if not self.files:
            return
        if self.ends_with_the_files_fault(self.files[0]):
            return
        if self.held and not self.files_begin(self.files[0]):
            return
        self.give_files(self.files)

    def files_from_a_checkpoint(self, known):
        """A resume after an event: the files are searched first, and the hub is asked if they lack it (decision 0177)."""
        ahead = [event for event in self.files if event["seq"] > known["seq"]]
        own = [event for event in self.files if event["seq"] == known["seq"]]
        if own and ahead:
            need(own[0]["enqueued"] == known["enqueued"], "the model has no rule for another event in the files")
            if own[0]["offset"] != known["offset"]:
                self.gap_item("position-unproven", known, ahead[0])
            self.give_files(ahead)
            return
        self.after = known["seq"]
        place = next((seq for seq in self.held if seq >= known["seq"]), None)
        need(place is not None, "the model has no rule for a hub that brings nothing at such a resume")
        what, first = self.found(place)
        # One without a usable offset is not compared. If it would come next, the gap item and the error for it follow (decision 0162, point 4).
        is_next = what == "offset-unusable" and ahead and known["seq"] < first["seq"] < ahead[0]["seq"]
        need(what == "event" or is_next, "the model has no rule for a first event of the hub with such a fault")
        if own:
            need(self.named(own[0]) == self.named(known) == self.named(first), "both hold the checkpoint's own event")
            return
        next_one = ahead[0] if ahead else None
        # If one of its fields cannot be used, it is not compared, and the reader remembers it all the same (decision 0162, point 4).
        sound = next_one and not fault_in_the_files(next_one)
        need(
            sound or not next_one or first["seq"] < next_one["seq"],
            "the model has no rule for such an event that comes first",
        )
        is_old = sound and (moment(known["enqueued"]) - moment(next_one["enqueued"])).total_seconds() > 10
        if first["seq"] == known["seq"]:
            if self.confirm(known) and not is_old:
                self.remembered = next_one
            return
        if is_old:
            # Its number is higher, but it is from another history.
            self.gap_item("position-mismatch", known, None)
            self.other = self.named(next_one)
            self.end("position-mismatch")
            return
        is_first = sound and what == "event" and first["seq"] < next_one["seq"]
        if is_first and self.starts_in_two_histories(first, next_one, known):
            return
        if next_one is None or first["seq"] < next_one["seq"]:
            self.gap, self.remembered = ("live-position-missing", known, None), next_one
            return
        same = first["seq"] > next_one["seq"] or self.named(first) == self.named(next_one)
        need(same, "the model has no rule for two events under one number")
        self.gap = ("files-position-missing", known, None)
        self.remembered = first if first["seq"] > next_one["seq"] else None
        self.give_files(ahead)

    def files_from_an_event_to_come(self, known):
        """A resume at an event that the program has not had: it comes first, from whichever origin holds it."""
        ahead = [event for event in self.files if event["seq"] >= known["seq"]]
        if ahead and ahead[0]["seq"] == known["seq"]:
            need(self.named(ahead[0]) == self.named(known), "the model has no rule for another event in the files")
            self.give_files(ahead)
            return
        need(ahead and not fault_in_the_files(ahead[0]), "the model has no rule for files without a later event")
        is_later = moment(known["enqueued"]) <= moment(ahead[0]["enqueued"])
        need(is_later, "the model has no rule for files of another history at such a resume")
        place = next((seq for seq in self.held if seq >= known["seq"]), None)
        need(place is not None, "the model has no rule for a hub that brings nothing at such a resume")
        what, first = self.found(place)
        need(what == "event", "the model has no rule for a first event of the hub with such a fault")
        if first["seq"] == known["seq"]:
            need(self.named(first) == self.named(known), "the model has no rule for another event in the hub")
            self.after, self.remembered = known["seq"] - 1, ahead[0]
            return
        need(first["seq"] > ahead[0]["seq"], "the model has no rule for a hub that goes on first")
        # The event itself is among those that may be missing, so no last one is known (ITEM-16).
        self.gap, self.remembered = ("files-position-missing", None, None), first
        self.give_files(ahead)

    def files_from_a_number(self):
        """A start at a number, if there are files: what each origin holds decides, and not the hub alone (ITEM-19)."""
        if "requests_fail" in self.case and self.ends_without_an_answer():
            return
        if not self.files:
            return  # Capture has written nothing yet, so there is nothing to compare: the hub alone decides.
        ahead = [event for event in self.files if event["seq"] >= self.least]
        if self.ends_with_the_files_fault(ahead[0] if ahead else None):
            return
        # The reader has the whole block of its first event in hand, so the hub has to reach the end of that (decision 0164).
        compared = self.hub[self.ends[ahead[0]["seq"]]] if ahead else self.files[-1]
        if not ahead or ahead[0]["seq"] > self.least:
            if self.last < compared["seq"]:
                # The hub has not come as far as the files. The reader asks again until the answer time is over (decision 0164).
                # What such an answer has named counts all the same.
                self.gap, self.asks = None, True
                self.hub_names()
                return
            own = next(event for event in self.files if event["seq"] == compared["seq"])
            if self.last == own["seq"] and self.hub[self.last]["enqueued"] != own["enqueued"]:
                # The hub ends with another event under the number that is compared: at once (decision 0164, point 2).
                self.gap = None
                self.two_events(self.hub[self.last])
                return
        if not ahead:
            # The hub brings it, now or later. If it has removed what lies behind the files, the gap item is due (decision 0161).
            return
        self.hub_names()
        behind = [seq for seq in self.held if seq >= self.least]
        need(behind, "the model has no rule for a number that only the files have reached")
        kind, first = self.found(behind[0])
        # With the number of the files' first event, only another time speaks against that one (decision 0182).
        need(
            kind == "event" or kind != "unreadable" and first["seq"] == ahead[0]["seq"],
            "the model has no rule for a first event of the hub that cannot be read",
        )
        earliest = min(self.files[0]["seq"], self.held[0])
        # Also if an answer has named an event between the start and the first event, whatever the files hold (ITEM-19).
        has_gone = any(self.least <= seq < min(first["seq"], ahead[0]["seq"]) for seq in self.told)
        self.gap = ("start-unavailable", None, self.least) if earliest > self.least or has_gone else None
        self.first = self.start if self.gap else None
        if first["seq"] < ahead[0]["seq"]:
            # If the hub ends with another event under the number that is compared, that goes first (decision 0164, point 2).
            own = next(event for event in self.files if event["seq"] == compared["seq"])
            alike = self.last != own["seq"] or self.hub[self.last]["enqueued"] == own["enqueued"]
            need(alike, "the model has no rule for a hub that ends with another event under the number compared")
            if self.starts_in_two_histories(first, ahead[0]):
                return
            # As for the earliest event, below.
            need(len(self.files) == 1, "the model has no rule for the way back to the files")
            self.seen = [ahead[0]]
            return
        if first["seq"] == ahead[0]["seq"] and first["enqueued"] not in (None, ahead[0]["enqueued"]):
            # No reference tells which is right. An item for the start goes first, and names no next event (ITEM-18).
            self.due(None)
            self.two_events(first)
            return
        same = first["seq"] > ahead[0]["seq"] or first["offset"] in (None, ahead[0]["offset"])
        need(same, "the model has no rule for a probable match at a start at a number")
        if self.held[0] < ahead[0]["seq"]:
            # Otherwise the reader doesn't open the hub here, and has only heard the number (decision 0164, point 4).
            self.seen = [self.hub[behind[0]]]
        self.give_files(ahead)

    def ends_without_an_answer(self):
        """Some requests for files fail. Whether the read ends with that. If not, only the files that count are left (decision 0201)."""
        fails, names = self.case["requests_fail"], self.case["files"]

        def counting(silent):
            """The files from the last one on that has answered and begins with the number or a lower one, and those of them that are silent."""
            early = [
                n
                for n, name in enumerate(names)
                if name not in silent and self.blobs[name] and self.blobs[name][0]["seq"] <= self.least
            ]
            left = names[max(early, default=0) :]
            return left, [name for name in left if name in silent]

        def found_before(left, silent):
            """Whether these files hold the number, in front of the first silent one."""
            heard = itertools.takewhile(lambda name: name not in silent, left)
            return any(event["seq"] == self.least for name in heard for event in self.blobs[name])

        need(not found_before(*counting(set(fails))), "the reader needs the files whose requests fail")
        left, silent = counting({name for name, way in fails.items() if way == "every-time"})
        if silent:
            need(not found_before(left, silent), "the model has no rule for a silent file behind the start")
            # The first event from the number on, if a file in front of the silent one has it. If it cannot be used, that is the first fault in the order of the files.
            heard = itertools.takewhile(lambda name: name not in silent, left)
            first = next((e for name in heard for e in self.blobs[name] if e["seq"] >= self.least), None)
            if not self.ends_with_the_files_fault(first):
                self.gap = None
                self.end("request-failed")
            return True
        # The numbers of what is left have to go on from one file to the next: this maker has no rule for other files here.
        ends = [[event["seq"] for event in self.blobs[name]] for name in left]
        need_steps_of_one([(numbers[0], numbers[-1]) for numbers in ends if numbers])
        self.files = [event for name in left for event in self.blobs[name]]
        return False

    def two_events(self, other):
        """The hub has another event under a number of the files, and the read ends before its first event."""
        self.gap_item("position-mismatch", None, None)
        self.first, self.other = self.start, self.named(other)
        self.end("position-mismatch")

    def ends_with_the_files_fault(self, event):
        """Whether the read ends here, since a field of this event of the files cannot be used. It is the first one that fits
        the start, or can be that. The hub is not asked (decision 0182)."""
        fault = event and fault_in_the_files(event)
        if fault:
            self.gap = None
            self.end(fault)
        return bool(fault)

    def starts_in_two_histories(self, first, event, known=None):
        """Whether the hub's first event and the files' one show two histories, so that the read ends (decision 0162)."""
        if not self.much_later(first, event):
            return False
        self.gap = None
        self.gap_item("position-mismatch", known, None)
        self.first, self.other = self.start, self.named(first)
        self.end("position-mismatch")
        return True

    def files_begin(self, event):
        """Whether a start at the earliest event of both begins with this one, the first of the files (ITEM-19)."""
        kind, first = self.found(self.held[0])
        need(first["seq"] is not None, "the model has no rule for a first event of the hub without a number")
        # Behind the files' first event, no field but the number matters: the reader never has to give the hub's one here.
        # With the same number, only another time speaks against the files' one (decision 0182).
        sound = kind in ("event", "unreadable") or first["seq"] >= event["seq"]
        need(sound, "the model has no rule for a first event of the hub with such a fault")
        if first["seq"] > event["seq"]:
            self.seen = [first]
            return True
        if first["seq"] < event["seq"]:
            if self.starts_in_two_histories(first, event):
                return False
            # With two events in the files, a reader that is far enough behind could go back to them (ITEM-12, fell-behind).
            need(len(self.files) == 1, "the model has no rule for the way back to the files")
            self.seen = [event]
            return False
        if first["enqueued"] in (None, event["enqueued"]):
            return True
        # Two events under one number, and no reference to tell which is right (ITEM-18, "A mismatch").
        self.gap_item("position-mismatch", None, None)
        self.first, self.other = self.start, self.named(first)
        self.end("position-mismatch")
        return False

    def give_files(self, ahead, behind=None):
        """These events, and the way to the hub: behind them all, or if the read is live first, as soon as a check is due.
        `behind` is the event of the files after which they come, if the reader has gone on from one."""
        need(ahead, "the files hold an event that comes out")
        live_first = self.case["read"] == "live-first"
        self.goes_on_in_the_files()
        begins = {blob[0]["seq"] for blob in self.blobs.values() if blob}
        need(not any(map(fault_in_the_files, ahead)), "the model has no rule for a damaged event behind the first one")
        for event in ahead:
            texts = {key: {"string": value} for key, value in event["properties"].items()}
            is_step = behind and event["seq"] in begins and event["seq"] > behind["seq"] + 1
            if is_step and not self.gap and not self.missed(event):
                # Between two files, a hole can be a loss (ITEM-18, "From blob to blob"). One item stands for both.
                self.gap = ("files-continuity-unproven", self.had, None)
            self.give({**event, "body": unhex(event["body"]), "properties": texts}, "files")
            behind = event
            if live_first and self.remembered is None and self.goes_live("live-available"):
                return
        # The files have run out, and a read that is files first accepts no lag (ITEM-12, caught-up).
        self.stays = live_first or self.remembered is not None or not self.goes_live("caught-up")

    def goes_on_in_the_files(self):
        """From now on, the rules for the files hold for what the hub has named (decision 0187, point 6)."""
        for event in self.names:
            event["in_files"] = True

    def file_comes(self, name):
        """Capture has written one more file, and the reader finds it with its next listing (ITEM-18, "From blob to blob")."""
        if not self.stays:
            # A read that is live lists nothing now. It finds the file if it loses its place.
            self.files += self.blobs[name]
            return
        need(
            self.remembered or self.checks, "the model has a rule only for a read that waits after a check that failed"
        )
        self.checks = False
        ahead = self.blobs[name]
        need(ahead, "the new file has an event")
        numbers = [event["seq"] for event in ahead]
        need(numbers == sorted(set(numbers)), "the numbers in the new file rise")
        need(numbers[0] > self.reference["seq"], "the new file goes on behind the last event")
        self.files += ahead
        self.give_files(ahead, self.reference)

    def link_breaks(self, newest, gone=-1):
        """The receiver ends, events up to this number come and the oldest ones go, and the reader opens the hub again (ITEM-25)."""
        need(not self.stays, "the model has a rule only for a read that is live")
        need(newest >= self.last, "a break takes back no number that the hub has given")
        need(self.brings is None, "the model has no rule for a slow receiver after a break")
        self.held += [seq for seq in self.hub if self.last < seq <= newest]
        self.last = newest
        self.held = [seq for seq in self.held if seq > gone]
        need(self.reference, "the model has no rule for a break before the read has a last event")
        place = self.reference["seq"]
        if place not in self.held:
            # An unreadable event that was reported has been seen: if that one is left, nothing is missing (decision 0170).
            seen = max(place, self.reported["seq"]) if self.reported else place
            self.after, self.passed = place, None
            if not self.held:
                need(seen == place, "the model has no rule for a break behind an unreadable event that has gone")
                self.unproven = True
            elif self.found(self.held[0])[1]["seq"] in range(place):
                # The hub was asked for this place or a later one.
                self.end("sequence-number-not-rising")
            elif self.held[0] > seen and not self.covers:
                self.gap = ("live-position-missing", self.had, None)
                if "files" in self.case:
                    self.look_in_the_files(self.held[0])
            return
        # Decision 0110 leaves open what follows after a break if only the offset differs.
        same = self.named(self.hub[place]) == {key: self.reference[key] for key in ("seq", "offset", "enqueued")}
        need(same, "the model has no rule for a break behind an event that differs in the hub")
        need(not self.reported or self.reported["seq"] in self.held, "the hub still has the last unreadable event")
        # An unreadable event that was reported comes again behind the last event, and take() passes over it.
        self.after, self.passed = place, None

    def look_in_the_files(self, goes_on_with):
        """The hub no longer has the last event, or counts as lacking it, and goes on with this later one. So the reader looks
        in the files too (ITEM-18, "A lost place"). Says whether the read goes on there."""
        need(not self.reported, "the model has no rule for a look into the files behind an unreadable event")
        need(not (self.remembered or self.searched), "the model has no rule for this look while an event is remembered")
        known = self.reference
        kind, first = self.found(goes_on_with)
        need(kind == "event", "the model has no rule for a hub that goes on with such a message")
        own = [event for event in self.files if event["seq"] == known["seq"]]
        ahead = [event for event in self.files if event["seq"] > known["seq"]]
        if own and own[0]["enqueued"] != known["enqueued"]:
            # The files disagree, and the hub doesn't hold the last event (ITEM-18, "A mismatch").
            self.two_histories(known, own[0])
            return False
        if own and not ahead:
            if self.new_from_files:
                # The files have nothing new, so a way back would only lead here again (decision 0191, point 7).
                return False
            self.back_to_the_files(known)
            self.gap, self.remembered, self.stays = None, first, True
            return True
        if own and first["seq"] < ahead[0]["seq"] and not self.much_later(first, ahead[0]):
            # The files lack an event that the hub still has, so the read stays there (decision 0194).
            self.remembered = ahead[0]
            return False
        if own:
            # What stands behind it comes next, whatever its time is. If only the offset differs, an item says so.
            self.back_to_the_files(known)
            self.gap = None
            if own[0]["offset"] != known["offset"]:
                self.gap_item("position-unproven", known, ahead[0])
            self.remembered = first
            self.give_files(ahead, own[0])
            return True
        again = [event for event in self.files if event["seq"] < known["seq"] and self.much_later(event, known)]
        if again:
            # The numbers have begun again (decision 0186, point 6). What the hub goes on with doesn't matter then.
            self.two_histories(known, again[0])
            return False
        if not ahead or self.much_later(known, ahead[0]):
            # Files that only trail, or those of an older hub: its event is not behind the last one, and is not remembered.
            return False
        need(ahead[0]["seq"] != first["seq"], "the model has no rule for a next event that both hold")
        if first["seq"] < ahead[0]["seq"] and self.much_later(first, ahead[0]):
            # By the numbers, the hub's event comes first, and by the times much later (decision 0186, point 5).
            self.two_histories(known, first)
            return False
        need(
            moment(first["enqueued"]) > moment(known["enqueued"])
            and moment(ahead[0]["enqueued"]) > moment(known["enqueued"]),
            "the model has no rule for a clock that went back",
        )
        if ahead[0]["seq"] > first["seq"]:
            self.remembered = ahead[0]
            return False
        self.back_to_the_files(known)
        self.gap, self.remembered = ("files-position-missing", known, None), first
        self.give_files(ahead)
        return True

    def much_later(self, one, other):
        """More than ten seconds later. No clock is taken to go back so far (decision 0097)."""
        return moment(one["enqueued"]) - moment(other["enqueued"]) > ANOTHER_HISTORY

    def two_histories(self, known, event):
        """The files and the hub are from different histories, so the read ends (decision 0186)."""
        self.gap = None
        self.gap_item("position-mismatch", known, None)
        self.other = self.named(event)
        self.end("position-mismatch")

    def back_to_the_files(self, known):
        self.goes_on_in_the_files()
        self.lines.append(
            {
                "mode_change": {
                    "from": "live",
                    "to": "files",
                    "reason": "live-position-expired",
                    "reference": known["seq"],
                }
            }
        )

    def files_fall_silent(self):
        """No file has come for the silence time of the files, although the hub has held a later event (ITEM-12, files-stalled)."""
        need(self.stays, "the model has a rule only for a read that waits after a check that has not passed")
        known = self.reference
        need(not self.checks, "the check by choice has come to its end")
        # The checks go on during the silence. So an event that has come since the last one is found.
        place = next(iter(self.brought(known["seq"])), None)
        if place is not None and not self.remembered and self.hub[place]["seq"] > known["seq"]:
            self.remembered = self.found(place)[1]
        shown = [event["seq"] for event in (self.remembered, *self.seen, *self.names) if event]
        # While the hub disagrees, the reader remembers nothing of it, and only its number counts (ITEM-18, "A mismatch").
        if not any(seq > known["seq"] for seq in shown + [self.last] * bool(self.disagrees)):
            return  # The hub has shown nothing behind the files. The partition can be quiet (decision 0192, point 5).
        # The hub is checked once more. The files hold the last event, so it is compared with the hub's first one from there on.
        if place is None:
            # Nothing comes, and the files are still listed. The answer time says what follows (decision 0187).
            self.silent = 1
            return
        self.stays = False
        kind, first = self.found(place)
        need(kind == "event", "the model has no rule for a forced switch that meets such a message")
        if self.named(first) == self.named(known):
            # The hub had it all the time, and only counted as lacking it at a jump (decision 0191, point 4).
            self.lines.append(
                {"mode_change": {"from": "files", "to": "live", "reason": "files-stalled", "reference": known["seq"]}}
            )
            self.after, self.passed, self.new_from_files = known["seq"], None, True
            return
        if first["seq"] == known["seq"] or self.disagrees:
            need(self.disagrees, "the model has no rule for a disagreement that this check is the first to find")
            # The gap item for this disagreement has come already (ITEM-18, "A mismatch").
            self.other = self.disagrees
            self.end("position-mismatch")
            return
        same = self.remembered and self.named(first) == self.named(self.remembered)
        need(same, "the model has a rule only if the hub still begins with the event that the check has found")
        self.lines.append(
            {"mode_change": {"from": "files", "to": "live", "reason": "files-stalled", "reference": known["seq"]}}
        )
        self.gap = ("live-position-missing", known, None)
        self.after = known["seq"]

    def switch_waits(self, step):
        """What ends the wait of the switch after a stall while the hub brings nothing (decision 0187)."""
        known = self.reference
        if "arrives" in step:
            if not self.brought(known["seq"]):
                return  # What came has gone again before the receiver got it.
            first = self.found(self.brought(known["seq"])[0])
            need(first[0] == "event", "the model has no rule for a switch that meets such a message")
            if self.disagrees:
                # An earlier check has found another event, and none has found the reference since (decision 0187, point 1).
                self.other = self.disagrees
                self.end("position-mismatch")
                return
        else:
            need(step == {"time_runs_out": "answer-time"}, "the model has no rule for this step while the switch waits")
            need(self.last > known["seq"] and not self.disagrees, "the hub names a later event, and agrees")
            self.hub_names()
            if self.silent == 1:
                # One receiver can only have been slow. The reader opens another one.
                self.silent = 2
                return
        self.silent, self.stays = 0, False
        self.lines.append(
            {"mode_change": {"from": "files", "to": "live", "reason": "files-stalled", "reference": known["seq"]}}
        )
        # The item covers what the reader has remembered of the hub.
        self.remembered, self.after = None, known["seq"]
        if "arrives" in step:
            self.gap = ("live-position-missing", known, None)
        else:
            self.gap_item("live-position-missing", known, None)
            self.covers = True

    def goes_live(self, reason):
        """The check at a switch by choice, by the hub's first event from the reference on, and what follows (ITEM-18)."""
        known = self.reference
        place = next(iter(self.brought(known["seq"])), None)
        if place is None:
            # Nothing comes, so the read waits. Once the answer time is over, the reader asks the hub (decision 0192).
            self.checks = True
            return False
        kind, first = self.found(place)
        need(kind in ("event", "unreadable"), "the model has no rule for a check that meets such a fault")
        if first["seq"] > known["seq"]:
            self.remembered = min(self.remembered or first, first, key=lambda event: event["seq"])
            return False
        if first["enqueued"] != known["enqueued"]:
            need(reason == "caught-up", "the model has no rule for the check after a mismatch")
            self.gap_item("position-mismatch", known, None)
            # Until a check finds the reference, the reader remembers no event of the hub.
            self.disagrees, self.remembered, self.searched, self.names = self.named(first), None, None, []
            return False
        self.disagrees, self.new_from_files, self.stays = None, True, False
        self.lines.append({"mode_change": {"from": "files", "to": "live", "reason": reason, "reference": known["seq"]}})
        if first["offset"] != known["offset"]:
            self.gap_item("position-unproven", known, None)
        self.after, self.passed = known["seq"], None
        return True

    def ask_for_the_oldest(self, seq):
        """At a start at a number, or at the newest event, the question before a later event comes out (decision 0161)."""
        if self.least is None or self.lines or self.gap or seq <= self.least:
            return
        self.hub_names()
        # At a time, the reader cannot name the event that it wants: only a hub that holds nothing in front of this one shows a loss.
        if self.held[0] >= (self.least if self.time is None else seq):
            self.gap = ("start-unavailable", None, self.least)
            # At the newest event, the checkpoint names that one. Without one, it is a start at the earliest.
            self.first = self.first or ("earliest" if self.start == "newest" else self.start)

    def look_behind(self, seq):
        """At a jump in a live read, whether the hub still holds the event before it (decision 0163), and whether the hub has
        named one inside the jump (decision 0191, point 4). Says whether the read has gone back to the files."""
        need(not self.unproven, "the model has no rule for an event before the hub has confirmed the place")
        if self.covers:
            self.covers, self.covered = False, True
            return False
        before = [event["seq"] for event in (self.reference, self.reported) if event]
        if not before or self.gap or seq <= max(before) + 1:
            return False
        event = self.found(seq)[1]
        own = [known for known in self.names if not known["in_files"] and known["seq"] > max(before)]
        if any(known not in own for known in self.missed(event)):
            return False  # The item for a known event is due, so the reader doesn't ask.
        is_lost = self.held[0] > max(before) or any(known["seq"] < seq for known in own)
        # What counts at each jump in hand is what the reader remembered before the answer, so it takes that in afterwards.
        self.has_asked = True
        if is_lost and "files" in self.case or not self.whole:
            self.takes_the_answer_in()
        if is_lost:
            self.gap = ("live-position-missing", self.had, None)
        return is_lost and "files" in self.case and self.look_in_the_files(seq)

    def takes_the_answer_in(self):
        """What the hub has named at a jump, once no jump that is in hand needs the older answers any more."""
        if self.has_asked:
            self.hub_names()
        self.has_asked = False

    def hears_nothing(self):
        """The live link has been silent, or the receiver after a break has. The reader asks the hub (decision 0166)."""
        need(not self.stays and "files" not in self.case, "the model has a rule only for a live read without files")
        if self.start == "earliest" and not (self.reference or self.reported):
            # The reader opens the hub anew. If nothing comes again, there is no item.
            need(not self.brought(), "the hub gives what it holds")
            self.hub_names()
            return
        before = [event["seq"] for event in (self.reference, self.reported) if event]
        place = max(before) if before else self.least - 1 if self.least is not None else None
        need(place is not None, "the model has no rule for silence at this start")
        need(self.last >= place, "the hub has not named a lower number")
        self.hub_names()
        need(not [seq for seq in self.held if seq > place], "the hub gives what it holds")
        self.unproven = False
        if self.time and not before and self.last > place and self.is_before(self.last):
            self.least = self.last + 1
            return
        if self.covers or self.last == place and not self.awaits:
            return
        need(place not in self.held, "the hub has removed everything up to its newest number")
        if before:
            self.gap_item("live-position-missing", self.had, None)
        else:
            self.gap_item("start-unavailable", None, None, self.least)
            self.first = self.first or ("earliest" if self.start == "newest" else self.start)
        self.covers = True

    def read_live(self):
        """Everything that a receiver has to give now."""
        while not (self.over or self.stays) and self.brought(self.after + 1):
            seq = self.brought(self.after + 1)[0]
            self.after = seq
            if self.time and not self.lines and self.is_before(seq):
                self.least = max(self.least, seq + 1)
                self.seen = [self.hub[seq]]
                continue
            if self.time and not self.lines and self.ends_by_the_one_before(seq):
                return
            # At a time, an event with a lower number than the place can come: the hub's clock can have gone back.
            if self.least is None or self.time or seq >= self.least:
                self.ask_for_the_oldest(seq)
                if not self.look_behind(seq) and not self.over:
                    self.take(seq)
        self.takes_the_answer_in()

    def run(self):
        self.begin()
        for step in [None, *self.case["steps"]]:
            need(step is None or not self.over, "nothing happens after the end of the read")
            if step and "arrives" in step:
                self.held += [seq for seq in self.hub if self.last < seq <= step["arrives"]]
                self.last = step["arrives"]
                self.held = [seq for seq in self.held if seq > step.get("ages_out", -1) and seq != step.get("loses")]
                self.brings = step.get("brings")
                if self.silent:
                    self.switch_waits(step)
                elif self.asks:
                    # The reader's next question gets an answer that goes by what the hub holds now.
                    need("at_sequence_number" in self.start, "the model has a rule for this step only at a number")
                    self.asks = False
                    self.files_from_a_number()
            elif step and "file_comes" in step:
                # A later event in a file ends the switch, and nothing says so.
                self.silent = 0
                self.file_comes(step["file_comes"])
            elif step and self.silent:
                self.switch_waits(step)
            elif step and self.asks:
                need(
                    step == {"time_runs_out": "answer-time"},
                    "the model has no rule for this step while the reader asks again",
                )
                self.gap_item("position-mismatch", None, None)
                self.first, self.other = self.start, self.named(self.hub[self.last]) if self.last >= 0 else None
                self.end("position-mismatch")
            elif step == {"time_runs_out": "answer-time"} and self.checks:
                # The check has brought nothing. The hub's newest event counts from now on, if it is a later one.
                self.checks = False
                self.hub_names()
            elif step and step.get("time_runs_out") == "silence-of-the-files":
                self.files_fall_silent()
            elif step and "time_runs_out" in step:
                need(self.unproven == (step["time_runs_out"] == "answer-time"), "the answer time runs after a break")
                self.hears_nothing()
            elif step and "link_breaks" in step:
                self.link_breaks(step["link_breaks"], step.get("ages_out", -1))
            elif step:
                self.held = [seq for seq in self.held if seq > step["ages_out"]]
            if not (self.over or self.stays or self.asks):
                self.read_live()
            if not self.over:
                self.rests.append(len(self.lines))
        if self.first is None:
            # No event came, so the checkpoint is still the start (ITEM-19). One at the newest event is then at the earliest.
            self.first = "earliest" if self.start == "newest" else self.start
        return self


# ---- The form ----


def check_message(event):
    """The form of what is different in a message."""
    special = event.get("message", {})
    need(isinstance(special, dict) and set(special) <= MESSAGE_KEYS, "message has the keys that the README names")
    need("message" not in event or special, "message is not empty")
    alone = set(special) <= {"damage", "number"} and special.get("damage") in DAMAGE
    need("damage" not in special or alone, "a damage stands alone, or with a number")
    need("number" not in special or is_long(special["number"]), "the number of a message is a long")
    need("properties" not in special or not event["properties"], "the properties are in one of the two places")
    pairs = itertools.chain(special.get("annotations", []), special.get("properties", []))
    need(all(isinstance(pair, list) and len(pair) == 2 for pair in pairs), "an entry is a key and a value")


def check_events(events):
    need(isinstance(events, list), "events are a list")
    for event in events:
        need(
            isinstance(event, dict) and [key for key in event if key not in ("message", "in_files")] == EVENT_KEYS,
            f"an event has the keys {EVENT_KEYS}, in this order",
        )
        check_message(event)
        need("in_files" not in event or event["in_files"] in LACKS, "in_files is one that the README names")
        need(is_long(event["seq"]) and event["seq"] >= 0, "seq is a number from 0 on")
        moment(event["enqueued"])
        need(isinstance(event["offset"], str) and event["offset"], "an offset is a text that is not empty")
        properties = event["properties"]
        need(
            isinstance(properties, dict) and all(isinstance(v, str) for v in properties.values()),
            "properties are texts",
        )
        plain = not any(v in SPECIAL or v.endswith(" cannot be converted to an Avro type") for v in properties.values())
        need(plain, "no property has a text that EVENT-9 treats in its own way")
    numbers = [event["seq"] for event in events]
    need(numbers == sorted(set(numbers)), "each number is there once, in order")
    return {event["seq"]: event for event in events}


def check_case(case, rules, events, files):
    need(
        isinstance(case, dict)
        and set(case) - {"open", "files", "other_event", "unread", "other_number", "requests_fail"} == KEYS,
        f"case.json has the keys {sorted(KEYS)}",
    )
    need(case["read"] in ("live-first", "files-first"), "read is live-first or files-first")
    need("files" in case or case["read"] == "live-first", "a read that is files first has files")
    coming = [step["file_comes"] for step in case["steps"] if "file_comes" in step]
    named = [*case.get("files", []), *coming]
    need(named == list(files), "events.json and case.json name the same files, in the same order")
    need(not coming or "files" in case, "a file can come only if there are files")
    need(all(isinstance(r, str) and r in rules for r in case["rules"]) and case["rules"], "rules holds ids of spec/")
    need(case["wrong_reader"] and all(isinstance(t, str) and t for t in case["wrong_reader"]), "wrong_reader has text")
    need(type(case["include_offset"]) is bool, "include_offset is a boolean")
    start = case["start"]
    known = start in ("earliest", "newest") if isinstance(start, str) else len(start) == 1 and set(start) <= STARTS
    need(known, "start is one that the README names")
    kind, value = ("", None) if isinstance(start, str) else next(iter(start.items()))
    if kind.endswith("sequence_number"):
        need(is_long(value) and value >= 0, "a start has a number from 0 on")
        need(kind[:2] == "at" or value < 2**63 - 1, "no number comes after the greatest one")
    elif kind == "at_time":
        fine = isinstance(value, str) and re.fullmatch(r"[^.]*\.[0-9]{7}Z", value) and not value.endswith("0000Z")
        need(moment(value[:-5] + "Z" if fine else value), "a start has a time, in milliseconds or finer")
    elif kind.endswith("offset"):
        need(is_offset(value), "a start has an offset that is not empty, alone or with a number")
    elif kind:
        wanted = {"seq", "offset", "enqueued"} | ({"merge_time"} if kind == "after_event" else set())
        need(isinstance(value, dict) and set(value) == wanted and is_long(value["seq"]), "a checkpoint has its fields")
        need(isinstance(value["offset"], str) and value["offset"], "a checkpoint has an offset that is not empty")
        need(all(moment(value[key]) for key in wanted - {"seq", "offset"}), "a checkpoint has its times")
    if "requests_fail" in case:
        fails = case["requests_fail"]
        need(
            case["read"] == "files-first" and kind.endswith("sequence_number"),
            "requests_fail goes with a read that is files first, at a number",
        )
        need(
            isinstance(fails, dict) and fails and set(fails) <= set(case["files"]),
            "requests_fail names files of the listing",
        )
        need(
            set(fails.values()) <= {"every-time", "until-asked-again"}, "a request fails in a way that the README names"
        )
    need(
        set(case["hub"]) - {"brings", "at_first", "lacks", "begins_early"} == {"holds", "last_given"},
        "hub has holds and last_given",
    )
    lacks = case["hub"].get("lacks", [])
    need(isinstance(lacks, list) and set(lacks) <= set(events), "the hub lacks events of the case")
    need(not lacks or case["hub"]["last_given"] not in lacks and not case["steps"], "lacks has its limits")
    need("begins_early" not in case["hub"] or "at_time" in case["start"], "only a start at a time begins early")
    need(set(case["hub"].get("at_first", ("holds", "last_given"))) == {"holds", "last_given"}, "at_first has these two")
    for state in (case["hub"], case["hub"].get("at_first", case["hub"])):
        held, last = state["holds"], state["last_given"]
        need(held is None or len(held) == 2 and all(map(is_long, held)), "holds has two numbers, or is null")
        need(is_long(last), "last_given is a number")
        need(held is None or held[0] in events and held[1] in events, "the hub holds events of the case")
        need(last == -1 or last in events, "the last number given is that of an event of the case")
    other = case.get("other_number")
    need(other is None or is_long(other), "other_number is a number, or null")
    need("brings" not in case["hub"] or case["hub"]["brings"] in events, "a receiver brings events of the case")
    for step in case["steps"]:
        need(
            len(step) == 1
            and set(step) <= {"arrives", "ages_out", "file_comes", "time_runs_out", "link_breaks"}
            or set(step) == {"link_breaks", "ages_out"}
            or "arrives" in step
            and set(step) <= {"arrives", "ages_out", "brings", "loses"},
            "a step is one that the README names",
        )
        if "time_runs_out" in step:
            known = {"silence-of-the-files", "silence-of-the-live-link", "answer-time"}
            need(step["time_runs_out"] in known, "a time that runs out is one that the README names")
            continue
        for value in step.values():
            need("file_comes" in step or is_long(value) and value in events, "a step names an event of the case")
        come = step.get("arrives", step.get("link_breaks"))
        need(len(step) == 1 or max(step.values()) <= come, "a step says nothing of an event that has not come")
    given = {seq for blocks in files.values() for block in blocks for seq in block}
    need(given <= set(events), "a file holds events of the case")
    lacking = {seq for seq, event in events.items() if "in_files" in event}
    need(lacking <= given, "an event that lacks something in the files is in a file")
    plain = all(set(events[seq].get("message", {})) <= {"damage"} for seq in given)
    need(plain, "an event of a file has no values that a file cannot show")


def make(folder, rules):
    """The files that the script writes for a case, after a check of everything else in it."""
    case, source = parse_file(folder / "case.json"), parse_file(folder / "events.json")
    need(isinstance(source, dict) and set(source) - {"other_events"} == {"events", "files"}, "events.json has its keys")
    events, others = check_events(source["events"]), check_events(source.get("other_events", []))
    need(set(others) <= set(events), "another event has the number of an event of the case")
    need(not any("in_files" in event for event in others.values()), "another event is in no file")
    files = source["files"]
    need(all(re.fullmatch(r"blobs/[a-z0-9-]+\.avro", name) for name in files), "a file is blobs/<name>.avro")
    check_case(case, rules, events, files)
    model, other = (Model(case, events, others, files, whole).run() for whole in (False, True))
    lines, first = model.lines, model.first
    need(
        same([lines, model.rests, first], [other.lines, other.rests, other.first]),
        "both ways to hand events over give one stream",
    )
    data = (folder / "expected.jsonl").read_bytes().decode()
    need(data.endswith("\n") or not data, "each line ends in a line feed")
    expected = [parse(line) for line in data.splitlines()]
    for number, (want, have) in enumerate(zip(expected, lines, strict=False), 1):
        need(same(want, have), f"line {number} of expected.jsonl should be {json.dumps(have)}")
    need(len(expected) == len(lines), f"expected.jsonl should have {len(lines)} lines")
    need(same(case["first_checkpoint"], first), f"first_checkpoint should be {json.dumps(first)}")
    need(same(case["lines_at_rest"], model.rests), f"lines_at_rest should be {model.rests}")
    need(same(case.get("other_event"), model.other), f"other_event should be {json.dumps(model.other)}")
    search = {key: case[key] for key in ("unread", "other_number") if key in case}
    need(same(search, model.search), f"what the error of the search says should be {json.dumps(model.search)}")
    hub = {**events, **others}
    text = "".join(json.dumps({"seq": seq, "hex": message(event).hex()}) + "\n" for seq, event in hub.items())
    made = {folder / "messages.jsonl": text.encode()}
    for name, blocks in files.items():
        made[folder / name] = capture_file([[record(events[seq]) for seq in block] for block in blocks], None)
    return made


def main():
    if sys.argv[1:] not in ([], ["--check"]):
        print(__doc__)
        return 2
    rules = {rule for page in (ROOT / "spec").glob("*.md") for rule in RULE.findall(page.read_text(encoding="utf-8"))}
    folders = sorted(p for p in OUT.iterdir() if p.is_dir())
    problems, wanted, known = [] if folders else ["no cases found"], {}, {OUT / "README.md"}
    for folder in folders:
        known |= {folder / name for name in ("case.json", "events.json", "expected.jsonl")}
        try:
            wanted |= make(folder, rules)
        except (Wrong, OSError, UnicodeError) as error:
            problems.append(f"{folder.name}: {error}")
            known |= {p for p in folder.rglob("*") if p.is_file()}
    strays = {p for p in OUT.rglob("*") if p.is_file()} - known - set(wanted)
    problems += [f"not part of a case: {p.relative_to(ROOT).as_posix()}" for p in sorted(strays)]
    stale = [p for p, data in wanted.items() if not p.is_file() or p.read_bytes() != data]
    if sys.argv[1:]:
        problems += [f"out of date: {p.relative_to(ROOT).as_posix()}" for p in stale]
    else:
        for path in stale:
            path.parent.mkdir(exist_ok=True)
            path.write_bytes(wanted[path])
    print(f"{len(folders)} live cases, {len(problems)} problems")
    for problem in problems:
        print(problem)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
