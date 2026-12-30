"""Choose the small lists of files in testdata/partition-lists/lists.jsonl, and write them with the streams that partition_reader.py gives.

Usage: python3 spikes/capture-cases/make_partition_lists.py [OUT]

Some lists are written by hand. The others are drawn from a fixed seed. Of those it keeps the shortest one for each way
through the rules: the same kind of start, the same lines of partition_reader.py, and the same kinds of items and end. For
each rule that check_partition_lists.py breaks, it also keeps the shortest lists that notice it.

So the choice, and not the streams, hangs on how partition_reader.py is laid out and on Python's version: another one can
report other lines as run. check_partition_lists.py checks the streams, and does not choose again.
"""

import json
import pathlib
import random
import sys

import partition_reader
from check_partition_lists import LISTS, answer, as_list, broken, is_open
from partition_reader import Event, File

DRAWN = 200_000
SEED = 1
FOR_A_BROKEN_RULE = 12
GREATEST = 2**63 - 1
# The file is there and cannot be read to its end. A codec stands in the header, so no block comes before that fault.
READ_IN_PART = ("bad-sync-marker", "unsupported-codec", "limit-exceeded")
IN_HEADER = ("unsupported-codec",)
# Nothing of the file can be read.
NOT_READ = ("file-gone", "file-changed", "file-in-archive-tier")
FAULTS = READ_IN_PART + NOT_READ


class Draw:
    """It uses random() alone: Python promises to keep its numbers from version to version."""

    def __init__(self, seed):
        self.random = random.Random(seed).random

    def of(self, *weighted):
        """One of the values, each given behind its weight."""
        left = self.random() * sum(weight for weight, _ in weighted)
        for weight, value in weighted:
            left -= weight
            if left < 0:
                return value
        return weighted[-1][1]

    def below(self, limit):
        return int(self.random() * limit)


def draw_files(draw, most):
    """Up to so many files, each as its blocks and a fault."""
    files, number, time, count = [], 1 + draw.below(3), 1000 * draw.below(4), 0
    for _ in range(draw.below(most + 1)):
        fault = draw.of(
            (72, None),
            (12, "bad-sync-marker"),
            (4, "unsupported-codec"),
            (2, "limit-exceeded"),
            (4, "file-gone"),
            (2, "file-changed"),
            (4, "file-in-archive-tier"),
        )
        blocks = []
        for _ in range(0 if fault in NOT_READ + IN_HEADER else draw.of((20, 0), (55, 1), (25, 2))):
            block = []
            for _ in range(draw.of((8, 0), (45, 1), (35, 2), (12, 3))):
                count += 1
                offset = draw.of((92, f"o{count}"), (4, None), (4, f"o{max(1, count - 1)}"))
                block.append(Event(number, offset, draw.of((93, time), (4, None), (3, max(0, time - 2000)))))
                number = max(0, number + draw.of((62, 1), (16, 2), (6, 4), (5, 0), (6, -1), (5, -3)))
                time += draw.of((80, 1000), (6, 0), (4, 10_000), (4, 10_001), (6, 12_000))
            blocks.append(block)
        files.append((blocks, fault))
        # The numbers begin again, soon or much later.
        if draw.random() < 0.12:
            number, time = max(0, number - 2 - draw.below(4)), time + draw.of((1, 0), (1, 1000), (2, 11_000))
    return files


def moved_up(files):
    """The same files, with the greatest number that there is as their greatest."""
    up = GREATEST - max(event.number for blocks, _ in files for block in blocks for event in block)
    return [
        ([[event._replace(number=event.number + up) for event in block] for block in blocks], fault)
        for blocks, fault in files
    ]


def draw_start(draw, files):
    """A start near one of the events, and whether a resume may go past a file that cannot be read."""
    events = [event for blocks, _ in files for block in blocks for event in block]
    if events and draw.random() < 0.9:
        near = events[draw.below(len(events))]
    else:
        near = Event(draw.below(8), "none", 1000 * draw.below(12))
    kind = draw.of(
        (6, "earliest"),
        (8, "newest"),
        (16, "at_number"),
        (10, "at_time"),
        (8, "at_offset"),
        (8, "after_offset"),
        (28, "after_event"),
        (16, "at_event"),
    )
    if kind in ("earliest", "newest"):
        return (kind,), False
    if kind == "at_number":
        return (kind, min(GREATEST, max(0, near.number + draw.of((6, 0), (2, 1), (2, -1), (1, 3))))), False
    if kind == "at_time":
        return (kind, max(0, (near.time or 0) + draw.of((5, 0), (2, 1), (2, -1), (1, 5000)))), False
    if kind in ("at_offset", "after_offset"):
        number = draw.of((5, None), (4, near.number), (2, min(GREATEST, near.number + 1)))
        return (kind, near.offset or "none", number), False
    # A checkpoint has all three fields. It is an event of the files, or differs from one in one field.
    same = Event(near.number, near.offset or "none", near.time or 0)
    event = draw.of(
        (60, same),
        (10, same._replace(offset="other")),
        (9, same._replace(time=same.time + 1)),
        (5, same._replace(time=max(0, same.time - 11_000))),
        (8, same._replace(number=min(GREATEST, same.number + 1))),
        (8, same._replace(number=max(0, same.number - 1))),
    )
    past_unreadable = draw.random() < 0.4
    if kind == "at_event":
        return (kind, event), past_unreadable
    return (kind, event, draw.of((6, event.time), (2, event.time + 3000), (2, None))), past_unreadable


def by_number(number, time=None, offset=""):
    """An event whose offset and time follow from its number, if they are not given."""
    return Event(number, offset or f"o{number}", 1000 * number if time is None else time)


def one_block(*events, fault=None):
    """A file with one block, or with none."""
    return ([list(events)] if events else [], fault)


# The checkpoint of the lists by hand, and the four resumes from it.
C = by_number(5)
RESUMES = [(start, past) for start in (("after_event", C, 5000), ("at_event", C)) for past in (False, True)]


def by_hand():
    """Lists that a draw would hardly give, each for a place where a reader can go wrong: files, start, past_unreadable."""
    yield from by_hand_times()
    yield from by_hand_faults()
    yield from by_hand_falls()
    yield from by_hand_matches()
    yield from by_hand_offsets()
    yield from by_hand_greatest()


def by_hand_times():
    e, f = by_number, one_block
    # Another history: exactly ten seconds after the checkpoint's event, and one millisecond more.
    for late in (15_000, 15_001):
        for resume in RESUMES:
            yield [f(e(3), e(4)), f(e(1, late, "x1"), e(2, late + 1, "x2"))], *resume
    # A lower number that is too late, with and without an offset that can be used.
    for offset in ("late", None):
        for resume in RESUMES:
            yield [f(e(3), e(4)), f(Event(1, offset, 30_000))], *resume
            yield [f(e(3), Event(4, offset, 30_000), e(7))], *resume
            yield [f(e(3)), f(Event(1, offset, 30_000), Event(2, "u", 31_000))], *resume
    # Two events of another history: the first one is named. A merge time later than the checkpoint's event does not count.
    for start in [start for start, _ in RESUMES] + [("after_event", C, 9000)]:
        yield [f(e(3)), f(e(1, 15_001, "x1"), e(2, 15_002, "x2"))], start, False
    # A start at a time near an event whose number falls, or whose time cannot be used.
    for start in (1000, 2000, 3000):
        yield [f(e(1), e(1, 2000, "b")), f(e(2, 3000))], ("at_time", start), False
        yield [f(e(1), Event(2, "b", None), e(3))], ("at_time", start), False
    # The first event behind a bad file cannot be used, and the next one can.
    yield [f(fault="file-gone"), f(Event(1, "a", None)), f(e(2))], ("earliest",), False
    # The first event of a file has no usable time.
    no_time = Event(4, "o4", None)
    starts = (
        ("at_number", 5),
        ("at_number", 4),
        ("at_time", 5000),
        ("at_offset", "o4", None),
        ("earliest",),
        ("newest",),
    )
    for start in RESUMES + [(start, False) for start in starts]:
        yield [f(e(1), e(2)), f(no_time, e(5), e(6))], *start
        yield [f(e(1), e(2)), f(no_time)], *start
    for resume in RESUMES:
        for fault in FAULTS:
            yield [f(fault=fault), f(no_time)], *resume
    for fault in FAULTS:
        yield [f(fault=fault), f(no_time)], ("newest",), False
    # Neither a time nor an offset can be used: the time is named.
    neither = Event(5, None, None)
    for start in (
        ("earliest",),
        ("at_number", 5),
        ("at_time", 4500),
        ("after_event", e(4), 4000),
        ("after_event", C, 5000),
    ):
        yield [f(e(4), neither, e(6))], start, False
    # The numbers begin again: one millisecond earlier, at the same time, and one later.
    for time in (4999, 5000, 5001):
        yield [f(e(5)), f(e(5, time, "y"))], ("earliest",), False
        yield [f(e(5)), f(e(5, time, "y")), f(e(7))], ("earliest",), False
        yield [f(e(5)), f(e(3, time, "y")), f(e(4, 6000))], ("earliest",), False


def by_hand_faults():
    e, f = by_number, one_block
    # Two faults, also of one group, in each order, with the event behind them and without it.
    for one in FAULTS:
        for two in FAULTS:
            for start in [*RESUMES, (("newest",), False)]:
                yield [f(fault=one), f(fault=two), f(e(6), e(7))], *start
                yield [f(e(4)), f(fault=one), f(fault=two)], *start
            for three in FAULTS:
                yield [f(e(3), e(4)), f(fault=one), f(fault=two), f(fault=three), f(e(8))], *RESUMES[0]
    for fault in FAULTS:
        # Two histories, with a file between them that cannot be read.
        for resume in RESUMES:
            yield [f(e(4), e(5)), f(fault=fault), f(e(8), e(9)), f(e(1, 30_000, "y1"), e(2, 31_000, "y2"))], *resume
        # A new start behind such a file and one without events, which begins too low or not.
        for number in (2, 3, 4, 5):
            yield [f(e(1), e(2), e(3)), f(fault=fault), f(), f(e(number, 9000, "z"), e(9))], ("earliest",), False


def by_hand_falls():
    e, f = by_number, one_block
    # A number falls before the checkpoint's event, with its number or a greater one behind it, or neither.
    for last in (e(5), e(6), e(5, 5000, "v"), e(5, 5001), e(4, 4500, "v")):
        for falling in (
            ([[e(4), e(3), last]], None),
            ([[e(4), e(3)], [last]], None),
            ([[e(4)], [e(3)], [last]], None),
            ([[e(4), e(3)], [last]], "bad-sync-marker"),
        ):
            for fault in (*NOT_READ, "bad-sync-marker", "unsupported-codec", None):
                for resume in RESUMES:
                    yield [falling, f(fault=fault), f(e(7))], *resume
                yield [falling, f(), f(fault=fault), f(e(7))], *RESUMES[0]


def by_hand_matches():
    e, f = by_number, one_block
    # The checkpoint's event is in the last file that its number allows, whose first event can be later than it.
    for back in (e(4, 9000), e(4, 5001), e(4, 5000), e(4, 4000)):
        for between in (
            [],
            [f(fault="bad-sync-marker")],
            [f(fault="file-gone")],
            [f(e(6, 3500, "v"))],
            [f(e(5, 3500, "v"))],
        ):
            for resume in RESUMES:
                yield [f(e(1), e(3)), *between, f(back, C, e(6))], *resume
    for resume in RESUMES:
        # A probable match, and behind it a jump, an event at fault, or both.
        for behind in (Event(7, None, 7000), Event(7, "o7", None), e(7), e(6), e(5, 6000, "w")):
            yield [f(e(5, offset="v")), f(behind)], *resume
            yield [f(e(5, offset="v"), behind)], *resume
        # A match wins against a fault before it, and that fault against another event under the number.
        yield [f(fault="file-gone"), f(e(4, 5001), e(5, offset="v"))], *resume
        yield [f(fault="file-gone"), f(e(5, 5001))], *resume


def by_hand_offsets():
    e, f = by_number, one_block
    # Several events have the offset, and none the number asked for, or one of them.
    x, y = e(3, offset="same"), e(5, offset="same")
    for files in (
        [f(x, y)],
        [f(e(1), x, e(4), y)],
        [([[x], [y]], None)],
        [([[e(1)], [x], [y]], None)],
        [f(x), f(y)],
        [f(e(1), y), f(x, e(9))],
        [f(y), f(), f(x)],
        [f(fault="file-gone"), f(x), f(y)],
        [f(x, fault="bad-sync-marker"), f(y, fault="limit-exceeded"), f(fault="file-in-archive-tier")],
        [f(fault="unsupported-codec"), f(e(1), fault="bad-sync-marker"), f(y), f(x), f(fault="file-changed")],
        [f(e(1)), f(e(2), fault="limit-exceeded"), f(fault="file-gone")],
    ):
        for kind in ("at_offset", "after_offset"):
            for number in (None, 3, 5, 4, 8):
                yield files, (kind, "same", number), False
                yield files, (kind, "none", number), False
    # The event behind the one found: in its file or the next, one that rises by one, by more, not at all, or cannot be used.
    for behind in (e(6), e(8), e(5, 6000, "w"), e(4, 6000, "w"), Event(8, "o8", None), Event(8, None, 8000)):
        yield [f(e(5)), f(behind)], ("after_offset", "o5", None), False
        yield [f(e(5), behind)], ("after_offset", "o5", None), False
    # The event found does not rise above the one before it.
    for start in (("at_offset", "o4", None), ("at_offset", "o4", 4), ("after_offset", "o4", None)):
        yield [f(e(3), e(5), e(4), e(5, 6000, "w"), e(6))], start, False
        yield [f(e(3), e(5), Event(4, "o4", None))], start, False
    # An offset is a text and no number.
    for start in (
        ("at_offset", "01", None),
        ("at_offset", "1", None),
        ("after_offset", "01", 5),
        ("after_offset", "1", 5),
    ):
        for one, two in (("1", "2"), ("1", "01"), ("01", "1")):
            yield [f(e(5, offset=one), e(6, offset=two))], start, False


def by_hand_greatest():
    # Nothing can follow the greatest number.
    f, last, before = one_block, Event(GREATEST, "q", 2), Event(GREATEST - 1, "p", 1)
    for files in (
        [f(before, last)],
        [f(before), f(last)],
        [f(last), f(Event(1, "r", 3))],
        [f(Event(GREATEST - 2, "p", 1)), f(last)],
    ):
        for start in (
            ("earliest",),
            ("newest",),
            ("at_number", GREATEST),
            ("at_number", GREATEST - 1),
            ("after_offset", "q", None),
            ("at_offset", "q", GREATEST),
            ("after_event", last, 2),
            ("at_event", last),
            ("after_event", before, 1),
            ("after_event", Event(GREATEST, "none", 1), 1),
        ):
            yield files, start, False


def for_reader(files):
    return [File([event for block in blocks for event in block], fault) for blocks, fault in files]


def written_start(start, past_unreadable):
    kind, *values = start
    if not values:
        return {kind: None}
    line = {kind: as_list(values[0]) if isinstance(values[0], Event) else values[0]}
    if kind in ("at_offset", "after_offset"):
        line["number"] = values[1]
    if kind == "after_event":
        line["merge_time"] = values[1]
    if kind in ("after_event", "at_event"):
        line["past_unreadable"] = past_unreadable
    return line


def as_line(files, start, past_unreadable):
    """A list as the file has it, or None if its stream rests on what the specification leaves open."""
    flat = for_reader(files)
    if is_open(flat, start, past_unreadable):
        return None
    written = [
        {"blocks": [[as_list(event) for event in block] for block in blocks], "fault": fault} for blocks, fault in files
    ]
    stream = answer(partition_reader.read, flat, start, past_unreadable)
    line = {"files": written, "start": written_start(start, past_unreadable), **stream}
    return json.dumps(line, separators=(",", ":"))


def way(files, start, past_unreadable):
    """The way that a read takes through the rules."""
    lines = set()

    def trace_line(frame, happened, _):
        if happened == "line":
            lines.add(frame.f_lineno)
        return trace_line

    def trace_call(frame, *_):
        return trace_line if frame.f_code.co_filename == partition_reader.__file__ else None

    sys.settrace(trace_call)
    try:
        items, end = partition_reader.read(files, start, past_unreadable)
    finally:
        sys.settrace(None)
    kinds = []
    for item in items:
        kind = item[0] if item[0] == "event" else item[1]
        if kinds[-1:] != [kind]:
            kinds.append(kind)
    return start[0], frozenset(lines), tuple(kinds), end.error, end.facts.get("new_start") is None


def answer_or_none(read, *asked):
    try:
        return answer(read, *asked)
    except Exception:  # a broken rule can end in any way
        return None


class Shortest:
    """The shortest lists given to it, each once. Of two equally long ones, the first counts."""

    def __init__(self, most):
        self.most, self.kept = most, []

    def takes(self, size):
        return len(self.kept) < self.most or size < self.kept[-1][0]

    def add(self, size, place, line):
        if all(line != other for _, _, other in self.kept):
            self.kept = sorted([*self.kept, (size, place, line)])[: self.most]


def drawn():
    """The drawn lists that are worth keeping, the shortest first."""
    draw, ways = Draw(SEED), {}
    rules = [(module.read, Shortest(FOR_A_BROKEN_RULE)) for _, module in broken()]
    for place in range(DRAWN):
        files = draw_files(draw, 3 if place % 4 else 6)
        if draw.random() < 0.04 and any(block for blocks, _ in files for block in blocks):
            files = moved_up(files)
        start, past_unreadable = draw_start(draw, files)
        line = as_line(files, start, past_unreadable)
        if line is None:
            continue
        asked = for_reader(files), start, past_unreadable
        size = sum(1 + sum(1 + len(block) for block in blocks) for blocks, _ in files)
        shortest = ways.setdefault(way(*asked), Shortest(1))
        if shortest.takes(size):
            shortest.add(size, place, line)
        right = answer(partition_reader.read, *asked)
        for read, noticing in rules:
            if noticing.takes(size) and answer_or_none(read, *asked) != right:
                noticing.add(size, place, line)
    kept = [entry for shortest in [*ways.values(), *(noticing for _, noticing in rules)] for entry in shortest.kept]
    return [line for _, _, line in sorted(kept)]


def main():
    out = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else LISTS
    hand = [line for line in (as_line(*one) for one in by_hand()) if line]
    lines = list(dict.fromkeys([*hand, *drawn()]))
    out.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    print(f"{out.name}: {len(lines)} lists, {len(set(hand))} of them by hand")


if __name__ == "__main__":
    main()
