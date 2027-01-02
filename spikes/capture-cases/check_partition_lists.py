"""Check testdata/partition-lists/lists.jsonl, and the function that works out its streams.

Usage: python3 spikes/capture-cases/check_partition_lists.py [--break] [LISTS]

partition_reader.py has to give what each list says, and what each case in testdata/partition/ says but for its
first_checkpoint. With --break, it also breaks the function in one place after the other, and says how many cases and how
many lists notice each: every one has to be noticed by a list.
"""

import datetime
import json
import pathlib
import re
import sys
import types

import partition_reader
from partition_reader import Event, File

ROOT = pathlib.Path(__file__).resolve().parents[2]
CASES = ROOT / "testdata" / "partition"
LISTS = ROOT / "testdata" / "partition-lists" / "lists.jsonl"
# Each kind of start, with the keys beside it.
STARTS = {
    "earliest": [],
    "newest": [],
    "at_number": [],
    "at_time": [],
    "at_offset": ["number"],
    "after_offset": ["number"],
    "after_event": ["merge_time", "past_unreadable"],
    "at_event": ["past_unreadable"],
}
# Each fault that a list can have, and whether blocks can come before it.
FAULTS = {
    None: True,
    "bad-sync-marker": True,
    "limit-exceeded": True,
    "unsupported-codec": False,
    "file-gone": False,
    "file-changed": False,
    "file-in-archive-tier": False,
}
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.UTC)
# What the README promises of every list.
MOST_FILES, MOST_EVENTS = 6, 5
FIRST_NUMBER, LAST_NUMBER = -(2**63), 2**63 - 1
# The years 1 to 9999, in milliseconds from 1970.
FIRST_TIME, LAST_TIME = -62_135_596_800_000, 253_402_300_799_999
# What the damages of the shared cases are in a header, and in a block.
IN_HEADER = {"bad-magic": "bad-magic", "other-codec": "unsupported-codec", "cut-after-header": "truncated"}
IN_BLOCK = {
    "other-sync-marker": "bad-sync-marker",
    "extra-byte": "block-trailing-bytes",
    "cut-before-sync-marker": "truncated",
    "bad-union-index": "union-index-out-of-range",
}
STATES = {
    "changed": "file-changed",
    "gone": "file-gone",
    "archived": "file-in-archive-tier",
    "empty": "truncated",
    "empty-and-changed": "file-changed",
    "empty-without-an-etag": "file-length-unknown",
    "length-unknown": "file-length-unknown",
    "refused": "file-refused",
}

# Each rule that --break takes out or turns round: its name, the text in partition_reader.py, and what stands there instead.
BROKEN = [
    ("a gap item from file to file", "i == 0 and before is not None and event.number > before.number + 1", "False"),
    ("no gap item inside a file", "if i == 0 and before is not None and", "if before is not None and"),
    ("a step of one is no gap", "event.number > before.number + 1", "event.number > before.number"),
    ("numbers rise", "event.number <= before.number:\n        return FALLS", "False:\n        return FALLS"),
    (
        "the time counts before the offset",
        '    if event.time is None:\n        return "enqueued-time-unusable"\n',
        '    if event.time is None and event.offset is not None:\n        return "enqueued-time-unusable"\n',
    ),
    (
        "a bound needs a time",
        "None if event is None or event.time is None else (event.number, event.time)",
        "None if event is None else (event.number, event.time or 0)",
    ),
    ("the merge time is the greatest time", "max(merge_time, event.time)", "event.time"),
    ("new start: where the numbers begin again", 'if end.facts.get("again"):', "if False:"),
    ("new start: again needs a later time", "return usable and event.time > before.time", "return usable"),
    ("new start: again needs an offset", "usable = event.offset is not None and event.time", "usable = event.time"),
    ("new start: greater than the last given", "(given is None or number > given)", "True"),
    ("new start: its event can be used", "return number if usable and ", "return number if "),
    (
        "new start: only the first event behind",
        "            return number if usable and (given is None or number > given) else None\n",
        "            if usable and (given is None or number > given):\n                return number\n            continue\n",
    ),
    (
        "new start: gives up at a fault",
        "        if fault:\n            return None\n    return None",
        "    return None",
    ),
    (
        "new start: none for the archive tier",
        '(FAILED, "file-in-archive-tier", "file-length-unknown", "file-refused", "limit-exceeded")',
        '(FAILED, "file-length-unknown", "file-refused", "limit-exceeded")',
    ),
    (
        "new start: none after a limit",
        '(FAILED, "file-in-archive-tier", "file-length-unknown", "file-refused", "limit-exceeded")',
        '(FAILED, "file-in-archive-tier", "file-length-unknown", "file-refused")',
    ),
    ("newest: gone before refused", "in (GONE, REFUSED | {FAILED}):", "in (GONE | REFUSED | {FAILED},):"),
    (
        "newest: only behind the last event",
        "        if files[f].events:\n            break\n    for group",
        "    for group",
    ),
    ("newest: the first fault of a group", "for f, fault in behind:", "for f, fault in behind[::-1]:"),
    ("newest: the gap item", "    if behind:\n", "    if False:\n"),
    ("number: a later file rules out", "f = begins or 0", "f = 0"),
    ("number: start-unavailable", 'gap(items, "start-unavailable", None, event, number)', "pass"),
    (
        "number: it falls before the start",
        "                    fault = FALLS\n                    break\n",
        "                    pass\n",
    ),
    (
        "time: numbers and times are judged",
        "                raise End(wrong, file=f, event=event, search=too_early)\n",
        "                continue\n",
    ),
    (
        "time: numbers are judged",
        'fault_of(event._replace(offset="any"), before)',
        'fault_of(event._replace(offset="any"), None)',
    ),
    (
        "time: times are judged",
        "                # With a time late enough",
        "                if event.time is None:\n                    continue\n                # With a time late enough",
    ),
    ("time: the time itself counts", "if event.time >= time:", "if event.time > time:"),
    ("time: the offset is not judged", 'event._replace(offset="any")', "event"),
    ("offset: the event found needs a time", "                if event.time is None:\n", "                if False:\n"),
    (
        "offset: the number of the start counts",
        "event.offset == offset and number in (None, event.number)",
        "event.offset == offset",
    ),
    ("offset: the first other number", " and other_number is None", ""),
    ("offset: the next event is compared with the one found", "last=event, before=event)", "last=event)"),
    ("resume: step 1", "if event == c:", "if False:"),
    (
        "resume: step 1 takes an exact match only",
        "if event == c:",
        "if event.number == c.number and event.time == c.time:",
    ),
    (
        "resume: step 1 stops at a fall",
        "if (before is not None and event.number <= before.number) or event.number > c.number:",
        "if event.number > c.number:",
    ),
    ("resume: step 2 looks at the time", "(event.time is None or event.time <= c.time)", "True"),
    ("resume: step 2, a time that cannot be used", "(event.time is None or", "(event.time is not None and"),
    ("resume: a fall ends the search", "falls_in = f\n", "pass\n"),
    ("resume: files behind a fall", "            if fault in GONE:\n", "            if False:\n"),
    (
        "resume: files behind a fall, up to a greater number",
        "            if any(event.number >= number for event in events):\n                break\n            continue\n",
        "            continue\n",
    ),
    (
        "resume: files behind a fall, the same file counts",
        "            if any(event.number >= number for event in events):\n                break\n        elif fault:",
        "            pass\n        elif fault:",
    ),
    ("resume: a probable match", "same_number.offset is not None:", "same_number.offset == c.offset:"),
    (
        "resume: a match before the faults",
        "same_number.offset is not None:",
        "same_number.offset is not None and not any(fault[1] != FALLS and fault[1] in GONE | REFUSED for fault in faults):",
    ),
    ("resume: gone before refused", "in (GONE, REFUSED | {FALLS, FAILED}):", "in (GONE | REFUSED | {FALLS, FAILED},):"),
    ("resume: a fault before a mismatch", "if error in group:", "if error in group and not same_number:"),
    ("resume: the first fault of a group", "for f, error, event in faults:", "for f, error, event in faults[::-1]:"),
    (
        "resume: the first unreadable file",
        "End(faults[0][1], file=faults[0][0])",
        "End(faults[-1][1], file=faults[-1][0])",
    ),
    ("resume: another event under the number", "    if same_number:\n", "    if False:\n"),
    ("resume: another history", "event.time > c.time + ANOTHER_HISTORY", "False"),
    (
        "resume: another history goes by the checkpoint's time",
        (
            "event.time > c.time + ANOTHER_HISTORY",
            '    merge_time = start[2] if kind == "after_event" else None\n'.lstrip(),
            'FAILED = "request-failed"\n',
        ),
        (
            "event.time > (MERGE_TIME[0] or c.time) + ANOTHER_HISTORY",
            'merge_time = MERGE_TIME[0] = start[2] if kind == "after_event" else None\n',
            'FAILED = "request-failed"\nMERGE_TIME = [None]\n',
        ),
    ),
    ("resume: the first event of another history", "for event in lower:", "for event in lower[::-1]:"),
    (
        "resume: more than ten seconds",
        "event.time > c.time + ANOTHER_HISTORY",
        "event.time >= c.time + ANOTHER_HISTORY",
    ),
    (
        "resume: another history needs an offset",
        "if event.offset is not None and event.time is not None and",
        "if event.time is not None and",
    ),
    ("resume: the next number", "nothing_missing = following and", "nothing_missing = False and"),
    ("resume: the next number, first in its file", " and found_at[1] == 0", ""),
    ("resume at: the next number does not help", "following and not still_due and", "following and"),
    ("resume: past an unreadable file", "if not past_unreadable:", "if True:"),
    (
        "resume: that gap item has the next event",
        '"file-unreadable", known, following)',
        '"file-unreadable", known, None)',
    ),
    ("resume at: no last known event", "known = None if still_due else c", "known = c"),
    ("resume: position missing", 'gap(items, "files-position-missing", known, following)', "pass"),
    (
        "probable match: the first event that comes out",
        "following = given[0] if given else None",
        "following = next(iter([*files[f].events[i + (not still_due) :], *(e for g in files[f + 1 :] for e in g.events)]), None)",
    ),
    ("probable match: before the events", "items.insert(first, (", "items.append(("),
    (
        "probable match: before another gap item",
        "items.insert(first, (",
        'items.insert(first + (items[first : first + 1] != [] and items[first][0] == "gap"), (',
    ),
]


def broken(rules=BROKEN):
    """partition_reader with each of these rules broken. A rule is one place in its text, or several that change together."""
    source = pathlib.Path(partition_reader.__file__).read_text(encoding="utf-8")
    for name, rule, instead in rules:
        text = source
        for was, now in [(rule, instead)] if isinstance(rule, str) else zip(rule, instead, strict=True):
            if text.count(was) != 1:
                sys.exit(f"{name}: its text is not once in partition_reader.py")
            text = text.replace(was, now)
        module = types.ModuleType("broken_partition_reader")
        exec(compile(text, name, "exec"), module.__dict__)
        yield name, module


def answer(read, files, start, past_unreadable):
    """What a list says of its stream: its items, and its end."""
    items, end = read(files, start, past_unreadable)
    written = []
    for item in items:
        if item[0] == "event":
            written.append({"event": [item[1].number, item[1].time, item[2]]})
        else:
            _, reason, last, following, requested = item
            bounds = {"last_known": last and [*last], "next_found": following and [*following]}
            written.append({"gap": reason, **bounds, "requested": requested})
    facts, how = end.facts, {"error": end.error}
    if "file" in facts:
        event = facts.get("event")
        how |= {"file": facts["file"], "event": event and event.number, "new_start": facts["new_start"]}
    how |= {key: facts[key] for key in ("last_given", "unread", "other_number") if key in facts}
    if "other_event" in facts:
        how["other_event"] = as_list(facts["other_event"])
    return {"items": written, "end": how}


def as_list(event):
    """An event as the lists write it."""
    return [event.number, event.time, event.offset]


def from_list(event):
    number, time, offset = event
    return Event(number, offset, time)


def question(line):
    """The files, the start and the program's choice that a list has."""
    files = [
        File([from_list(event) for block in file["blocks"] for event in block], file["fault"]) for file in line["files"]
    ]
    start = line["start"]
    kind, value = next(iter(start.items()))
    if kind in ("earliest", "newest"):
        chosen = (kind,)
    elif kind in ("at_offset", "after_offset"):
        chosen = (kind, value, start["number"])
    elif kind == "after_event":
        chosen = (kind, from_list(value), start["merge_time"])
    else:
        chosen = (kind, from_list(value) if kind == "at_event" else value)
    return files, chosen, start.get("past_unreadable", False)


def is_number(value):
    return type(value) is int and FIRST_NUMBER <= value <= LAST_NUMBER


def is_time(value):
    return type(value) is int and FIRST_TIME <= value <= LAST_TIME


def is_offset(value):
    return isinstance(value, str) and value != ""


def is_event(value, whole=False):
    """Whether this is an event of a list. One of a checkpoint is whole: it has a time and an offset that can be used."""
    if not isinstance(value, list) or len(value) != 3:
        return False
    number, time, offset = value
    absent = time is None or offset is None
    return is_number(number) and not (whole and absent) and time_or_none(time) and (offset is None or is_offset(offset))


def time_or_none(value):
    return value is None or is_time(value)


def is_start(start):
    """Whether a start has the form that the README gives."""
    kind = next(iter(start), None)
    if kind not in STARTS or [*start] != [kind, *STARTS[kind]]:
        return False
    value = start[kind]
    if kind in ("earliest", "newest"):
        return value is None
    if kind == "at_number":
        return is_number(value)
    if kind == "at_time":
        return is_time(value)
    if kind in ("at_offset", "after_offset"):
        return is_offset(value) and (start["number"] is None or is_number(start["number"]))
    merge_time = start.get("merge_time")
    whole = is_event(value, whole=True) and type(start["past_unreadable"]) is bool and time_or_none(merge_time)
    # The merge time is the greatest time so far, so it is never below the event's own.
    return whole and (merge_time is None or merge_time >= value[1])


def is_open(files, start, past_unreadable):
    """Whether the stream rests on what the specification leaves open.

    That is so for a start at a time that ends at a fault before it has met a time late enough, if a later file has events:
    ITEM-19 leaves open which files such a start can do without.
    """
    _, end = partition_reader.read(files, start, past_unreadable)
    return bool(end.facts.get("search")) and any(file.events for file in files[end.facts["file"] + 1 :])


def form_fault(line, raw):
    """What is wrong with the form of a list, or None."""
    if raw != json.dumps(line, separators=(",", ":")) or [*line] != ["files", "start", "items", "end"]:
        return "it is not written as the script writes it"
    if not isinstance(line["start"], dict) or not is_start(line["start"]):
        return "its start is not one that the README names"
    if not isinstance(line["files"], list) or len(line["files"]) > MOST_FILES:
        return "its files are no list, or too many"
    for file in line["files"]:
        if [*file] != ["blocks", "fault"] or file["fault"] not in FAULTS:
            return "a file is not one that the README names"
        if not isinstance(file["blocks"], list):
            return "the blocks of a file are no list"
        if file["blocks"] and not FAULTS[file["fault"]]:
            return "a file has blocks before a fault that no block can come before"
        if not all(isinstance(block, list) and len(block) <= MOST_EVENTS for block in file["blocks"]):
            return "a block is no list, or too long"
        if not all(is_event(event) for block in file["blocks"] for event in block):
            return "an event has a value that no event here can have"
    return None


def read_lines(path):
    """The lines of a file of lists, and what is wrong with it as a whole."""
    text = path.read_bytes().decode()
    # Only a line feed ends a line of JSON Lines, and the last line has one too.
    raw = text.removesuffix("\n").split("\n")
    faults = [] if text.endswith("\n") else ["the last line does not end"]
    if text in ("", "\n") or len(set(raw)) != len(raw):
        faults.append("no list, or a list twice")
    return raw, faults


def agrees(read, line):
    given = answer(read, *question(line))
    # As text, since Python takes true for 1.
    return json.dumps(given) == json.dumps({"items": line["items"], "end": line["end"]})


def milliseconds(text, up=False):
    """A time of a case. One finer than a millisecond is rounded down, or up."""
    seconds, digits = re.fullmatch(r"([^.]+)\.([0-9]+)Z", text).groups()
    since = datetime.datetime.fromisoformat(seconds + "+00:00") - EPOCH
    digits = digits.ljust(7, "0")
    return (since.days * 86_400 + since.seconds) * 1000 + int(digits[:3]) + (up and int(digits[3:]) > 0)


def text(time):
    moment = EPOCH + datetime.timedelta(milliseconds=time)
    return moment.strftime("%Y-%m-%dT%H:%M:%S.").rjust(20, "0") + f"{moment.microsecond // 1000:03}Z"


def event_of_case(event):
    time = dict(event["system_properties"]).get("x-opt-enqueued-time")
    time = time.get("long") if isinstance(time, dict) else None
    return Event(
        event["seq"], event["offset"] or None, time if time is not None and FIRST_TIME <= time <= LAST_TIME else None
    )


def start_of_case(start):
    if isinstance(start, str):
        return (start,)
    ((kind, value),) = start.items()
    if kind in ("at_sequence_number", "after_sequence_number"):
        return ("at_number", value + (kind == "after_sequence_number"))
    if kind == "at_time":
        return (kind, milliseconds(value, up=True))
    if kind in ("at_offset", "after_offset"):
        return (kind, value["offset"], value["seq"]) if isinstance(value, dict) else (kind, value, None)
    event = Event(value["seq"], value["offset"], milliseconds(value["enqueued"]))
    if kind == "at_event":
        return (kind, event)
    return ("after_event", event, milliseconds(value["merge_time"]) if "merge_time" in value else None)


def load(folder):
    """A shared case: what it says, its files, and the lines of its stream."""
    case = json.loads((folder / "case.json").read_text(encoding="utf-8"))
    events = json.loads((folder / "events.json").read_text(encoding="utf-8"))
    states = {entry["file"]: STATES[entry["state"]] for entry in case.get("storage", [])}
    damage = case.get("damage")
    files = []
    for name in case["files"]:
        blocks, fault = events[name], states.get(name)
        if fault:
            blocks = []
        elif damage and damage["file"] == name:
            in_header = IN_HEADER.get(damage["kind"])
            fault = in_header or IN_BLOCK[damage["kind"]]
            blocks = [] if in_header else blocks[: damage["block"]]
        files.append(File([event_of_case(event) for block in blocks for event in block], fault))
    lines = [json.loads(line) for line in (folder / "expected.jsonl").read_text(encoding="utf-8").splitlines()]
    return case, files, lines


def wrong_in_case(read, case, files, lines):
    """What the function gives otherwise than a shared case."""
    items, end = read(files, start_of_case(case["start"]), case.get("past_unreadable", False))
    given, last_given = [], None
    for item in items:
        if item[0] == "event":
            last_given = item[1].number
            event = {"seq": last_given, "enqueued": text(item[1].time), "merge_time": text(item[2])}
            given.append({"event": event | {"offset": item[1].offset if case["include_offset"] else None}})
        else:
            last, following = (side and {"seq": side[0], "enqueued": text(side[1])} for side in item[2:4])
            given.append(
                {"gap": {"last_known": last, "next_found": following, "reason": item[1], "requested": item[4]}}
            )
    given.append({"end": {"error": end.error}})
    keys = ("seq", "enqueued", "merge_time", "offset")
    expected = [{"event": {key: line["event"][key] for key in keys}} if "event" in line else line for line in lines]
    facts, event, other = end.facts, end.facts.get("event"), end.facts.get("other_event")
    said = {
        "new_start": facts.get("new_start"),
        "stopped_at": event and event.number,
        "failed_file": case["files"][facts["file"]] if "file" in facts else None,
        "unread": [case["files"][f] for f in facts["unread"]] if "unread" in facts else None,
        "other_number": facts.get("other_number"),
        "other_event": other and {"seq": other.number, "offset": other.offset, "enqueued": text(other.time)},
    }
    # As text, since Python takes true for 1.
    same = json.dumps(given, sort_keys=True) == json.dumps(expected, sort_keys=True)
    wrong = [] if same else ["the stream"]
    wrong += [
        key
        for key, value in said.items()
        if key in case and json.dumps(case[key], sort_keys=True) != json.dumps(value, sort_keys=True)
    ]
    # A fact that the case does not have. It has the file at fault for some errors only.
    wrong += [key for key, value in said.items() if key not in case and value is not None and key != "failed_file"]
    if end.error and facts["last_given"] != last_given:
        wrong.append("the last number given")
    return wrong


def notices(differs):
    """Whether a broken rule gives another stream. One that only makes the function crash is not noticed by that."""
    try:
        return bool(differs())
    except Exception:  # a broken rule can end in any way
        return False


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--break"]
    path = pathlib.Path(arguments[0]) if arguments else LISTS
    raw, faults = read_lines(path)
    lines = [json.loads(line) for line in raw]
    cases = {folder.name: load(folder) for folder in sorted(CASES.iterdir()) if folder.is_dir()}
    faults += [
        f"{name}: the function differs in {', '.join(wrong)}"
        for name, case in cases.items()
        if (wrong := wrong_in_case(partition_reader.read, *case))
    ]
    for number, line in enumerate(lines, 1):
        if fault := form_fault(line, raw[number - 1]):
            faults.append(f"line {number}: {fault}")
        elif is_open(*question(line)):
            faults.append(f"line {number}: its stream rests on an open question")
        elif not agrees(partition_reader.read, line):
            faults.append(f"line {number}: the function gives another stream")
    if not cases:
        faults.append("no case")
    print(*faults[:20], sep="\n", end="\n" if faults else "")
    print(f"{path.name}: {len(lines)} lists and {len(cases)} shared cases, {len(faults)} faults")
    if "--break" in sys.argv and not faults:
        print("Noticed by: cases, lists")
        for name, module in broken():
            by_cases, by_lists = (
                sum(notices(lambda c=case, r=module.read: wrong_in_case(r, *c)) for case in cases.values()),
                sum(notices(lambda o=line, r=module.read: not agrees(r, o)) for line in lines),
            )
            print(f"{by_cases:>5} {by_lists:>6}  {name}")
            if not by_lists:
                faults.append(name)
        print(f"{len(BROKEN)} broken rules")
    return 1 if faults else 0


if __name__ == "__main__":
    sys.exit(main())
