"""Choose the small lists in testdata/partition-lists/failed-requests.jsonl, in which a request for a file fails, and write them.

Usage: python3 spikes/capture-cases/make_failed_lists.py [OUT]

The streams are those that partition_reader.py gives. The lists are chosen as make_partition_lists.py chooses its own: some
by hand, the others drawn from a fixed seed. Here the way through the rules counts only the lines about failed requests, since
the lists without a failure have the others. For each rule that check_failed_lists.py breaks, it keeps the shortest lists
that give another stream then; one that only makes the broken function crash does not count.
"""

import json
import pathlib
import sys

import partition_reader
from check_failed_lists import BROKEN, LISTS, WAYS, answer
from check_partition_lists import as_list, broken
from make_partition_lists import (
    GREATEST,
    RESUMES,
    C,
    Draw,
    Event,
    Shortest,
    by_number,
    draw_files,
    draw_start,
    for_reader,
    one_block,
    written_start,
)

DRAWN = 60_000
SEED = 2
FOR_A_BROKEN_RULE = 12
ALWAYS, ONCE, TWICE, THRICE = WAYS


def by_hand():
    """Lists for places where a reader can go wrong: files, start, past_unreadable, fails, time_over."""
    yield from by_hand_resumes()
    yield from by_hand_asked_twice()
    yield from by_hand_numbers()
    yield from by_hand_others()
    yield from by_hand_greatest()
    yield from by_hand_groups()
    yield from by_hand_unusable()


def by_hand_resumes():
    e, f = by_number, one_block
    gone, event, nothing = f(fault="file-gone"), f(e(4), C, e(6)), f()
    late = f(e(4, 9000), C, e(6))
    before = (
        gone,
        f(Event(5, "z", 4500)),
        f(Event(1, "y", 30_000)),
        f(e(3), e(2, 4000, "x")),
        f(fault="bad-sync-marker"),
        f(fault="unsupported-codec"),
        f(e(5, offset="v")),
        f(e(6)),
        f(e(8)),
    )
    for start, past in RESUMES:
        for way in WAYS[:3]:
            yield [f(C)], start, past, [way], None
            for first in before:
                # The choice to go past a file that cannot be read matters only behind such a file.
                if past and first[1] is None:
                    continue
                for later in (late, event, f(e(4)), f(e(6)), gone, nothing):
                    yield [first, later], start, past, [None, way], None
                    yield [first, f(e(7)), later], start, past, [None, None, way], None
                for later in (late, event):
                    yield [first, later, f(e(4, 9500))], start, past, [None, way, ONCE], None
                    yield [first, later, f(e(4, 9500))], start, past, [None, way, None], None
                for other in WAYS[:3]:
                    yield [first, event, f(e(7)), f(e(5), e(8))], start, past, [None, way, ONCE, other], None
                    yield [first, f(e(4)), event], start, past, [None, way, other], None
            for over in (0, 1, 2):
                yield [gone, f(e(7)), event], start, past, [None, None, way], over
                yield [f(e(1)), f(e(3), e(4)), f(e(8))], start, past, [None, way, way], over
        # The search fails three times at a file, and then the search for a new start or the read asks for it.
        for first in (gone, f(fault="bad-sync-marker"), f(e(1)), f(e(8))):
            for last in (event, f(e(4)), f(e(6))):
                yield [first, last], start, past, [None, THRICE], None
                yield [first, last, f(e(9))], start, past, [None, THRICE, ONCE], None
        # Nothing has failed yet when the search asks for the file at which the time would be over.
        yield [f(e(1)), event], start, past, [ONCE, None], 1
        yield [f(e(1)), f(e(3)), f(e(8))], start, past, [ONCE, None, None], 2


def by_hand_asked_twice():
    """A checkpoint, and a file that answers only on the way forward, since its request has failed in both looks back."""
    e, f = by_number, one_block
    behind = ([], [f(e(7))], [f(e(8), e(9))])
    for start, past in RESUMES[::2]:
        for rest in behind:
            # Behind a number that falls, that file holds the event itself. It begins too late in time to rule anything out.
            for falls in (f(e(3), e(2, 4000, "x")), f(e(1), e(1, 2000, "x")), f(e(2), e(4), e(3, 4500, "x"))):
                for holder in (
                    f(e(4, 9000), C, e(6)),
                    f(e(3, 8000), C),
                    f(e(4, 9000), C, e(6), fault="bad-sync-marker"),
                ):
                    yield [falls, holder, *rest], start, past, [None, TWICE] + [None] * len(rest), None
            # An event with a lower number that is much later in time speaks for another history. That file rules it out.
            for other in (f(Event(1, "y", 30_000)), f(e(2), Event(4, "y", 20_000))):
                for ruler in (f(e(4)), f(e(3), e(4)), f(e(4), e(6))):
                    yield [other, ruler, *rest], start, past, [None, TWICE] + [None] * len(rest), None


def by_hand_numbers():
    e, f = by_number, one_block
    gone, falls = f(fault="file-gone"), f(e(3), e(2, 4000, "x"))
    two = [gone, f(e(9), e(10)), f(e(8, 11_000, "p"), e(11, 12_000))]
    for way in WAYS[:3]:
        for first in (f(e(6)), falls, gone, f(fault="bad-sync-marker"), f()):
            for later in (f(e(5)), f(e(4)), f(e(4), e(7)), f(e(7)), gone, f()):
                for fault in (None, "bad-sync-marker"):
                    yield [first, later, f(fault=fault)], ("at_number", 5), False, [None, way, None], None
                yield [first, later, f(e(5, 9000, "w"))], ("at_number", 5), False, [None, way, ONCE], None
                yield [first, later, f(e(5, 9000, "w"))], ("at_number", 5), False, [None, ONCE, way], None
        for other in WAYS[:3]:
            yield [gone, f(e(5)), f(e(6))], ("at_number", 5), False, [None, way, other], None
            yield [f(e(6)), f(e(7)), f(e(8))], ("at_number", 5), False, [None, way, other], None
        for number in (4, 5, 10, 11):
            for over in (None, 0, 1, 2):
                yield two, ("at_number", number), False, [None, way, way], over
            for over in (None, 0, 1):
                yield [f(e(10), e(11)), f(e(12), e(13))], ("at_number", number), False, [None, way], over
    # Nothing has failed yet when the search asks for the file at which the time would be over.
    yield [f(e(1)), f(e(4), e(5))], ("at_number", 5), False, [ONCE, None], 1


def by_hand_others():
    e, f = by_number, one_block
    everything = [f(e(1)), f(e(5)), f(e(7))]
    for start in (("newest",), ("at_number", 5), *(start for start, _ in RESUMES[::2])):
        for over in (None, 0, 1, 2):
            yield everything, start, False, [ALWAYS] * 3, over
    for way in WAYS[:3]:
        for over in (None, 0, 1, 2):
            yield [f(e(1)), f(e(2)), f(fault="file-gone")], ("newest",), False, [None, way, None], over
            yield [f(e(1)), f(e(2)), f(fault="bad-sync-marker")], ("newest",), False, [way, way, None], over
            yield [f(e(1)), f(), f()], ("newest",), False, [None, way, way], over
        for start in (("earliest",), ("at_time", 2000), ("at_offset", "o2", None), ("after_offset", "o2", 2)):
            yield [f(e(1)), f(e(2)), f(e(3))], start, False, [None, way, None], None
            yield [f(e(1)), f(fault="file-changed"), f(e(3)), f(e(4))], start, False, [None, None, way, None], None
        # The search needs the last file, or has found its event before it.
        for start in (
            ("at_time", 1000),
            ("at_time", 2000),
            ("at_offset", "o1", None),
            ("at_offset", "o2", None),
            ("after_offset", "o1", 1),
        ):
            yield [f(e(1)), f(e(2))], start, False, [None, way], None
            yield [f(e(1)), f(e(2))], start, False, [way, None], None
        # Behind a file at fault, the search for a new start asks for the next one.
        for over in (None, 1, 2):
            yield [f(fault="file-gone"), f(), f(e(6))], ("at_number", 5), False, [None, way, None], over
            yield [f(e(5), fault="bad-sync-marker"), f(), f(e(6))], ("at_number", 5), False, [None, None, way], over


def by_hand_greatest():
    """A file that failed begins with the greatest number that there is, or ends with it."""
    f = one_block
    last, before = Event(GREATEST, "g", 9000), Event(GREATEST - 1, "h", 8000)
    starts = (("at_number", GREATEST), ("after_event", before, 8000), ("at_event", last), ("newest",))
    for start in starts:
        for way in WAYS[:3]:
            for files in (
                [f(before), f(last)],
                [f(before, last)],
                [f(by_number(4)), f(last)],
                [f(fault="file-gone"), f(last)],
            ):
                yield files, start, False, [None] * (len(files) - 1) + [way], None
                yield files, start, False, [way] + [None] * (len(files) - 1), None


def by_hand_groups():
    """A request that fails for good and another fault, in both orders: the group decides first, and then the order of the files."""
    f = one_block
    for start, past in [(("newest",), False), *RESUMES]:
        for fault in ("unsupported-codec", "limit-exceeded", "file-gone", "bad-sync-marker"):
            for first in ([], [f(by_number(3))]):
                known = [None] * len(first)
                yield [*first, f(), f(fault=fault)], start, past, [*known, ALWAYS, None], None
                yield [*first, f(fault=fault), f()], start, past, [*known, None, ALWAYS], None


def by_hand_unusable():
    """The event with which the read would begin has a time or an offset that cannot be used, and a later file fails."""
    e, f = by_number, one_block
    for way in WAYS:
        for low in (e(4), e(4, 9000, "q")):
            for five in (Event(5, None, 5000), Event(5, "o5", None)):
                yield [f(e(4), five), f(low, e(6))], ("at_number", 5), False, [None, way], None
                yield [f(five), f(low, e(6))], ("at_number", 5), False, [None, way], None
                yield [f(e(4), five), f(e(8))], ("at_number", 5), False, [None, way], None
                for start, past in RESUMES:
                    yield [f(e(4), five), f(low, e(6))], start, past, [None, way], None
                # Two later files fail at first, and it varies which one answers then. Only the last one has a 5 that can be used.
                yield [f(e(6)), f(five), f(low, e(5, 9500, "w"))], ("at_number", 5), False, [None, way, ONCE], None
                yield [f(e(6)), f(five), f(low, e(5, 9500, "w"))], ("at_number", 5), False, [None, ONCE, way], None
            for six in (Event(6, None, 6000), Event(6, "o6", None)):
                # No file begins low, so a gap item is due before the event.
                yield [f(six), f(low, e(7))], ("at_number", 5), False, [None, way], None
                for start, past in RESUMES:
                    yield [f(six), f(low, e(7))], start, past, [None, way], None
                    yield [f(six), f(e(8))], start, past, [None, way], None
                    yield [f(Event(4, "y", 30_000)), f(six), f(low, e(7))], start, past, [None, None, way], None
                    yield [f(e(3), fault="bad-sync-marker"), f(six), f(low, e(7))], start, past, [None, None, way], None


def as_line(files, start, past_unreadable, fails, time_over):
    """A list as the file has it, or None if nothing fails in it or its stream rests on what no rule says."""
    if not any(fails):
        return None
    stream, is_open = answer(partition_reader, for_reader(files), start, past_unreadable, fails, time_over)
    if is_open:
        return None
    written = [
        {"blocks": [[as_list(event) for event in block] for block in blocks], "fault": fault}
        | ({"fails": way} if way else {})
        for (blocks, fault), way in zip(files, fails, strict=True)
    ]
    line = {"files": written, "start": written_start(start, past_unreadable)}
    if time_over is not None:
        line["time_over"] = time_over
    return json.dumps(line | stream, separators=(",", ":"))


def about_failures():
    """The numbers of the function's lines about failed requests: those that name them, and each one behind such a line."""
    text = pathlib.Path(partition_reader.__file__).read_text(encoding="utf-8").splitlines()
    named = {
        n for n, line in enumerate(text, 1) if any(word in line for word in ("storage", "FAILED", "later", "missing"))
    }
    first, behind = text.index("class Storage:") + 1, text.index("class End(Exception):") + 1
    return named | {n + 1 for n in named} | set(range(first, behind))


def way_through(lines, files, start, past_unreadable, fails, time_over):
    """The way that a read takes through the rules on failed requests."""
    ran = set()

    def trace_line(frame, happened, _):
        if happened == "line":
            ran.add(frame.f_lineno)
        return trace_line

    def trace_call(frame, *_):
        return trace_line if frame.f_code.co_filename == partition_reader.__file__ else None

    storage = partition_reader.Storage(files, fails, time_over)
    sys.settrace(trace_call)
    try:
        items, end = partition_reader.read(files, start, past_unreadable, storage)
    finally:
        sys.settrace(None)
    kinds = []
    for item in items:
        kind = item[0] if item[0] == "event" else item[1]
        if kinds[-1:] != [kind]:
            kinds.append(kind)
    return start[0], frozenset(ran & lines), tuple(kinds), end.error


def notices(module, right, *asked):
    """Whether a broken rule gives another stream."""
    try:
        return answer(module, *asked)[0] != right
    except Exception:  # a broken rule can end in any way
        return False


def drawn():
    """The drawn lists that are worth keeping, the shortest first."""
    draw, ways, lines = Draw(SEED), {}, about_failures()
    rules = [(module, Shortest(FOR_A_BROKEN_RULE)) for _, module in broken(BROKEN)]
    for place in range(DRAWN):
        files = draw_files(draw, 3 if place % 4 else 5)
        start, past_unreadable = draw_start(draw, files)
        fails = [draw.of((50, None), (15, ALWAYS), (25, ONCE), (10, TWICE), (4, THRICE)) for _ in files]
        time_over = draw.below(len(files)) if files and draw.random() < 0.25 else None
        line = as_line(files, start, past_unreadable, fails, time_over)
        if line is None:
            continue
        asked = for_reader(files), start, past_unreadable, fails, time_over
        size = sum(
            1 + bool(way) + sum(1 + len(block) for block in blocks)
            for (blocks, _), way in zip(files, fails, strict=True)
        )
        size += time_over is not None
        shortest = ways.setdefault(way_through(lines, *asked), Shortest(1))
        if shortest.takes(size):
            shortest.add(size, place, line)
        right = answer(partition_reader, *asked)[0]
        for module, noticing in rules:
            if noticing.takes(size) and notices(module, right, *asked):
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
