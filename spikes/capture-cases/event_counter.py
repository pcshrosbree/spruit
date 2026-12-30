"""What the object gives that counts the events of one partition, by records 0125 (points 9 to 13), 0140 (points 2 to 8) and 0147.

A list is a list of steps, one after the other. play() says what each step gives. The runs are 1, 2, ... in the order in which they begin: the real names
are drawn. A run begins with the call that sends its first event, so a batch that is never sent uses up neither a number nor a run.
"""

NAMED = 8  # the most earlier runs that an event names
THROWS = "throws"


class Counter:
    def __init__(self, limit):
        self.limit = limit  # the greatest number
        # The open run (0: none), the last number used in it, and up to where it is confirmed.
        self.run, self.last, self.confirmed = 0, 0, 0
        self.begun = 0  # how many runs have begun
        self.earlier = []  # the runs that ended and are still to be named, in the order in which they ended
        self.batch = None  # the events of the open batch; None: there is none
        self.pending = False  # the batch is being sent
        self.source = None  # that of the last event in the last batch whose send was called
        self.closing_was_last = False  # whether the last thing sent was a closing event

    # Numbers. Nothing here is used up before a send is called.

    def full(self):
        return self.run != 0 and self.last == self.limit

    def next_event(self, place):
        """The fields of the event at this place (0, 1, ...) of the next batch, or None if there is no number left for it."""
        new = self.run == 0 or self.full()
        number = place + 1 if new else self.last + place + 1
        if number > self.limit:
            return None
        event = {
            "run": self.begun + 1 if new else self.run,
            "number": number,
            "confirmed": 0 if new else self.confirmed,
        }
        if number == 1:
            earlier = [*self.earlier, self.ended()] if self.full() else self.earlier
            event |= {"earlier": earlier[-NAMED:], "more": len(earlier) > NAMED}
        return event

    def ended(self):
        """What the next run says of the open one: how far it was confirmed, its last number, and the first and the last of the numbers whose fate nobody knows."""
        return {
            "run": self.run,
            "confirmed": self.confirmed,
            "last": self.last,
            "unknown": [self.confirmed + 1, self.last] if self.confirmed < self.last else None,
        }

    def uses(self, events):
        """The send of these events is called: from now on their numbers are used."""
        if events[0]["number"] == 1:
            if self.full():
                self.earlier.append(self.ended())
            self.begun += 1
            self.run, self.last, self.confirmed = self.begun, 0, 0
        self.last = events[-1]["number"]

    def confirm(self, events):
        self.confirmed = self.last
        if events[0]["number"] == 1:
            self.earlier = []

    def end_run(self):
        self.earlier.append(self.ended())
        self.run = self.last = self.confirmed = 0

    # The calls of a program.

    def begin(self):
        if self.batch is not None:
            return THROWS
        self.batch = []
        return "open"

    def add(self, answer, source):
        """answer: "refused" is the object's own, for an event with a mistake. The others are what the program's function says."""
        if self.batch is None or self.pending:
            return THROWS
        if answer == "refused":
            return "refused"  # before the number: the event's mistake stays in the next batch too
        event = self.next_event(len(self.batch))
        if event is None:
            return "no-room"  # there is no number, so the program's function isn't called
        if answer == "throws":
            self.batch = None  # it is over: nobody knows whether the event is in the client's batch
            return THROWS
        if answer == "no-room":
            return "no-room"
        self.batch.append((event, source))
        return event

    def send(self, answer):
        if self.batch is None or self.pending:
            return THROWS
        if not self.batch or answer == "cancelled-before":
            self.batch = None
            return "not-called"
        self.uses([event for event, _ in self.batch])
        self.source, self.closing_was_last = self.batch[-1][1], False
        if answer == "pending":
            self.pending = True
            return "pending"
        return self.result(answer == "ok")

    def result(self, ok):
        events, self.batch, self.pending = [event for event, _ in self.batch], None, False
        if ok:
            self.confirm(events)
            return "confirmed"
        self.end_run()
        return "not-known"

    def end(self):
        """The batch is ended. If it is over already, nothing happens."""
        if self.pending:
            return self.result(False)
        self.batch = None
        return "ended"

    def late(self, answer):
        """The send that is pending ends."""
        return self.result(answer == "ok")

    def stale(self, _):
        """The send of a batch that was ended while it was pending ends only now. It changes nothing, also if the next batch is being sent."""
        return "too-late"

    def old(self, call):
        """A call on the batch before the newest one. That one is over, so to end it does nothing, also while the newest one is being sent. The other calls fail."""
        return "ended" if call == "end" else THROWS

    def close(self, answer):
        if self.batch is not None:
            return THROWS
        if self.source is None or self.closing_was_last or answer == "cancelled-before":
            return "not-called"
        event = self.next_event(0)
        self.uses([event])
        self.closing_was_last = True
        if answer == "ok":
            self.confirm([event])
        self.end_run()
        return event | {"closing": True, "source": self.source, "batch": "confirmed" if answer == "ok" else "not-known"}


def play(limit, steps, counter=Counter):
    one, gives = counter(limit), []
    for step in steps:
        (call, answer), *more = step.items()
        if call == "add":
            gives.append(one.add(answer, dict(more).get("source")))
        elif call in ("begin", "end"):
            gives.append(getattr(one, call)())
        else:
            gives.append(getattr(one, call)(answer))
    return gives
