"""Check 2 of decision 0018 on the tool's logs: does memory still grow? By the rules in RULES.md."""

from dataclasses import dataclass

STEP = 50_000  # events between two readings
SERIES = ("managedBytes", "mallocBytes")


@dataclass(frozen=True)
class Plan:
    """What a run with one body size consists of, and the growth, in bytes for each event, that is too much."""

    readings: int
    limits: dict

    @property
    def warm(self):
        return self.readings * 3 // 10


PLANS = {
    1024: Plan(40, {"managedBytes": 0.5, "mallocBytes": 0.5}),
    65536: Plan(20, {"managedBytes": 5, "mallocBytes": 1}),
}


def growth(values, plan):
    """The lower of the last two readings less the lower of the two after the warm-up, for each event."""
    late, early = min(values[-2:]), min(values[plan.warm : plan.warm + 2])
    return (late - early) / (STEP * (plan.readings - 1 - plan.warm))


def problems(log, plan):
    """Why the log can't be read as one complete run without an interruption."""
    names = [e["event"] for e in log.events if e["event"] != "token-renewed"]
    readings = [e for e in log.events if e["event"] == "memory"]
    opened = [(e["link"], e["partition"]) for e in log.events if e["event"] == "link-open"]
    size = log.start["bodyBytes"]
    if log.fault:
        yield log.fault
    if log.start["allocator"] != "glibc":
        yield "the allocator isn't glibc's"
    if not opened or sorted(opened) != [(i, str(i)) for i in range(log.start["partitions"])]:
        yield "it doesn't have one link for each partition"
    if [(e["reading"], e["events"]) for e in readings] != [(i, i * STEP) for i in range(plan.readings + 1)]:
        yield "its readings aren't those of the plan"
    if any(
        (e["smallestBody"], e["largestBody"], e["bodyBytes"]) != (size, size, e["events"] * size) for e in readings[1:]
    ):
        yield "it received bodies of another size"
    if log.start["leak"] == "none" and any(e["leaked"] for e in readings):
        yield "it kept memory on purpose without saying so"
    if any(e["event"].endswith("-close") and not e["afterObservation"] for e in log.events):
        yield "a link or the connection ended during the run"
    order = [n for n in names if not n.endswith("-close")]
    if order != ["link-open"] * len(opened) + ["memory"] * len(readings) or names[: len(order)] != order:
        yield "its records aren't in the order of the plan"


def memory_run(log):
    """One run: no verdict, growing or not growing, with the numbers."""
    if log.start is None or log.start["mode"] != "memory":
        return {"outcome": "no verdict", "why": [log.fault or "not a memory run"]}
    plan = PLANS.get(log.start["bodyBytes"])
    if plan is None:
        return {"outcome": "no verdict", "why": ["there is no limit for this body size"]}
    if why := list(problems(log, plan)):
        return {"outcome": "no verdict", "why": why}
    readings = [e for e in log.events if e["event"] == "memory"]
    grown = {name: growth([e[name] for e in readings], plan) for name in SERIES}
    late, early = readings[-1], readings[plan.warm]
    return {
        "outcome": "growing" if any(grown[n] > plan.limits[n] for n in SERIES) else "not growing",
        "growing": [n for n in SERIES if grown[n] > plan.limits[n]],
        "growth": grown,
        "limits": plan.limits,
        "allocatedForEachEvent": (late["allocatedBytes"] - early["allocatedBytes"])
        / (late["events"] - early["events"]),
        "wireForEachEvent": (late["wireBytes"] - early["wireBytes"]) / (late["events"] - early["events"]),
        "planted": log.start["leak"],
    }


def memory_outcome(runs):
    """The table of the first and the second run: an outcome, or None if a second run is due."""
    first = runs[0]["outcome"]
    if first == "not growing":
        return "no growth"
    if len(runs) < 2:
        return None
    second = runs[1]["outcome"]
    if first == "no verdict" and second == "not growing":
        return "no growth"
    if first == second == "growing" and set(runs[0]["growing"]) & set(runs[1]["growing"]):
        return "evidence of a leak"
    return "open"
