"""Check the lists of events for the check of lost and repeated events. Usage: python3 spikes/capture-cases/check_checker_lists.py [--break] [LISTS]

Each list has to give what event_checker.py says, and what by_marks() says, which keeps a mark for each number in place of ranges. With --break, the
rules of event_checker.py are broken one after the other: each has to be noticed by a list.
"""

import json
import pathlib
import sys
import types

import event_checker

LISTS = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "envelopes" / "check.jsonl"
GREATEST = 9_223_372_036_854_775_807
SPREAD = 1_000  # by_marks() keeps a mark for each number, so it leaves out a list with greater ones
KINDS = ("ordinary", "cloud-event", "failed")

STATEMENT = '        if "earlier" in event and not (name in self.runs and self.runs[name].begun):\n            self.statement(event, found)\n'
REPORT = '        self.report(name, event["confirmed"], [], found)\n'
LIMIT = "        self.keep_holes(name, found)\n        run.begun"
MORE = '        if event["more"]:\n            found.append({"find": "more-runs", "run": event["run"]})\n'
NAMED = '                self.report(name, last, named["unknown"], found)\n'
TOUCHED = "            self.touch(name)\n\n    def take_in"
BROKEN = [
    ("a number is reported twice", "        run.reported = max(run.reported, up_to)\n", ""),
    ("a number that was jumped over is missing at once", REPORT, REPORT.replace("confirmed", "number")),
    ("only a new event's confirmed number counts", REPORT, '        if answer == "new":\n    ' + REPORT),
    ("what is confirmed is never missing", REPORT, ""),
    (
        "a statement is taken in again from a second copy",
        STATEMENT,
        STATEMENT.replace(" and not (name in self.runs and self.runs[name].begun)", ""),
    ),
    (
        "a statement is passed over if its run is held",
        STATEMENT,
        STATEMENT.replace("(name in self.runs and self.runs[name].begun)", "name in self.runs"),
    ),
    (
        "an event with number 1 and no statement doesn't close the way for a later one",
        'event["number"] == 1\n',
        'event["number"] == 1 and "earlier" in event\n',
    ),
    ("that there were more runs isn't said", MORE, ""),
    (
        "that there were more runs comes after the runs",
        MORE,
        "",
        TOUCHED,
        "            self.touch(name)\n" + MORE + "\n    def take_in",
    ),
    (
        "the statement comes after the event's own run",
        STATEMENT,
        "",
        "        self.touch(name)\n        self.forget(name)\n",
        '        if "earlier" in event and (event["number"] == 1 and answer == "new"):\n            self.statement(event, found)\n        self.touch(name)\n        self.forget(name)\n',
    ),
    ("uncertain numbers are missing", NAMED, NAMED.replace('named["unknown"]', "[]")),
    ("all that a statement covers is given up", NAMED, NAMED.replace('named["unknown"]', "[[1, last]]")),
    ("a statement says nothing of a run that is held", NAMED, ""),
    (
        "a statement counts for its confirmed numbers alone",
        NAMED,
        NAMED.replace("name, last", 'name, named["confirmed"]'),
    ),
    ("a statement doesn't raise the highest number", "                    run.highest = last\n", ""),
    (
        "the holes of a statement aren't kept to the limit",
        NAMED + "                self.keep_holes(name, found)\n",
        NAMED,
    ),
    (
        "a named run that isn't held is judged by the statement",
        "                self.take_in(name, last, found)\n",
        '                self.runs[name] = Run(last)\n                self.runs[name].reported = 0\n                self.report(name, last, named["unknown"], found)\n',
    ),
    (
        "a named run that isn't held isn't taken in",
        "                self.take_in(name, last, found)\n",
        '                found.append({"find": "not-checked", "run": name, "from": 1, "to": last})\n                continue\n',
    ),
    ("to be named isn't an event of the run", TOUCHED, "\n    def take_in"),
    (
        "to be named closes the run",
        TOUCHED,
        "            self.runs[name].closed = True\n" + TOUCHED,
    ),
    (
        "to be named opens a closed run again",
        TOUCHED,
        "            self.runs[name].closed = False\n" + TOUCHED,
    ),
    (
        "runs are forgotten while a statement is taken in",
        TOUCHED,
        "            self.touch(name)\n            self.forget(name)\n\n    def take_in",
    ),
    (
        "a run that is taken in above number 1 says nothing",
        '            found.append({"find": "not-checked", "run": name, "from": 1, "to": highest})\n',
        "            pass\n",
    ),
    (
        "what lies below the first event of a run can't be told",
        "        self.first, self.highest = 1, highest\n        self.holes = [[1, highest]] if highest else []\n",
        "        self.first, self.highest = highest + 1, highest\n        self.holes = []\n",
    ),
    (
        "a run that is taken in has reported nothing yet",
        "        self.reported = highest ",
        "        self.reported = 0 ",
    ),
    (
        "a late event came before",
        '                ]\n                return "new"\n',
        '                ]\n                return "came-before"\n',
    ),
    (
        "a late event doesn't fill its hole",
        "part for part in ([first, number - 1], [number + 1, last]) if part[0] <= part[1]",
        "part for part in ([first, last],)",
    ),
    (
        "a number below the first one came before",
        '"cannot-tell" if number < run.first else "came-before"',
        '"came-before"',
    ),
    ("a hole that is given up leaves the first number", "            run.first = last + 1\n", ""),
    ("the highest hole is given up", "run.holes.pop(0)", "run.holes.pop()"),
    (
        "a hole that is given up isn't said",
        '                found.append({"find": "not-checked", "run": name, "from": max(first, run.reported + 1), "to": last})\n',
        "                pass\n",
    ),
    (
        "a hole that is given up is said whole",
        '"from": max(first, run.reported + 1), "to": last',
        '"from": first, "to": last',
    ),
    (
        "a hole is given up before what the event shows of it",
        REPORT + LIMIT,
        LIMIT.replace("        run.begun", "") + REPORT + "        run.begun",
    ),
    ("one hole too few", "len(run.holes) > self.most_holes", "len(run.holes) >= self.most_holes"),
    ("one hole too many", "len(run.holes) > self.most_holes", "len(run.holes) > self.most_holes + 1"),
    (
        "a hole that goes on counts as another one",
        "run.holes and run.holes[-1][1] == first - 1",
        "False",
    ),
    ("one run too few", "len(self.runs) > self.most_runs", "len(self.runs) >= self.most_runs"),
    ("one run too many", "len(self.runs) > self.most_runs", "len(self.runs) > self.most_runs + 1"),
    ("closed runs don't go first", "(closed or others)[0]", "others[0]"),
    ("the run of the latest event goes first", "(closed or others)[0]", "(closed or others)[-1]"),
    ("the event's own run can be forgotten", " if name != own]", "]"),
    ("a closing event doesn't close", '        run.closed |= event.get("closing", False)\n', ""),
    (
        "a second copy isn't an event of its run",
        "        self.touch(name)\n        self.forget(name)\n",
        '        if answer == "new":\n            self.touch(name)\n        self.forget(name)\n',
    ),
    ("a forgotten run isn't counted", '            self.counts["forgotten"] += 1\n', ""),
    ("a failed event brings no finding", '            found.append({"find": "failed"})\n', ""),
    ("missing doesn't say that an event failed", "            self.failed = True\n", ""),
    (
        "only the first missing says that an event failed",
        'finding["or-failed"] = True\n',
        'finding["or-failed"], self.failed = True, False\n',
    ),
    (
        "given up says it too",
        'find == "missing" and self.failed',
        "self.failed",
    ),
]


def broken():
    """event_checker.py, once for each rule, with that rule broken."""
    source = pathlib.Path(event_checker.__file__).read_text(encoding="utf-8")
    for name, *changes in BROKEN:
        text = source
        for old, new in zip(changes[::2], changes[1::2], strict=True):
            if text.count(old) != 1:
                sys.exit(f"{name}: {text.count(old)} places in event_checker.py have this text: {old!r}")
            text = text.replace(old, new)
        module = types.ModuleType("broken")
        exec(compile(text, name, "exec"), module.__dict__)
        yield name, module


def in_a_row(kinds, run, failed):
    """The findings for {number: kind}: the lowest number first, and one finding for as many numbers in a row as it can cover."""
    found = []
    for number in sorted(kinds):
        if found and found[-1]["find"] == kinds[number] and found[-1]["to"] == number - 1:
            found[-1]["to"] = number
        else:
            found.append({"find": kinds[number], "run": run, "from": number, "to": number})
    return [one | ({"or-failed": True} if failed and one["find"] == "missing" else {}) for one in found]


def by_marks(most_holes, most_runs, events):
    """The same as event_checker.play(), with a mark for each number of a run: "here", "said" (not here, in a finding already) or "open" (neither)."""
    held, last_heard, closed, began = {}, {}, set(), set()
    counts = dict.fromkeys(("ordinary", "cloud-event", "failed", "new", "came-before", "cannot-tell", "forgotten"), 0)
    gives, clock, failed = [], 0, False

    def stretches(marks):
        away = sorted(number for number, mark in marks.items() if mark in ("open", "said"))
        return [number for number in away if number - 1 not in away], away

    def one_too_many(run, marks):
        starts, away = stretches(marks)
        if len(starts) <= most_holes:
            return []
        lowest = [number for number in away if number < starts[1]]
        unsaid = {number: "not-checked" for number in lowest if marks[number] == "open"}
        for number in [number for number in marks if number <= lowest[-1]]:
            del marks[number]
        return in_a_row(unsaid, run, failed)

    def say(run, marks, kind_of):
        kinds = {number: kind_of(number) for number, mark in marks.items() if mark == "open" and kind_of(number)}
        marks.update(dict.fromkeys(kinds, "said"))
        return in_a_row(kinds, run, failed)

    for event in events:
        findings = []
        if isinstance(event, str):
            failed |= event == "failed"
            findings = [{"find": "failed"}] if event == "failed" else []
            counts[event] += 1
            gives.append({"answer": event, "findings": findings})
            continue
        run, number = event["run"], event["number"]
        if run not in began and "earlier" in event:
            findings += [{"find": "more-runs", "run": run}] * event["more"]
            for named in event["earlier"]:
                old, last = named["run"], named["last"]
                clock += 1
                last_heard[old] = clock
                unsure = {n for first, end in named["unknown"] for n in range(first, end + 1)}
                if old in held:
                    top = max(held[old])
                    held[old].update({n: "open" for n in range(top + 1, last + 1)})
                    findings += say(
                        old,
                        held[old],
                        lambda n, last=last, unsure=unsure: (
                            None if n > last else "given-up" if n in unsure else "missing"
                        ),
                    )
                    findings += one_too_many(old, held[old])
                else:
                    held[old] = {n: "said" for n in range(1, last + 1)}
                    findings += in_a_row(dict.fromkeys(held[old], "not-checked"), old, failed)
        if run not in held:
            held[run] = {n: "said" for n in range(1, number)}
            findings += in_a_row(dict.fromkeys(held[run], "not-checked"), run, failed)
        marks = held[run]
        top = max(marks, default=0)
        answer = (
            "new"
            if number > top or marks.get(number) in ("open", "said")
            else "came-before"
            if marks.get(number) == "here"
            else "cannot-tell"
        )
        marks.update({n: "open" for n in range(top + 1, number)})
        if answer == "new":
            marks[number] = "here"
        findings += say(run, marks, lambda n, up_to=event["confirmed"]: "missing" if n <= up_to else None)
        findings += one_too_many(run, marks)
        clock += 1
        last_heard[run] = clock
        began |= {run} if number == 1 else set()
        closed |= {run} if event.get("closing") else set()
        while len(held) > most_runs:
            gone = min((name for name in held if name != run), key=lambda name: (name not in closed, last_heard[name]))
            del held[gone]
            closed.discard(gone)
            began.discard(gone)
            counts["forgotten"] += 1
        counts[answer] += 1
        gives.append({"answer": answer, "findings": findings})
    return gives, counts


def greatest(events):
    return max(
        (
            number
            for event in events
            if isinstance(event, dict)
            for number in (event["number"], *(named["last"] for named in event.get("earlier", ())))
        ),
        default=0,
    )


def event_fault(event):
    """An event that ENV-1 and ENV-4 don't allow would come to the check as failed."""
    if isinstance(event, str):
        return None if event in KINDS else "an event of a kind that the README does not name"
    keys = ["run", "number", "confirmed"] + [key for key in ("earlier", "more", "closing") if key in event]
    if [*event] != keys or ("earlier" in event) != ("more" in event):
        return "an event has other keys"
    if not 0 <= event["confirmed"] < event["number"] <= GREATEST or event.get("closing", True) is not True:
        return "an event's numbers are not those of ENV-1"
    if "earlier" not in event:
        return None
    names = [named["run"] for named in event["earlier"]]
    if event["number"] != 1 or not 1 <= len(names) <= 8 or len({*names, event["run"]}) != len(names) + 1:
        return "a statement is not one of ENV-4"
    for named in event["earlier"]:
        ends = [named["confirmed"], *(number for stretch in named["unknown"] for number in stretch)]
        rising = all(
            first <= last and (place == 0 or first > named["unknown"][place - 1][1] + 1)
            for place, (first, last) in enumerate(named["unknown"])
        )
        begins = named["unknown"][0][0] == named["confirmed"] + 1 if named["unknown"] else ends[0] == named["last"]
        if [*named] != ["run", "confirmed", "last", "unknown"] or not rising or not begins:
            return "a statement is not one of ENV-4"
        if not 1 <= named["last"] <= GREATEST or max(ends) > named["last"] or len(named["unknown"]) > 16:
            return "a statement is not one of ENV-4"
    return None


def form_fault(line, raw):
    if raw != json.dumps(line, separators=(",", ":")) or [*line] != ["holes", "runs", "steps", "counts"]:
        return "it is not written as the script writes it"
    if not line["steps"] or any([*step] != ["event", "gives"] for step in line["steps"]):
        return "a step has other keys, or there is none"
    named = max((len(s["event"].get("earlier", ())) for s in line["steps"] if isinstance(s["event"], dict)), default=0)
    if not 1 <= line["holes"] <= 16 or not named + 1 <= line["runs"] <= 100:
        return "its limits are out of range"
    return next((fault for step in line["steps"] if (fault := event_fault(step["event"]))), None)


def question(line):
    return line["holes"], line["runs"], [step["event"] for step in line["steps"]]


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--break"]
    path = pathlib.Path(arguments[0]) if arguments else LISTS
    raw = path.read_text(encoding="utf-8").splitlines()
    lines, faults, spread = [json.loads(line) for line in raw], [], 0
    for n, line in enumerate(lines, 1):
        if fault := form_fault(line, raw[n - 1]):
            faults.append(f"line {n}: {fault}")
            continue
        wanted = [step["gives"] for step in line["steps"]], line["counts"]
        if json.dumps(event_checker.play(*question(line))) != json.dumps(wanted):
            faults.append(f"line {n}: the function gives something else")
        if greatest(question(line)[2]) <= SPREAD:
            spread += 1
            if json.dumps(by_marks(*question(line))) != json.dumps(wanted):
                faults.append(f"line {n}: the marks say something else")
    if len(set(raw)) != len(raw) or not raw:
        faults.append("a list is there twice, or there is none")
    print(*faults[:20], sep="\n", end="\n" if faults else "")
    print(f"{path.name}: {len(lines)} lists, {spread} of them worked out with marks too, {len(faults)} faults")
    if "--break" in sys.argv and not faults:
        for name, module in broken():
            noticed = 0
            for line in lines:
                try:
                    noticed += module.play(*question(line)) != (
                        [step["gives"] for step in line["steps"]],
                        line["counts"],
                    )
                except Exception:  # a broken rule that only crashes does not count
                    pass
            print(f"{noticed:>5}  {name}")
            if not noticed:
                faults.append(name)
        print(f"{len(BROKEN)} broken rules")
    return 1 if faults else 0


if __name__ == "__main__":
    sys.exit(main())
