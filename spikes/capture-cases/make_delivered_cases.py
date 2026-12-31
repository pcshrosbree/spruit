"""Write the cases for the list of delivered events (spec/check.md, CHECK-11 to CHECK-14): testdata/envelopes/form.json and delivered.jsonl.

Usage: python3 spikes/capture-cases/make_delivered_cases.py [--check | --break]
With --check, it writes nothing and says whether the files are what it would write. With --break, the rules of delivered_events.py are broken one after
the other: each has to be noticed by a list. Each time, every form is read back into its event, and every list is worked out a second time from the
plain history of its events.
"""

import base64
import itertools
import json
import pathlib
import random
import sys
import types

import delivered_events
import event_form
from make_checker_lists import ended, ours

FOLDER = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "envelopes"
KEY = bytes(range(32))
RUN = "00112233445566778899aabbccddeeff"
SEED, DRAWN, KEPT = 1, 20_000, 3
NAMES = {kind: name for name, kind in event_form.KINDS.items()}


def event(run=RUN, number=1, key=None, body=b"", properties=None, annotations=None, fields=None, dropped=()):
    return {
        "run": run,
        "number": number,
        "partition_key": key,
        "body": None if body is None else base64.b64encode(body).decode(),
        "properties": properties or {},
        "annotations": annotations or {},
        "fields": fields or {},
        "dropped": list(dropped),
    }


def one(value):
    return event(properties={"p": value})


def forms():
    """A name, what the case shows, and the event."""
    yield "nothing-but-a-number", "No key, an empty body and no names", event()
    yield "no-body", "No body isn't an empty one", event(body=None)
    yield "empty-key", "An empty key isn't the same as none", event(key="")
    yield "key", "A key with letters of one, two, three and four bytes", event(key="aä€😀")
    yield "body", "A body with every byte", event(body=bytes(range(256)))
    yield "another-number", "The greatest number", event(number=9_223_372_036_854_775_807)
    yield "another-run", "A run with other digits", event(run="fedcba98765432100123456789abcdef")
    yield "null", "A null is a value", one({"null": None})
    yield "empty-string", "A string without a letter", one({"string": ""})
    yield "empty-bytes", "Bytes, and none of them: another kind than the empty string", one({"bytes": ""})
    yield "string", "A string", one({"string": "1"})
    yield "long", "The number 1 is no string", one({"long": 1})
    yield "long-below-zero", "A number below zero is in two's complement", one({"long": -1})
    yield "least-long", "The least number", one({"long": -9_223_372_036_854_775_808})
    yield "greatest-long", "The greatest number as a value", one({"long": 9_223_372_036_854_775_807})
    yield "zero", "Zero as a double", one({"double": "0000000000000000"})
    yield "minus-zero", "Minus zero has other bits than zero", one({"double": "8000000000000000"})
    yield "nan", "A NaN with a payload", one({"double": "7ff82468a0000000"})
    yield "another-nan", "A NaN with another payload and a sign", one({"double": "fff8000000000001"})
    yield "bytes", "Bytes with the letters of the string", one({"bytes": base64.b64encode(b"1").decode()})
    yield "a-then-bc", "A name and a value", event(properties={"a": {"string": "bc"}})
    yield "ab-then-c", "The same letters, divided elsewhere", event(properties={"ab": {"string": "c"}})
    yield "in-an-annotation", "The same name and value as an annotation", event(annotations={"a": {"string": "bc"}})
    names = {"b": {"long": 1}, "a": {"long": 2}, "ab": {"long": 3}, "": {"long": 4}, "B": {"long": 5}}
    yield "names-in-order", "Names rise, and one that begins another comes before it", event(properties=names)
    yield (
        "names-turned",
        "The same event with its names in another order",
        event(properties=dict(reversed(names.items()))),
    )
    wide = {"\U0001f600": {"long": 1}, "\uff5e": {"long": 2}, "ä": {"long": 3}, "z": {"long": 4}}
    yield (
        "names-beyond-utf-16",
        "By their bytes in UTF-8, U+FF5E comes before U+1F600. In UTF-16, it is the other way round",
        event(properties=wide, annotations=wide),
    )
    yield (
        "names-as-they-are",
        "Only the fields have hyphens for their names. These two stay apart",
        event(properties={"message_id": {"long": 1}, "message-id": {"long": 2}, "cloudEvents:id": {"string": "7"}}),
    )
    fields = {
        "message-id": {"string": "42"},
        "user-id": {"bytes": "AQI="},
        "to": {"string": "t"},
        "subject": {"string": ""},
        "reply-to": {"string": "r"},
        "correlation-id": {"string": "c"},
        "content-type": {"string": "text/plain"},
        "content-encoding": {"string": "gzip"},
        "absolute-expiry-time": {"time": "9999-12-31T23:59:59.998Z"},
        "creation-time": {"time": "2026-12-20T10:00:00.123Z"},
        "group-id": {"string": "g"},
        "group-sequence": {"long": 4_294_967_295},
        "reply-to-group-id": {"string": "rg"},
    }
    yield "all-fields", "Every field of the properties section", event(key="k", body=b"hi", fields=fields)
    yield (
        "a-millisecond-later",
        "One millisecond of a time is a difference",
        event(key="k", body=b"hi", fields=fields | {"creation-time": {"time": "2026-12-20T10:00:00.124Z"}}),
    )
    for name, about, time in (
        ("time-at-the-beginning", "The first moment of 1970", "1970-01-01T00:00:00.000Z"),
        ("time-before-1970", "One millisecond before 1970", "1969-12-31T23:59:59.999Z"),
        ("first-time", "The first moment of the year 1", "0001-01-01T00:00:00.000Z"),
    ):
        yield name, about, event(fields={"creation-time": {"time": time}})
    many = {f"n{n}": {"long": n} for n in range(300)}
    yield "many-names", "A count and a length above 255", event(body=b"y" * 300, properties=many)
    gone = {"place": "property", "key": "price"}
    yield "dropped-value", "A value was dropped, so the event can't be compared", event(dropped=[gone])


class Reader:
    """Reads a form back. If that gives the event again, no other event has the same bytes."""

    def __init__(self, data):
        self.data, self.at = data, 0

    def some(self, count):
        self.at += count
        assert count >= 0 and self.at <= len(self.data)
        return self.data[self.at - count : self.at]

    def number(self):
        return int.from_bytes(self.some(8), "big", signed=True)

    def sized(self):
        return self.some(self.number())

    def maybe(self, read):
        return {0: lambda: None, 1: read}[self.some(1)[0]]()

    def value(self):
        kind = NAMES[self.some(1)[0]]
        if kind == "null":
            return {kind: None}
        if kind == "string":
            return {kind: self.sized().decode()}
        if kind == "double":
            return {kind: self.some(8).hex()}
        if kind == "bytes":
            return {kind: base64.b64encode(self.sized()).decode()}
        if kind == "long":
            return {kind: self.number()}
        time = event_form.EPOCH + event_form.datetime.timedelta(milliseconds=self.number())
        return {kind: time.isoformat(timespec="milliseconds").replace("+00:00", "Z")}

    def group(self):
        return {self.sized().decode(): self.value() for _ in range(self.number())}

    def event(self):
        found = {
            "run": self.some(16).hex(),
            "number": self.number(),
            "partition_key": self.maybe(lambda: self.sized().decode()),
        }
        found |= {"fields": self.group(), "properties": self.group(), "annotations": self.group()}
        found["body"] = self.maybe(lambda: base64.b64encode(self.sized()).decode())
        assert self.at == len(self.data)
        return found


def form_cases():
    seen = {}
    for name, about, given in forms():
        case = {"name": name, "about": about, "event": given}
        if given["dropped"]:
            yield case | {"compared": False}
            continue
        form = event_form.form(given)
        assert Reader(form).event() == {key: value for key, value in given.items() if key != "dropped"}, name
        same = seen.setdefault(form, name)
        assert same == name or name == "names-turned", (same, name)
        written = {"bytes": form.hex()} if len(form) < 2_000 else {"length": len(form)}
        yield case | written | {"hash": event_form.event_hash(KEY, given).hex()}


def fits(given):
    """Whether the event's statement has the form of ENV-4, as far as the lists here can break it."""
    earlier = [] if isinstance(given, str) else given.get("earlier", [])
    whole = all(
        0 <= each["confirmed"] <= each["last"]
        and [first for first, _ in each["unknown"][:1]] == [each["confirmed"] + 1] * (each["confirmed"] < each["last"])
        and all(first <= last <= each["last"] for first, last in each["unknown"])
        for each in earlier
    )
    names = [each["run"] for each in earlier]
    return (
        whole and len(set(names)) == len(names) and (not names or (given["number"] == 1 and given["run"] not in names))
    )


def with_content(given, content=0, dropped=False):
    return given | {"content": content} | ({"dropped": True} if dropped else {})


def a(number, content=0, confirmed=0, dropped=False, run=1, **more):
    return with_content(ours(run, number, confirmed, **more), content, dropped)


def by_hand():
    """The holes, the runs and the events that the check keeps, and what comes."""
    # The page's second example, with room for 4 events in place of 16,384. Content 1 is the stranger's.
    yield 16, 100, 4, [a(1), a(2), a(2), a(3, 1), a(3), a(3), a(2, dropped=True), a(4), a(1), a(4)]
    # An event that can't be compared, before and after its copy that can.
    yield 16, 100, 9, [a(1, dropped=True), a(1), a(1)]
    yield 16, 100, 9, [a(1), a(1, dropped=True), a(1), a(1, 1, dropped=True), a(1, 1)]
    # A third event with the number brings the finding again. All three are known then.
    yield 16, 100, 9, [a(1), a(1, 1), a(1, 2), a(1), a(1, 1), a(1, 2)]
    # An event that is left out doesn't move the first copy to the end.
    yield 16, 100, 2, [a(1), a(2), a(1), a(3), a(1)]
    # The events of a forgotten run stay. The run is taken in anew, and the event is left out all the same.
    yield 16, 2, 9, [a(5), a(1, run=2), a(1, run=3), a(5), a(5, 1)]
    # A closing event with a known number still closes its run, whether it is delivered or left out.
    closing = a(2, 1, 1, closing=True)
    yield 16, 2, 9, [a(1), a(2), closing, closing, a(1, run=2), a(1, run=3), a(3)]
    # The finding stands behind those on earlier runs. A statement counts only until number 1 has arrived, so run 2 has to be forgotten first.
    tells = a(1, 1, run=2, earlier=[ended(1, 3, 4, (4, 4))], more=True)
    yield 16, 3, 9, [*(a(1, run=run) for run in range(2, 6)), tells, tells]
    # The finding stands before what the event shows of its own run.
    yield 16, 100, 9, [a(1), a(3, 0, 1), a(3, 1, 2)]
    # The second event with a number confirms what the first one didn't.
    yield 16, 100, 9, [a(1), a(4), a(4, 1, 3), a(4, 1, 3), a(2)]
    # Events that aren't ours, or have failed, are delivered as often as they come.
    yield 16, 100, 9, ["ordinary", "ordinary", "cloud-event", "cloud-event", "failed", "failed", a(1), "failed", a(1)]
    # The same number and content in two runs.
    yield 16, 100, 9, [a(1), a(1, run=2), a(1), a(1, run=2)]
    # Below a hole that was given up, an event is counted as not compared, and then known.
    yield 1, 100, 9, [a(1), a(3), a(5), a(2), a(2), a(2, 1)]


def by_history(holes, runs, most_events, events):
    """A second way: no list, but each time all that came before. The findings on numbers are those of the first step."""
    plain, counts = delivered_events.event_checker.play(holes, runs, events)
    counts |= {"repeats": 0, "not-compared": 0}
    gave, history = [], []
    for given, gives in zip(events, plain, strict=True):
        delivered, findings = True, gives["findings"]
        if not isinstance(given, str):
            latest = history[-most_events:]
            mine = [each for each in latest if (each["run"], each["number"]) == (given["run"], given["number"])]
            known = [each["content"] for each in mine]
            if given.get("dropped") or not known:
                counts["not-compared"] += gives["answer"] != "new"
            elif given["content"] in known:
                delivered = False
                counts["repeats"] += 1
            else:
                new = {"find": "number-used-twice", "run": given["run"], "number": given["number"]}
                of_others = [each for each in findings if each["find"] == "more-runs" or each["run"] != given["run"]]
                findings = [*of_others, new, *(each for each in findings if each not in of_others)]
            if delivered and not given.get("dropped"):
                history.append(given)
        gave.append({"answer": gives["answer"], "findings": findings, "delivered": delivered})
    return gave, counts


SHIFT = "            if len(self.list) > self.most_events:\n                del self.list[0]\n"
APPEND = "            self.list.append(entry)\n"
BROKEN = [
    ("every known number is left out", "entry in with_this_number", "with_this_number"),
    ("nothing is left out", "compared and entry in with_this_number", "False"),
    ("an event with a dropped value is compared", 'not event.get("dropped")', "True"),
    (
        "an event with a dropped value goes into the list",
        "        if compared:\n" + APPEND,
        "        if True:\n" + APPEND,
    ),
    (
        "the second event with a number doesn't go into the list",
        "        if compared:\n" + APPEND,
        "        if compared and not with_this_number:\n" + APPEND,
    ),
    (
        "a repeat goes to the end of the list",
        '            self.counts["repeats"] += 1\n',
        '            self.counts["repeats"] += 1\n            self.list.append(self.list.pop(self.list.index(entry)))\n',
    ),
    ("a repeat isn't counted", '            self.counts["repeats"] += 1\n', ""),
    ("the finding stands first", "insert(self.of_earlier_runs, finding)", "insert(0, finding)"),
    ("the finding stands last", "insert(self.of_earlier_runs, finding)", "append(finding)"),
    (
        "there is no finding",
        '            gives["findings"].insert(self.of_earlier_runs, finding)\n',
        "            pass\n",
    ),
    (
        "only an event that came before has the finding",
        "if compared and with_this_number:",
        'if compared and with_this_number and gives["answer"] == "came-before":',
    ),
    ("a new event counts as not compared", 'elif gives["answer"] != "new":', "elif True:"),
    ("nothing counts as not compared", 'self.counts["not-compared"] += 1', "pass"),
    ("the run doesn't count", "each[:2] == entry[:2]", "each[1] == entry[1]"),
    ("the newest entry goes out", "del self.list[0]", "del self.list[-1]"),
    ("room for one more", "> self.most_events", "> self.most_events + 1"),
    ("room for one less", "> self.most_events", ">= self.most_events"),
    ("the list never gets full", SHIFT, ""),
    (
        "events of a forgotten run go out",
        "        entry = (",
        "        self.list = [each for each in self.list if each[0] in self.runs]\n        entry = (",
    ),
]


def broken():
    source = pathlib.Path(delivered_events.__file__).read_text(encoding="utf-8")
    for name, old, new in BROKEN:
        assert source.count(old) == 1, (name, source.count(old))
        module = types.ModuleType("broken")
        exec(compile(source.replace(old, new), name, "exec"), module.__dict__)
        yield name, module


def drawn(rng):
    names, most = range(1, rng.choice((2, 3))), rng.choice((2, 3, 5))
    events = []
    for _ in range(rng.randrange(2, 10)):
        dice = rng.random()
        if dice < 0.05:
            events.append(rng.choice(("ordinary", "cloud-event", "failed")))
        elif dice < 0.45 and events:
            events.append(rng.choice(events))
        else:
            run, number = rng.choice(names), rng.randint(1, most)
            earlier, last = None, rng.randint(1, most)
            if number == 1 and rng.random() < 0.3:
                earlier = [ended(3 - run, 1, last, *([(2, last)] if last > 1 else []))]
            more = earlier is not None and rng.random() < 0.3
            given = ours(run, number, rng.randint(0, number - 1), earlier, more, rng.random() < 0.1)
            events.append(with_content(given, rng.randint(0, 2), rng.random() < 0.12))
    return rng.choice((1, 2)), rng.choice((2, 3)), rng.choice((1, 2, 3, 5)), events


def differs(module, given, gives):
    try:
        return module.play(*given) != gives
    except Exception:  # a broken rule that only crashes shows nothing
        return False


def lists():
    rng, rules = random.Random(SEED), list(broken())
    kept = {name: [] for name, _ in rules}
    for n in range(DRAWN):
        given = drawn(rng)
        gives = delivered_events.play(*given)
        assert by_history(*given) == gives, given
        for name, module in rules:
            place = kept[name]
            if (len(place) < KEPT or len(given[3]) < place[-1][0]) and differs(module, given, gives):
                place.append((len(given[3]), n, given))
                place.sort(key=lambda each: each[:2])
                del place[KEPT:]
    chosen = sorted(itertools.chain(*kept.values()), key=lambda each: each[:2])
    seen = set()
    for given in [*by_hand(), *(each for _, _, each in chosen)]:
        key = json.dumps(given)
        if key not in seen:
            seen.add(key)
            yield given


def main():
    cases, lines, chosen = list(form_cases()), [], list(lists())
    for given in chosen:
        holes, runs, most_events, events = given
        gives, counts = delivered_events.play(*given)
        assert by_history(*given) == (gives, counts) and all(map(fits, events)), given
        steps = [{"event": event, "gives": give} for event, give in zip(events, gives, strict=True)]
        line = {"holes": holes, "runs": runs, "events": most_events, "steps": steps, "counts": counts}
        lines.append(json.dumps(line, separators=(",", ":")))
    if "--break" in sys.argv:
        for name, module in broken():
            noticed = sum(differs(module, given, delivered_events.play(*given)) for given in chosen)
            if not noticed:
                sys.exit(f"no list notices: {name}")
            print(f"{noticed:3} lists notice: {name}")
    form_text = json.dumps({"key": KEY.hex(), "cases": cases}, indent=2, ensure_ascii=False) + "\n"
    for name, text in (("form.json", form_text), ("delivered.jsonl", "\n".join(lines) + "\n")):
        out = FOLDER / name
        if "--check" in sys.argv or "--break" in sys.argv:
            if out.read_bytes() != text.encode():
                sys.exit(f"{name} is not what this script makes")
        else:
            out.write_text(text, encoding="utf-8", newline="\n")
    print(f"{len(cases)} forms, {len(lines)} lists")


if __name__ == "__main__":
    main()
