"""Choose the small lists in testdata/partition-lists/failed-blocks.jsonl, for requests that fail at single blocks, and write them.

Usage: python3 spikes/capture-cases/make_block_lists.py [OUT]

The streams are those that block_reader.py gives. A list stays only if all of its right readers give the same stream. Some
are written by hand, the others drawn from a fixed seed. For each rule that check_block_lists.py breaks, the script keeps the
shortest drawn lists that give another stream then, and also the shortest one for each kind of start, items and end.
"""

import json
import pathlib
import sys

import block_reader
from block_reader import READERS
from check_block_lists import LATER_WAYS, LISTS, UNSEEN, WAYS, answer, broken, is_fair
from check_partition_lists import as_list
from make_partition_lists import RESUMES, C, Draw, Event, Shortest, by_number, written_start

DRAWN = 60_000
SEED = 3
FOR_A_BROKEN_RULE = 2  # for each reader
ALWAYS, ONCE, TWICE, THRICE, FOUR_TIMES = WAYS
NUMBER = [(("at_number", 5), False)]
# An event before the checkpoint's had a later time; the checkpoint has no merge time.
OTHER_TIMES = [(("after_event", C, 9000), False), (("after_event", C, None), False)]


def by_name():
    """Lists that always stay: each is an example that somebody has worked out from the rules."""
    e = by_number
    late, one = e(4, 9000, "q"), [None]
    for start, past in RESUMES:
        # The second file ends the look at its second block, and nothing of it is needed again.
        for before in ([[e(5, 6000, "o")]], [[e(4, 16_000, "y"), e(7)]]):
            yield [(before, None, one), ([[late], [e(6)]], None, [None, ONCE])], start, past
        yield [([[e(5, 6000, "o")]], None, one), ([[late], [e(7)], [e(8)]], None, [None, ONCE, ALWAYS])], start, past
        for way in (ONCE, ALWAYS):
            yield [([[e(1), e(7)]], None, one), ([[late], [e(7)], [e(8)]], None, [None, ONCE, way])], start, past
        # A part that nobody has asked for yet fails for the first time on the way forward, or in step 4.
        yield [([[e(1, 4000)], [C, e(6)]], None, [ONCE, ONCE]), ([[e(3, 6000)]], None, [ONCE])], start, past
        yield (
            [
                ([[e(1, 3000), e(20, 3500)]], None, one),
                ([[e(2, 4500), e(3, 4600)]], None, [ONCE]),
                ([[e(4, 6000)], [C, e(6)]], None, [None, ONCE]),
                ([[e(3, 5500), e(15)]], None, one),
            ],
            start,
            past,
        )
        # The first file fails for good. The second one brings its beginning in its turn, which rules the first one out, and
        # then breaks off itself.
        for behind in LATER_WAYS:
            for last in ([], [([[e(8)]], None, one)]):
                turn = ([[e(3)], [e(2, 3000, "x")]], None, [TWICE, behind])
                yield [([[e(7, 4500)]], "limit-exceeded", [ALWAYS]), turn, *last], start, past
                yield (
                    [([[e(7, 4500)]], None, [ALWAYS]), ([[e(3)], [e(4), e(6)]], None, [TWICE, behind]), *last],
                    start,
                    past,
                )
        # Two files fail for good. The one between them rules the first one out, and the last one still counts: nobody knows whether it ends.
        for one_event in (e(3), e(7, 4500)):
            yield (
                [([[one_event]], None, [ALWAYS]), ([[e(4), e(6)]], None, [ONCE]), ([[late], []], None, [None, ALWAYS])],
                start,
                past,
            )
        # Record 0134's own example: the later file goes before the missing rest of the chosen one, and rules it out.
        for more in ([], [([[e(8)]], None, one)]):
            yield [([[e(4)], [C, e(6)]], None, [None, ONCE]), ([[e(4), e(7)]], None, [ONCE]), *more], start, past
        # The second file begins at the very time of the checkpoint's event. That still rules the first one out.
        yield [([[e(3)]], None, [ALWAYS]), ([[e(4, 5000, "q"), e(7)]], None, [TWICE])], start, past
        # A file without a block fails three times: on the way back, in step 1 and in step 4. Nobody asks for it a fourth time.
        yield [([[e(7, 4500)]], None, one), ([], "file-gone", [THRICE])], start, past
        # The fourth request is the last one, in the search for a new start. It brings the new start, or fails, and then the error names none.
        for way in (THRICE, FOUR_TIMES):
            yield [([], "file-gone", []), ([[e(7)]], None, [way])], start, past
        # Step 1 ends at the second file, which begins low and rules the first one out, although that one holds the event.
        for more in ([], [([[e(8)]], None, one)]):
            yield [([[C, e(6)]], None, [ONCE]), ([[e(3)]], None, [ONCE]), *more], start, past
        # The third failure is the last one that a search takes.
        yield [([[C, e(6)]], None, [THRICE])], start, past
        # The first look had chosen the second file, and the third one takes its place: nobody needs the second one's rest any more.
        for way in (TWICE, ONCE):
            yield (
                [
                    ([[e(5, 6000, "o")]], None, one),
                    ([[late], [e(6)]], None, [None, ALWAYS]),
                    ([[e(3, 9000), e(7)]], None, [way]),
                ],
                start,
                past,
            )
        # A number falls in the file that the first look has chosen, so that look needs nothing behind it.
        for way in LATER_WAYS:
            yield (
                [([[e(5, 6000, "o")]], None, one), ([[late, e(3, 9500, "low")], [e(8)]], None, [None, way])],
                start,
                past,
            )
        # A number falls in the block that comes in the file's own turn: the file has answered, and is read on.
        yield (
            [
                ([[e(4)], [e(4, 5000, "x")], [e(5, 6000, "o"), e(6, 7000)]], None, [ONCE, ONCE, None]),
                ([], "file-gone", [ONCE]),
            ],
            start,
            past,
        )
        # The groups of faults: a file that has changed goes before a request that failed again, and a refused one stands beside it.
        for fault in ("file-changed", "file-gone", "unsupported-codec", "limit-exceeded"):
            yield [([[e(4)], []], None, [None, ALWAYS]), ([], fault, [])], start, past
            yield [([], fault, []), ([[late], []], None, [None, ALWAYS])], start, past
        # What has come before the failing block settles the matter.
        yield [([[e(1), C, e(6)], [e(7)]], None, [None, ALWAYS])], start, past
    # The merge time goes on from the checkpoint's, or begins with the first event that comes, also behind a failure.
    for start, past in OTHER_TIMES:
        yield [([[e(6, 4500)]], None, [ONCE])], start, past
        yield [([[e(4)], [C, e(6, 5500)]], None, [None, ONCE])], start, past
    yield [([[e(3)]], None, one), ([[e(4)], [C, e(6)]], None, [ONCE, ONCE])], *NUMBER[0]
    # Two blocks that come don't give the file another turn, in step 3 and behind step 4.
    for start, past in RESUMES:
        yield (
            [([[e(7, 4500)]], None, one), ([[e(1)], [e(2)], [e(3)], [C]], None, [TWICE, None, None, ONCE])],
            start,
            past,
        )
    yield [([[e(1)], [e(2)], [e(3)], [e(5)]], None, [ONCE, None, None, ONCE])], *NUMBER[0]
    # A request of the read fails behind an event that has come out of the same file: there is no other one.
    yield [([[e(5)]], None, one), ([[e(6)], [e(7)]], None, [ONCE, ONCE])], *NUMBER[0]
    for behind in LATER_WAYS:
        yield [([[e(7, 4500)]], None, [ALWAYS]), ([[e(3)], [e(4), e(6)]], None, [ONCE, behind])], *NUMBER[0]
    # The search has used up the failure of the file that holds the new start.
    for fault in ("bad-sync-marker", "limit-exceeded"):
        yield [([[e(5)]], fault, one), ([[e(7)]], None, [ONCE])], *NUMBER[0]
    # Two files fail for good, and the first one gives the error.
    yield [([[e(4)]], None, [ALWAYS]), ([[e(6)]], None, [ALWAYS])], *NUMBER[0]
    # The file of the start breaks off behind the start for good, and a later file answers only when it is asked again.
    for behind in ([], [e(7)]):
        yield [([[e(6)], behind], None, [None, ALWAYS]), ([[e(9)]], None, [ONCE])], *NUMBER[0]


def by_hand():
    """Lists for places where a reader can go wrong: files as (blocks, fault, what each block does), start, past_unreadable."""
    e = by_number
    late, low = e(4, 9000, "q"), e(3, 9500, "low")
    other, history = ([[e(5, 6000, "o")]], None, [None]), ([[e(4, 16_000, "y"), e(7)]], None, [None])
    first = [
        other,
        history,
        ([[e(1), e(7)]], None, [None]),
        ([[e(1), e(3)]], None, [None]),
        ([[e(1)]], "bad-sync-marker", [None]),
        ([], "file-gone", []),
        ([], "file-in-archive-tier", []),
        ([[e(1)], [C, e(6)]], None, [None, None]),
    ]
    for start, past in RESUMES:
        for before in first:
            # A block comes after a failure and ends the look: nothing behind it, or a block that is not needed.
            for way in LATER_WAYS:
                for ends in (e(6), e(7), low, C):
                    yield [before, ([[late], [ends]], None, [None, way])], start, past
                    for behind in LATER_WAYS:
                        yield [before, ([[late], [ends], [e(8)]], None, [None, way, behind])], start, past
                    yield [before, ([[late, ends], [e(8)]], None, [None, way])], start, past
                # Only the end of the file fails, and what has come settles the matter, or does not.
                yield [before, ([[late, e(7)], []], None, [None, way])], start, past
                yield [before, ([[late], []], None, [None, way])], start, past
                yield [before, ([[late], []], "bad-sync-marker", [None, way])], start, past
    for start, past in RESUMES + NUMBER:
        for one in WAYS[:3]:
            for two in (None, *LATER_WAYS):
                # The beginning comes in one step, and its next part fails in another: one turn for the whole file.
                for behind in (
                    [],
                    [([[e(3, 6000)]], None, [ONCE])],
                    [([[e(3, 6000)]], None, [ALWAYS])],
                    [([[e(7)]], None, [one])],
                ):
                    yield [([[e(1, 4000)], [C, e(6)]], None, [one, two]), *behind], start, past
                    yield [([[e(1, 4000)], [e(4)], [C, e(6)]], None, [one, None, two]), *behind], start, past
                yield [([[e(6)]], None, [None]), ([[e(4)], [C]], None, [one, two])], start, past
                if one in LATER_WAYS:
                    yield [([[e(6)]], None, [None]), ([[], [e(4)], [C]], None, [None, one, two])], start, past
                yield [([], "file-gone", []), ([[e(4)], [C, e(6)]], None, [one, two])], start, past
                # Nobody has asked for the third file's second block before the second file answers.
                yield (
                    [
                        ([[e(1, 3000), e(20, 3500)]], None, [None]),
                        ([[e(2, 4500), e(3, 4600)]], None, [one]),
                        ([[e(4, 6000)], [C, e(6)]], None, [None, two]),
                        ([[e(3, 5500), e(15)]], None, [None]),
                    ],
                    start,
                    past,
                )


def by_hand_later():
    """Several later files that fail, behind the place where the search would end."""
    e = by_number
    late = e(4, 9000, "q")
    for start, past in RESUMES + NUMBER:
        for before in (
            [([[e(1)]], "bad-sync-marker", [None]), ([[e(7)]], None, [None])],
            [([], "file-in-archive-tier", []), ([[e(7)]], None, [None])],
            [([], "file-gone", []), ([[e(7)]], None, [None])],
            [([[e(1), e(7)]], None, [None])],
            [([[e(6)]], None, [None])],
        ):
            for one in WAYS[:3]:
                for behind in ([[e(4)], [C, e(6)]], [[late], [C, e(6)]], [[e(3)]], [[e(8)]], [[], [e(4)]]):
                    ways = [one] + [None] * (len(behind) - 1)
                    yield [*before, (behind, None, ways)], start, past
                    for two in WAYS[:3]:
                        yield (
                            [*before, (behind, None, ways), ([[e(4, 9500, "r")], [e(7)]], None, [two, None])],
                            start,
                            past,
                        )
                        if two in LATER_WAYS:
                            yield (
                                [*before, (behind, None, ways), ([[e(3, 9500, "r")], [C]], None, [None, two])],
                                start,
                                past,
                            )
                        yield (
                            [*before, ([[e(4, 9500, "r")], [e(7)]], None, [two, None]), (behind, None, ways)],
                            start,
                            past,
                        )
                        if len(behind) > 1 and two in LATER_WAYS:
                            yield [*before, (behind, None, [one, two] + [None] * (len(behind) - 2))], start, past


def written_file(file):
    blocks, fault, ways = file
    written = {"blocks": [[as_list(event) for event in block] for block in blocks], "fault": fault}
    if not blocks and any(ways):  # a request for a file of which nothing can be read
        return written | {"fails": ways[0]}
    return written | ({"block_fails": ways} if any(ways) else {})


class Unfair:
    """The lists on which two right readers differ: how many, and the shortest."""

    def __init__(self):
        self.count, self.shortest, self.mixed = 0, None, 0

    def add(self, files, start, past_unreadable, streams):
        self.count += 1
        line = json.dumps([written_file(file) for file in files]) + f" {start} {past_unreadable}"
        if self.shortest is None or len(line) < len(self.shortest[0]):
            self.shortest = line, streams


def as_line(files, start, past_unreadable, unfair):
    """A list as the file has it, and its stream, or None if nothing fails in it or two right readers differ."""
    if not any(any(ways) for _, _, ways in files):
        return None
    asked = (
        [(blocks or [[]], fault) for blocks, fault, _ in files],
        start,
        past_unreadable,
        [ways or [None] for *_, ways in files],
    )
    streams = [answer(block_reader, *asked, reader) for reader in READERS]
    if any(stream != streams[0] for stream in streams) or any(
        block_reader.play(*asked, *reader)[1] for reader in READERS
    ):
        unfair.add(files, start, past_unreadable, streams)
        return None
    line = {"files": [written_file(file) for file in files], "start": written_start(start, past_unreadable)}
    return json.dumps(line | streams[0], separators=(",", ":")), streams[0], asked


def draw_list(draw):
    """One to three files near event 5, with blocks of one or two events."""
    files = []
    for _ in range(draw.of((2, 1), (6, 2), (4, 3))):
        fault = draw.of(
            (72, None),
            (8, "bad-sync-marker"),
            (6, "file-gone"),
            (3, "file-changed"),
            (3, "unsupported-codec"),
            (4, "file-in-archive-tier"),
            (4, "limit-exceeded"),
        )
        blocks, number = [], draw.of((3, 1), (3, 3), (6, 4), (1, 5), (2, 6), (1, 7))
        time = 1000 * number if draw.random() < 0.6 else draw.of((2, 4500), (3, 9000), (1, 16_000))
        for _ in range(
            0
            if fault in ("file-gone", "file-changed", "unsupported-codec", "file-in-archive-tier")
            else draw.of((3, 1), (5, 2), (3, 3))
        ):
            block = []
            for _ in range(draw.of((2, 0), (12, 1), (3, 2))):
                same = number == 5 and draw.random() < 0.7
                block.append(C if same else Event(number, f"o{number}-{len(files)}", time))
                number = max(0, number + draw.of((6, 1), (2, 2), (2, -1), (1, 0)))
                time += draw.of((6, 1000), (1, 0))
            blocks.append(block)
        ways = [draw.of((12, None), (3, ALWAYS), (6, ONCE), (3, TWICE), (2, THRICE), (1, FOUR_TIMES))]
        ways += [draw.of((12, None), (3, ALWAYS), (6, ONCE)) for _ in blocks[1:]]
        files.append((blocks, fault, ways))
    start, past_unreadable = (RESUMES + NUMBER + OTHER_TIMES)[
        draw.of((4, 0), (1, 1), (2, 2), (1, 3), (3, 4), (1, 5), (1, 6))
    ]
    return files, start, past_unreadable


def notices(module, right, asked, reader):
    """Whether a broken rule gives this reader another stream."""
    try:
        return answer(module, *asked, reader) != right
    except Exception:  # a broken rule can end in any way
        return False


def main():
    out, unfair = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else LISTS, Unfair()
    rules = [
        (name, module, reader, Shortest(FOR_A_BROKEN_RULE))
        for name, module in broken()
        if name != UNSEEN
        for reader in READERS
    ]
    kinds, draw = {}, Draw(SEED)
    named = [as_line(*one, unfair) for one in by_name()]
    unfit = [n for n, one in enumerate(named, 1) if one is None or not is_fair(*one[2])]
    if unfit:
        sys.exit(f"right readers can differ on these named lists: {unfit}")

    def size(files):
        return sum(1 + sum(1 + len(block) for block in blocks) + sum(map(bool, ways)) for blocks, _, ways in files)

    for place, one in enumerate([*by_hand(), *by_hand_later(), *(draw_list(draw) for _ in range(DRAWN))]):
        made = as_line(*one, unfair)
        if made is None:
            continue
        line, right, asked = made
        fair = None
        kind = one[1][0], one[2], *sorted({item.get("gap", "event") for item in right["items"]}), right["end"]["error"]
        shortest = kinds.setdefault(kind, Shortest(1))
        # The free reader is asked only about a list that would stay: that takes long.
        if shortest.takes(size(one[0])):
            fair = is_fair(*asked)
            unfair.mixed += not fair
            if fair:
                shortest.add(size(one[0]), place, line)
        for _, module, reader, noticing in rules:
            if fair is not False and noticing.takes(size(one[0])) and notices(module, right, asked, reader):
                if fair is None:
                    fair = is_fair(*asked)
                    unfair.mixed += not fair
                if fair:
                    noticing.add(size(one[0]), place, line)
    kept = [entry for shortest in [*kinds.values(), *(noticing for *_, noticing in rules)] for entry in shortest.kept]
    lines = list(dict.fromkeys([*(line for line, *_ in named), *(line for _, _, line in sorted(kept))]))
    out.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    print(
        f"{out.name}: {len(lines)} lists; left out, since two of the {len(READERS)} right readers differ: {unfair.count}. "
        f"Of those that could have stayed, a reader that forgets here and keeps there differs on {unfair.mixed}"
    )
    if unfair.shortest:
        print("the shortest one left out:", unfair.shortest[0])
        for reader, stream in zip(READERS, unfair.shortest[1], strict=True):
            print("   ", reader, json.dumps(stream))


if __name__ == "__main__":
    main()
