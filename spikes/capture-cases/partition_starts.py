"""What a files-only read gives from a start other than the earliest event, for the check in make_stream_cases.py.

It works out the numbers, times and gap items of a stream and how it ends, by ITEM-18, ITEM-19 and ITEM-22. The
other values of the events are not its matter.
"""

import datetime
import re

INT64_MIN, INT64_MAX = -(2**63), 2**63 - 1
# The years 1 to 9999, in milliseconds from 1970.
FIRST_TIME, LAST_TIME = -62_135_596_800_000, 253_402_300_799_999
EPOCH = datetime.datetime(1970, 1, 1)
TIME = re.compile(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}([0-9]{4})?Z")
POSITION = ("seq", "offset", "enqueued")
ARCHIVED = "file-in-archive-tier"
# Files with these errors end the read at every start that needs them. The first set counts first: a new read lists the files again.
ENDS_THE_READ = ({"file-changed", "file-gone"}, {"unsupported-codec"})
RESUMES = {"at_event", "after_event", "after_undelivered_event"}
# The keys that a case has only with one of these ends.
END_KEYS = {"offset-not-found": {"unread"}, "position-mismatch": {"other_event"}}


def is_long(value):
    return type(value) is int and INT64_MIN <= value <= INT64_MAX


def is_time(value, digits):
    if not isinstance(value, str) or not TIME.fullmatch(value) or len(value) != len("2026-12-17T22:21:14.Z") + digits:
        return False
    try:
        datetime.datetime.strptime(value[:19], "%Y-%m-%dT%H:%M:%S")
    except ValueError:
        return False
    return True


def is_position(value, keys):
    return (
        isinstance(value, dict)
        and set(value) == {*keys}
        and is_long(value["seq"])
        and isinstance(value["offset"], str)
        and value["offset"] != ""
        and all(is_time(value[key], 3) for key in keys[2:])
        # A merge time is never before the event's own time (MERGE-2). Both are text in one form, so they compare as text.
        and value.get("merge_time", value["enqueued"]) >= value["enqueued"]
    )


STARTS = {
    "at_sequence_number": is_long,
    "after_sequence_number": lambda value: is_long(value) and value < INT64_MAX,
    "at_time": lambda value: is_time(value, 3) or is_time(value, 7) and not value.endswith("0000Z"),
    "at_offset": lambda value: isinstance(value, str) and value != "",
    "after_offset": lambda value: isinstance(value, str) and value != "",
    "at_event": lambda value: is_position(value, POSITION),
    "after_event": lambda value: is_position(value, (*POSITION, "merge_time")),
    "after_undelivered_event": lambda value: is_position(value, POSITION),
}


def is_start(start):
    """Whether `start` has a form that testdata/partition/README.md describes."""
    if isinstance(start, str):
        return start in ("earliest", "newest")
    return isinstance(start, dict) and len(start) == 1 and all(k in STARTS and STARTS[k](v) for k, v in start.items())


def written(milliseconds):
    return (EPOCH + datetime.timedelta(milliseconds=milliseconds)).isoformat(timespec="milliseconds") + "Z"


def milliseconds(text):
    """The time in whole milliseconds, rounded up (ITEM-19)."""
    whole = datetime.datetime.strptime(text[:19], "%Y-%m-%dT%H:%M:%S") - EPOCH
    finer = text[23:-1].strip("0") != ""
    return whole // datetime.timedelta(milliseconds=1) + int(text[20:23]) + finer


def bound(event):
    """An event as the bound of a gap item, or None if its time cannot be used (ITEM-16)."""
    seq, time, _ = event
    return {"seq": seq, "enqueued": written(time)} if has_time(event) else None


def has_time(event):
    return event[1] is not None and FIRST_TIME <= event[1] <= LAST_TIME


def named(event):
    """An event as a checkpoint names it, or None if one of the three fields cannot be used."""
    seq, time, offset = event[:3]
    return {"seq": seq, "offset": offset, "enqueued": written(time)} if has_time(event) and offset else None


class Unsettled(Exception):
    """The specification leaves open what this read gives (ITEM-19), so no case can expect anything."""


class Ended(Exception):
    """The stream is at its end: the error, or None, and the keys of case.json that go with it."""

    def __init__(self, error=None, **keys):
        super().__init__(error)
        self.error, self.keys = error, keys


class Read:
    """One read. `files` has the blocks of each file, and `errors` the error of each file that cannot be read, by its place
    in the list. An event is its number, its time or None, and its offset."""

    def __init__(self, case, files, errors):
        self.names, self.start, self.errors = case["files"], case["start"], errors
        self.blocks, self.files = files, []
        damage = case.get("damage", {})
        for n, blocks in enumerate(files):
            sound = blocks[: damage.get("block", 0)] if n in errors else blocks
            self.files.append([event for block in sound for event in block])
        self.items, self.top, self.given = [], None, []
        # The checkpoint right before the first event (decision 0066). A start as it was given, until the reader has found the
        # event for another one. A start at the newest event has none until its end is known.
        self.first_checkpoint = None if self.start == "newest" else self.start
        # What the files held when they were listed counts, also in a file that changed or went away. A file that ends
        # after its header holds nothing.
        cut = damage.get("file") if damage.get("kind") == "cut-after-header" else None
        listed = [[] if n == cut else [event[0] for block in file for event in block] for n, file in enumerate(files)]
        numbers = [file for file in listed if file]
        overlap = any(max(one) >= min(following) for one, following in zip(numbers, numbers[1:], strict=False))
        # A search for an offset goes through the files in their order, whatever their numbers are, and the newest event
        # needs no search.
        if overlap and self.start != "newest" and not {"at_offset", "after_offset"} & set(self.start):
            raise Unsettled("a search by number or time in files whose numbers overlap")
        self.past = case.get("past_unreadable", False)

    def run(self):
        """The items, how the stream ends, and the keys that go with the end."""
        try:
            if self.start == "newest":
                self.from_newest()
            else:
                ((kind, value),) = self.start.items()
                getattr(self, "from_" + kind.removeprefix("at_").removeprefix("after_"))(value, kind.startswith("at_"))
            raise Ended
        except Ended as end:
            return self.items, end.error, end.keys

    # ---- What comes out ----

    def gap(self, reason, last_known, next_found, requested=None):
        item = {"last_known": last_known, "next_found": next_found, "reason": reason, "requested": requested}
        self.items.append({"gap": item})

    def fail(self, error, file, event=None):
        """An error of a file. It names a number for a new start, if it can (ITEM-22)."""
        keys = {"new_start": None if error == ARCHIVED else self.new_start(file)}
        if error.startswith("file-"):
            keys["failed_file"] = self.names[file]
        if event:
            keys["stopped_at"] = event[0]
        raise Ended(error, **keys)

    def new_start(self, file):
        for n in range(file + 1, len(self.files)):
            if self.files[n]:
                seq, _, offset = first = self.files[n][0]
                rises = not self.given or seq > self.given[-1]
                return seq if rises and has_time(first) and offset else None
            if n in self.errors:
                return None
        return None

    def rises(self, before, event, file):
        if before is not None and event[0] <= before:
            self.fail("sequence-number-not-rising", file, event)

    def usable(self, event, file):
        if not has_time(event):
            self.fail("enqueued-time-unusable", file, event)
        if not event[2]:
            self.fail("offset-unusable", file, event)

    def go_on(self, file, place, before=None):
        """Everything from this place. `before` is the event to compare the first one with, if there is one."""
        for n in range(file, len(self.files)):
            for event in self.files[n][place if n == file else 0 :]:
                # A gap item before the event that the checkpoint would name leaves the start as it was given.
                if not self.items and not before and not RESUMES & set(self.start) and named(event):
                    self.first_checkpoint = {"at_event": named(event)}
                if before:
                    last, last_file = before
                    self.rises(last[0], event, n)
                    if n != last_file and event[0] > last[0] + 1:
                        self.gap("files-continuity-unproven", bound(last), bound(event))
                self.usable(event, n)
                self.top = event[1] if self.top is None else max(self.top, event[1])
                self.given.append(event[0])
                times = {"enqueued": written(event[1]), "merge_time": written(self.top)}
                self.items.append({"event": {"seq": event[0], **times}})
                before = (event, n)
            self.end_of(n)
        raise Ended

    def end_of(self, file):
        if file in self.errors:
            self.fail(self.errors[file], file)

    # ---- The starts ----

    def from_newest(self):
        """The end of the files can be in a file behind the last event that can be read (decision 0075)."""
        last = max((n for n, events in enumerate(self.files) if events), default=0)
        behind = [n for n in self.errors if n >= last]
        if behind:
            self.none_ends_the_read(behind)
            self.gap("file-unreadable", None, None)
            return
        end = next((event for events in reversed(self.files) for event in reversed(events)), None)
        self.first_checkpoint = "earliest" if end is None else named(end) and {"after_undelivered_event": named(end)}

    def none_ends_the_read(self, files):
        """Some faults end the read, whatever the program chose (decision 0076, point 9)."""
        for errors in ENDS_THE_READ:
            for n in files:
                if self.errors[n] in errors:
                    self.fail(self.errors[n], n)

    def gone_first(self, file, number):
        """A file that has changed or gone, and can hold the event, gives the error before a number that does not rise (decision 0079)."""
        for n in range(file, len(self.files)):
            if any(event[0] >= number for event in self.files[n]):
                return
            if self.errors.get(n) in ENDS_THE_READ[0]:
                self.fail(self.errors[n], n)

    def without(self, file, number, known, at):
        """A resume whose event can be in this file, which cannot be read (decision 0076)."""
        following = next((n for n in range(file + 1, len(self.files)) if self.files[n]), None)
        behind = len(self.files) if following is None else following
        self.none_ends_the_read([n for n in sorted(self.errors) if file <= n < behind])
        event = None if following is None else self.files[following][0]
        if event and event[0] == number + 1 and not at:
            self.go_on(following, 0)
        if not self.past:
            self.fail(self.errors[file], file)
        self.gap("file-unreadable", known, event and bound(event))
        if event:
            self.go_on(following, 0)
        raise Ended

    def first_needed(self, number):
        """The last file that begins with this number or a lower one: it rules out the files before it (ITEM-19)."""
        for events in self.files:
            above = False
            for event in events:
                # Such a number falls, so it is a fault as well as a sign that the file holds what is looked for.
                if above and event[0] <= number:
                    raise Unsettled("a file that rises above the wanted number and falls to it or below")
                above = above or event[0] > number
        return max((n for n, events in enumerate(self.files) if events and events[0][0] <= number), default=0)

    def from_sequence_number(self, number, at):
        number += not at
        first = self.first_needed(number)
        # Such an event, wherever it is, shows that the number is not before the earliest event (ITEM-19).
        lower = any(event[0] <= number for events in self.files for event in events)
        for n in range(first, len(self.files)):
            before = None
            for place, event in enumerate(self.files[n]):
                self.rises(before, event, n)
                before = event[0]
                if before >= number:
                    if before > number and not lower:
                        self.gap("start-unavailable", None, bound(event), number)
                    self.go_on(n, place)
            self.end_of(n)

    def from_time(self, time, _):
        for n, events in enumerate(self.files):
            before = None
            for place, event in enumerate(events):
                self.rises(before, event, n)
                before = event[0]
                if not has_time(event):
                    self.fail("enqueued-time-unusable", n, event)
                if event[1] >= milliseconds(time):
                    self.go_on(n, place)
            if n in self.errors:
                raise Unsettled("a start at a time after a file that cannot be read")

    def from_offset(self, offset, at):
        for n, events in enumerate(self.files):
            for place, event in enumerate(events):
                if event[2] == offset:
                    self.usable(event, n)
                    if not at:
                        self.first_checkpoint = {"after_undelivered_event": named(event)}
                    self.go_on(n, place + (not at), None if at else (event, n))
        raise Ended("offset-not-found", unread=[self.names[n] for n in self.errors])

    def from_undelivered_event(self, position, at):
        self.from_event(position, at)

    def from_event(self, position, at):
        number = position["seq"]
        reference = (number, milliseconds(position["enqueued"]), position["offset"])
        # At an event, there is no last known. After one, it is that event, even if the program never had it (ITEM-16).
        known = None if at else bound(reference)
        if "merge_time" in position:
            self.top = milliseconds(position["merge_time"])
        for n in range(self.first_needed(number), len(self.files)):
            before = None
            for place, event in enumerate(self.files[n]):
                if before is not None and event[0] <= before:
                    self.gone_first(n, number)
                self.rises(before, event, n)
                before = event[0]
                if before == number:
                    self.usable(event, n)
                    if event != reference:
                        self.gap("position-mismatch", known, None)
                        other = dict(zip(POSITION, (event[0], event[2], written(event[1])), strict=True))
                        raise Ended("position-mismatch", other_event=other)
                    self.go_on(n, place + (not at), None if at else (event, n))
                if before > number:
                    if at or place or before > number + 1:
                        self.gap("files-position-missing", known, bound(event))
                    self.go_on(n, place)
            if n in self.errors:
                self.without(n, number, known, at)
