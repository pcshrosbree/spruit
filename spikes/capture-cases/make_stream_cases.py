"""Makes the Capture files of the shared stream cases in testdata/stream/, or checks that they are
up to date. Both also check the form of each case's other files.

The files are built from each case's events.json. What a case expects is written by hand from the
specification: this script checks its form and that its sequence numbers are those of the files. It
says nothing about whether the values are right. The format of a case is described in testdata/stream/README.md.

Usage: python3 make_stream_cases.py [--check]
"""

import base64
import datetime
import json
import pathlib
import re
import sys

from make_cases import FIVE, FOUR, INT64_MAX, INT64_MIN, OTHER_SYNC, SYNC, block, entry, header, long, raw, text

ROOT = pathlib.Path(__file__).resolve().parents[2]
OUT = ROOT / "testdata" / "stream"
CASE_KEYS = {"about", "rules", "wrong_reader", "read", "include_offset", "asks_hub", "files"}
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
HEADER_DAMAGE = {"bad-magic": "bad-magic", "cut-after-header": "truncated"}
BLOCK_DAMAGE = {
    "other-sync-marker": "bad-sync-marker",
    "extra-byte": "block-trailing-bytes",
    "cut-before-sync-marker": "truncated",
}
# The fields of the properties section (EVENT-10), each with the type of its value.
FIELDS = {
    **dict.fromkeys(["message-id", "to", "subject", "reply-to", "correlation-id"], "string"),
    **dict.fromkeys(["content-type", "content-encoding", "group-id", "reply-to-group-id"], "string"),
    **dict.fromkeys(["creation-time", "absolute-expiry-time"], "time"),
    "user-id": "bytes",
    "group-sequence": "long",
}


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


def stored_event(event):
    need(isinstance(event, dict) and list(event) == STORED_KEYS, f"an event has the keys {STORED_KEYS}, in this order")
    need(is_long(event["seq"]), "seq is a signed 64-bit integer")
    for key in ("note", "offset", "enqueued_time_utc"):
        need(isinstance(event[key], str), f"{key} is a string")
    body = event["body"]
    return b"".join(
        [
            long(event["seq"]),
            text(event["offset"]),
            text(event["enqueued_time_utc"]),
            stored_map(event["system_properties"], FOUR),
            stored_map(event["properties"], FIVE),
            long(0) if body is None else long(1) + raw(unhex(body)),
        ]
    )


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
    made = [head]
    for n, events in enumerate(blocks):
        data = b"".join(map(stored_event, events))
        here = kind if damage and damage.get("block") == n else None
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
    need(event["origin"] == "archive", "the origin is archive")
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
    order = [(item["place"].encode(), item["key"].encode()) for item in dropped]
    need(order == sorted(set(order)), "dropped is sorted by UTF-8 bytes, with each pair once")


def check_expected(data, include_offset, blocks, stopped_at, damage):
    stored = [seq for block in blocks for seq in block]
    need(data.endswith(b"\n") and b"\r" not in data, "each line ends in a line feed")
    lines = [parse(line) for line in data.decode().split("\n")[:-1]]
    need(all(isinstance(line, dict) and len(line) == 1 for line in lines), "a line is an object with one key")
    kinds = [next(iter(line)) for line in lines]
    need(kinds == ["event"] * (len(kinds) - 1) + ["end"], "the lines are events and then one end")
    end = lines[-1]["end"]
    need(isinstance(end, dict) and set(end) == {"error"}, "end has the key error")
    error = end["error"]
    of_damage = damage and {**HEADER_DAMAGE, **BLOCK_DAMAGE}[damage["kind"]]
    known = error is None or isinstance(error, str) and (error in EVENT_ERRORS or error == of_damage)
    need(known, "error is null, the name of a fault in an event, or that of the case's damage")
    need(error is not None or damage is None, "a read of a damaged file does not end normally")
    for line in lines[:-1]:
        check_event(line["event"], include_offset)
    given = [line["event"]["seq"] for line in lines[:-1]]
    need(
        all(a < b for a, b in zip(given, given[1:], strict=False)),
        "the sequence numbers of the events that are given rise",
    )
    need(given == stored[: len(given)], "the events are the first ones of the files, in order")
    need(error is not None or len(given) == len(stored), "a read that ends normally gives every event of the files")
    need((error in EVENT_ERRORS) == (stopped_at is not None), "stopped_at is there exactly if an event stops the read")
    # Only these events can come out or stop the read: the blocks before the damage, or all if there is none.
    sound = blocks[: damage.get("block", 0)] if damage else blocks
    due = [seq for block in sound for seq in block]
    need(given == due[: len(given)], "no event of a damaged block or after it is given")
    if error is not None and error == of_damage:
        need(given == due, "the events of the blocks before the damage are all given")
    if stopped_at is not None:
        need(
            due[len(given) :][:1] == [stopped_at],
            "stopped_at is the event stored after the ones that are given, in a block before any damage",
        )


# ---- A case ----


def check_damage(damage):
    need(isinstance(damage, dict) and isinstance(damage.get("kind"), str), "damage is an object with a kind")
    if damage["kind"] in HEADER_DAMAGE:
        need(set(damage) == {"kind"}, "damage of the header has a kind alone")
    else:
        need(damage["kind"] in BLOCK_DAMAGE, "the kind of the damage is one of the README's")
        number = damage.get("block")
        need(
            set(damage) == {"kind", "block"} and type(number) is int and number >= 0,
            "damage of a block names it, from 0",
        )


def check_case(case, rules):
    need(
        isinstance(case, dict) and set(case) - {"open", "stopped_at", "damage"} == CASE_KEYS,
        f"case.json has the keys {sorted(CASE_KEYS)}",
    )
    for key in ("rules", "wrong_reader", "files"):
        need(isinstance(case[key], list) and case[key], f"{key} is a list, and not empty")
    texts = [case["about"], case.get("open", "-"), *case["wrong_reader"]]
    need(all(isinstance(t, str) and t for t in texts), "about, open and wrong_reader have text")
    need(all(isinstance(r, str) and r in rules for r in case["rules"]), "rules holds ids that spec/ has")
    need("stopped_at" not in case or is_long(case["stopped_at"]), "stopped_at is a sequence number")
    if "damage" in case:
        check_damage(case["damage"])
    need(case["read"] == "file" and len(case["files"]) == 1, "a read of one file has one file")
    need(
        type(case["include_offset"]) is bool and case["asks_hub"] is False,
        "include_offset is a boolean, asks_hub false",
    )


def make(folder, rules):
    """The bytes of a case's files, by path, after a check of the form of everything else in it."""
    case = parse((folder / "case.json").read_text(encoding="utf-8"))
    check_case(case, rules)
    files = parse((folder / "events.json").read_text(encoding="utf-8"))
    need(isinstance(files, dict), "events.json is an object")
    need(list(files) == case["files"], "events.json and case.json name the same files, in the same order")
    need(all(re.fullmatch(r"blobs/[a-z0-9-]+\.avro", name) for name in files), "a file is blobs/<name>.avro")
    damage = case.get("damage")
    made = {folder / name: capture_file(blocks, damage) for name, blocks in files.items()}
    stored = [[event["seq"] for event in events] for blocks in files.values() for events in blocks]
    expected = (folder / "expected.jsonl").read_bytes()
    check_expected(expected, case["include_offset"], stored, case.get("stopped_at"), damage)
    return made


def main():
    if sys.argv[1:] not in ([], ["--check"]):
        print(__doc__)
        return 2
    folders = sorted(p for p in OUT.iterdir() if p.is_dir())
    rules = {rule for page in (ROOT / "spec").glob("*.md") for rule in RULE.findall(page.read_text(encoding="utf-8"))}
    problems = [] if folders else ["no cases found"]
    wanted, failed = {}, set()
    for folder in folders:
        try:
            wanted |= make(folder, rules)
        except (Wrong, OSError, UnicodeError) as error:
            problems.append(f"{folder.name}: {error}")
            failed.add(folder)
    known = {f / name for f in folders for name in ("case.json", "events.json", "expected.jsonl")} | {OUT / "README.md"}
    # A case that failed has not said which files it has.
    present = {p for p in OUT.rglob("*") if p.is_file() and not failed & set(p.parents)}
    strays = present - known - set(wanted)
    problems += [f"not part of a case: {p.relative_to(OUT).as_posix()}" for p in sorted(strays)]
    stale = [p for p, data in wanted.items() if not p.is_file() or p.read_bytes() != data]
    if sys.argv[1:]:
        problems += [f"out of date: {p.relative_to(OUT).as_posix()}" for p in stale]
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
