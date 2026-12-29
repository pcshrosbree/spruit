"""Check testdata/partition-lists/failed-requests.jsonl, the small lists in which a request for a file fails.

Usage: python3 spikes/capture-cases/check_failed_lists.py [--break] [LISTS]

partition_reader.py has to give what each list says. With --break, it also breaks the function's rules on failed requests in
one place after the other, and says how many lists notice each: every one has to be noticed. check_partition_lists.py does
the same for the lists in which no request fails, and for the other rules.
"""

import json
import pathlib
import sys

import check_partition_lists as plain
import partition_reader
from check_partition_lists import MOST_FILES

LISTS = plain.LISTS.with_name("failed-requests.jsonl")
# What the requests for a file can do, one after the other: each fails, or the first one, two or three fail.
WAYS = ([0], [0, None], [0, 0, None], [0, 0, 0, None])

ASKS = "        later, again = ask_later(files, storage, lambda g: rules_out(files[g].events[0]) or takes(g) is not None)\n"
ASKS_AT_NUMBER = "            later, again = ask_later(files, storage, lambda g: fits(files[g].events[0]))\n"
IN_READ = "        if storage.fails_at(f):\n            raise End(FAILED, file=f)\n        events, fault = files[f]\n"
IN_NEW_START = "        if storage.fails_at(f):\n            return None\n"
IN_SEARCH = "enumerate(files):\n        if storage.fails_at(f):\n            raise End(FAILED, file=f)\n        "
RULED_OUT = "            faults, lower, falls_in = [], [], None\n"
ENDS = 'if how == "match" or (how == "go-on" and (found_at is None or facts["nothing_missing"])):'
COUNTS = "            faults += [(f, FAILED, None) for f in again]\n"
AGAIN = """        can_hold = last_that_begins(files, storage, low, len(files) - 1)
        if can_hold is not None and (i := holds(can_hold)) is not None:
            return go_on(can_hold, i)
"""
ASKS_FORWARD = "    for f in sorted(storage.failed):\n        if storage.fails_at(f):\n            again.append(f)\n            continue\n"
USEFUL = "        if files[f].events and useful(f):\n            return f, again\n"
AT_NUMBER = "        if storage.fails_at(f):\n            fault = FAILED\n"
ON_THE_WAY = "            faults.append((f, FAILED, None))\n            continue\n"
TWO_GROUPS = "(GONE, REFUSED | {FALLS, FAILED})"
# Each rule that --break takes out or turns round: its name, the text in partition_reader.py, and what stands there instead.
BROKEN = [
    ("the first failure starts the time", "if self.searches and self.first_failed is None:", "if self.searches:"),
    ("the time: the error of the first failure", "End(FAILED, file=self.first_failed)", "End(FAILED, file=f)"),
    ("the time ends the search", "self.first_failed is not None and self.time_over == f:", "False:"),
    (
        "the time runs only from a failure",
        "self.first_failed is not None and self.time_over == f:",
        "self.time_over == f:",
    ),
    (
        "the time ends with the search",
        "    storage.searches = False\n    for f in range(first_file",
        "    for f in range(first_file",
    ),
    (
        "the time does not end the search for a new start",
        IN_NEW_START,
        IN_NEW_START.replace("if ", "if (storage.first_failed is not None and storage.time_over == f) or "),
    ),
    (
        "a file that failed is asked again",
        "        if ways[min(",
        "        if not (self.searches and self.had[f]) and ways[min(",
    ),
    (
        "a file that failed is asked again, in the search or in the read",
        "        if ways[min(",
        "        if not self.had[f] and ways[min(",
    ),
    ("in the read a failure ends it", IN_READ, IN_READ.replace("raise End(FAILED, file=f)", "continue")),
    (
        "in the read a failed file is asked once",
        IN_READ,
        IN_READ.replace("fails_at(f)", "fails_at(f) and storage.fails_at(f)"),
    ),
    ("no new start after a failed request", 'if end.error in (FAILED, "file', 'if end.error in ("file'),
    ("new start: gives up at a failure", IN_NEW_START, IN_NEW_START.replace("return None", "continue")),
    (
        "new start: behind the file at fault, not the last one asked",
        'range(end.facts["file"] + 1, len(files))',
        'range(max(storage.worked | {end.facts["file"]}) + 1, len(files))',
    ),
    (
        "time: a failure ends the search",
        IN_SEARCH.replace("file=f)", "file=f, search=True)") + "before",
        IN_SEARCH.replace("raise End(FAILED, file=f)", "continue") + "before",
    ),
    (
        "offset: a failure ends the search",
        IN_SEARCH + "for i",
        IN_SEARCH.replace("raise End(FAILED, file=f)", "continue") + "for i",
    ),
    (
        "newest: the search goes on behind a failure",
        "            behind.insert(0, (f, FAILED))\n            continue\n",
        "            behind.insert(0, (f, FAILED))\n            break\n",
    ),
    ("newest: a failure is of the second group", "(GONE, REFUSED | {FAILED})", "(GONE, REFUSED)"),
    ("newest: no refusal goes before a failure", "(GONE, REFUSED | {FAILED})", "(GONE, REFUSED, {FAILED})"),
    ("newest: no failure goes before a refusal", "(GONE, REFUSED | {FAILED})", "(GONE, {FAILED}, REFUSED)"),
    (
        "newest: gone before failed",
        "(GONE, REFUSED | {FAILED})",
        "((GONE | {FAILED},) if any(x[1] in GONE for x in behind) else ()) + (GONE, REFUSED | {FAILED})",
    ),
    (
        "back: the search goes on behind a failure",
        "            failed.add(f)\n",
        "            raise End(FAILED, file=f)\n",
    ),
    (
        "asking again: forward",
        "for f in sorted(storage.failed):",
        "for f in sorted(storage.failed)[::-1]:",
    ),
    (
        "asking again: no file is asked behind the first useful one",
        USEFUL,
        USEFUL.replace(
            "            return",
            "            for g in [g for g in sorted(storage.failed) if g > f]:\n                storage.fails_at(g)\n            return",
        ),
    ),
    (
        "asking again: only files whose request had failed",
        "for f in sorted(storage.failed):",
        "for f in sorted(storage.failed | {f for f in storage.worked if files[f].fault}):",
    ),
    (
        "asking again: a file without an event rules nothing out",
        USEFUL,
        USEFUL.replace("files[f].events and", "not files[f].events or"),
    ),
    (
        "asking again: also behind a second failure",
        ASKS_FORWARD,
        ASKS_FORWARD.replace("            continue\n", "            return None, again\n"),
    ),
    (
        "asking again: one more request in step 4",
        ASKS_FORWARD,
        ASKS_FORWARD.replace("fails_at(f)", "fails_at(f) and storage.fails_at(f)"),
    ),
    (
        "back: one more request for each file",
        "f not in storage.worked and storage.fails_at(f):",
        "f not in storage.worked and storage.fails_at(f) and storage.fails_at(f):",
    ),
    (
        "newest: one more request",
        "        if storage.fails_at(f):\n            behind",
        "        if storage.fails_at(f) and storage.fails_at(f):\n            behind",
    ),
    (
        "time: one more request",
        IN_SEARCH.replace("file=f)", "file=f, search=True)") + "before",
        IN_SEARCH.replace("file=f)", "file=f, search=True)").replace(
            "fails_at(f)", "fails_at(f) and storage.fails_at(f)"
        )
        + "before",
    ),
    (
        "offset: one more request",
        IN_SEARCH + "for i",
        IN_SEARCH.replace("fails_at(f)", "fails_at(f) and storage.fails_at(f)") + "for i",
    ),
    (
        "number: one more request in step 3",
        AT_NUMBER,
        AT_NUMBER.replace("fails_at(f)", "fails_at(f) and storage.fails_at(f)"),
    ),
    ("number: a turn in step 3 and another in step 4", AT_NUMBER, AT_NUMBER + "            storage.failed.add(f)\n"),
    (
        "resume: one more request in step 3",
        "        if storage.fails_at(f):\n            # Behind a number",
        "        if storage.fails_at(f) and storage.fails_at(f):\n            # Behind a number",
    ),
    ("resume: a turn in step 3 and another in step 4", ON_THE_WAY, "            storage.failed.add(f)\n" + ON_THE_WAY),
    (
        "number: a start that is ruled in ends the search, and no file is asked before the read comes to it",
        "            if not fault:\n                return deliver(files, items, storage, f, found)\n",
        "            if not fault:\n                ask_later(files, storage, lambda g: False)\n                return deliver(files, items, storage, f, found)\n",
    ),
    (
        "number: a start that cannot be used does not end the search",
        "            if not fault:\n                return deliver",
        "            if True:\n                return deliver",
    ),
    (
        "number: a start that cannot be used does not end the search, in a file asked again too",
        "            if not fault:\n                return deliver",
        "            if not fault or storage.had[f]:\n                return deliver",
    ),
    ("number: a second failure ends the read", "            if again:\n", "            if False:\n"),
    ("number: the first failed file gives the error", "End(FAILED, file=again[0])", "End(FAILED, file=again[-1])"),
    (
        "number: a fault goes before a second failure",
        "            if fault:\n                raise End(fault, file=f, event=event)\n",
        "            if fault and not again:\n                raise End(fault, file=f, event=event)\n",
    ),
    ("resume: a second failure counts", COUNTS, ""),
    ("resume: the first failed file gives the error", COUNTS, COUNTS.replace("in again]", "in again[::-1]]")),
    (
        "resume: a second failure counts behind damage too",
        COUNTS,
        '            if how == "unreadable":\n                break\n' + COUNTS,
    ),
    (
        "resume: a second failure counts at a mismatch too",
        COUNTS,
        '            if how == "mismatch":\n                break\n' + COUNTS,
    ),
    (
        "number: asked again before a fault",
        ASKS_AT_NUMBER,
        "            later, again = (None, []) if fault else " + ASKS_AT_NUMBER.split(" = ", 1)[1],
    ),
    (
        "number: asked again also before a fall",
        "        if fault or found is not None:\n",
        "        if fault == FALLS:\n            raise End(fault, file=f, event=event)\n        if fault or found is not None:\n",
    ),
    (
        "number: asked again before the gap item",
        ASKS_AT_NUMBER,
        "            later, again = None, []\n            if fault:\n    " + ASKS_AT_NUMBER,
    ),
    (
        "number: what a file shows now counts",
        "                if i == 0 and fits(event):\n                    begins = f\n",
        "",
    ),
    ("resume: step 1 of 0134 asks again", "    if storage.failed:\n", "    if False:\n"),
    (
        "resume: step 2 of 0134 asks again",
        "        can_hold = last_that_begins(files, storage, rules_out, can_hold - 1)\n",
        "        silent = set(storage.failed)\n        storage.worked |= silent\n"
        "        heard = [File([], None) if f in silent else file for f, file in enumerate(files)]\n"
        "        can_hold = last_that_begins(heard, storage, rules_out, can_hold - 1)\n        storage.worked -= silent\n",
    ),
    (
        "resume: step 1 of 0134 begins with the last file",
        AGAIN,
        # Step 2 can then ask once more for a file that step 1 has asked in vain. Hardly a list notices only that.
        "        failed = set()\n        for f in sorted(storage.failed):\n            if storage.fails_at(f):\n                failed.add(f)\n"
        "            elif files[f].events and low(files[f].events[0]):\n                can_hold = f\n                break\n"
        "        storage.failed |= failed\n" + "".join(AGAIN.splitlines(keepends=True)[1:]),
    ),
    ("resume: a file that answers in step 1 can hold the event", AGAIN, "".join(AGAIN.splitlines(keepends=True)[:1])),
    ("resume: asked again before anything else", ASKS, "        later, again = None, []\n"),
    ("resume: asked again before a fault", ENDS, ENDS[:-1] + ' or how == "error":'),
    (
        "resume: asked again before damage ends the read",
        ENDS,
        ENDS[:-1] + ' or (how == "unreadable" and not past_unreadable):',
    ),
    (
        "resume: asked again before the way past damage",
        ENDS,
        ENDS[:-1] + ' or (how == "unreadable" and past_unreadable):',
    ),
    ("resume: asked again also before a fall", ENDS, ENDS[:-1] + ' or (how == "error" and facts["error"] == FALLS):'),
    ("resume: asked again before a mismatch", ENDS, ENDS[:-1] + ' or how == "mismatch":'),
    ("resume: asked again before the gap item", ENDS, 'if how in ("match", "go-on"):'),
    ("resume: a match ends the search", ENDS, ENDS.replace('how == "match" or ', "")),
    ("resume: without a gap item the search ends", ENDS, 'if how == "match":'),
    (
        "resume: a next event that cannot be used does not end the search",
        "if nothing_missing and (wrong := fault_of(following, None)):",
        "if False:",
    ),
    (
        "resume: a next event that cannot be used comes behind a failure",
        TWO_GROUPS + ":\n",
        # Only where that event's fault would end the read if no request had failed.
        "(GONE, REFUSED | ({FALLS} if following and not still_due and following.number == c.number + 1 and found_at[1] == 0"
        " and fault_of(following, None) and not any(x[1] != FAILED and x[1] in GONE | REFUSED | {FALLS} for x in faults)"
        " and not any(e.offset is not None and e.time is not None and e.time > c.time + ANOTHER_HISTORY for e in lower)"
        " else {FALLS, FAILED})):\n",
    ),
    ("resume: a later file can hold the event", " or takes(g) is not None)", ")"),
    ("resume: not behind the file of step 1", "return holds(f) if f > looked_to else None", "return holds(f)"),
    ("resume: behind a fall, a file can hold the event", "if had_failed and (i := takes(f)) is not None:", "if False:"),
    (
        "resume: the way forward goes on behind a failure",
        "            faults.append((f, FAILED, None))\n            continue\n",
        "            faults.append((f, FAILED, None))\n            break\n",
    ),
    (
        "resume: a file asked again gives no error of its own",
        ASKS,
        "        asked = sorted(storage.failed)\n" + ASKS + "        if later is None:\n"
        "            faults += [(g, files[g].fault, None) for g in asked if g in storage.worked and files[g].fault]\n",
    ),
    ("resume: ruled out, the faults", RULED_OUT, "            lower, falls_in = [], None\n"),
    ("resume: ruled out, another history", RULED_OUT, "            faults, falls_in = [], None\n"),
    ("resume: ruled out, a number that fell", RULED_OUT, "            faults, lower = [], []\n"),
    ("resume: a failure is of the second group", "REFUSED | {FALLS, FAILED}", "REFUSED | {FALLS}"),
    ("resume: no refusal and no fall goes before a failure", TWO_GROUPS, "(GONE, REFUSED | {FALLS}, {FAILED})"),
    ("resume: no failure goes before a refusal or a fall", TWO_GROUPS, "(GONE, {FAILED}, REFUSED | {FALLS})"),
    (
        "resume: gone before failed",
        TWO_GROUPS,
        "((GONE | {FAILED},) if any(x[1] in GONE for x in faults) else ()) + (GONE, REFUSED | {FALLS, FAILED})",
    ),
]


def question(line):
    """What a list asks: the files, the start, the program's choice, what the requests do, and where the time is over."""
    return *plain.question(line), [file.get("fails") for file in line["files"]], line.get("time_over")


def answer(module, files, start, past_unreadable, fails, time_over):
    """What a list says of its stream, and whether that rests on what no rule says."""
    ends, asked_for = [], 0

    class Storage(module.Storage):
        def fails_at(self, f):
            nonlocal asked_for
            asked_for += 1
            # A broken rule can go round in a circle.
            if asked_for > 100:
                raise RuntimeError("it asks without an end")
            return super().fails_at(f)

    storage = Storage(files, fails, time_over)

    def read(*asked):
        items, end = module.read(*asked, storage)
        ends.append(end)
        return items, end

    stream = plain.answer(read, files, start, past_unreadable)
    # As in check_partition_lists.is_open: which files a start at a time can do without. Here a failure can count too.
    behind = range(ends[0].facts["file"] + 1, len(files)) if ends[0].facts.get("search") else ()
    return stream, storage.is_open or any(files[f].events or fails[f] for f in behind)


def form_fault(line, raw):
    """What is wrong with the form of a list, or None."""
    timed = "time_over" in line
    if [*line] != ["files", "start", *(["time_over"] if timed else []), "items", "end"]:
        return "its keys are not those that the README names"
    if raw != json.dumps(line, separators=(",", ":")):
        return "it is not written as the script writes it"
    if not isinstance(line["files"], list) or len(line["files"]) > MOST_FILES:
        return "its files are no list, or too many"
    if any(
        "fails" in file and json.dumps([[*file][-1], file["fails"]]) not in [json.dumps(["fails", way]) for way in WAYS]
        for file in line["files"]
    ):
        return "its requests fail in a way that the README does not name"
    if not any("fails" in file for file in line["files"]):
        return "no request fails"
    if timed and (type(line["time_over"]) is not int or not 0 <= line["time_over"] < len(line["files"])):
        return "the time is over at a file that is not there"
    files = [{key: value for key, value in file.items() if key != "fails"} for file in line["files"]]
    rest = {"files": files, "start": line["start"], "items": line["items"], "end": line["end"]}
    if fault := plain.form_fault(rest, json.dumps(rest, separators=(",", ":"))):
        return fault
    return "its stream rests on an open question" if answer(partition_reader, *question(line))[1] else None


def agrees(module, line):
    given, _ = answer(module, *question(line))
    # As text, since Python takes true for 1.
    return json.dumps(given) == json.dumps({"items": line["items"], "end": line["end"]})


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--break"]
    path = pathlib.Path(arguments[0]) if arguments else LISTS
    raw, faults = plain.read_lines(path)
    lines = [json.loads(line) for line in raw]
    for number, line in enumerate(lines, 1):
        if fault := form_fault(line, raw[number - 1]):
            faults.append(f"line {number}: {fault}")
        elif not agrees(partition_reader, line):
            faults.append(f"line {number}: the function gives another stream")
    print(*faults[:20], sep="\n", end="\n" if faults else "")
    print(f"{path.name}: {len(lines)} lists, {len(faults)} faults")
    if "--break" in sys.argv and not faults:
        for name, module in plain.broken(BROKEN):
            noticed = sum(plain.notices(lambda o=line, m=module: not agrees(m, o)) for line in lines)
            print(f"{noticed:>6}  {name}")
            if not noticed:
                faults.append(name)
        print(f"{len(BROKEN)} broken rules")
    return 1 if faults else 0


if __name__ == "__main__":
    sys.exit(main())
