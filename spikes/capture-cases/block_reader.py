"""What a files-only read gives when the bytes of single blocks fail, by records 0130 (points 8 to 11) and 0134.

partition_reader.py knows a request that brings a whole file or nothing. Here a file comes block by block. The older rules stay
there: this module tells it what is known of each file, and works out only which file is asked again, when, and how the search
ends then. It is for the starts whose search goes on without a file: at a sequence number, and at a checkpoint.

There is more than one right reader. One keeps what has come in the search. Another forgets it before the way forward and opens the
files anew, and a third one does so before each of the two looks at a checkpoint too. A fourth one doesn't even keep with which
event a file begins, so its second look opens each file that it comes to.
So it is once more when the stream begins. One asks for a block at a time, another for more. Where they give different
streams, no rule says which is right. These are examples: every_way() lets a reader forget each file, or not, at each of these
moments, and tries every mixture.
"""

import partition_reader as rules
from partition_reader import FAILED, FALLS, GONE, REFUSED, End, File

# The gap items that say that the start is missing, or may be (0134, point 3).
CLAIMS = {"start-unavailable", "files-position-missing", "position-mismatch", "file-unreadable"}
WHOLE = 1_000_000  # more blocks than any file has
# The right readers: what one does with what has come in the search, whether it keeps that for the stream, and how many blocks it
# asks for at once.
KEEPS, FORGETS, FORGETS_AT_ONCE, FORGETS_ALL = "keeps", "forgets", "forgets at once", "forgets all"
READERS = [
    (search, stream, size)
    for search in (KEEPS, FORGETS, FORGETS_AT_ONCE, FORGETS_ALL)
    for stream in (True, False)
    for size in (1, 2, WHOLE)
]


class Choices:
    """What a free reader decides, one yes or no after the other: first those given, and then always no."""

    def __init__(self, given):
        self.given, self.made = given, []

    def __call__(self):
        n = len(self.made)
        self.made.append(self.given[n] if n < len(self.given) else False)
        return self.made[-1]


class Need(Exception):
    """The search needs the next block of a file."""


class Found(Exception):
    """The search has found the event with which the stream begins."""


class Bytes:
    """What the requests get. block_fails[f][b] says what happens each time that a request gets as far as block b of file f.

    0: it fails, and the request ends there. None: it comes. The last entry holds on.
    """

    def __init__(self, block_fails):
        self.ways, self.times = block_fails, [[0] * len(ways) for ways in block_fails]

    def come(self, f, b):
        ways = self.ways[f][b] or [None]
        way = ways[min(self.times[f][b], len(ways) - 1)]
        self.times[f][b] += 1
        return way is None

    def always_come(self, f):
        """Whether every block of the file comes from now on."""
        return all(
            (ways or [None])[min(times, len(ways or [None]) - 1)] is None
            for ways, times in zip(self.ways[f], self.times[f], strict=True)
        )


class Heard:
    """The events of a file, as far as they are known. Whoever goes past them needs more of the file."""

    def __init__(self, search, f):
        self.search, self.f = search, f

    def __bool__(self):
        return bool(self.search.heard(self.f))

    def __getitem__(self, i):
        return self.search.heard(self.f)[i]

    def __iter__(self):
        return self.search.go_through(self.f)


class Search:
    """The search, and what is known of the files. It takes the place of the files and of their Storage in partition_reader."""

    def __init__(self, files, start, past_unreadable, block_fails, keeps, keeps_for_stream, size):
        self.files, self.start, self.past_unreadable = files, start, past_unreadable
        self.bytes, self.keeps_for_stream, self.size = Bytes(block_fails), keeps_for_stream, size
        self.kind = keeps  # one of the examples, or the choices of a free reader
        self.checkpoint = None if start[0] == "at_number" else start[1]
        self.number = start[1] if start[0] == "at_number" else start[1].number
        self.known = [0] * len(files)  # how many blocks have come
        self.at_hand = [0] * len(files)  # how many the reader still has, or has asked for again
        self.missed = set()  # each (file, block) that the search needed, and whose request failed
        self.broke_off = set()  # files whose last request failed
        self.behind = {}  # the block at which a request failed behind one that it had brought
        self.brought_back = {}  # such a block, once a request that began before it has brought it
        self.touched, self.waiting, self.in_turn, self.given_up = set(), set(), set(), set()
        self.from_memory = False  # whether a block counted that the reader had forgotten, and asked for in vain
        self.lacked = set()  # the files given up whose missing part the search has needed, as it stands now
        self.come_to, self.first_look, self.only_search, self.reads = -1, False, False, False
        self.start_in = None  # the file in which the stream begins
        self.worked, self.failed = set(), set()  # partition_reader looks at these: there, no request fails

    # What is known, and the requests.

    def blocks(self, f):
        return self.files[f][0]

    def heard(self, f):
        return [event for block in self.blocks(f)[: self.known[f]] for event in block]

    def whole(self, f):
        return self.known[f] == len(self.blocks(f))

    def forgets(self, f, *kinds):
        """Whether the reader forgets a file now: the kinds that do, or as a free one decides."""
        if not callable(self.kind):
            return self.kind in kinds
        # If every request for the file works from now on, and no failure is left that can still count, it makes no difference. The free reader
        # isn't asked then, or there are too many ways.
        counts = f in self.given_up or f in self.behind or (f, self.known[f]) in self.missed
        return (counts or not self.bytes.always_come(f)) and self.kind()

    def forget(self):
        """Between two looks. If a request has failed in a file's turn, there is no other one: that file stays at hand."""
        stays = self.in_turn & set(self.behind)
        for f in range(len(self.files)):
            if self.at_hand[f] and f not in stays and self.forgets(f, FORGETS, FORGETS_AT_ONCE, FORGETS_ALL):
                self.at_hand[f] = 0

    def opens_anew(self, f):
        """Between choosing a file by its first number and looking for the event in it. Only a free reader can do this.

        If the look needs the block at which a request has failed, that failure counts (0130, point 8): then nobody can undo it so.
        """
        if callable(self.kind) and not (f in self.behind and self.holds(f, asks=False) is None) and self.forgets(f):
            self.at_hand[f] = 0

    def ask(self, f):
        """One request, from the first block that is not at hand. Whether that block came."""
        first = self.at_hand[f]
        self.touched.add(f)
        # 0130, point 8: the search needed what that request asked for. So its failure counts as soon as the next block is needed.
        if self.behind.get(f) == first:
            del self.behind[f]
            self.missed.add((f, first))
            return False
        self.broke_off.discard(f)
        for b in range(first, min(first + self.size, len(self.blocks(f)))):
            if not self.bytes.come(f, b):
                self.broke_off.add(f)
                if b > first:
                    self.behind[f] = b
                    return True
                self.missed.add((f, b))
                return False
            if self.behind.get(f) == b:
                del self.behind[f]
                self.brought_back[f] = b
            self.at_hand[f] = b + 1
            self.known[f] = max(self.known[f], b + 1)
        return True

    def ask_for_more(self, f):
        """Ask until a block has come that had not come before. Whether one did."""
        known = self.known[f]
        while self.known[f] == known:
            if not self.ask(f):
                return False
        return True

    def ask_for_beginning(self, f):
        """Ask until the file's first event has come, or all of the file. Whether that worked."""
        self.touched.add(f)
        while not self.heard(f) and not self.whole(f):
            if not self.ask(f):
                return False
        return True

    def asks_for_beginning_anew(self, f):
        """The same for a reader that has forgotten the file, as far as it had come."""
        self.at_hand[f] = 0
        first = next((b for b, block in enumerate(self.blocks(f)) if block), len(self.blocks(f)) - 1)
        while self.at_hand[f] <= first:
            if not self.ask(f):
                return False
        return True

    # What partition_reader sees in place of the files and of their Storage.

    def __len__(self):
        return len(self.files)

    def __getitem__(self, f):
        if not self.reads:
            # Whoever has forgotten the file does not know its end either.
            ended = self.whole(f) and (self.kind == KEEPS or self.at_hand[f] == len(self.blocks(f)))
            return File(Heard(self, f), self.files[f][1] if ended else FAILED)
        if self.start_in is None:
            self.start_in = f
        # 0134, point 6: a request that was sent for the search does not end the stream. What is missing is asked for once
        # more, also in the file of the start. One that is sent for the stream ends it as soon as a byte is missing.
        self.broke_off.discard(f)
        self.behind.pop(f, None)
        while self.at_hand[f] < len(self.blocks(f)):
            if f in self.broke_off or not self.ask(f):
                return File([event for block in self.blocks(f)[: self.at_hand[f]] for event in block], FAILED)
        return File([event for block in self.blocks(f) for event in block], self.files[f][1])

    def fails_at(self, _):
        return False

    def comes_back(self, _):
        """No time that is over in these lists, so it makes no difference here."""

    @property
    def searches(self):
        return not self.reads

    @searches.setter
    def searches(self, searches):
        if searches:
            return
        if self.only_search:
            raise Found
        if not self.reads:
            for f in range(len(self.files)):
                if self.at_hand[f] and (self.forgets(f) if callable(self.kind) else not self.keeps_for_stream):
                    self.at_hand[f] = 0
        self.reads = True

    def go_through(self, f):
        first_look, self.first_look = self.first_look, False
        if not first_look:
            self.come_to = max(self.come_to, f)
        # What the first look has shown is known, and so is the part of a file that is given up.
        known = self.known[f] if first_look or f in self.given_up or f not in self.touched else self.at_hand[f]
        for b, block in enumerate(self.blocks(f)[:known]):
            if f in self.given_up and not first_look and b >= self.at_hand[f]:
                self.from_memory = True
            yield from block
        if f in self.given_up and known < len(self.blocks(f)):
            self.lacked.add(f)
        if known == len(self.blocks(f)) or f in self.given_up or f not in self.touched:
            return
        if first_look and f in self.waiting:
            return
        raise Need(f)

    # The first look, and the steps of 0134, point 2.

    def begins_low(self, f):
        heard = self.heard(f)
        return bool(heard) and heard[0].number <= self.number

    def rules_out(self, f):
        """Whether what the file begins with rules out every earlier file."""
        if not self.begins_low(f):
            return False
        time = self.heard(f)[0].time
        return self.checkpoint is None or time is None or time <= self.checkpoint.time

    def holds(self, f, asks=True):
        """Whether the file holds the checkpoint's event, reached by rising numbers. None: a block that is needed has failed.

        Without asks, None: the blocks at hand don't tell.
        """
        before = None
        for b, block in enumerate(self.blocks(f)):
            while self.at_hand[f] <= b:
                if not (asks and self.ask(f)):
                    return None
            for event in block:
                if before is not None and event.number <= before:
                    return False
                if event == self.checkpoint:
                    return True
                if event.number >= self.number:
                    return False
                before = event.number
        return False

    def look_back(self):
        """The first look and, at a checkpoint, steps 1 and 2. Whether it has found the checkpoint's event."""
        place, failed = None, set()
        for f in reversed(range(len(self.files))):
            if not self.ask_for_beginning(f):
                failed.add(f)
            elif self.begins_low(f):
                place = f
                break
        if self.checkpoint is not None:
            if place is not None:
                self.opens_anew(place)
                holds = self.holds(place)
                if holds:
                    return True
                if holds is None:
                    failed.add(place)
            asked = set()
            for f in sorted(failed, reverse=True):  # step 1
                asked.add(f)
                if self.at_hand[f] and self.forgets(f, FORGETS, FORGETS_AT_ONCE, FORGETS_ALL):
                    self.at_hand[f] = 0
                if self.ask_for_beginning(f) and self.begins_low(f):
                    place = f
                    self.opens_anew(f)
                    if self.holds(f):
                        return True
                    break
            if place is None:
                place = -1
            # Whoever has forgotten what lies behind the chosen file begins the second look at the last file again. Those files begin too
            # high or have no event, and whether one that has answered does so again makes the only difference.
            for f in reversed(range(place + 1, len(self.files))):
                known = self.heard(f) or self.whole(f)
                if known and self.forgets(f, FORGETS_ALL) and not self.asks_for_beginning_anew(f):
                    self.from_memory = True
                    failed.add(f)
            f = place
            while f >= 0:
                known = self.heard(f) or self.whole(f)
                if known and self.forgets(f, FORGETS_ALL) and not self.asks_for_beginning_anew(f):
                    # It goes on without what it knew. What follows depends on what a reader remembers.
                    self.from_memory = True
                    failed.add(f)
                    f -= 1
                    continue
                if self.rules_out(f):
                    break
                # Step 2, for one that failed in the first look. Another one is asked for the first time here.
                left_out = f in asked
                if known and not left_out and self.forgets(f, FORGETS_AT_ONCE):
                    self.at_hand[f] = 0
                    if not self.ask(f):
                        self.from_memory = True
                        failed.add(f)
                if not known and not left_out and self.at_hand[f] and self.forgets(f, FORGETS_AT_ONCE, FORGETS_ALL):
                    self.at_hand[f] = 0  # blocks without an event
                if not left_out and not self.ask_for_beginning(f):
                    failed.add(f)
                if self.rules_out(f):
                    break
                f -= 1
        # Step 3 goes by what is missing now: whether a request for that has failed.
        self.waiting = {f for f in failed if (f, self.known[f]) in self.missed}
        return False

    def looks_back_anew(self):
        """After an answer in step 4, the search is worked out anew. A free reader can open each file for that that it has forgotten."""
        if not callable(self.kind):
            return
        for f in reversed(range(len(self.files))):
            if (self.heard(f) or self.whole(f)) and not self.at_hand[f] and f not in self.given_up and self.forgets(f):
                if not self.asks_for_beginning_anew(f):
                    self.from_memory = True
                if f not in self.in_turn & set(self.behind) and self.forgets(f):
                    self.at_hand[f] = 0
            if self.rules_out(f):
                break

    def how_it_ends(self):
        """How the search would end by the older rules: need, start, gap, fault or nothing, and the file or the error."""
        self.come_to, self.lacked = -1, set()
        self.first_look = self.checkpoint is not None and any(self.begins_low(f) for f in range(len(self.files)))
        items, error = [], None
        found = False
        self.only_search = True
        try:
            rules.begin(self, self.start, self.past_unreadable, items, self)
        except Found:
            found = True
        except Need as need:
            return "need", need.args[0]
        except End as end:
            error = end.error
        finally:
            self.only_search = False
        if any(item[0] == "gap" and item[1] in CLAIMS for item in items):
            return "gap", next(item[1] for item in items if item[0] == "gap" and item[1] in CLAIMS)
        if found:
            return "start", None
        return ("fault", error) if error else ("nothing", None)

    def run(self):
        """The search to its end. The file whose failed request ends it, or None if the older rules say how it ends."""
        if self.look_back():
            return None
        self.forget()
        self.brought_back.clear()
        while True:
            how, what = self.how_it_ends()
            if how == "need":  # step 3
                f = what
                if self.brought_back.get(f, WHOLE) < self.at_hand[f]:
                    # The search has needed that block. The request that brought it can count as the file's turn, or not: the reader
                    # may have forgotten that the block had failed.
                    del self.brought_back[f]
                    if self.forgets(f):
                        self.in_turn.add(f)
                if f in self.waiting and self.at_hand[f] == self.known[f]:
                    self.waiting.discard(f)
                    self.in_turn.add(f)
                if not self.ask(f):
                    if f in self.in_turn:
                        self.given_up.add(f)
                    self.in_turn.add(f)
                continue
            if how in ("start", "nothing"):
                self.start_in = None
                return None
            self.start_in = None if how == "gap" else -1  # behind a fault, the reader looks only for a new start
            begins_low = [f for f in range(len(self.files)) if self.begins_low(f)]
            looked_in = begins_low[-1] if begins_low and self.checkpoint is not None else None
            waiting = [f for f in sorted(self.waiting) if not self.whole(f)]
            later = [f for f in waiting if f > self.come_to and (not self.heard(f) or f == looked_in)]
            if later:  # step 4
                f = later[0]
                self.waiting.discard(f)
                self.in_turn.add(f)
                if self.ask_for_more(f) if self.heard(f) else self.ask_for_beginning(f):
                    self.forget()
                    self.looks_back_anew()
                else:
                    self.given_up.add(f)
                continue
            place = max((f for f in begins_low if self.rules_out(f)), default=-1)
            again = [f for f in sorted(self.given_up) if f >= place and (f in self.lacked or not self.heard(f))]
            if again and (how == "gap" or (self.checkpoint is not None and what not in GONE | REFUSED | {FALLS})):
                return again[0]
            return None


def read(files, start, past_unreadable, block_fails, keeps=KEEPS, keeps_for_stream=True, size=1):
    """The items of the stream and its end, as partition_reader.read gives them, for one of the right readers."""
    return play(files, start, past_unreadable, block_fails, keeps, keeps_for_stream, size)[0]


def every_way(files, start, past_unreadable, block_fails, size):
    """What play gives for each mixture of a free reader's choices."""
    given = []
    while given is not None:
        choices = Choices(given)
        yield play(files, start, past_unreadable, block_fails, choices, True, size)
        made = choices.made
        while made and made[-1]:
            made.pop()
        given = [*made[:-1], True] if made else None


def play(files, start, past_unreadable, block_fails, keeps, keeps_for_stream, size):
    """What read gives, and whether it rests on a block that this reader had forgotten and asked for in vain. The rules leave open what
    comes then: another reader ends with the error (0134, point 5). It stays so if a later answer rules that file out, although nothing
    rests on it then: some lists are left out for that without need.

    A file is (blocks, fault), and block_fails has an entry for each block of each file.
    """
    search = Search(files, start, past_unreadable, block_fails, keeps, keeps_for_stream, size)
    failed = search.run()
    if failed is not None:
        return ([], End(FAILED, file=failed, new_start=None, last_given=None)), search.from_memory
    # The same way once more, now with the stream behind it.
    search.first_look = search.checkpoint is not None and any(search.begins_low(f) for f in range(len(files)))
    return rules.read(search, start, past_unreadable, search), search.from_memory
