"""Makes the shared cases in testdata/message-limits/, or checks them: messages with very many entries (EVENT-22).

A case says how its message is built, and not its bytes, since one has more than 100 KB. This builds the message, works
out its length, its hash, how many entries count, and what has to come of it. The README there describes the form.

Usage: python3 make_message_limits.py [--check]
"""

import hashlib
import json
import pathlib
import sys

import read_messages
from make_live_cases import listed, section, sized, typed

OUT = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "message-limits" / "cases.json"
LIMIT = 16_384
CODES = {"annotations": 0x72, "application-properties": 0x74, "data": 0x75, "footer": 0x78}
MAPS = ("annotations", "application-properties")
ERRORS = ("sequence-number-unusable", "enqueued-time-unusable", "offset-unusable")

# ---- What the cases are made of ----

EPOCH = {"key": {"symbol": "x-opt-sequence-number-epoch"}, "value": {"raw": "54ff"}}
NUMBER = {"key": {"symbol": "x-opt-sequence-number"}, "value": {"long": 7}}
OFFSET = {"key": {"symbol": "x-opt-offset"}, "value": {"string": "100"}}
TIME = {"key": {"symbol": "x-opt-enqueued-time"}, "value": {"raw": "83000001a2b9817ae4"}}
HUBS = [EPOCH, NUMBER, OFFSET, TIME]
BODY = {"data": "00"}


def many(count, kind="string", value=None):
    """This many entries, with the keys p00000, p00001 and so on, and the value 1 or another one."""
    return {"repeat": count, "key": {kind: "p"}, "value": value or {"long": 1}}


def with_annotations(*entries):
    return [{"annotations": list(entries)}, BODY]


def with_properties(*entries):
    return [{"annotations": HUBS}, {"application-properties": list(entries)}, BODY]


CASES = [
    (
        "properties-at-the-limit",
        "As many application properties as the reader takes.",
        "One that refuses the last entry that fits.",
        with_properties(many(LIMIT)),
    ),
    (
        "properties-one-over",
        "One more. A gap item comes in the event's place.",
        "One that has no limit for a live message, or that ends the read.",
        with_properties(many(LIMIT + 1)),
    ),
    (
        "annotations-at-the-limit",
        "The hub's epoch and time count, and with them there are as many as the reader takes. The number and the offset do not count.",
        "One that counts the sequence number or the offset.",
        with_annotations(*HUBS, many(LIMIT - 2, kind="symbol")),
    ),
    (
        "annotations-one-over",
        "One more. The hub's epoch and time count.",
        "One that leaves out the epoch or the time, since a program does not see them among the annotations.",
        with_annotations(*HUBS, many(LIMIT - 1, kind="symbol")),
    ),
    (
        "a-null-annotation-beside-the-limit",
        "An annotation whose value is null does not count, since Capture stores nothing for it.",
        "One that counts it.",
        with_annotations(
            *HUBS, many(LIMIT - 2, kind="symbol"), {"key": {"symbol": "nothing"}, "value": {"null": None}}
        ),
    ),
    (
        "more-null-annotations-than-the-limit",
        "There are more annotations than the reader takes, and nearly all are null. They do not count, so this is an ordinary event.",
        "One that counts them, or that ends the read since it cannot keep them all.",
        with_annotations(*HUBS, many(LIMIT + 1, kind="symbol", value={"null": None})),
    ),
    (
        "a-null-property-over-the-limit",
        "An application property counts also if its value is null.",
        "One that leaves nulls out of both maps.",
        with_properties(many(LIMIT), {"key": {"string": "nothing"}, "value": {"null": None}}),
    ),
    (
        "a-property-without-a-usable-key-over-the-limit",
        "The key of the last property is a number, so the property is dropped. It counts all the same.",
        "One that counts what it keeps.",
        with_properties(many(LIMIT), {"key": {"long": 5}, "value": {"long": 1}}),
    ),
    (
        "a-key-twice-over-the-limit",
        "One key is there twice, and each entry counts.",
        "One that counts the keys.",
        with_properties(many(LIMIT), {"key": {"string": "p00000"}, "value": {"long": 1}}),
    ),
    (
        "many-values-inside-a-list",
        "The only property is a list with more values than the limit. What is inside a list does not count. The list is dropped, as always.",
        "One that counts every value of the message.",
        with_properties({"key": {"string": "list"}, "value": {"list-of-nulls": LIMIT + 1}}),
    ),
    (
        "the-number-behind-the-limit",
        "The sequence number is the very last annotation. The reader looks for it there too.",
        "One that stops looking at the limit, and ends the read since it has no number.",
        with_annotations(EPOCH, OFFSET, TIME, many(LIMIT - 1, kind="symbol"), NUMBER),
    ),
    (
        "the-time-and-the-offset-behind-the-limit",
        "The same for the other two.",
        "One that stops looking at the limit.",
        with_annotations(EPOCH, NUMBER, many(LIMIT - 1, kind="symbol"), TIME, OFFSET),
    ),
    (
        "one-over-without-a-number",
        "There is no sequence number, so nobody can say which event the gap item would stand for. The read ends with an error.",
        "One that gives a gap item without a number.",
        with_annotations(EPOCH, OFFSET, TIME, many(LIMIT - 1, kind="symbol")),
    ),
    (
        "a-second-number-behind-the-limit",
        "The number is there twice, the second time as the very last annotation. Then it cannot be used.",
        "One that has what it needs before the limit, and stops looking.",
        with_annotations(*HUBS, many(LIMIT - 1, kind="symbol"), NUMBER),
    ),
    (
        "one-over-with-a-fault-behind-it",
        "There are too many properties, and the footer is wrong inside. Either would bring the same gap item.",
        "One that ends the read, or gives two gap items.",
        [*with_properties(many(LIMIT + 1)), {"footer": {"raw": "c10603a10161a1c8"}}],
    ),
]

# ---- The bytes, and what has to come of them ----


def value_of(value):
    if "list-of-nulls" in value:
        return listed([b"\x40"] * value["list-of-nulls"])
    return typed(value)


def entries_of(entries):
    """The entries one by one, each as the bytes of its key and of its value."""
    for entry in entries:
        ((kind, text),) = entry["key"].items()
        for at in range(entry.get("repeat", 1)):
            key = {kind: f"{text}{at:05}"} if "repeat" in entry else entry["key"]
            yield typed(key), value_of(entry["value"])


def message_of(sections):
    built = b""
    for one in sections:
        ((name, content),) = one.items()
        if name in MAPS:
            pairs = list(entries_of(content))
            data = b"".join(key + value for key, value in pairs)
            value = b"\xd1" + (len(data) + 4).to_bytes(4, "big") + (2 * len(pairs)).to_bytes(4, "big") + data
        elif name == "data":
            value = sized(0xA0, 0xB0, bytes.fromhex(content))
        else:
            value = typed(content)
        built += section(CODES[name], value)
    return built


def result_of(message):
    """How many entries of each map count, and what has to come out. It reads the finished message."""
    maps, fault = {}, False
    try:
        for code, (_, content), _ in read_messages.sections(message):
            # A list, so that a fault inside is found. Only the footer here has one.
            pairs = list(read_messages.pairs(content)) if code != CODES["data"] else []
            maps[code] = pairs
    except read_messages.Fault:
        fault = True
    annotations, properties = (maps.get(CODES[name], []) for name in MAPS)
    free = (read_messages.NUMBER, read_messages.OFFSET)
    counted = {
        "annotations": sum(read_messages.name_of(key) not in free and value[0] != "null" for key, value in annotations),
        "application-properties": len(properties),
    }
    for error, usable in zip(ERRORS, read_messages.hub_values(annotations), strict=True):
        if usable is None:
            return counted, {"error": error}
    return counted, "unreadable" if fault or max(counted.values()) > LIMIT else "event"


def made():
    cases = []
    for name, description, wrong_reader, sections in CASES:
        message = message_of(sections)
        counted, result = result_of(message)
        cases.append(
            {
                "name": name,
                "description": description,
                "wrong_reader": wrong_reader,
                "sections": sections,
                "length": len(message),
                "sha256": hashlib.sha256(message).hexdigest(),
                "counted": counted,
                "result": result,
            }
        )
    return (json.dumps({"limit": LIMIT, "cases": cases}, indent=2) + "\n").encode()


# What each case has to give, written by hand from the rule. The rest of a case is worked out above.
GIVEN = {
    "properties-at-the-limit": "event",
    "properties-one-over": "unreadable",
    "annotations-at-the-limit": "event",
    "annotations-one-over": "unreadable",
    "a-null-annotation-beside-the-limit": "event",
    "more-null-annotations-than-the-limit": "event",
    "a-null-property-over-the-limit": "unreadable",
    "a-property-without-a-usable-key-over-the-limit": "unreadable",
    "a-key-twice-over-the-limit": "unreadable",
    "many-values-inside-a-list": "event",
    "the-number-behind-the-limit": "unreadable",
    "the-time-and-the-offset-behind-the-limit": "unreadable",
    "one-over-without-a-number": {"error": "sequence-number-unusable"},
    "a-second-number-behind-the-limit": {"error": "sequence-number-unusable"},
    "one-over-with-a-fault-behind-it": "unreadable",
}


def main():
    if sys.argv[1:] not in ([], ["--check"]):
        print(__doc__)
        return 2
    wanted = made()
    results = {case["name"]: case["result"] for case in json.loads(wanted)["cases"]}
    problems = [
        f"{name}: {results.get(name)}, and by hand {GIVEN.get(name)}"
        for name in GIVEN | results
        if results.get(name) != GIVEN.get(name)
    ]
    if not sys.argv[1:]:
        OUT.parent.mkdir(exist_ok=True)
        OUT.write_bytes(wanted)
    elif not OUT.is_file() or OUT.read_bytes() != wanted:
        problems.append("out of date: testdata/message-limits/cases.json")
    for problem in problems:
        print(problem)
    print(f"{len(CASES)} messages with many entries, {len(problems)} problems")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
