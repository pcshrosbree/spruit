"""Check the lists of steps for the object that counts events. Usage: python3 spikes/capture-cases/check_counting_lists.py [--break] [LISTS]

Each list has to give what event_counter.py says, and has to keep what the records promise, judged from the steps alone. With --break, the rules of
event_counter.py are broken one after the other: each has to be noticed by a list.
"""

import json
import pathlib
import sys
import types

import event_counter
from event_counter import THROWS

LISTS = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "envelopes" / "counting.jsonl"
ANSWERS = {
    "begin": [None],
    "add": ["fits", "no-room", "refused", "throws"],
    "send": ["ok", "fails", "cancelled-before", "pending"],
    "end": [None],
    "late": ["ok", "fails"],
    "stale": ["ok", "fails"],
    "old": ["end", "add", "send"],
    "close": ["ok", "fails", "cancelled-before"],
}
SOURCES = ("a", "b")
MOST_LIMIT = 100

OPEN = "        if self.batch is None or self.pending:\n            return THROWS\n"
REFUSED = '        if answer == "refused":\n            return "refused"  # before the number: the event\'s mistake stays in the next batch too\n'
LOST = "            self.batch = None  # it is over: nobody knows whether the event is in the client's batch\n"
OLD = 'return "ended" if call == "end" else THROWS'
UNKNOWN = '"unknown": [self.confirmed + 1, self.last] if self.confirmed < self.last else None'
BROKEN = [
    (
        "a second batch can be begun while one is open",
        "        if self.batch is not None:\n            return THROWS\n        self.batch = []\n",
        "        self.batch = []\n",
    ),
    (
        "the run can be closed while a batch is open",
        "    def close(self, answer):\n        if self.batch is not None:\n            return THROWS\n",
        "    def close(self, answer):\n",
    ),
    (
        "an event can be added to a batch that is over",
        OPEN + REFUSED,
        "        if self.batch is None:\n            self.batch = []\n" + REFUSED,
    ),
    (
        "the send of a batch that is over says that it is confirmed",
        OPEN + "        if not self.batch or",
        '        if self.batch is None:\n            return "confirmed"\n        if self.pending:\n            return THROWS\n        if not self.batch or',
    ),
    ("a batch takes more events and goes out although an add threw", LOST, ""),
    ("a batch whose add threw has to be ended before the next one", LOST, LOST + "            self.lost = True\n"),
    ("an add that threw uses a number of the open run", LOST, LOST + "            self.last += self.run != 0\n"),
    (
        "no room goes before a refusal",
        REFUSED,
        REFUSED.replace('return "refused"', 'return "refused" if self.next_event(len(self.batch)) else "no-room"'),
    ),
    (
        "a batch that is over can't be ended again",
        '        self.batch = None\n        return "ended"\n',
        '        if self.batch is None:\n            return THROWS\n        self.batch = None\n        return "ended"\n',
    ),
    (
        "an event that finds no room uses a number of the open run",
        '        if answer == "no-room":\n',
        '        if answer == "no-room" and self.run:\n            self.last += 1\n        if answer == "no-room":\n',
    ),
    (
        "a refused event uses a number of the open run",
        REFUSED,
        '        if answer == "refused" and self.run:\n            self.last += 1\n' + REFUSED,
    ),
    (
        "a refused event uses a number in its batch",
        "event = self.next_event(len(self.batch))",
        "event = self.next_event(len(self.batch) + self.gaps)",
    ),
    (
        "a batch that is never sent uses its numbers",
        "        if self.pending:\n            return self.result(False)\n        self.batch = None\n",
        '        if self.pending:\n            return self.result(False)\n        if self.batch and self.run:\n            self.last = self.batch[-1][0]["number"]\n        self.batch = None\n',
    ),
    (
        "a send that is cancelled before the call uses its numbers",
        '        if not self.batch or answer == "cancelled-before":\n',
        '        if self.batch and answer == "cancelled-before":\n            self.uses([event for event, _ in self.batch])\n        if not self.batch or answer == "cancelled-before":\n',
    ),
    (
        "a send that is cancelled before the call ends the run",
        '        if not self.batch or answer == "cancelled-before":\n',
        '        if self.batch and self.run and answer == "cancelled-before":\n            self.end_run()\n        if not self.batch or answer == "cancelled-before":\n',
    ),
    (
        "a batch without an event ends the run",
        '        if not self.batch or answer == "cancelled-before":\n',
        '        if not self.batch and self.run:\n            self.end_run()\n        if not self.batch or answer == "cancelled-before":\n',
    ),
    (
        "a run goes on after a send that failed",
        '        self.end_run()\n        return "not-known"\n',
        '        return "not-known"\n',
    ),
    (
        "a failed batch counts as confirmed in what the next run says",
        '        self.end_run()\n        return "not-known"\n',
        '        self.confirmed = self.last\n        self.end_run()\n        return "not-known"\n',
    ),
    ("the next run says nothing of the numbers whose fate isn't known", UNKNOWN, '"unknown": None'),
    (
        "only the last number of a batch that failed counts as unknown",
        UNKNOWN,
        UNKNOWN.replace("self.confirmed + 1", "self.last"),
    ),
    ("all numbers of a run that failed count as unknown", UNKNOWN, UNKNOWN.replace("self.confirmed + 1", "1")),
    (
        "each event says that the ones before it in its batch are confirmed",
        '"confirmed": 0 if new else self.confirmed,\n',
        '"confirmed": number - 1,\n',
    ),
    (
        "the earlier runs are forgotten before the event that names them is confirmed",
        '        self.last = events[-1]["number"]\n',
        '        self.last = events[-1]["number"]\n        if events[0]["number"] == 1:\n            self.earlier = []\n',
    ),
    (
        "the earlier runs are never forgotten",
        '        if events[0]["number"] == 1:\n            self.earlier = []\n',
        "",
    ),
    (
        "each confirmed batch forgets the earlier runs, but not the first one",
        '        if events[0]["number"] == 1:\n            self.earlier = []\n',
        '        if events[0]["number"] != 1:\n            self.earlier = []\n',
    ),
    (
        "each event of the first batch names the earlier runs",
        "        if number == 1:\n            earlier",
        "        if new:\n            earlier",
    ),
    ("the earlier runs are named the latest one first", "earlier[-NAMED:]", "earlier[-NAMED:][::-1]"),
    ("the oldest runs are named and not the latest", "earlier[-NAMED:]", "earlier[:NAMED]"),
    ("nine runs are named", "earlier[-NAMED:]", "earlier[-NAMED - 1:]"),
    ('"more" is said of eight runs', "len(earlier) > NAMED", "len(earlier) >= NAMED"),
    ('"more" is never said', "len(earlier) > NAMED", "False"),
    (
        "a send that is given up while it is pending is confirmed",
        "        if self.pending:\n            return self.result(False)\n",
        "        if self.pending:\n            return self.result(True)\n",
    ),
    (
        "a send that is given up while it is pending gives its numbers again",
        "        if self.pending:\n            return self.result(False)\n",
        '        if self.pending:\n            self.last = self.confirmed\n            self.batch, self.pending = None, False\n            return "not-known"\n',
    ),
    (
        "the answer to a batch that was given up confirms the last run that ended",
        '        return "too-late"\n',
        "        return self.afterwards(answer)\n",
    ),
    ("the end of an old batch ends the newest one", OLD, 'return self.end() if call == "end" else THROWS'),
    (
        "an old batch can't be ended while the newest one is being sent",
        OLD,
        'return "ended" if call == "end" and not self.pending else THROWS',
    ),
    (
        "an event for an old batch goes into the newest one",
        OLD,
        'return "ended" if call == "end" else self.add("fits", "a") if call == "add" else THROWS',
    ),
    (
        "a send of an old batch sends the newest one",
        OLD,
        'return "ended" if call == "end" else self.send("ok") if call == "send" else THROWS',
    ),
    (
        "the answer to a batch that was given up counts for the batch after it",
        '        return "too-late"\n',
        '        if self.pending:\n            self.result(answer == "ok")\n        return "too-late"\n',
    ),
    (
        "the answer to a batch that was given up ends the run after it",
        '        return "too-late"\n',
        '        if answer == "fails" and self.run and self.batch is None:\n            self.end_run()\n        return "too-late"\n',
    ),
    (
        "a send that ends well while it is pending counts as not known",
        '        return self.result(answer == "ok")\n\n    def stale',
        "        return self.result(False)\n\n    def stale",
    ),
    (
        "a full run never makes way for a new one",
        "        new = self.run == 0 or self.full()\n",
        "        new = self.run == 0\n",
    ),
    ("the greatest number isn't used", "        if number > self.limit:\n", "        if number >= self.limit:\n"),
    ("one number too many is used", "        if number > self.limit:\n", "        if number > self.limit + 1:\n"),
    (
        "a full run isn't named",
        "earlier = [*self.earlier, self.ended()] if self.full() else self.earlier",
        "earlier = self.earlier",
    ),
    (
        "a full run is forgotten if the batch that names it fails",
        "            if self.full():\n                self.earlier.append(self.ended())\n",
        "",
    ),
    (
        "the program's function is asked although no number is left",
        '            return "no-room"  #',
        '            return THROWS if answer == "throws" else answer if answer != "fits" else "no-room"  #',
    ),
    (
        "a run that was closed isn't named",
        "        self.end_run()\n        return event |",
        '        if answer == "ok":\n            self.run = self.last = self.confirmed = 0\n        else:\n            self.end_run()\n        return event |',
    ),
    (
        "the next batch goes on in the closed run",
        "        self.end_run()\n        return event |",
        '        if answer != "ok":\n            self.end_run()\n        return event |',
    ),
    (
        "a confirmed closing event leaves it on that there were more runs",
        "            self.confirm([event])\n        self.end_run()\n",
        '            self.confirm([event])\n            self.still_more = event["number"] == 1 and event["more"]\n        self.end_run()\n',
    ),
    ("a closing event is sent although nothing was", "        if self.source is None or", "        if"),
    (
        "a second closing event follows the first",
        "        if self.source is None or self.closing_was_last or",
        "        if self.source is None or",
    ),
    (
        "a second closing event follows one whose send failed",
        "        self.closing_was_last = True\n",
        '        self.closing_was_last = answer == "ok"\n',
    ),
    (
        "after a closing event, there is never another one",
        "self.source, self.closing_was_last = self.batch[-1][1], False",
        "self.source = self.batch[-1][1]",
    ),
    (
        "a batch that was never sent allows another closing event",
        '        self.batch = None\n        return "ended"\n',
        '        if self.batch:\n            self.closing_was_last = False\n        self.batch = None\n        return "ended"\n',
    ),
    (
        "a closing event that is cancelled uses a number",
        "        event = self.next_event(0)\n        self.uses([event])\n",
        "        event = self.next_event(0)\n        self.uses([event])\n",
    ),
    (
        "a closing event needs an open run",
        "        if self.source is None or self.closing_was_last or",
        "        if self.source is None or self.run == 0 or self.closing_was_last or",
    ),
    (
        "the source of the closing event is that of the first event",
        "self.source, self.closing_was_last = self.batch[-1][1], False",
        "self.source, self.closing_was_last = self.batch[0][1], False",
    ),
    (
        "the source is that of the last event added, sent or not",
        "        self.batch.append((event, source))\n",
        "        self.batch.append((event, source))\n        if self.source:\n            self.source = source\n",
    ),
    (
        "the source is only taken from a batch that was confirmed at once",
        "self.source, self.closing_was_last = self.batch[-1][1], False",
        'self.source, self.closing_was_last = self.batch[-1][1] if answer == "ok" or self.source is None else self.source, False',
    ),
]


def broken():
    source = pathlib.Path(event_counter.__file__).read_text(encoding="utf-8")
    for name, rule, instead in BROKEN:
        if source.count(rule) != 1:
            sys.exit(f"{name}: its text is {source.count(rule)} times in event_counter.py")
        text = source.replace(rule, instead)
        if "self.gaps" in instead:
            text = text.replace("        self.batch = []\n", "        self.batch, self.gaps = [], 0\n")
            text = text.replace(REFUSED, '        self.gaps += answer == "refused"\n' + REFUSED)
        if "self.lost" in instead:
            text = text.replace(
                "        self.pending = False  #", "        self.lost = False\n        self.pending = False  #"
            )
            text = text.replace(
                "    def begin(self):\n        if self.batch is not None:\n",
                "    def begin(self):\n        if self.batch is not None or self.lost:\n",
            )
            text = text.replace(
                '        self.batch = None\n        return "ended"\n',
                '        self.batch, self.lost = None, False\n        return "ended"\n',
            )
        if "self.still_more" in instead:
            text = text.replace(
                "        self.pending = False  #", "        self.still_more = False\n        self.pending = False  #"
            )
            text = text.replace("len(earlier) > NAMED", "len(earlier) > NAMED or self.still_more")
            text = text.replace(
                "            self.earlier = []\n", "            self.earlier, self.still_more = [], False\n"
            )
        if "self.afterwards" in instead:
            text = text.replace(
                "    def close(self",
                '    def afterwards(self, answer):\n        if answer == "ok" and self.earlier:\n            self.earlier[-1] = self.earlier[-1] | {"confirmed": self.earlier[-1]["last"], "unknown": None}\n        return "too-late"\n\n    def close(self',
            )
        if "counts for the batch after it" in name:
            text = text.replace(
                '        return self.result(answer == "ok")\n\n    def stale',
                '        return self.result(answer == "ok") if self.pending else "confirmed" if answer == "ok" else "not-known"\n\n    def stale',
            )
        if "that was given up" in name:
            text = text.replace("def stale(self, _):", "def stale(self, answer):")
        if "is cancelled uses a number" in name:
            text = text.replace(
                'self.closing_was_last or answer == "cancelled-before":\n            return "not-called"\n',
                'self.closing_was_last:\n            return "not-called"\n        if answer == "cancelled-before":\n            if self.run:\n                self.last += 1\n            return "not-called"\n',
            )
        module = types.ModuleType("broken_event_counter")
        exec(compile(text, name, "exec"), module.__dict__)
        yield name, module


def question(line):
    return line["limit"], [step["do"] for step in line["steps"]]


def answer(module, limit, steps):
    return module.play(limit, steps, module.Counter)


def is_misuse(gives, limit, steps):
    """Whether a call throws that wouldn't compile in Rust: one on a batch that is used up or being sent, or a second batch or the end of the run beside an open
    batch. A call on a batch whose add threw compiles, and throws in .NET and panics in Rust, until the program does something else with the object."""
    one, lost = event_counter.Counter(limit), False
    for step, give in zip(steps, gives, strict=True):
        call, value = next(iter(step.items()))
        if call == "old":
            return True
        if give == event_counter.THROWS and (
            call in ("begin", "close") or one.pending or (one.batch is None and not lost)
        ):
            return True
        was_open = one.batch is not None
        getattr(one, call)(*([value, step["source"]] if call == "add" else [] if call in ("begin", "end") else [value]))
        if call == "add":
            lost = lost or (was_open and one.batch is None)
        elif call != "stale":
            lost = False
    return False


def by_history(limit, steps):
    """What each step has to give, worked out in another way than event_counter.py does: from the history of what was sent and how that ended."""
    sent = []  # for each batch or closing event that went out: its run, its first and its last number, its source, whether it closes, and how it ended
    batch, sending, gives = None, False, []

    def next_run():
        """The run of the next event and up to where it is confirmed."""
        if sent and sent[-1]["end"] == "confirmed" and not sent[-1]["closing"] and sent[-1]["last"] < limit:
            return sent[-1]["run"], sent[-1]["last"]
        return 1 + max((one["run"] for one in sent), default=0), 0

    def event(place):
        run, confirmed = next_run()
        fields = {"run": run, "number": confirmed + place + 1, "confirmed": confirmed}
        if fields["number"] == 1:
            # Once a first event is confirmed, no run before its own is still to be named, also none that it had to leave out.
            named = max((one["run"] for one in sent if one["first"] == 1 and one["end"] == "confirmed"), default=1)
            earlier = []
            for r in range(named, run):
                confirmed = max(
                    (one["last"] for one in sent if one["run"] == r and one["end"] == "confirmed"), default=0
                )
                last = max(one["last"] for one in sent if one["run"] == r)
                earlier.append(
                    {
                        "run": r,
                        "confirmed": confirmed,
                        "last": last,
                        "unknown": None if confirmed == last else [confirmed + 1, last],
                    }
                )
            fields |= {"earlier": earlier[-8:], "more": len(earlier) > 8}
        return fields

    def goes_out(events, source, closing, end):
        sent.append(
            {
                "run": events[0]["run"],
                "first": events[0]["number"],
                "last": events[-1]["number"],
                "source": source,
                "closing": closing,
                "end": end,
            }
        )

    for step in steps:
        call, value = next(iter(step.items()))
        give = THROWS
        if call == "begin" and batch is None:
            batch, give = [], "open"
        elif call == "add" and batch is not None and not sending:
            one = event(len(batch))
            if value == "refused":
                give = "refused"
            elif one["number"] > limit or value == "no-room":
                give = "no-room"
            elif value == "throws":
                batch = None
            else:
                batch.append((one, step["source"]))
                give = one
        elif call == "send" and batch is not None and not sending:
            give = "not-called"
            if batch and value != "cancelled-before":
                give = {"ok": "confirmed", "fails": "not-known", "pending": "pending"}[value]
                goes_out([one for one, _ in batch], batch[-1][1], False, give)
            sending = give == "pending"
            batch = batch if sending else None
        elif call in ("end", "late"):
            give = "ended"
            if sending:
                give = sent[-1]["end"] = "confirmed" if value == "ok" else "not-known"
            batch, sending = None, False
        elif call == "stale":
            give = "too-late"
        elif call == "old" and value == "end":
            give = "ended"
        elif call == "close" and batch is None:
            give = "not-called"
            if sent and not sent[-1]["closing"] and value != "cancelled-before":
                end = "confirmed" if value == "ok" else "not-known"
                give = event(0) | {"closing": True, "source": sent[-1]["source"], "batch": end}
                goes_out([give], None, True, end)
        gives.append(give)
    return gives


def form_fault(line, raw):
    if raw != json.dumps(line, separators=(",", ":")) or [*line] not in (
        ["limit", "steps"],
        ["limit", "misuse", "steps"],
    ):
        return "it is not written as the script writes it"
    if not isinstance(line["limit"], int) or not 1 <= line["limit"] <= MOST_LIMIT:
        return "its limit is out of range"
    if (
        line.get("misuse", True) is not True
        or type(line["limit"]) is not int
        or not isinstance(line["steps"], list)
        or not line["steps"]
    ):
        return "its limit, its mark or its steps have another type"
    begun, pending, given_up = (
        0,
        False,
        0,
    )  # how many batches were begun; whether one is being sent; sends whose batch was ended before they were
    for step in line["steps"]:
        if [*step] != ["do", "gives"] or not isinstance(step["do"], dict) or not step["do"]:
            return "a step has other keys"
        call, value = next(iter(step["do"].items()))
        given_up += (call == "end" and step["gives"] == "not-known") - (call == "stale")
        if (
            (call in ("add", "send", "end") and not begun)
            or (call == "late" and not pending)
            or (call == "old" and begun < 2)
        ):
            return "a call on a batch, or the end of a send, that isn't there"
        begun += step["gives"] == "open"
        pending = step["gives"] == "pending" or (pending and call not in ("late", "end"))
        if given_up < 0:
            return "the send of a batch that was given up ends, and there is none"
        if call not in ANSWERS or value not in ANSWERS[call]:
            return "a step that the README does not name"
        if [*step["do"]] != ([call, "source"] if call == "add" else [call]) or step["do"].get(
            "source", "a"
        ) not in SOURCES:
            return "a step has no source, or one too many"
    return None


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--break"]
    path = pathlib.Path(arguments[0]) if arguments else LISTS
    raw = path.read_text(encoding="utf-8").splitlines()
    lines, faults = [json.loads(line) for line in raw], []
    for n, line in enumerate(lines, 1):
        if fault := form_fault(line, raw[n - 1]):
            faults.append(f"line {n}: {fault}")
            continue
        limit, steps = question(line)
        gives = answer(event_counter, limit, steps)
        if json.dumps(gives) != json.dumps([step["gives"] for step in line["steps"]]):
            faults.append(f"line {n}: the function gives something else")
        if json.dumps(by_history(limit, steps)) != json.dumps(gives):
            faults.append(f"line {n}: the history says something else")
        if ("misuse" in line) != is_misuse(gives, limit, steps):
            faults.append(f"line {n}: its mark for misuse is wrong")
    if len(set(raw)) != len(raw) or not raw:
        faults.append("a list is there twice, or there is none")
    print(*faults[:20], sep="\n", end="\n" if faults else "")
    print(f"{path.name}: {len(lines)} lists, {len(faults)} faults")
    if "--break" in sys.argv and not faults:
        for name, module in broken():
            noticed = 0
            for line in lines:
                try:
                    noticed += answer(module, *question(line)) != [step["gives"] for step in line["steps"]]
                except Exception:  # a broken rule that only crashes does not count
                    pass
            print(f"{noticed:>5}  {name}")
            if not noticed:
                faults.append(name)
        print(f"{len(BROKEN)} broken rules")
    return 1 if faults else 0


if __name__ == "__main__":
    sys.exit(main())
