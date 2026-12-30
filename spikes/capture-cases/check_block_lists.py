"""Check testdata/partition-lists/failed-blocks.jsonl, the small lists for requests that fail at single blocks.

Usage: python3 spikes/capture-cases/check_block_lists.py [--break] [LISTS]

Each of the right readers of block_reader.py has to give what each list says. With --break, it also breaks the rules of
block_reader.py in one place after the other, and says how many lists notice each. UNNOTICED names those that a kind of reader can break unseen.
"""

import json
import pathlib
import sys
import types

import block_reader
import check_partition_lists as plain
from block_reader import READERS
from check_partition_lists import MOST_FILES

LISTS = plain.LISTS.with_name("failed-blocks.jsonl")
# What the requests do that are for a file without a block, or that get as far as a file's first block: each fails, or the first ones do.
WAYS = ([0], [0, None], [0, 0, None], [0, 0, 0, None], [0, 0, 0, 0, None])
# The same for a later block. If one failed twice, it could matter who has forgotten the blocks before it and asks for them again. And what
# has come once comes each time, for the same reason: the records don't say what a reader remembers.
LATER_WAYS = WAYS[:2]
MOST_BLOCKS = 5  # in a file

STEP_1 = "            for f in sorted(failed, reverse=True):  # step 1\n"
LATER = "later = [f for f in waiting if f > self.come_to and (not self.heard(f) or f == looked_in)]"
STILL_WAITS = "self.waiting = {f for f in failed if (f, self.known[f]) in self.missed}"
TURN = "                    if f in self.in_turn:\n                        self.given_up.add(f)\n                    self.in_turn.add(f)\n"
ASKED_LATER = "if self.ask_for_more(f) if self.heard(f) else self.ask_for_beginning(f):"
# No list can show this one. A request fails behind the start only if it asked for more than one block. A reader that asks for one at a
# time meets that failure in the read itself, which ends there. So the readers differ on every list that would show it.
UNSEEN = "an old failure in the file of the start ends the stream, behind what came before it"
AFTER_A_BLOCK = "a request of the read, or for a new start, is sent once more: a block of it had come"
PREFIX = "a request that fails brings nothing, not even the blocks before the one that fails"
# For which of the readers no list notices a rule. Every other rule is noticed for all of them.
# This one opens a file once more for the way forward and asks for all of it. By then, a later block has failed once already and comes now.
WHOLE_ANEW = lambda search, stream, size: search != "keeps" and size > 2  # noqa: E731
UNNOTICED = {
    UNSEEN: lambda search, stream, size: True,
    AFTER_A_BLOCK: lambda search, stream, size: size == 1,
    PREFIX: lambda search, stream, size: size == 1,
    "a failure behind the block that was needed does not count": lambda search, stream, size: size == 1,
    "a file that has shown enough still waits: for its rest": WHOLE_ANEW,
    "a file that has shown enough still waits: from its beginning": WHOLE_ANEW,
    "a part that nobody asked for gets no second request, if the file had failed at its beginning": WHOLE_ANEW,
    "step 3: a failure on the way forward is final": WHOLE_ANEW,
    "an old failure in the file of the start hides what came before it": lambda search, stream, size: (
        size == 1 or (stream and not (search == "forgets all" and size > 2))
    ),
}
# Each rule that --break takes out or turns round: its name, the text in block_reader.py, and what stands there instead.
BROKEN = [
    (
        "the first look ends at the first failure",
        "                failed.add(f)\n            elif self.begins_low(f):",
        "                failed.add(f)\n                break\n            elif self.begins_low(f):",
    ),
    (
        "step 1 comes after the missing rest of the chosen file",
        STEP_1,
        STEP_1.replace("sorted(failed, reverse=True)", "sorted(failed, key=lambda f: (f != place, -f))"),
    ),
    (
        "behind a number that has fallen, the first look still needs the rest",
        "                if before is not None and event.number <= before:\n                    return False\n",
        "                if before is not None and event.number <= before:\n                    while self.at_hand[f] < len(self.blocks(f)):\n"
        "                        if not self.ask(f):\n                            return None\n                    return False\n",
    ),
    ("step 1 is left out", STEP_1, "            for f in ():\n"),
    ("step 1 goes forward", STEP_1, STEP_1.replace(", reverse=True", "")),
    (
        "step 1 is a file's turn",
        "                asked.add(f)\n",
        "                asked.add(f)\n                self.in_turn.add(f)\n",
    ),
    (
        "step 1 goes on behind a file that begins low",
        "                    if self.holds(f):\n                        return True\n                    break\n",
        # The event that it finds there is the start. The stream still has the later files as they are.
        "                    if self.holds(f):\n                        self.hidden = asked - {f}\n                        return True\n",
    ),
    ("step 2 is left out", "left_out = f in asked\n", "left_out = f in asked or f in failed\n"),
    (
        PREFIX,
        "                self.broke_off.add(f)\n                if b > first:\n                    self.behind[f] = b\n                    return True\n",
        "                self.broke_off.add(f)\n                self.at_hand[f], self.known[f] = first, known\n"
        "                self.missed.add((f, first))\n                return False\n",
    ),
    (
        "a failure takes away all that the file has brought",
        "                self.broke_off.add(f)\n                if b > first:\n                    self.behind[f] = b\n                    return True\n",
        "                self.broke_off.add(f)\n                self.at_hand[f] = self.known[f] = 0\n                self.behind.pop(f, None)\n                self.missed.add((f, 0))\n                return False\n",
    ),
    ("a failure behind the block that was needed does not count", "                    self.behind[f] = b\n", ""),
    (
        "a file that has shown enough still waits: for its rest",
        STILL_WAITS,
        "self.waiting = {f for f in failed if not self.whole(f)}",
    ),
    (
        "a file that has shown enough still waits: from its beginning",
        STILL_WAITS,
        "self.waiting = {f for f in failed if self.known[f] or (f, 0) in self.missed}",
    ),
    (
        "a part that nobody asked for gets no second request, if the file had failed at its beginning",
        "                    if f in self.in_turn:\n",
        "                    if f in self.in_turn or f in self.once_failed:\n",
    ),
    ("step 3: a failure on the way forward is final", TURN, "                    self.given_up.add(f)\n"),
    (
        "step 3: a failure on the way back is final",
        "                    self.waiting.discard(f)\n                    self.in_turn.add(f)\n                if not self.ask(f):\n",
        "                    self.waiting.discard(f)\n                    self.given_up.add(f)\n                    continue\n                if not self.ask(f):\n",
    ),
    (
        "a file has two turns",
        TURN,
        TURN.replace(
            "                        self.given_up.add(f)\n",
            "                        (self.given_up if f in self.turns else self.turns).add(f)\n",
        ),
    ),
    (
        "a file has another turn behind step 4",
        "                else:\n                    self.given_up.add(f)\n                continue\n",
        "                else:\n                    (self.given_up if f in self.turns else self.waiting).add(f)\n                    self.turns.add(f)\n                continue\n",
    ),
    (
        "a request of the read, or for a new start, is sent once more: none of it had come",
        "or not self.ask(f):\n                return File(",
        "or not (self.ask(f) or self.ask(f)):\n                return File(",
    ),
    (
        AFTER_A_BLOCK,
        "            if f in self.broke_off or not self.ask(f):\n",
        "            if f in self.broke_off:\n                self.broke_off.discard(f)\n                self.behind.pop(f, None)\n            if not self.ask(f):\n",
    ),
    (
        "step 3: a turn for each block",
        TURN,
        "                    block = f, self.at_hand[f]\n                    if block in self.turns | self.failed_before:\n                        self.given_up.add(f)\n                    self.turns.add(block)\n                    self.in_turn.add(f)\n",
    ),
    ("step 4 is left out", LATER, "later = []"),
    ("step 4 only for a file that has brought no event", LATER, LATER.replace(" or f == looked_in", "")),
    ("step 4 backwards", "                f = later[0]\n", "                f = later[-1]\n"),
    (
        "step 4 is no turn",
        "                self.in_turn.add(f)\n                if self.ask",
        "                if self.ask",
    ),
    (
        "step 4 ends with the first file that answers",
        "                    self.forget()\n                    self.looks_back_anew()\n                else:",
        "                    return None\n                else:",
    ),
    (
        "what a file brings in step 4 changes nothing",
        "                    self.forget()\n                    self.looks_back_anew()\n                else:",
        "                    self.known[f] = self.at_hand[f] = 0\n                    self.forget()\n                else:",
    ),
    (
        "a file that failed again counts though the search no longer needs its rest",
        " and (f in self.lacked or not self.heard(f))]",
        "]",
    ),
    (
        "a later failure is lost once the first failed file is ruled out",
        "again = [f for f in sorted(self.given_up) if",
        "again = [f for f in sorted(self.given_up)[:1] if",
    ),
    (
        UNSEEN,
        "        self.broke_off.discard(f)\n        self.behind.pop(f, None)\n        while self.at_hand[f] < len(self.blocks(f)):\n",
        "        ends = self.known[f] if f == self.start_in and f in self.broke_off else None\n        self.broke_off.discard(f)\n        self.behind.pop(f, None)\n"
        "        while self.at_hand[f] < len(self.blocks(f)):\n            if self.at_hand[f] == ends:\n"
        "                return File([event for block in self.blocks(f)[: self.at_hand[f]] for event in block], FAILED)\n",
    ),
    (
        "an old failure in the file of the start hides what came before it",
        "        self.broke_off.discard(f)\n        self.behind.pop(f, None)\n",
        "        if f != self.start_in:\n            self.broke_off.discard(f)\n            self.behind.pop(f, None)\n",
    ),
    ("the last failed file gives the error", "return again[0]", "return again[-1]"),
    (
        "the last failed file gives the error of a fault at a number",
        '            if again and (how == "gap" or ',
        '            if again and how == "fault" and self.checkpoint is None:\n                return again[-1]\n            if again and (how == "gap" or ',
    ),
    *(
        (
            f"{gap} in spite of a failure",
            'if again and (how == "gap" or ',
            f'if again and what != "{gap}" and (how == "gap" or ',
        )
        for gap in ("start-unavailable", "files-position-missing", "position-mismatch", "file-unreadable")
    ),
    ("a failure does not go before damage", "and what not in GONE | REFUSED | {FALLS}", "and False"),
    (
        "after a failure of a block that was needed, the merge time begins with the checkpoint's own event",
        "    return rules.read(search, start, past_unreadable, search), search.from_memory\n",
        '    if search.missed and start[0] == "after_event":\n        start = (*start[:2], start[1].time)\n'
        "    return rules.read(search, start, past_unreadable, search), search.from_memory\n",
    ),
    (
        "a failed file gives the error though a later one begins at the very time of the checkpoint's event",
        "time is None or time <= self.checkpoint.time",
        "time is None or time < self.checkpoint.time",
    ),
    ("a file that is ruled out gives the error", "if f >= place and (", "if ("),
]


def broken():
    """block_reader with each of these rules broken."""
    source = pathlib.Path(block_reader.__file__).read_text(encoding="utf-8")
    for name, rule, instead in BROKEN:
        if source.count(rule) != 1:
            sys.exit(f"{name}: its text is not once in block_reader.py")
        text = source.replace(rule, instead)
        if "still needs the rest" in name:
            known = "        known = self.known[f] if first_look or"
            text = text.replace(
                known, "        if first_look and f in self.given_up:\n            self.lacked.add(f)\n" + known
            )
        if "from its beginning" in name:
            text = text.replace(
                ASKED_LATER,
                "self.at_hand[f] = 0\n                if all(self.ask(f) for _ in range(max(1, self.known[f]))) and self.ask_for_beginning(f):",
            )
        if "step 1 is a file's turn" in name:
            text = text.replace(
                STILL_WAITS,
                STILL_WAITS
                + "\n        self.given_up |= {f for f in self.in_turn if (f, self.known[f]) in self.missed}\n        self.waiting -= self.given_up",
            )
        if "step 1 goes on behind" in name:
            ended = "            # Whoever has forgotten the file does not know its end either.\n"
            text = text.replace(
                ended, "            if f in self.hidden:\n                return File([], None)\n" + ended
            )
            text = text.replace(
                "        self.start_in = None  #", "        self.hidden = set()\n        self.start_in = None  #"
            )
        if name == PREFIX:
            text = text.replace(
                "        first = self.at_hand[f]\n", "        first, known = self.at_hand[f], self.known[f]\n"
            )
        if "once_failed" in instead:
            text = text.replace(
                "                failed.add(f)\n            elif",
                "                failed.add(f)\n                self.once_failed.add(f)\n            elif",
            )
            text = text.replace(
                "        self.start_in = None  #", "        self.once_failed = set()\n        self.start_in = None  #"
            )
        text = text.replace(
            "        self.waiting = {f for f in failed",
            "        self.failed_before = set(self.missed)\n        self.waiting = {f for f in failed",
        )
        text = text.replace(
            "        self.start_in = None  #", "        self.turns = set()\n        self.start_in = None  #"
        )
        module = types.ModuleType("broken_block_reader")
        exec(compile(text, name, "exec"), module.__dict__)
        yield name, module


def question(line):
    """What a list asks: the files as their blocks and fault, the start, the program's choice, and what the requests do."""
    _, start, past_unreadable = plain.question(line)
    files, ways = [], []
    for file in line["files"]:
        blocks = [[plain.from_list(event) for event in block] for block in file["blocks"]]
        way = file.get("block_fails") or [file.get("fails")] + [None] * (len(blocks) - 1)
        # A request for a file without a block fails or works too.
        files.append((blocks or [[]], file["fault"]))
        ways.append(way)
    return files, start, past_unreadable, ways


def answer(module, files, start, past_unreadable, ways, reader=READERS[0]):
    """What a list says of its stream, by one of the readers."""
    asked = [0]

    class Bytes(module.Bytes):
        def come(self, f, b):
            asked[0] += 1
            # A broken rule can go round in a circle.
            if asked[0] > 300:
                raise RuntimeError("it asks without an end")
            return super().come(f, b)

    was, module.Bytes = module.Bytes, Bytes
    try:
        return plain.answer(
            lambda *_: module.read(files, start, past_unreadable, ways, *reader), files, start, past_unreadable
        )
    finally:
        module.Bytes = was


def is_fair(files, start, past_unreadable, ways):
    """Whether every mixture of what a reader can forget gives the same stream, for each size of a request."""
    first = None
    for size in dict.fromkeys(size for _, _, size in READERS):
        for (items, end), remembered in block_reader.every_way(files, start, past_unreadable, ways, size):
            one = repr((items, end.error, end.facts))
            first = first or one
            if remembered or one != first:
                return False
    return True


def form_fault(line, raw):
    """What is wrong with the form of a list, or None."""
    if [*line] != ["files", "start", "items", "end"] or raw != json.dumps(line, separators=(",", ":")):
        return "it is not written as the script writes it"
    if not isinstance(line["files"], list) or len(line["files"]) > MOST_FILES:
        return "its files are no list, or too many"
    if [*line["start"]][:1] not in (["at_number"], ["after_event"], ["at_event"]):
        return "its start is none whose search goes on without a file"
    failing = 0
    for file in line["files"]:
        if len(file["blocks"]) > MOST_BLOCKS:
            return "a file has too many blocks"
        more = [key for key in file if key not in ("blocks", "fault")]
        if [*file] != ["blocks", "fault", *more] or more not in ([], ["fails"], ["block_fails"]):
            return "a file has keys that the README does not name"
        ways = file.get("block_fails", [file.get("fails")])
        if "block_fails" in file and len(ways) != len(file["blocks"]):
            return "a file does not have an entry for each block"
        if more and ("block_fails" in file) != bool(file["blocks"]):
            return "a file with blocks has fails, or one without has block_fails"
        fitting = all(
            way is None or json.dumps(way) in map(json.dumps, LATER_WAYS if b else WAYS) for b, way in enumerate(ways)
        )
        if not fitting or (more and not any(ways)):
            return "its requests fail in a way that the README does not name"
        failing += any(ways)
    if not failing:
        return "no request fails"
    files = [{"blocks": file["blocks"], "fault": file["fault"]} for file in line["files"]]
    rest = line | {"files": files}
    return plain.form_fault(rest, json.dumps(rest, separators=(",", ":")))


def agrees(module, line, reader=READERS[0]):
    # As text, since Python takes true for 1.
    given = answer(module, *question(line), reader)
    return json.dumps(given) == json.dumps({"items": line["items"], "end": line["end"]})


def notices(module, line, reader):
    """Whether a broken rule gives this reader another stream. One that crashes, or asks without an end, notices nothing."""
    try:
        return not agrees(module, line, reader)
    except Exception:  # a broken rule can end in any way
        return False


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--break"]
    path = pathlib.Path(arguments[0]) if arguments else LISTS
    raw, faults = plain.read_lines(path)
    lines = [json.loads(line) for line in raw]
    for number, line in enumerate(lines, 1):
        if fault := form_fault(line, raw[number - 1]):
            faults.append(f"line {number}: {fault}")
        for reader in READERS:
            if fault:
                continue
            if not agrees(block_reader, line, reader):
                faults.append(f"line {number}: the reader {reader} gives another stream")
            files, start, past_unreadable, ways = question(line)
            if block_reader.play(files, start, past_unreadable, ways, *reader)[1]:
                faults.append(f"line {number}: for the reader {reader}, it depends on what is remembered")
        if not fault and not is_fair(*question(line)):
            faults.append(f"line {number}: a reader that forgets here and keeps there gives another stream")
    print(*faults[:20], sep="\n", end="\n" if faults else "")
    print(f"{path.name}: {len(lines)} lists, {len(READERS)} readers, {len(faults)} faults")
    if "--break" in sys.argv and not faults:
        for name, module in broken():
            noticed = [sum(notices(module, line, reader) for line in lines) for reader in READERS]
            print(*(f"{count:>4}" for count in noticed), f" {name}")
            silent = UNNOTICED.get(name, lambda *_: False)
            if wrong := [
                reader for reader, count in zip(READERS, noticed, strict=True) if bool(count) == silent(*reader)
            ]:
                print(f"      otherwise than UNNOTICED says for {wrong}")
                faults.append(name)
        print(
            f"{len(BROKEN)} broken rules, for each reader (it keeps what has come in the search, and for the stream; blocks in a request): {READERS}"
        )
    return 1 if faults else 0


if __name__ == "__main__":
    sys.exit(main())
