"""Makes the Capture files of the shared cases in testdata/stream/ and testdata/partition/, or checks
that they are up to date. Both also check the form of each case's other files.

The files are built from each case's events.json. What a case expects is written by hand from the
specification. This script checks its form, the numbers and times of its events, the gap items, and how
the read ends, with the keys of case.json that describe the error. It says nothing about whether the
other values are right. Each of the two folders describes its cases in its README.md.

Usage: python3 make_stream_cases.py [--check]
"""

import base64
import datetime
import itertools
import json
import pathlib
import re
import sys

from make_cases import DOCUMENTED, FIVE, FOUR, INT64_MAX, INT64_MIN, OTHER_SYNC, SYNC
from make_cases import block, entry, header, long, raw, stored, text
from partition_starts import (
    ARCHIVED,
    END_KEYS,
    NO_LENGTH,
    NO_RIGHT,
    RESUMES,
    Read,
    Unsettled,
    begins_again,
    is_start,
    named,
)

ROOT = pathlib.Path(__file__).resolve().parents[2]
# Each folder of cases, with what a case there asks: the read of one file, or of a partition's files.
OUT = {ROOT / "testdata" / "stream": "file", ROOT / "testdata" / "partition": "files-only"}
CASE_KEYS = {"about", "rules", "wrong_reader", "read", "include_offset", "asks_hub", "files"}
# What a read of a partition's files is asked besides.
PARTITION_KEYS = {"start", "until", "first_checkpoint"}
GAP_REASON = "files-continuity-unproven"
# The years 1 to 9999, in milliseconds from 1970.
FIRST_TIME, LAST_TIME = -62_135_596_800_000, 253_402_300_799_999
STORED_KEYS = ["note", "seq", "offset", "enqueued_time_utc", "system_properties", "properties", "body"]
EVENT_KEYS = {
    "seq",
    "enqueued",
    "merge_time",
    "origin",
    "partition_key",
    "offset",
    "body",
    "properties",
    "annotations",
    "fields",
    "dropped",
}
PLACES = {"annotation", "field", "property"}
# The hub's own names, which are never given or dropped as an annotation (EVENT-12, EVENT-15).
HUB_NAMES = {
    f"x-opt-{name}" for name in ("sequence-number", "offset", "enqueued-time", "partition-key", "sequence-number-epoch")
}
TIME = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}Z")
RULE = re.compile(r"\*\*((?:EVENT|ITEM|MERGE|CAP)-[1-9][0-9]*)")
# The names that testdata/stream/README.md lists: of a fault in an event, and of each kind of damage.
EVENT_ERRORS = {"enqueued-time-unusable", "offset-unusable", "sequence-number-not-rising"}
HEADER_DAMAGE = {"bad-magic": "bad-magic", "cut-after-header": "truncated", "other-codec": "unsupported-codec"}
BLOCK_DAMAGE = {
    "other-sync-marker": "bad-sync-marker",
    "extra-byte": "block-trailing-bytes",
    "cut-before-sync-marker": "truncated",
    "bad-union-index": "union-index-out-of-range",
}
# What can happen to a file between the listing and the first request for it, each with its error (ITEM-22).
STORAGE_ERRORS = {
    "changed": "file-changed",
    "gone": "file-gone",
    "archived": ARCHIVED,
    "empty": "truncated",
    "empty-and-changed": "file-changed",
    "empty-without-an-etag": NO_LENGTH,
    "length-unknown": NO_LENGTH,
    "refused": NO_RIGHT,
}
# The fields of the properties section (EVENT-10), each with the type of its value.
FIELDS = {
    **dict.fromkeys(["message-id", "to", "subject", "reply-to", "correlation-id"], "string"),
    **dict.fromkeys(["content-type", "content-encoding", "group-id", "reply-to-group-id"], "string"),
    **dict.fromkeys(["creation-time", "absolute-expiry-time"], "time"),
    "user-id": "bytes",
    "group-sequence": "long",
}


# The keys of case.json that go with how the read ends.
END_ONLY = {"stopped_at", "new_start", "failed_file"}.union(*END_KEYS.values())


class Wrong(Exception):
    """A file of a case is not in the form that the README describes."""


def need(condition, what):
    if not condition:
        raise Wrong(what)


# ---- Reading JSON strictly ----


def one_of_each(pairs):
    names = [name for name, _ in pairs]
    need(len(set(names)) == len(names), "an object has a key twice")
    return dict(pairs)


def refuse(literal):
    raise Wrong(f"{literal} is not a number that a case can hold")


def parse(data):
    try:
        # Text, and not bytes, so that only UTF-8 is read.
        value = json.loads(data, object_pairs_hook=one_of_each, parse_float=refuse, parse_constant=refuse)
        # Half of a surrogate pair, written as an escape, is no text that every language can hold.
        json.dumps(value, ensure_ascii=False).encode()
    except ValueError as error:
        raise Wrong(f"not JSON that every language can read: {error}") from error
    return value


def parse_file(path):
    data = path.read_bytes()
    need(b"\r" not in data, f"{path.name} has no carriage return")
    return parse(data.decode())


def is_long(value):
    return type(value) is int and INT64_MIN <= value <= INT64_MAX


def unhex(value, size=None):
    need(isinstance(value, str) and re.fullmatch(r"([0-9a-f]{2})*", value) is not None, "bytes are lowercase hex")
    data = bytes.fromhex(value)
    need(size is None or len(data) == size, f"{size} bytes are needed")
    return data


# ---- The files ----


def stored_entry(pair, union):
    need(isinstance(pair, list) and len(pair) == 2 and isinstance(pair[0], str), "an entry is a key and a value")
    key, value = pair
    need(isinstance(value, dict) and len(value) == 1, "a value is an object with one key, its type")
    kind, content = next(iter(value.items()))
    need(kind in union, f"the file's schema has no {kind} here")
    if kind == "double":
        # The bits are written as they are: a NaN need not survive a conversion to Python's float.
        return text(key) + long(union.index(kind)) + unhex(content, 8)[::-1]
    if kind == "long":
        need(is_long(content), "a long is a signed 64-bit integer")
    elif kind == "string":
        need(isinstance(content, str), "a string is a JSON string")
    elif kind == "bytes":
        content = unhex(content)
    else:
        need(content is None, "a null is a JSON null")
    return entry(key, kind, content, union)


def stored_map(pairs, union):
    need(isinstance(pairs, list), "a map is a list of entries")
    if not pairs:
        return long(0)
    return long(len(pairs)) + b"".join(stored_entry(pair, union) for pair in pairs) + long(0)


def stored_event(event, union=FIVE, bad_index=False):
    """`bad_index` gives the body a type that its union does not have."""
    need(isinstance(event, dict) and list(event) == STORED_KEYS, f"an event has the keys {STORED_KEYS}, in this order")
    need(is_long(event["seq"]), "seq is a signed 64-bit integer")
    for key in ("note", "offset", "enqueued_time_utc"):
        need(isinstance(event[key], str), f"{key} is a string")
    body = event["body"]
    stored_body = long(0) if body is None else long(1) + raw(unhex(body))
    return b"".join(
        [
            long(event["seq"]),
            text(event["offset"]),
            text(event["enqueued_time_utc"]),
            stored_map(event["system_properties"], FOUR),
            stored_map(event["properties"], union),
            long(2) if bad_index else stored_body,
        ]
    )


def stored_time(event):
    """The enqueued time in milliseconds, or None if the entry is not there once, as a long."""
    times = [value for key, value in event["system_properties"] if key == "x-opt-enqueued-time"]
    return times[0].get("long") if len(times) == 1 else None


def file_with_other_header(blocks):
    """A sound file with the documented schema, the deflate codec and a sync marker of its own."""
    made = [header(DOCUMENTED, b"deflate")[: -len(SYNC)] + OTHER_SYNC]
    for events in blocks:
        data = b"".join(stored_event(event, FOUR) for event in events)
        made.append(block(len(events), stored(data), sync=OTHER_SYNC))
    return b"".join(made)


def capture_file(blocks, damage):
    need(isinstance(blocks, list) and all(isinstance(events, list) for events in blocks), "a file is a list of blocks")
    need(blocks, "a file has at least one block, which can be empty")
    kind = damage and damage["kind"]
    if kind in BLOCK_DAMAGE:
        need(damage["block"] < len(blocks), "the damaged block is one of the file's")
        need(kind != "cut-before-sync-marker" or damage["block"] == len(blocks) - 1, "nothing follows a cut")
    head = header()
    if kind == "bad-magic":
        head = b"Obj\x02" + head[4:]
    if kind == "other-codec":
        head = header(codec=b"snappy")
    made = [head]
    for n, events in enumerate(blocks):
        here = kind if damage and damage.get("block") == n else None
        need(here != "bad-union-index" or events, "the block with a bad index has an event")
        data = b"".join(map(stored_event, events[:-1]))
        if events:
            data += stored_event(events[-1], bad_index=here == "bad-union-index")
        if here == "extra-byte":
            data += b"\x00"
        made.append(block(len(events), data, sync=OTHER_SYNC if here == "other-sync-marker" else SYNC))
        if here == "cut-before-sync-marker":
            made[-1] = made[-1][: -len(SYNC)]
    return head if kind == "cut-after-header" else b"".join(made)


# ---- The form of an expected stream ----


def check_value(value, kinds):
    need(isinstance(value, dict) and len(value) == 1, "a value is an object with one key, its type")
    kind, content = next(iter(value.items()))
    need(kind in kinds, f"no value has the type {kind} here")
    if kind == "long":
        need(is_long(content), "a long is a signed 64-bit integer")
    elif kind == "string":
        need(isinstance(content, str), "a string is a JSON string")
    elif kind == "bytes":
        check_base64(content)
    elif kind == "double":
        unhex(content, 8)
    elif kind == "null":
        need(content is None, "a null is a JSON null")
    else:
        check_time(content)


def check_base64(value):
    need(isinstance(value, str), "bytes are a base64 string")
    try:
        same = base64.b64encode(base64.b64decode(value, validate=True)).decode() == value
    except ValueError:
        same = False
    need(same, f"{value!r} is not base64 in its one normal form")


def check_time(value):
    need(isinstance(value, str) and TIME.fullmatch(value) is not None, f"{value!r} is not a time with three digits")
    try:
        datetime.datetime.strptime(value, "%Y-%m-%dT%H:%M:%S.%fZ")
    except ValueError:
        raise Wrong(f"{value!r} is not a real time") from None


def check_event(event, include_offset):
    need(isinstance(event, dict) and set(event) == EVENT_KEYS, f"an event has the keys {sorted(EVENT_KEYS)}")
    need(is_long(event["seq"]), "seq is a signed 64-bit integer")
    check_time(event["enqueued"])
    check_time(event["merge_time"])
    need(event["origin"] == "files", "the origin is files")
    need(event["partition_key"] is None or isinstance(event["partition_key"], str), "partition_key is a string or null")
    need(isinstance(event["offset"], str if include_offset else type(None)), "offset is there exactly if asked for")
    need(event["offset"] != "", "an offset is not empty")
    if event["body"] is not None:
        check_base64(event["body"])
    for place in ("properties", "annotations", "fields"):
        need(isinstance(event[place], dict), f"{place} is an object")
    for value in event["properties"].values():
        check_value(value, FIVE)
    for name, value in event["annotations"].items():
        need(name not in {*FIELDS, *HUB_NAMES}, f"{name} is not given as an annotation")
        check_value(value, FOUR)
    for name, value in event["fields"].items():
        need(name in FIELDS, f"{name} is not a field")
        check_value(value, [FIELDS[name]])
        need(name != "group-sequence" or 0 <= value["long"] < 1 << 32, "a group sequence has 32 bits and no sign")
    dropped = event["dropped"]
    need(isinstance(dropped, list), "dropped is a list")
    for item in dropped:
        need(isinstance(item, dict) and set(item) == {"place", "key"}, "a dropped key has a place and a key")
        need(all(isinstance(v, str) for v in item.values()), "a dropped key's place and key are strings")
        need(item["place"] in PLACES, "a dropped key has a known place")
        named = item["key"] in FIELDS or item["key"] == "partition-key"
        need(item["place"] != "field" or named, "a dropped field has a field's name")
        need(
            item["place"] != "annotation" or item["key"] not in {*FIELDS, *HUB_NAMES},
            "this key is dropped as a field, or left out",
        )
        kept = event[{"property": "properties", "annotation": "annotations", "field": "fields"}[item["place"]]]
        need(item["key"] not in kept, "a dropped key has no value in its place")
        key_dropped = item == {"place": "field", "key": "partition-key"}
        need(not key_dropped or event["partition_key"] is None, "a dropped partition key is null")
    order = [(item["place"].encode(), item["key"].encode()) for item in dropped]
    need(order == sorted(set(order)), "dropped is sorted by UTF-8 bytes, with each pair once")


def fault_of(event, before):
    """The error that an event stops the read with, after one with the number `before`, or None (CAP-3)."""
    seq, time, offset, _ = event
    if before is not None and seq <= before:
        return "sequence-number-not-rising"
    if time is None or not FIRST_TIME <= time <= LAST_TIME:
        return "enqueued-time-unusable"
    return None if offset else "offset-unusable"


def gaps_due(events, placed, error):
    """The gap items that a partition's files call for, each with the number of events that come before it.

    `events` are the ones that the expected stream gives, `placed` all that could come: number, time, offset and file."""
    due = []
    for n in range(1, min(len(events), len(placed) - 1) + 1):
        (seq, _, _, file), (next_seq, time, _, next_file) = placed[n - 1], placed[n]
        if next_file == file or next_seq <= seq + 1:
            continue
        found = None if error == "enqueued-time-unusable" else {"seq": next_seq, "enqueued": written_time(time)}
        if n < len(events):
            found = {key: events[n][key] for key in ("seq", "enqueued")}
        last = {key: events[n - 1][key] for key in ("seq", "enqueued")}
        due.append((n, {"last_known": last, "next_found": found, "reason": GAP_REASON, "requested": None}))
    return due


def new_start_due(files, failed, given, failing):
    """The number at which a new read can start behind the file that failed, or None (ITEM-22). `given` has the numbers."""
    for n, file in enumerate(files[failed + 1 :], failed + 1):
        for place, events in enumerate(file):
            if n in failing and place >= failing[n][0]:
                return None
            if events:
                usable = fault_of((*events[0], n), given[-1] if given else None) is None
                return events[0][0] if usable else None
    return None


def written_time(milliseconds):
    moment = datetime.datetime(1970, 1, 1) + datetime.timedelta(milliseconds=milliseconds)
    return moment.isoformat(timespec="milliseconds") + "Z"


def same(one, other):
    """As JSON: in Python, True is equal to 1."""
    return json.dumps(one, sort_keys=True) == json.dumps(other, sort_keys=True)


def files_that_fail(case):
    """The files that cannot be read to their end, by their place in the list and in its order: the sound blocks before the
    fault, and the error."""
    failing = {case["files"].index(one["file"]): (0, STORAGE_ERRORS[one["state"]]) for one in case.get("storage", [])}
    if damage := case.get("damage"):
        failing[damage["file"]] = (damage.get("block", 0), {**HEADER_DAMAGE, **BLOCK_DAMAGE}[damage["kind"]])
    return dict(sorted(failing.items()))


def check_expected(data, case, files):
    """`files` has the number, time and offset of each event, in the blocks of each file."""
    stopped_at, failing = case.get("stopped_at"), files_that_fail(case)
    # From the earliest event, the first of these files is the only one that the read comes to.
    first = min(failing, default=None)
    sound_blocks, of_file = failing.get(first, (0, None))
    blocks = [[(*event, n) for event in block] for n, file in enumerate(files) for block in file]
    stored = [event[0] for block in blocks for event in block]
    need(data.endswith(b"\n") and b"\r" not in data, "each line ends in a line feed")
    lines = [parse(line) for line in data.decode().split("\n")[:-1]]
    need(all(isinstance(line, dict) and len(line) == 1 for line in lines), "a line is an object with one key")
    kinds = [next(iter(line)) for line in lines]
    need(
        kinds[-1:] == ["end"] and set(kinds[:-1]) <= {"event", "gap"}, "the lines are events and gaps, and then one end"
    )
    end = lines[-1]["end"]
    need(isinstance(end, dict) and set(end) == {"error"}, "end has the key error")
    error = end["error"]
    events = [line["event"] for line in lines if "event" in line]
    for event in events:
        check_event(event, case["include_offset"])
    if case.get("start", "earliest") != "earliest":
        check_from_start(lines, error, case, files, {n: name for n, (_, name) in failing.items()})
        return
    known = error is None or isinstance(error, str) and (error in EVENT_ERRORS or error == of_file)
    need(known, "error is null, the name of a fault in an event, or that of the first file that fails")
    need(error is not None or not failing, "a read that needs a file that fails does not end normally")
    given = [event["seq"] for event in events]
    need(
        all(a < b for a, b in zip(given, given[1:], strict=False)),
        "the sequence numbers of the events that are given rise",
    )
    need(given == stored[: len(given)], "the events are the first ones of the files, in order")
    need(error is not None or len(given) == len(stored), "a read that ends normally gives every event of the files")
    need((error in EVENT_ERRORS) == (stopped_at is not None), "stopped_at is there exactly if an event stops the read")
    # Only these events can come out or stop the read: the blocks before the first fault of a file, or all if there is none.
    sound = blocks
    if failing:
        sound = blocks[: sum(map(len, files[:first])) + sound_blocks]
    placed = [event for block in sound for event in block]
    due = [event[0] for event in placed]
    need(given == due[: len(given)], "no event of a block that cannot be read or after it is given")
    if error is not None and error == of_file:
        need(given == due, "the events of the blocks before the fault are all given")
    if stopped_at is not None:
        need(
            due[len(given) :][:1] == [stopped_at],
            "stopped_at is the event stored after the ones that are given, in a block before any fault of a file",
        )
    before = [None, *given]
    faults = [fault_of(event, last) for event, last in zip(placed, before, strict=False)]
    need(not any(faults[: len(given)]), "an event that stops the read is not given")
    times = [written_time(event[1]) for event in placed[: len(given)]]
    need([event["enqueued"] for event in events] == times, "enqueued is the time that is stored")
    # Times in this form compare as text.
    need([event["merge_time"] for event in events] == list(itertools.accumulate(times, max)), "merge_time never falls")
    if stopped_at is not None:
        need(error == faults[len(given)], f"the error of the event at stopped_at is {faults[len(given)]}")
    gaps = [(kinds[:n].count("event"), line["gap"]) for n, line in enumerate(lines) if "gap" in line]
    wanted = gaps_due(events, placed, error)
    need(same(gaps, wanted), f"the gap items, each with the number of events before it, are {json.dumps(wanted)}")
    given_by_storage = {one["file"] for one in case.get("storage", [])}
    of_storage = error is not None and error == of_file and case["files"][first] in given_by_storage
    need(("failed_file" in case) == of_storage, "failed_file is there with an error of storage")
    need(not of_storage or case["failed_file"] == case["files"][first], "failed_file is the first file that fails")
    need(("new_start" in case) == (case["read"] != "file" and error is not None), "new_start is there with an error")
    if case["read"] != "file":
        wanted = {"at_event": named(placed[0])} if given else "earliest"
        need(same(case["first_checkpoint"], wanted), f"first_checkpoint is {json.dumps(wanted)}")
    if "new_start" in case:
        failed = first if error == of_file else placed[len(given)][-1]
        # If somebody has to act, the error names no new start: the file can be sound (ITEM-22).
        wanted = None if error in (ARCHIVED, NO_LENGTH, NO_RIGHT) else new_start_due(files, failed, given, failing)
        if stopped_at is not None and given:
            last, fault = placed[len(given) - 1], placed[len(given)]
            if last[-1] != fault[-1] and begins_again(last, fault):
                wanted = fault[0]
        need(same(case["new_start"], wanted), f"new_start is {json.dumps(wanted)}")


def check_from_start(lines, error, case, files, errors):
    """The items of a read from another start than the earliest event, and the keys that go with its end."""
    try:
        read = Read(case, files, errors)
        items, ends_with, keys = read.run()
    except Unsettled as open_point:
        raise Wrong(f"no case can expect a stream for what is open: {open_point}") from None
    shown = [
        {"event": {key: line["event"][key] for key in ("seq", "enqueued", "merge_time")}} if "event" in line else line
        for line in lines[:-1]
    ]
    need(same(shown, items), f"the numbers and times of the events, and the gap items, are {json.dumps(items)}")
    need(same(error, ends_with), f"the error is {json.dumps(ends_with)}")
    has = {key: case[key] for key in END_ONLY if key in case}
    need(same(has, keys), f"the keys that go with the end are {json.dumps(keys)}")
    wanted = read.first_checkpoint
    need(same(case["first_checkpoint"], wanted), f"first_checkpoint is {json.dumps(wanted)}")
    numbers = [event[0] for file in files for block in file for event in block]
    need(numbers.count(case.get("stopped_at")) <= 1, "stopped_at is the number of one event alone")


# ---- A case ----


def check_damage(damage, read, files):
    need(isinstance(damage, dict) and isinstance(damage.get("kind"), str), "damage is an object with a kind")
    if read != "file":
        need(damage.get("file") in files, "damage names one of the case's files")
        damage = {key: value for key, value in damage.items() if key != "file"}
    if damage["kind"] in HEADER_DAMAGE:
        need(set(damage) == {"kind"}, "damage of the header has a kind alone")
    else:
        need(damage["kind"] in BLOCK_DAMAGE, "the kind of the damage is one of the README's")
        number = damage.get("block")
        need(
            set(damage) == {"kind", "block"} and type(number) is int and number >= 0,
            "damage of a block names it, from 0",
        )


def check_storage(storage, files):
    need(isinstance(storage, list) and storage, "storage is a list, and not empty")
    for one in storage:
        need(isinstance(one, dict) and set(one) == {"file", "state"}, "an entry of storage has a file and a state")
        need(isinstance(one["state"], str) and one["state"] in STORAGE_ERRORS, "a state is one of the README's")
    named = [one["file"] for one in storage]
    need(named == [name for name in files if name in named], "storage names files of the case once, in their order")


def check_case(case, rules, read):
    keys = CASE_KEYS if read == "file" else CASE_KEYS | PARTITION_KEYS
    need(
        isinstance(case, dict)
        and set(case) - {"open", "damage", "other_header", "storage", "past_unreadable"} - END_ONLY == keys,
        f"case.json has the keys {sorted(keys)}",
    )
    for key in ("rules", "wrong_reader"):
        need(isinstance(case[key], list) and case[key], f"{key} is a list, and not empty")
    need(isinstance(case["files"], list), "files is a list")
    texts = [case["about"], case.get("open", "-"), *case["wrong_reader"]]
    need(all(isinstance(t, str) and t for t in texts), "about, open and wrong_reader have text")
    need(all(isinstance(r, str) and r in rules for r in case["rules"]), "rules holds ids that spec/ has")
    need("stopped_at" not in case or is_long(case["stopped_at"]), "stopped_at is a sequence number")
    if "damage" in case:
        check_damage(case["damage"], read, case["files"])
    if "storage" in case:
        need(read != "file" and "other_header" not in case, "storage goes with a partition case, without other_header")
        check_storage(case["storage"], case["files"])
        damaged = case.get("damage", {}).get("file")
        need(damaged not in [one["file"] for one in case["storage"]], "storage and damage are about different files")
    need(case["read"] == read, f"a case in this folder has the read {read}")
    need(read != "file" or len(case["files"]) == 1, "a read of one file has one file")
    if read != "file":
        need(is_start(case["start"]) and case["until"] == "caught-up", "start and until are known")
    resumes = isinstance(case.get("start"), dict) and set(case["start"]) <= RESUMES
    need(
        "past_unreadable" not in case or case["past_unreadable"] is True and resumes,
        "past_unreadable is true, at a resume",
    )
    others = {key for of_end in END_KEYS.values() for key in of_end} & set(case)
    need(not others or case.get("start", "earliest") != "earliest", f"{sorted(others)} go with another start")
    other = case.get("other_number")
    need(other is None or is_long(other), "other_number is a number, or null")
    need(
        type(case["include_offset"]) is bool and case["asks_hub"] is False,
        "include_offset is a boolean, asks_hub false",
    )


def make(folder, rules, read):
    """The bytes of a case's files, by path, after a check of the form of everything else in it."""
    case = parse_file(folder / "case.json")
    check_case(case, rules, read)
    files = parse_file(folder / "events.json")
    need(isinstance(files, dict), "events.json is an object")
    need(list(files) == case["files"], "events.json and case.json name the same files, in the same order")
    need(all(re.fullmatch(r"blobs/[a-z0-9-]+\.avro", name) for name in files), "a file is blobs/<name>.avro")
    damage = case.get("damage")
    if damage:
        damage["file"] = case["files"].index(damage.get("file", case["files"][0]))
    made = {
        folder / name: capture_file(blocks, damage if damage and damage["file"] == n else None)
        for n, (name, blocks) in enumerate(files.items())
    }
    if "other_header" in case:
        other = case["other_header"]
        need(read != "file" and other in case["files"] and not damage, "other_header names one of several sound files")
        made[folder / other] = file_with_other_header(files[other])
    stored = [
        [[(event["seq"], stored_time(event), event["offset"]) for event in events] for events in blocks]
        for blocks in files.values()
    ]
    expected = (folder / "expected.jsonl").read_bytes()
    check_expected(expected, case, stored)
    return made


def main():
    if sys.argv[1:] not in ([], ["--check"]):
        print(__doc__)
        return 2
    folders = {p: read for out, read in OUT.items() for p in sorted(out.iterdir()) if p.is_dir()}
    rules = {rule for page in (ROOT / "spec").glob("*.md") for rule in RULE.findall(page.read_text(encoding="utf-8"))}
    problems = [f"no cases found for the read {read}" for read in OUT.values() if read not in folders.values()]
    wanted, failed = {}, set()
    for folder, read in folders.items():
        try:
            wanted |= make(folder, rules, read)
        except (Wrong, OSError, UnicodeError) as error:
            problems.append(f"{folder.relative_to(ROOT).as_posix()}: {error}")
            failed.add(folder)
    known = {f / name for f in folders for name in ("case.json", "events.json", "expected.jsonl")}
    known |= {out / "README.md" for out in OUT}
    # A case that failed has not said which files it has.
    present = {p for out in OUT for p in out.rglob("*") if p.is_file() and not failed & set(p.parents)}
    strays = present - known - set(wanted)
    problems += [f"not part of a case: {p.relative_to(ROOT).as_posix()}" for p in sorted(strays)]
    stale = [p for p, data in wanted.items() if not p.is_file() or p.read_bytes() != data]
    if sys.argv[1:]:
        problems += [f"out of date: {p.relative_to(ROOT).as_posix()}" for p in stale]
    else:
        for path in stale:
            path.parent.mkdir(exist_ok=True)
            path.write_bytes(wanted[path])
        print(f"{len(folders)} cases, {len(stale)} files written")
    for problem in problems:
        print(problem)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
