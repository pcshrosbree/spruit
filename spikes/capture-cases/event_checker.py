"""What the check gives for the events of one partition, by spec/check.md, CHECK-1 to CHECK-9.

A list is a list of events, one after the other, each as ENV-3 judged it. play() says what each event brings. A hole stays a pair of numbers, so the
numbers can be as great as the format allows.
"""


class Run:
    def __init__(self, highest):
        """A run that is taken in: the numbers up to `highest` are one hole, and they are in a finding already."""
        self.first, self.highest = 1, highest
        self.holes = [[1, highest]] if highest else []
        self.reported = highest  # each number of a hole up to here was in a finding, and none above it
        self.begun = False  # an event with number 1 has arrived
        self.closed = False


class Checker:
    def __init__(self, most_holes, most_runs):
        self.most_holes, self.most_runs = most_holes, most_runs
        self.runs = {}  # in the order in which they last had an event: the furthest back is at the front
        self.failed = False  # whether an event has failed
        self.counts = dict.fromkeys(
            ("ordinary", "cloud-event", "failed", "new", "came-before", "cannot-tell", "forgotten"), 0
        )

    def take(self, event):
        """The answer for one event, and the findings that stand before it."""
        found = []
        if event == "failed":
            self.failed = True
            found.append({"find": "failed"})
        answer = event if isinstance(event, str) else self.ours(event, found)
        self.counts[answer] += 1
        return {"answer": answer, "findings": found}

    def ours(self, event, found):
        name = event["run"]
        if "earlier" in event and not (name in self.runs and self.runs[name].begun):
            self.statement(event, found)
        # Its own run (CHECK-5).
        if name not in self.runs:
            self.take_in(name, event["number"] - 1, found)
        run = self.runs[name]
        answer = self.arrive(run, event["number"])
        self.report(name, event["confirmed"], [], found)
        self.keep_holes(name, found)
        run.begun |= event["number"] == 1
        run.closed |= event.get("closing", False)
        self.touch(name)
        self.forget(name)
        return answer

    def statement(self, event, found):
        """What the event says of earlier runs (CHECK-4)."""
        if event["more"]:
            found.append({"find": "more-runs", "run": event["run"]})
        for named in event["earlier"]:
            name, last = named["run"], named["last"]
            if name not in self.runs:
                self.take_in(name, last, found)
            else:
                run = self.runs[name]
                if last > run.highest:
                    self.open_hole(run, run.highest + 1, last)
                    run.highest = last
                self.report(name, last, named["unknown"], found)
                self.keep_holes(name, found)
            self.touch(name)

    def take_in(self, name, highest, found):
        self.runs[name] = Run(highest)
        if highest:
            found.append({"find": "not-checked", "run": name, "from": 1, "to": highest})

    def open_hole(self, run, first, last):
        """The numbers are a new hole at the end, or make the last one longer."""
        if run.holes and run.holes[-1][1] == first - 1:
            run.holes[-1][1] = last
        else:
            run.holes.append([first, last])

    def arrive(self, run, number):
        if number > run.highest:
            if number > run.highest + 1:
                self.open_hole(run, run.highest + 1, number - 1)
            run.highest = number
            return "new"
        for place, (first, last) in enumerate(run.holes):
            if first <= number <= last:
                run.holes[place : place + 1] = [
                    part for part in ([first, number - 1], [number + 1, last]) if part[0] <= part[1]
                ]
                return "new"
        return "cannot-tell" if number < run.first else "came-before"

    def report(self, name, up_to, uncertain, found):
        """Everything of a hole that is above what was reported, and not above `up_to`, is in a finding now."""
        run = self.runs[name]
        for first, last in run.holes:
            at, end = max(first, run.reported + 1), min(last, up_to)
            while at <= end:
                inside = next((stretch for stretch in uncertain if stretch[0] <= at <= stretch[1]), None)
                if inside:
                    to, find = min(end, inside[1]), "given-up"
                else:
                    to, find = min([end] + [stretch[0] - 1 for stretch in uncertain if stretch[0] > at]), "missing"
                finding = {"find": find, "run": name, "from": at, "to": to}
                if find == "missing" and self.failed:
                    finding["or-failed"] = True
                found.append(finding)
                at = to + 1
        run.reported = max(run.reported, up_to)

    def keep_holes(self, name, found):
        """One hole too many: the lowest one is given up (CHECK-6)."""
        run = self.runs[name]
        if len(run.holes) > self.most_holes:
            first, last = run.holes.pop(0)
            if last > run.reported:
                found.append({"find": "not-checked", "run": name, "from": max(first, run.reported + 1), "to": last})
            run.first = last + 1

    def touch(self, name):
        self.runs[name] = self.runs.pop(name)

    def forget(self, own):
        """Too many runs: closed ones go first, then the one whose last event lies furthest back (CHECK-6)."""
        while len(self.runs) > self.most_runs:
            others = [name for name in self.runs if name != own]
            closed = [name for name in others if self.runs[name].closed]
            del self.runs[(closed or others)[0]]
            self.counts["forgotten"] += 1


def play(holes, runs, events, checker=Checker):
    one = checker(holes, runs)
    return [one.take(event) for event in events], one.counts
