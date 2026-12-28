"""What a files-only read of one partition gives, by ITEM-16 to ITEM-19, ITEM-21 and ITEM-22 of spec/stream-items.md.

It was written from the specification alone, to be read beside it. It looks at the whole list of files at once, so it is no
model for a library. It is for a read with an end ("caught-up") that asks the hub nothing: where a reader would wait, the
stream ends.

Not here: a request that fails, a right that storage refuses, a real folder in the listing, a file that changes while it is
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
REFUSED = {"unexpected-schema", "unsupported-codec", "limit-exceeded"}
FALLS = "sequence-number-not-rising"
# ITEM-18, "Another history", in milliseconds.
ANOTHER_HISTORY = 10_000


class End(Exception):
    """The end of the stream: with an error, or None. The facts are those that the error has to give."""

    def __init__(self, error=None, **facts):
        self.error, self.facts = error, facts


def read(files, start, past_unreadable=False):
    """The items of the stream, and its end.

    start: ("earliest",) ("newest",) ("at_number", number) ("at_time", time) ("at_offset", offset, number or None)
    ("after_offset", offset, number or None) ("after_event", event, merge time or None) ("at_event", event)
    """
    items = []
    try:
        begin(files, start, past_unreadable, items)
        raise End()
    except End as end:
        given = [item[1].number for item in items if item[0] == "event"]
        if "file" in end.facts:
            end.facts["new_start"] = new_start(files, end, given[-1] if given else None)
        if end.error:
            end.facts["last_given"] = given[-1] if given else None
        return items, end


def begin(files, start, past_unreadable, items):
    kind = start[0]
    if kind == "earliest":  # "A files-only read"
        deliver(files, items, 0, 0)
    elif kind == "newest":
        newest(files, items)
    elif kind == "at_number":
        at_number(files, items, start[1])
    elif kind == "at_time":
        at_time(files, items, start[1])
    elif kind in ("at_offset", "after_offset"):
        at_offset(files, items, kind == "after_offset", start[1], start[2])
    else:
        merge_time = start[2] if kind == "after_event" else None
        resume(files, items, start[1], kind == "at_event", merge_time, past_unreadable)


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


def deliver(files, items, first_file, first_event, last=None, before=None, merge_time=None):
    """From the first event that is due to the end.

    last is the last known event, for a gap item. before is the event that the next one is compared with, or None if there
    is none yet: a gap item right before the first event is the caller's.
    """
    for f in range(first_file, len(files)):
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


def new_start(files, end, given):
    """ITEM-22, "What it says" and "Where the numbers begin again"."""
    # "The error's kind": here somebody has to act. Only a file that cannot be used has a new start.
    if end.error in ("file-in-archive-tier", "limit-exceeded"):
        return None
    if end.facts.get("again"):
        return end.facts["event"].number
    for events, fault in files[end.facts["file"] + 1 :]:
        if events:
            number = events[0].number
            usable = fault_of(events[0], None) is None
            return number if usable and (given is None or number > given) else None
        if fault:
            return None
    return None


def newest(files, items):
    """ITEM-19, "A files-only start at the newest event". Only faults behind the last event that can be read count.

    An event can be read if its block can, also if its time or offset cannot be used.
    """
    last = max((f for f, file in enumerate(files) if file.events), default=0)
    behind = [(f, files[f].fault) for f in range(last, len(files)) if files[f].fault]
    for group in (GONE, REFUSED):
        for f, fault in behind:
            if fault in group:
                raise End(fault, file=f)
    if behind:
        gap(items, "file-unreadable", None, None)


def at_number(files, items, number):
    """ITEM-19, "For a start at sequence number N"."""
    begins = [f for f, file in enumerate(files) if file.events and file.events[0].number <= number]
    for f in range(begins[-1] if begins else 0, len(files)):
        before = None
        for i, event in enumerate(files[f].events):
            if before is not None and event.number <= before.number:
                raise End(FALLS, file=f, event=event)
            if event.number >= number:
                if not begins:
                    gap(items, "start-unavailable", None, event, number)
                return deliver(files, items, f, i)
            before = event
        if files[f].fault:
            raise End(files[f].fault, file=f)


def at_time(files, items, time):
    """ITEM-19, "A time T". Of the events before the start, the numbers and the times are judged, inside each file."""
    for f, (events, fault) in enumerate(files):
        before = None
        for i, event in enumerate(events):
            wrong = fault_of(event._replace(offset="any"), before)
            if wrong:
                # With a time late enough, the start lies in this file: then nothing is open.
                too_early = event.time is None or event.time < time
                raise End(wrong, file=f, event=event, search=too_early)
            if event.time >= time:
                return deliver(files, items, f, i)
            before = event
        if fault:
            # Open in the specification: which files such a start can do without. Here it needs all before the event it finds.
            raise End(fault, file=f, search=True)


def at_offset(files, items, after, offset, number):
    """ITEM-19, "An offset", "An offset with a sequence number" and "For an offset"."""
    other_number = None
    for f, (events, _) in enumerate(files):
        for i, event in enumerate(events):
            if event.offset == offset and number in (None, event.number):
                # The event found needs all three fields. Its number may be lower than the one before it.
                if event.time is None:
                    raise End("enqueued-time-unusable", file=f, event=event)
                if after:
                    return deliver(files, items, f, i + 1, last=event, before=event)
                return deliver(files, items, f, i)
            if event.offset == offset and other_number is None:
                other_number = event.number
    unread = [f for f, file in enumerate(files) if file.fault]
    raise End("offset-not-found", unread=unread, other_number=other_number)


def resume(files, items, event_of_checkpoint, still_due, merge_time, past_unreadable):
    """ITEM-19, "The search for a checkpoint's event". still_due: a resume at the event, and not after it."""
    c = event_of_checkpoint
    known = None if still_due else c

    def go_on(f, i, probable=False):
        first = len(items)
        try:
            if still_due:
                deliver(files, items, f, i, merge_time=merge_time)
            else:
                deliver(files, items, f, i + 1, last=c, before=c, merge_time=merge_time)
        finally:
            # ITEM-18, "A probable match": before any other gap item, and with the first event that comes out.
            if probable:
                given = [item[1] for item in items[first:] if item[0] == "event"]
                following = given[0] if given else None
                items.insert(first, ("gap", "position-unproven", bound(known), bound(following), None))

    def mismatch(event):
        gap(items, "position-mismatch", known, None)
        raise End("position-mismatch", other_event=event)

    # Step 1: the last file that begins with the event's number or a lower one.
    can_hold = [f for f, file in enumerate(files) if file.events and file.events[0].number <= c.number]
    if can_hold:
        before = None
        for i, event in enumerate(files[can_hold[-1]].events):
            if before is not None and event.number <= before.number:
                break
            if event.number >= c.number:
                if event == c:
                    return go_on(can_hold[-1], i)
                break
            before = event

    # Steps 2 and 3: from the last one that also does not begin later in time, to the first event with that number or a
    # greater one.
    times = {f: files[f].events[0].time for f in can_hold}
    can_hold = [f for f in can_hold if times[f] is None or times[f] <= c.time]
    faults = []  # (file, error, event)
    lower = []  # the events with a lower number
    found_at = None  # (file, place) of the event that ends the search
    falls_in = None
    for f in range(can_hold[-1] if can_hold else 0, len(files)):
        before = None
        for i, event in enumerate(files[f].events):
            if before is not None and event.number <= before.number:
                falls_in = f
                faults.append((f, FALLS, event))
                break
            if event.number >= c.number:
                found_at = (f, i)
                break
            lower.append(event)
            before = event
        if found_at or falls_in is not None:
            break
        if files[f].fault:
            faults.append((f, files[f].fault, None))
    if falls_in is not None:
        # The files behind count only if they have changed or gone, up to the first one with an event that has the
        # checkpoint's number or a greater one. That can be the file with the fall itself.
        for f in range(falls_in, len(files)):
            if f > falls_in and files[f].fault in GONE:
                faults.append((f, files[f].fault, None))
            if any(event.number >= c.number for event in files[f].events):
                break

    # Step 4: the first of these that applies.
    following = files[found_at[0]].events[found_at[1]] if found_at else None
    same_number = following if following and following.number == c.number else None
    if same_number and same_number.time == c.time and same_number.offset is not None:
        return go_on(*found_at, probable=same_number.offset != c.offset)
    for group in (GONE, REFUSED | {FALLS}):
        for f, error, event in faults:
            if error in group:
                raise End(error, file=f, event=event)
    if same_number:
        wrong = fault_of(same_number, None)
        if wrong:
            raise End(wrong, file=found_at[0], event=same_number)
        mismatch(same_number)
    for event in lower:
        if event.offset is not None and event.time is not None and event.time > c.time + ANOTHER_HISTORY:
            mismatch(event)
    nothing_missing = following and not still_due and following.number == c.number + 1 and found_at[1] == 0
    if faults and not nothing_missing:  # "A blob that cannot be read, at a start", points 1 to 3
        if not past_unreadable:
            raise End(faults[0][1], file=faults[0][0])
        gap(items, "file-unreadable", known, following)
    elif following and not nothing_missing:
        gap(items, "files-position-missing", known, following)
    if following:
        deliver(files, items, *found_at, last=known, merge_time=merge_time)
