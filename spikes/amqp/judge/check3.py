"""Check 3 of decision 0018 on the tool's logs: credit and takeover, by the rules in RULES.md."""

SECOND = 1_000_000  # `mono` is in microseconds
GRANTS = [1, 10, 100, 1, 10, 100, 1]  # six rounds and the probe
QUIET = 10 * SECOND
ARRIVAL = 30 * SECOND
LEAST_LISTED = 1000
TOO_MUCH = "amqp:link:transfer-limit-exceeded"

SIGN = "amqp:link:stolen"
NETWORK = ("reset", "closed", "silent")
KINDS = ("displaced", *NETWORK)
CASES = [(kind, f"{kind} {number}") for number in (1, 2, 3) for kind in KINDS]
WAIT = {"displaced": 60 * SECOND, "reset": 60 * SECOND, "closed": 60 * SECOND, "silent": 300 * SECOND}
OPENING = 60 * SECOND


class NotWhole(Exception):
    """The records aren't those of the procedure; the text says why."""


class NotValid(Exception):
    """The records are complete, but what the case is about did not happen as planned."""


def need(condition, why, error=NotWhole):
    if not condition:
        raise error(why)


# ---- credit


def credit_steps():
    yield "link-attach", None
    yield "link-open", None
    yield "window-start", 0
    yield "window-end", 0
    for i in range(1, len(GRANTS) + 1):
        yield from (("grant-start", i), ("grant-end", i), ("window-start", i), ("window-end", i))
    yield "next-event", None


class CreditWalk:
    """Follows a credit run record by record, so that an excess counts whatever comes after it."""

    def __init__(self, listed):
        self.partition, self.sequences = listed["partition"], listed["sequences"]
        self.steps = list(credit_steps())
        self.allowed = self.seen = 0
        self.last = None  # the last step's record
        self.problems, self.overlaps, self.excess = [], [], None

    def delivery(self, e):
        self.seen += 1
        need(e["ordinal"] == self.seen, f"delivery {self.seen} has the ordinal {e['ordinal']}")
        if self.seen > self.allowed:
            self.excess = {"ordinal": self.seen, "allowed": self.allowed, "n": e["n"], "utc": e["utc"]}
            return
        if self.last["event"] == "grant-start":
            self.overlaps.append({"grant": self.last["grant"], "ordinal": self.seen, "utc": e["utc"]})
        elif e["mono"] - self.last["mono"] > ARRIVAL:
            self.problems.append(f"delivery {self.seen} came too late")
        if e["sequence"] != self.sequences[self.seen - 1]:
            self.problems.append(f"delivery {self.seen} isn't the list's")

    def step(self, e):
        need(self.steps, f"{e['event']} after the last step")
        name, number = self.steps.pop(0)
        found = e["event"], e.get("grant", e.get("window"))
        need(found == (name, number), f"{found} in place of {(name, number)}")
        if name in ("link-attach", "link-open"):
            need((e["link"], e["partition"]) == (0, self.partition), f"{name}: the link is on another partition")
        elif name == "grant-start":
            need(e["credit"] == GRANTS[number - 1], f"grant {number} is of another size")
            self.allowed += e["credit"]
        elif name == "grant-end" and not e["ok"]:
            self.problems.append(f"grant {number} failed")
        elif name == "window-start" and self.seen < self.allowed:
            self.problems.append(f"grant {number}: {self.seen} deliveries in place of {self.allowed}")
        elif name == "window-end" and e["mono"] - self.last["mono"] < QUIET:
            self.problems.append(f"quiet window {number} is too short")
        elif name == "next-event" and e["sequence"] != self.sequences[self.seen]:
            self.problems.append("the list's next event wasn't there at the end")
        self.last = e

    def ending(self, e):
        need(e.get("link", 0) == 0, "a link ended that isn't the run's")
        if not e["afterObservation"]:
            self.problems.append(f"{e['event']} during the run")
        elif self.steps:
            self.problems.append(f"{e['event']} before the last step")

    def follow(self, events):
        for e in events:
            if e["event"] == "delivery":
                need(self.last is not None, "a delivery before the link began to open")
                self.delivery(e)
                if self.excess:
                    return
            elif e["event"] in ("link-close", "connection-close"):
                self.ending(e)
            else:
                self.step(e)
        need(not self.steps, "the run ended early")


def credit_run(log, listed):
    """One credit run: excess, no verdict or clear."""
    limit = any(e["event"] == "link-close" and e["condition"] == TOO_MUCH for e in log.events)
    start = log.start
    if start is None or start["mode"] != "credit":
        return {"outcome": "no verdict", "why": [log.fault or "not a credit run"]}
    unfit = []
    if start["autoCredit"]:
        unfit.append("automatic credit is on")
    if listed is None or len(listed["sequences"]) < LEAST_LISTED or listed["partition"] != start["partition"]:
        unfit.append(f"there is no list of {LEAST_LISTED} events of this partition")
    if unfit:
        return {"outcome": "no verdict", "why": unfit}
    walk, why = CreditWalk(listed), []
    try:
        walk.follow(log.events)
    except NotWhole as e:
        why.append(str(e))
    result = {"overlaps": walk.overlaps, "transferLimitExceeded": limit}
    if walk.excess:
        return {"outcome": "excess", "delivery": walk.excess, **result}
    why += walk.problems + [log.fault] * bool(log.fault)
    why += [f"{len(walk.overlaps)} deliveries came while a grant was being made"] * bool(walk.overlaps)
    return {"outcome": "no verdict" if why else "clear", "why": why, **result}


def credit_outcome(outcomes):
    """The table of the first and the second run: an outcome, or None if a second run is due."""
    if outcomes[0] == "clear":
        return "clear"
    if len(outcomes) < 2:
        return None
    return {("excess", "excess"): "a blocker", ("no verdict", "clear"): "clear"}.get(tuple(outcomes), "open")


# ---- takeover


def split_cases(events):
    """The records of each case. They come one after the other, each with an end."""
    rest = list(events)
    for kind, case in CASES:
        ends = [i for i, e in enumerate(rest) if e["event"] == "case-end"]
        need(ends, f"{case} has no end")
        own, rest = rest[: ends[0] + 1], rest[ends[0] + 1 :]
        need(all(e["case"] == case for e in own), f"{case}: a record of another case")
        yield kind, case, own
    need(not rest, "records after the last case")


def plan(kind):
    """The steps of a case, each with the field that says whether it worked."""
    yield ("connect", "first"), "ok"
    yield ("open-start", "first"), None
    yield ("open-end", "first"), "ok"
    yield ("first-delivery", "first"), "came"
    if kind == "displaced":
        yield ("connect", "challenger"), "ok"
    yield ("still-open", None), "open"
    if kind == "displaced":
        yield ("open-start", "challenger"), None
        yield ("open-end", "challenger"), "ok"
        yield ("first-delivery", "challenger"), "came"
    else:
        yield ("relay", None), "error"
    if kind == "silent":
        yield ("relay-end", None), None
    yield ("case-end", None), None


def worked(e, says):
    return says is None or (e["error"] is None if says == "error" else e[says])


def follow_case(kind, case, events):
    """The records of the steps by name. Raises NotValid if one says that it did not work."""
    steps = [e for e in events if e["event"] not in ("notice", "no-notice")]
    found = {}
    for (name, receiver), says in plan(kind):
        e = steps.pop(0) if steps else {"event": None}
        need((e["event"], e.get("receiver")) == (name, receiver), f"{case}: {e['event']} in place of {name}")
        found[name, receiver] = e
        if not worked(e, says):
            need([s["event"] for s in steps] == ["case-end"], f"{case}: it went on after {name} had failed")
            raise NotValid(f"{case}: {name} of {receiver or 'the case'} failed")
    return found


def endings(case, events, steps, due):
    """The first receiver's notices by origin. Where there is none, a record says so at the end."""
    result = {}
    for origin in ("link", "connection"):
        own = [e for e in events if e.get("receiver") == "first" and e.get("origin") == origin]
        notices = [e for e in own if e["event"] == "notice"]
        none = [e for e in own if e["event"] == "no-notice"]
        need(len(none) == (not notices), f"{case}: it isn't clear if the {origin} gave notice")
        need(all(e["n"] > steps["open-end", "first"]["n"] for e in own), f"{case}: a notice before the opening")
        need(all(e["mono"] >= due for e in none), f"{case}: the {origin}'s silence was noted too early")
        result[origin] = notices
    return result


def takeover_case(kind, case, events):
    """The conditions of the link's notices that count, for a valid case. A log that isn't whole is found out
    first: only then is it asked whether the case is valid."""
    doubts = []

    def valid(condition, why):
        if not condition:
            doubts.append(f"{case}: {why}")

    fault = events[-1]["fault"]
    need(fault is None, f"{case}: it broke off: {fault}", NotValid)
    known = {("first", "link"), ("first", "connection"), ("challenger", "link"), ("challenger", "connection")}
    said = [(e["receiver"], e["origin"]) for e in events if e["event"] in ("notice", "no-notice")]
    need(set(said) <= known, f"{case}: a notice from nobody that is known")
    steps = follow_case(kind, case, events)
    end = steps["case-end", None]
    first = steps["open-start", "first"]
    via = "hub" if kind == "displaced" else "relay"
    need(steps["connect", "first"]["via"] == via, f"{case}: the receiver didn't come through the {via}")
    if kind == "displaced":
        begins, opened = steps["open-start", "challenger"], steps["open-end", "challenger"]
        event = steps["first-delivery", "challenger"]
        need(begins["epoch"] == first["epoch"] + 1, f"{case}: the epochs aren't E and E + 1")
        place = begins["group"], begins["partition"]
        valid(place == (first["group"], first["partition"]), "the challenger is somewhere else")
        need(steps["connect", "challenger"]["via"] == "hub", f"{case}: the challenger didn't go to the hub")
        valid(opened["mono"] - begins["mono"] <= OPENING, "the challenger opened too late")
        valid(event["mono"] - opened["mono"] <= OPENING, "the challenger's event came too late")
        base = opened
    else:
        # The relay's record follows its action, so the ending can come before it.
        begins, base = steps["still-open", None], steps["relay", None]
        need(base["action"] == kind, f"{case}: the relay did something else")
        used = base["connections"] == 1 and base["passedBytes"] > 0
        valid(used, "the receiver's connection wasn't the relay's only one")
    due = base["mono"] + WAIT[kind]
    need(end["mono"] >= due, f"{case}: the wait was too short")
    found = endings(case, events, steps, due)
    for origin, notices in found.items():
        valid(all(e["n"] > begins["n"] for e in notices), f"the {origin} ended before the case began")
    if kind == "silent":
        held = steps["relay-end", None]
        need(held["mono"] >= due, f"{case}: the relay let go too early")
        valid(held["passedBytes"] == 0, "the relay let something pass")
        valid(not held["endedReceiver"], "the relay ended the connection")
    in_time = {origin: [e for e in notices if e["mono"] <= due] for origin, notices in found.items()}
    if kind in ("reset", "closed"):
        valid(in_time["link"] or in_time["connection"], "no notice of an ending in time")
    need(not doubts, "; ".join(doubts), NotValid)
    return {e["condition"] for e in in_time["link"] if e["condition"]}


def takeover_run(log):
    """The valid cases of a whole run as (kind, conditions), and why the others aren't valid."""
    if log.fault or log.start["mode"] != "takeover":
        return [], [log.fault or "not a takeover run"]
    valid, invalid = [], []
    try:
        for kind, case, events in split_cases(log.events):
            try:
                valid.append((kind, takeover_case(kind, case, events)))
            except NotValid as e:
                invalid.append(str(e))
    except NotWhole as e:
        return [], [str(e)]
    return valid, invalid


def takeover_outcome(valid):
    """The table over all valid cases: an outcome, or None if the run has to be repeated."""
    network = set().union(*(conditions for kind, conditions in valid if kind != "displaced"))
    displaced = [conditions for kind, conditions in valid if kind == "displaced"]
    good = [c for c in displaced if SIGN in c and SIGN not in network]
    failed = [c for c in displaced if c not in good]
    if not {kind for kind, _ in valid} >= set(NETWORK):
        return None
    if len(failed) >= 2:
        return "open, another sign" if all(c - network for c in failed) else "a blocker"
    return "distinguishable" if len(good) >= 3 and not failed else None
