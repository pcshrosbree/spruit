"""What becomes of each event of one partition, by spec/check.md, CHECK-11 to CHECK-13, on top of event_checker.py.

An event of ours has more than there: `content`, a small number that stands for everything in the event but its run and number, and `dropped`, which is
true if a value of it was dropped. Two events are the same if run, number and content are equal.
"""

import event_checker


class Checker(event_checker.Checker):
    def __init__(self, most_holes, most_runs, most_events):
        super().__init__(most_holes, most_runs)
        self.most_events = most_events
        self.list = []  # the run, the number and the content of each delivered event, the oldest one first
        self.counts |= {"repeats": 0, "not-compared": 0}

    def take(self, event):
        """The answer, the findings that stand before the event, and whether it is delivered."""
        self.of_earlier_runs = 0
        gives = super().take(event)
        gives["delivered"] = isinstance(event, str) or self.judge(event, gives)
        return gives

    def statement(self, event, found):
        super().statement(event, found)
        self.of_earlier_runs = len(found)

    def judge(self, event, gives):
        entry = (event["run"], event["number"], event["content"])
        with_this_number = [each for each in self.list if each[:2] == entry[:2]]
        compared = not event.get("dropped")
        if compared and entry in with_this_number:
            self.counts["repeats"] += 1
            return False
        if compared and with_this_number:
            finding = {"find": "number-used-twice", "run": entry[0], "number": entry[1]}
            gives["findings"].insert(self.of_earlier_runs, finding)
        elif gives["answer"] != "new":
            self.counts["not-compared"] += 1
        if compared:
            self.list.append(entry)
            if len(self.list) > self.most_events:
                del self.list[0]
        return True


def play(holes, runs, most_events, events, checker=Checker):
    one = checker(holes, runs, most_events)
    return [one.take(event) for event in events], one.counts
