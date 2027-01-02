"""What a files-only read of one partition gives, by ITEM-16 to ITEM-19, ITEM-21 and ITEM-22 of spec/stream-items.md.

It was written from the specification alone, to be read beside it. It looks at the whole list of files at once, so it is no
model for a library. It is for a read with an end ("caught-up") that asks the hub nothing: where a reader would wait, the
stream ends.

A request for a file can fail (Storage). Nothing else here takes time or does I/O.

Not here: a right that storage refuses, a real folder in the listing, a file that changes while it is
read, a start after the greatest number, which is refused before any file is looked at, and the checkpoint that a stream has
before its first event.
"""

from typing import NamedTuple


class Event(NamedTuple):
    number: int
    offset: str | None  # None if it cannot be used
    time: int | None  # whole milliseconds since 1970, None if it cannot be used


class File(NamedTuple):
    events: list  # those of the whole blocks before the first fault, in the order stored
    fault: str | None  # the name of that fault


# ITEM-19, "At these two starts, some faults": the three groups. Every other name of CAP-33 is damage, and with the archive
# tier that is the third.
GONE = {"file-changed", "file-gone"}
REFUSED = {"unexpected-schema", "unsupported-codec", "limit-exceeded", "file-length-unknown", "file-refused"}
FALLS = "sequence-number-not-rising"
# ITEM-18, "Another history", in milliseconds.
ANOTHER_HISTORY = 10_000


FAILED = "request-failed"


class Storage:
    """What the requests for the files do. A failure is one that another try could have helped (ITEM-24).

    fails[f] says what each request for file f does, one after the other: 0, it fails before any block, or None, it works.
    The last entry holds on, and None in the place of the list means that every request works. time_over is the file at which
    the search's shared time is over, once the search asks for it after its first failure, or None.
    """

    def __init__(self, files, fails=None, time_over=None):
        self.fails = fails or [None] * len(files)
        self.time_over = time_over
        self.had = [0] * len(files)
        self.first_failed = None
        self.worked = set()
        self.searches = False
        self.failed = set()  # files whose request failed on the way back, and that no later request has settled
        # The result rests on what no rule says: whether a reader asks again for a file that it has had already.
        self.is_open = False

    def fails_at(self, f):
        """Ask for file f. Whether the request fails. It ends the stream if the search's time is over."""
        if self.searches and self.first_failed is not None and self.time_over == f:
            self.is_open = self.is_open or f in self.worked
            raise End(FAILED, file=self.first_failed)
        ways = self.fails[f] or [None]
        if ways[min(self.had[f], len(ways) - 1)] is None:
            self.worked.add(f)
            self.failed.discard(f)
            return False
        self.had[f] += 1
        self.failed.discard(f)
        if self.searches and self.first_failed is None:
            self.first_failed = f
        return True

    def comes_back(self, files):
        """The search comes back to these files. One that remembers them does not ask again, and another one can meet the end of the time."""
        if self.first_failed is not None and self.time_over in self.worked and self.time_over in files:
            self.is_open = True


class End(Exception):
    """The end of the stream: with an error, or None. The facts are those that the error has to give."""

    def __init__(self, error=None, **facts):
        self.error, self.facts = error, facts


def read(files, start, past_unreadable=False, storage=None):
    """The items of the stream, and its end.

    start: ("earliest",) ("newest",) ("at_number", number) ("at_time", time) ("at_offset", offset, number or None)
    ("after_offset", offset, number or None) ("after_event", event, merge time or None) ("at_event", event)
    """
    items, storage = [], storage or Storage(files)
    try:
        begin(files, start, past_unreadable, items, storage)
        raise End()
    except End as end:
        storage.searches = False
        given = [item[1].number for item in items if item[0] == "event"]
        if "file" in end.facts:
            end.facts["new_start"] = new_start(files, end, given[-1] if given else None, storage)
        if end.error:
            end.facts["last_given"] = given[-1] if given else None
        return items, end


def begin(files, start, past_unreadable, items, storage):
    kind = start[0]
    # The other starts have no search that can go on without a file.
    storage.searches = kind in ("newest", "at_number", "after_event", "at_event")
    if kind == "earliest":  # "A files-only read"
        deliver(files, items, storage, 0, 0)
    elif kind == "newest":
        newest(files, items, storage)
    elif kind == "at_number":
        at_number(files, items, storage, start[1])
    elif kind == "at_time":
        at_time(files, items, storage, start[1])
    elif kind in ("at_offset", "after_offset"):
        at_offset(files, items, storage, kind == "after_offset", start[1], start[2])
    else:
        merge_time = start[2] if kind == "after_event" else None
        resume(files, items, storage, start[1], kind == "at_event", merge_time, past_unreadable)


def bound(event):
    """ITEM-16: a bound needs a time that can be used."""
    return None if event is None or event.time is None else (event.number, event.time)


def gap(items, reason, last, following, requested=None):
    items.append(("gap", reason, bound(last), bound(following), requested))


def fault_of(event, before):
    """CAP-3, EVENT-4, EVENT-5: what is wrong with an event that is due. The number comes first, then the time, then the offset."""
    if before is not None and event.number <= before.number:
        return FALLS
    if event.time is None:
        return "enqueued-time-unusable"
    return "offset-unusable" if event.offset is None else None


def begins_again(event, before):
    """ITEM-22, "Where the numbers begin again": may the first event of a file, whose number falls, be the new start itself?"""
    usable = event.offset is not None and event.time is not None and before.time is not None
    return usable and event.time > before.time


def deliver(files, items, storage, first_file, first_event, last=None, before=None, merge_time=None):
    """From the first event that is due to the end.

    last is the last known event, for a gap item. before is the event that the next one is compared with, or None if there
    is none yet: a gap item right before the first event is the caller's.
    """
    storage.searches = False
    for f in range(first_file, len(files)):
        if storage.fails_at(f):
            raise End(FAILED, file=f)
        events, fault = files[f]
        for i in range(first_event if f == first_file else 0, len(events)):
            event = events[i]
            wrong = fault_of(event, before)
            # ITEM-18, "From blob to blob"
            if i == 0 and before is not None and event.number > before.number + 1:
                gap(items, "files-continuity-unproven", last, event)
            if wrong:
                again = i == 0 and wrong == FALLS and begins_again(event, before)
                raise End(wrong, file=f, event=event, again=again)
            merge_time = event.time if merge_time is None else max(merge_time, event.time)
            items.append(("event", event, merge_time))
            last = before = event
        if fault:
            raise End(fault, file=f)


def new_start(files, end, given, storage):
    """ITEM-22, "What it says" and "Where the numbers begin again"."""
    # "The error's kind": here somebody has to act. Only a file that cannot be used has a new start.
    if end.error in (FAILED, "file-in-archive-tier", "file-length-unknown", "file-refused", "limit-exceeded"):
        return None
    if end.facts.get("again"):
        return end.facts["event"].number
    for f in range(end.facts["file"] + 1, len(files)):
        if storage.fails_at(f):
            return None
        events, fault = files[f]
        if events:
            number = events[0].number
            usable = fault_of(events[0], None) is None
            return number if usable and (given is None or number > given) else None
        if fault:
            return None
    return None


def newest(files, items, storage):
    """ITEM-19, "A files-only start at the newest event". Only faults behind the last event that can be read count.

    An event can be read if its block can, also if its time or offset cannot be used.
    """
    behind = []
    for f in reversed(range(len(files))):
        if storage.fails_at(f):
            behind.insert(0, (f, FAILED))
            continue
        if files[f].fault:
            behind.insert(0, (f, files[f].fault))
        if files[f].events:
            break
    for group in (GONE, REFUSED | {FAILED}):
        for f, fault in behind:
            if fault in group:
                raise End(fault, file=f)
    if behind:
        gap(items, "file-unreadable", None, None)


def last_that_begins(files, storage, fits, last):
    """Back from file last, to the first one met whose first event fits. Then that file, or None.

    A file that has answered already is not asked again: what it begins with is known.
    """
    failed, begins = set(), None
    for f in reversed(range(last + 1)):
        storage.comes_back({f})
        if f not in storage.worked and storage.fails_at(f):
            failed.add(f)
        elif files[f].events and fits(files[f].events[0]):
            begins = f
            break
    storage.failed |= failed
    return begins


def ask_later(files, storage, useful):
    """0130, point 8, and 0134, point 1: before a fault or a gap item ends the search, ask again for each later file whose
    request had failed, forward.

    The first one that is useful, or None, and those that have failed again. The search goes on from the useful one, so none
    behind it is asked. What else is wrong with the others does not count: they lie behind the place where the search ended.
    """
    again = []
    for f in sorted(storage.failed):
        if storage.fails_at(f):
            again.append(f)
            continue
        # After each answer, the search is worked out anew, both looks back included.
        storage.comes_back(range(len(files)))
        if files[f].events and useful(f):
            return f, again
    return None, again


def at_number(files, items, storage, number):
    """ITEM-19, "For a start at sequence number N", with record 0130, point 8."""

    def fits(event):
        return event.number <= number

    begins = last_that_begins(files, storage, fits, len(files) - 1)
    f = begins or 0
    while f < len(files):
        fault = event = found = None
        if storage.fails_at(f):
            fault = FAILED
        else:
            before = None
            for i, event in enumerate(files[f].events):
                if i == 0 and fits(event):
                    begins = f
                if before is not None and event.number <= before.number:
                    fault = FALLS
                    break
                if event.number >= number:
                    found = i
                    break
                before = event
            else:
                fault, event = files[f].fault, None
        if found is not None and begins is not None:
            # 0134, point 2: if the event cannot be used, the search ends with that fault, and does not end at the start.
            fault = fault_of(event, None)
            if not fault:
                return deliver(files, items, storage, f, found)
        if fault or found is not None:
            later, again = ask_later(files, storage, lambda g: fits(files[g].events[0]))
            if later is not None:
                f = later
                continue
            if fault:
                raise End(fault, file=f, event=event)
            if again:
                raise End(FAILED, file=again[0])
            gap(items, "start-unavailable", None, event, number)
            return deliver(files, items, storage, f, found)
        f += 1


def at_time(files, items, storage, time):
    """ITEM-19, "A time T". Of the events before the start, the numbers and the times are judged, inside each file."""
    for f, (events, fault) in enumerate(files):
        if storage.fails_at(f):
            raise End(FAILED, file=f, search=True)
        before = None
        for i, event in enumerate(events):
            wrong = fault_of(event._replace(offset="any"), before)
            if wrong:
                # With a time late enough, the start lies in this file: then nothing is open.
                too_early = event.time is None or event.time < time
                raise End(wrong, file=f, event=event, search=too_early)
            if event.time >= time:
                return deliver(files, items, storage, f, i)
            before = event
        if fault:
            # Open in the specification: which files such a start can do without. Here it needs all before the event it finds.
            raise End(fault, file=f, search=True)


def at_offset(files, items, storage, after, offset, number):
    """ITEM-19, "An offset", "An offset with a sequence number" and "For an offset"."""
    other_number = None
    for f, (events, _) in enumerate(files):
        if storage.fails_at(f):
            raise End(FAILED, file=f)
        for i, event in enumerate(events):
            if event.offset == offset and number in (None, event.number):
                # The event found needs all three fields. Its number may be lower than the one before it.
                if event.time is None:
                    raise End("enqueued-time-unusable", file=f, event=event)
                if after:
                    return deliver(files, items, storage, f, i + 1, last=event, before=event)
                return deliver(files, items, storage, f, i)
            if event.offset == offset and other_number is None:
                other_number = event.number
    unread = [f for f, file in enumerate(files) if file.fault]
    raise End("offset-not-found", unread=unread, other_number=other_number)


def resume(files, items, storage, event_of_checkpoint, still_due, merge_time, past_unreadable):
    """ITEM-19, "The search for a checkpoint's event". still_due: a resume at the event, and not after it."""
    c = event_of_checkpoint
    known = None if still_due else c

    def go_on(f, i, probable=False):
        first = len(items)
        try:
            if still_due:
                deliver(files, items, storage, f, i, merge_time=merge_time)
            else:
                deliver(files, items, storage, f, i + 1, last=c, before=c, merge_time=merge_time)
        finally:
            # ITEM-18, "A probable match": before any other gap item, and with the first event that comes out.
            if probable:
                given = [item[1] for item in items[first:] if item[0] == "event"]
                following = given[0] if given else None
                items.insert(first, ("gap", "position-unproven", bound(known), bound(following), None))

    def holds(f):
        """The place of the event itself in file f, reached by rising numbers, or None."""
        before = None
        for i, event in enumerate(files[f].events):
            if (before is not None and event.number <= before.number) or event.number > c.number:
                return None
            if event == c:
                return i
            if event.number == c.number:
                return None
            before = event
        return None

    # Step 1: the last file that begins with the event's number or a lower one.
    def low(event):
        return event.number <= c.number

    can_hold = last_that_begins(files, storage, low, len(files) - 1)
    if can_hold is not None and (i := holds(can_hold)) is not None:
        return go_on(can_hold, i)
    if storage.failed:
        # The files whose request had failed are asked again. One that answers now counts as if it had answered at first.
        can_hold = last_that_begins(files, storage, low, len(files) - 1)
        if can_hold is not None and (i := holds(can_hold)) is not None:
            return go_on(can_hold, i)
    looked_to = -1 if can_hold is None else can_hold

    def takes(f):
        """The place of the event itself in a file that answers only now, if step 1 would have looked there."""
        return holds(f) if f > looked_to else None

    # Steps 2 and 3: from the last one that also does not begin later in time, to the first event with that number or a
    # greater one.
    def rules_out(event):
        """Whether an event that begins a file rules out every earlier file."""
        return low(event) and (event.time is None or event.time <= c.time)

    if can_hold is not None and not rules_out(files[can_hold].events[0]):
        can_hold = last_that_begins(files, storage, rules_out, can_hold - 1)
    begin_at = can_hold or 0
    # The files before that place are ruled out.
    storage.failed = {f for f in storage.failed if f > begin_at}
    while True:
        faults, lower, found_at = walk(files, storage, c.number, rules_out, takes, begin_at)
        how, facts = decide(files, c, still_due, faults, lower, found_at)
        # A match ends the search, and so does the end of the files without a fault, or an event that shows that nothing is
        # missing.
        if how == "match" or (how == "go-on" and (found_at is None or facts["nothing_missing"])):
            break
        later, again = ask_later(files, storage, lambda g: rules_out(files[g].events[0]) or takes(g) is not None)
        if later is None:
            # One that has failed again counts as every request that fails: the groups of step 4 decide.
            faults += [(f, FAILED, None) for f in again]
            how, facts = decide(files, c, still_due, faults, lower, found_at)
            break
        if not rules_out(files[later].events[0]):
            found_at, how, facts = (later, takes(later)), "match", {"probable": False}
            break
        begin_at = later
    following = files[found_at[0]].events[found_at[1]] if found_at else None
    if how == "match":
        return go_on(*found_at, probable=facts["probable"])
    if how == "error":
        raise End(facts["error"], file=facts["file"], event=facts["event"])
    if how == "mismatch":
        gap(items, "position-mismatch", known, None)
        raise End("position-mismatch", other_event=facts["event"])
    if how == "unreadable":  # "A blob that cannot be read, at a start", points 1 to 3
        if not past_unreadable:
            raise End(faults[0][1], file=faults[0][0])
        gap(items, "file-unreadable", known, following)
    elif following and not facts["nothing_missing"]:
        gap(items, "files-position-missing", known, following)
    if following:
        deliver(files, items, storage, *found_at, last=known, merge_time=merge_time)


def walk(files, storage, number, rules_out, takes, begin_at):
    """Forward from a file to the first event with the number or a greater one.

    The faults on the way as (file, error, event), the events with a lower number, and the (file, place) of that event, or None.
    """
    faults, lower = [], []
    falls_in = None
    for f in range(begin_at, len(files)):
        had_failed = f in storage.failed
        if storage.fails_at(f):
            # Behind a number that falls, it changes nothing: that fall is of the same group, and comes first.
            faults.append((f, FAILED, None))
            continue
        events, fault = files[f]
        # Only a file whose request had failed on the way back can show this now. Nothing met before it counts any more.
        if events and rules_out(events[0]):
            faults, lower, falls_in = [], [], None
        if falls_in is not None:
            # A file whose request had failed on the way back can also hold the event itself.
            if had_failed and (i := takes(f)) is not None:
                return faults, lower, (f, i)
            # Behind a number that falls, a file counts only if it has changed or gone.
            if fault in GONE:
                faults.append((f, fault, None))
            if any(event.number >= number for event in events):
                break
            continue
        before = None
        for i, event in enumerate(events):
            if before is not None and event.number <= before.number:
                falls_in = f
                faults.append((f, FALLS, event))
                break
            if event.number >= number:
                return faults, lower, (f, i)
            lower.append(event)
            before = event
        if falls_in is not None:
            # An event with a number high enough can stand in the same file, behind the fall.
            if any(event.number >= number for event in events):
                break
        elif fault:
            faults.append((f, fault, None))
    return faults, lower, None


def decide(files, c, still_due, faults, lower, found_at):
    """ITEM-19, step 4: the first of these that applies, and its facts."""
    following = files[found_at[0]].events[found_at[1]] if found_at else None
    same_number = following if following and following.number == c.number else None
    if same_number and same_number.time == c.time and same_number.offset is not None:
        return "match", {"probable": same_number.offset != c.offset}
    for group in (GONE, REFUSED | {FALLS, FAILED}):
        for f, error, event in faults:
            if error in group:
                return "error", {"error": error, "file": f, "event": event}
    if same_number:
        wrong = fault_of(same_number, None)
        if wrong:
            return "error", {"error": wrong, "file": found_at[0], "event": same_number}
        return "mismatch", {"event": same_number}
    for event in lower:
        if event.offset is not None and event.time is not None and event.time > c.time + ANOTHER_HISTORY:
            return "mismatch", {"event": event}
    nothing_missing = following and not still_due and following.number == c.number + 1 and found_at[1] == 0
    if nothing_missing and (wrong := fault_of(following, None)):
        # 0134, point 2: also a fault of the search. A gap item that is due before the event goes first, so this is only without one.
        return "error", {"error": wrong, "file": found_at[0], "event": following}
    if faults and not nothing_missing:
        return "unreadable", {}
    return "go-on", {"nothing_missing": nothing_missing}
