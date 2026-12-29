"""Check the cases in testdata/retry/ against the rules for one request to storage and its tries (ITEM-24).

Usage: python3 spikes/capture-cases/check_retry_cases.py

It works out the calls to the strategy, the tries and the end from the events of each case, and compares them with what
the case expects. It needs no storage and waits for nothing. It is no model for a library: it knows all events in
advance.
"""

import json
import pathlib
import sys

FOLDER = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "retry"
SILENCE = 30_000
# How long an attempt to get a new token may take while the old one is valid (0107, point 4).
ATTEMPT = 30_000
# With less left than this, Spruit fetches a new one (0107, point 1).
EARLY = 300_000
# No case may depend on how long the pause after a "no" is, so each one is worked out with several.
PAUSES = (2, 100, 999)
STATUS = {408: "server_error", 429: "busy", 500: "server_error", 502: "server_error", 503: "busy", 504: "server_error"}
VALUES = ("elapsed", "time_left", "failed_tries", "last_failure", "http_status", "requested_wait")
GIVEN = {"limit", "strategy", "tries"}
MAY_BE_GIVEN = {"kind", "had_token", "found_name", "ready_at", "cancel_at", "taken_at", "ended_throws"}
RENEWAL_GIVEN = GIVEN | {"old_token_until"}
KINDS = {"list_files", "read_file", "get_token"}
# A cancellation goes before these, as long as the program has not taken the error.
BEFORE_IT_IS_OUT = {"refused", "gave_up", "not_tried_again", "time_up", "no_token"}
FAULTS = {"no_connection", "host_not_found", "no_token", "broken_off"}
TRY_KEYS = {
    "after",
    "status",
    "token",
    "fault",
    "hangs",
    "requested_wait",
    "bytes_at",
    "sign_in",
    "name_found",
    "token_runs_out",
    "new_token_until",
}


# What is a whole number or null in the calls, the tries and the end that a case expects.
NUMBERS = {
    "at",
    "from",
    "to",
    "elapsed",
    "time_left",
    "failed_tries",
    "http_status",
    "requested_wait",
    "tries",
    "pauses",
    "fetch",
}


def same(want, have):
    """Whether they are the same in JSON. For Python alone, true is 1, and 1.0 is 1 too."""
    return json.dumps(want, sort_keys=True) == json.dumps(have, sort_keys=True)


class Over(Exception):
    """The request is over: the outcome and what goes with it."""

    def __init__(self, outcome, **more):
        super().__init__(outcome)
        self.end = {"outcome": outcome, **more}


class Request:
    def __init__(self, given, pause):
        self.given, self.pause = given, pause
        self.limit = given["limit"]
        self.cancel = given.get("cancel_at")
        self.is_token = given.get("kind") == "get_token"
        self.had_token, self.found_name = given.get("had_token", True), given.get("found_name", True)
        self.answers, self.events = list(given["strategy"]), list(given["tries"])
        self.now = 0
        self.failed, self.failure, self.status, self.storage_until = 0, None, None, None
        self.calls, self.sent, self.told, self.renewed = [], [], 0, 0
        self.by_ended = False
        self.signed_in, self.asks_for_token = 0, False

    # ---- Time ----

    def stopped(self):
        """The error if the program has cancelled or the time is up. A cancellation goes first (0093, point 9)."""
        if self.cancel is not None and self.now >= self.cancel:
            return Over("cancelled")
        if self.limit is not None and self.now >= self.limit:
            return Over("time_up")
        return None

    def next_stop(self):
        return min((stop for stop in (self.cancel, self.limit) if stop is not None), default=None)

    def pass_until(self, end):
        """Let the time go on until end, or for ever if it is None; the error if the request is stopped before."""
        stop = self.next_stop()
        if stop is not None and (end is None or stop <= end):
            self.now = max(self.now, stop)
            return self.stopped()
        self.now = end
        return None

    # ---- The strategy ----

    def ask(self, call):
        left = None if self.limit is None else self.limit - self.now
        asked = self.storage_until - self.now if self.storage_until and self.storage_until > self.now else None
        self.values = dict(zip(VALUES, (self.now, left, self.failed, self.failure, self.status, asked), strict=True))
        self.calls.append({"call": call, "at": self.now, **self.values})
        answer = self.answers.pop(0)
        self.now += answer.get("takes", 0)
        if answer.get("cancelled_inside"):
            self.cancel = self.now
        stop = self.stopped()
        # What the call brought goes before the limit, and an exception also before a cancellation (0104, point 2).
        if "throws" in answer:
            raise Over("threw", exception=answer["throws"])
        if stop and "give_up" in answer and stop.end["outcome"] == "cancelled":
            raise stop
        return answer

    def tell(self, result):
        """Tell the strategy how a granted wait ended; the error if it throws."""
        self.calls.append({"call": "ended", "at": self.now, "result": result, **self.values})
        self.told += 1
        thrown = self.given.get("ended_throws", {}).get(str(self.told))
        return Over("threw", exception=thrown) if thrown else None

    # ---- The request ----

    def run(self):
        try:
            if stop := self.pass_until(self.given.get("ready_at", 0)):
                raise stop
            while True:
                self.one_round()
        except Over as over:
            end = over.end
        taken = self.given.get("taken_at")
        cancelled = taken is not None and self.cancel is not None and self.cancel < taken
        if cancelled and end["outcome"] in BEFORE_IT_IS_OUT:
            end = {"outcome": "cancelled"}
        return {"calls": self.calls, "tries": self.sent, "end": {"at": self.now, "tries": len(self.sent), **end}}

    def one_round(self):
        """One granted wait and what follows from it."""
        self.renewal = None
        answer = self.ask("wait_before")
        if "give_up" in answer:
            raise Over("gave_up", last_failure=self.failure) if self.failed else Over("refused")
        try:
            allowed = self.wait_and_ask(answer)
            result, over = self.send() if allowed else ("abandoned", None)
        except Over:
            # What has ended the request stays, also if ended throws (0093, point 21; 0099, point 7; 0104, point 4).
            self.tell("abandoned")
            raise
        thrown = self.tell(result)
        answered = over and over.end["outcome"] == "answered"
        if answered:
            # The answer counted, so nothing else has ended the request (0104, point 3).
            self.by_ended = thrown is not None
            raise thrown or over
        stop = self.stopped()
        if over:
            # The failure goes before the limit, but not before a cancellation (0104, point 6).
            raise stop if stop and stop.end["outcome"] == "cancelled" else over
        if thrown:
            # After a failure, Spruit looks at the limit before it calls ended, and at a cancellation only after it (0104, point 5).
            is_up = self.limit is not None and self.now >= self.limit
            found = stop if is_up or not allowed else None
            self.by_ended = found is None
            raise found or thrown
        if stop := self.stopped() if allowed else self.pass_until(self.now + self.pause):
            raise stop
        # Spruit has the token before it asks (0090, point 5).
        if self.renewal is not None:
            self.renewed += 1
            if stop := self.pass_until(self.now + self.renewal):
                raise stop

    def wait_and_ask(self, answer):
        end = self.now + max(answer["wait"], 0)
        if stop := self.stopped():
            raise stop
        if self.limit is not None and end >= self.limit:
            raise Over("time_up")
        if stop := self.pass_until(end):
            raise stop
        if renewal := answer.get("token_runs_out"):
            if stop := self.pass_until(None if renewal["takes"] is None else self.now + renewal["takes"]):
                raise stop
            if renewal.get("fails"):
                raise Over("no_token")
        allowed = self.ask("may_send")["may_send"]
        if allowed and (stop := self.stopped()):
            raise stop
        return allowed

    def send(self):
        """One try: its result, and the end of the request if this try brings it."""
        event, start = self.events.pop(0), self.now
        end, failure, given_up = self.outcome(event, start)
        stop = self.next_stop()
        is_stopped = stop is not None and stop <= end and not event.get("before_stop")
        self.now = stop if is_stopped else end
        if self.asks_for_token:
            sign_in = event["sign_in"]
            # One that fails at once ends the try at the moment when it begins.
            if start + sign_in["at"] < self.now or (sign_in.get("fails") and not is_stopped):
                self.signed_in += 1
        if is_stopped:
            self.sent.append({"from": start, "to": stop, "given_up": True})
            raise self.stopped()
        self.sent.append({"from": start, "to": end, "given_up": given_up})
        # The name server has given an address, unless the try says otherwise.
        self.found_name = self.found_name or event.get("name_found", "status" in event)
        if failure is None:
            return "answered", Over("answered", http_status=event.get("status"))
        self.failed, self.failure = self.failed + 1, failure
        self.status = event.get("status") if failure in ("busy", "server_error") else None
        self.storage_until = end + event["requested_wait"] if "requested_wait" in event else None
        self.renewal = event.get("token_runs_out", {}).get("takes")
        worked = {"no_token": self.had_token, "host_not_found": self.found_name}.get(failure, True)
        return "failed", None if worked else Over("not_tried_again", last_failure=failure)

    def outcome(self, event, start):
        """When a try would end if nobody stopped it, its failure or None, and whether Spruit gave it up."""
        silent_from, self.asks_for_token = start, False
        sign_in = event.get("sign_in")
        moments = [(start + at, None) for at in event.get("bytes_at", [])]
        if sign_in:
            back = start + sign_in["at"] + sign_in["takes"]
            moments += [(start + sign_in["at"], back)]
        for at, back in sorted(moments, key=lambda moment: moment[0]):
            if at >= silent_from + SILENCE:
                break
            self.asks_for_token = self.asks_for_token or back is not None
            if back is not None and sign_in.get("fails"):
                return back, "no_token", False
            silent_from = at if back is None else back
            self.had_token = self.had_token or back is not None
        silent = float("inf") if self.is_token else silent_from + SILENCE
        end = float("inf") if event.get("hangs") else start + event["after"]
        if silent <= end:
            return silent, "no_answer", True
        return end, event.get("fault") or STATUS.get(event.get("status")), False


class Renewal(Request):
    """The fetch of a new token that begins while the old one is valid (0107, points 1 to 7), and one more if need be."""

    def __init__(self, given, pause):
        super().__init__({**given, "kind": "get_token"}, pause)
        self.old_until = given["old_token_until"]
        self.new_until, self.began, self.fetch, self.found_run_out = None, 0, 1, 0
        self.stopped_in_ended = False

    def old_is_valid(self):
        return self.now < self.old_until

    def ask(self, call):
        try:
            return super().ask(call)
        finally:
            # Also if the strategy throws.
            self.of_this_fetch()

    def tell(self, result):
        thrown = super().tell(result)
        if self.fetch > 1:
            self.calls[-1]["fetch"] = self.fetch
        if takes := self.given.get("ended_takes", {}).get(str(self.told), 0):
            began = self.now
            self.now += takes
            # Each by itself, since the earlier one could hide the other.
            self.stopped_in_ended |= any(
                stop is not None and began <= stop <= self.now for stop in (self.cancel, self.limit)
            )
        return thrown

    def of_this_fetch(self):
        """The time that the strategy hears of counts from the start of the fetch that it is asked about."""
        self.values["elapsed"] -= self.began
        self.calls[-1].update(self.values)
        if self.fetch > 1:
            self.calls[-1]["fetch"] = self.fetch

    def send(self):
        self.new_until = self.events[0].get("new_token_until")
        return super().send()

    def one_round(self):
        try:
            self.one_attempt()
        except Over as over:
            # This is the first look at the new token, and what counts is whether it has run out by now (0124, point 4).
            if over.end["outcome"] != "answered" or self.new_until is None or self.now < self.new_until:
                raise
            self.found_run_out += 1
            if self.old_is_valid():
                raise Over("old_token") from None
            if self.fetch > 1:
                raise
            if stop := self.stopped():
                raise stop from None
            self.fetch, self.began = 2, self.now
            self.failed, self.failure, self.status, self.storage_until = 0, None, None, None

    def one_attempt(self):
        if not self.old_is_valid():
            super().one_round()
            return
        if self.limit is not None and self.limit - self.now <= ATTEMPT:
            raise Over("old_token")
        answer = self.ask("wait_before")
        if "give_up" in answer:
            raise Over("old_token")
        if answer["wait"] > 0:
            self.tell("abandoned")
            raise Over("old_token")
        try:
            allowed = self.wait_and_ask(answer)
            result, over = self.send() if allowed else ("abandoned", None)
        except Over:
            self.tell("abandoned")
            raise
        self.tell(result)
        if over:
            raise over
        if stop := self.stopped():
            raise stop
        if self.old_is_valid():
            raise Over("old_token")

    def outcome(self, event, start):
        end, failure, given_up = super().outcome(event, start)
        cut = start + ATTEMPT
        in_time = end < cut or (end == cut and event.get("before_stop"))
        # Once the old token has run out, nothing cuts an attempt off any more.
        if cut < self.old_until and not in_time:
            return cut, "no_token", True
        return end, failure, given_up


def with_pauses(expected, pause):
    """What the case expects, with the pauses after a "no" added to its times."""

    def add(entry):
        entry = dict(entry)
        shift = entry.pop("pauses", 0) * pause
        for key in ("at", "from", "to", "elapsed"):
            if key in entry:
                entry[key] += shift
        for key in ("time_left", "requested_wait"):
            if entry.get(key) is not None:
                entry[key] -= shift
        return entry

    return {
        "calls": [add(call) for call in expected["calls"]],
        "tries": [add(sent) for sent in expected["tries"]],
        "end": add(expected["end"]),
    }


def form(case):
    """What is wrong with the form of a case, or None."""
    given = case["given"]
    if case.get("only", ".NET") != ".NET" or given.get("kind", "read_file") not in KINDS:
        return "only or kind has a value that the README does not name"
    if "only" not in case and any(answer.get("wait", 0) < 0 for answer in given["strategy"]):
        return "a wait below zero is for .NET alone"
    for answer in given["strategy"]:
        more = set(answer) - {"takes", "cancelled_inside"} - ({"token_runs_out"} if "wait" in answer else set())
        if more not in ({"wait"}, {"give_up"}, {"may_send"}, {"throws"}):
            return f"an answer of the strategy has the wrong keys: {answer}"
        if not set(answer.get("token_runs_out", {"takes": 0})) - {"fails"} == {"takes"}:
            return f"token_runs_out has the wrong keys: {answer}"
    for event in given["tries"]:
        token = given.get("kind") == "get_token"
        whole = {"token"} if token else {"status"}
        outcome = set(event) & {"status", "token", "fault"}
        if not set(event) <= TRY_KEYS | {"before_stop"} or ("after" in event) == ("hangs" in event):
            return f"a try has the wrong keys: {event}"
        if "before_stop" in event and "hangs" in event:
            return f"before_stop is there for a try without an outcome: {event}"
        if "requested_wait" in event and ("fault" in event or event.get("status") not in STATUS):
            return f"requested_wait is there without an answer after which there can be another try: {event}"
        if event.get("token", True) is not True:
            return f"token has another value than true: {event}"
        fits = "token" in event and "old_token_until" in given
        new_until = event.get("new_token_until", 0)
        if type(new_until) is not int or new_until < 0 or "new_token_until" in event and not fits:
            return f"new_token_until is a whole number from 0 on, beside a token in renewals.json: {event}"
        if "hangs" in event and outcome or "after" in event and outcome not in (whole, {"fault"}, {"status", "fault"}):
            return f"a try has no outcome, or a wrong one: {event}"
        if (
            event.get("fault", "no_token") not in FAULTS
            or "status" in event
            and event.get("fault") not in (None, "broken_off")
        ):
            return f"a try has a fault that does not fit: {event}"
        renewal = event.get("token_runs_out", {"takes": 0})
        if set(renewal) != {"takes"} or type(renewal["takes"]) is not int or renewal["takes"] < 0:
            return f"token_runs_out has the wrong keys, or no whole number: {event}"
        if token and {"bytes_at", "sign_in", "requested_wait", "status", "token_runs_out"} & set(event):
            return f"a try for a token has keys that only storage's answers have: {event}"
        if "sign_in" in event and not {"at", "takes"} <= set(event["sign_in"]) <= {"at", "takes", "fails"}:
            return f"sign_in has the wrong keys: {event}"
        if "after" in event and any(at > event["after"] for at in event.get("bytes_at", [])):
            return f"a byte comes after the outcome of its try: {event}"
        if sign_in := event.get("sign_in"):
            if sign_in.get("fails") and "hangs" not in event:
                return f"a try has an outcome beside a sign_in that fails: {event}"
            back = sign_in["at"] + sign_in["takes"]
            if any(sign_in["at"] < moment < back for moment in [*event.get("bytes_at", []), event.get("after", 0)]):
                return f"storage answers while the credential is still asked: {event}"
    return None


def renewal_form(case):
    """What is wrong with the form of a case of renewals.json, beside what holds for all cases; or None."""
    given = case["given"]
    if not RENEWAL_GIVEN <= set(given) <= RENEWAL_GIVEN | {"cancel_at", "ended_takes"}:
        return "the keys of given are not the ones that the README names"
    until = given["old_token_until"]
    if type(until) is not int or not 0 < until < EARLY:
        return "the old token has run out, or it is too early to fetch a new one"
    if type(given.get("cancel_at", 1)) is not int or given.get("cancel_at", 1) <= 0:
        return "cancel_at is no whole number above zero"
    if any(event.get("fault", "no_token") != "no_token" for event in given["tries"]):
        return "a credential fails with no_token alone"
    for event in given["tries"][:1] if until > ATTEMPT else []:
        # Whether Spruit sees the outcome or the end of the 30 seconds first has to be said, and only then.
        after = event.get("after", 0)
        if after == ATTEMPT and "before_stop" not in event or after > ATTEMPT and "before_stop" in event:
            return "before_stop does not fit to the 30 seconds"
    if any(type(takes) is not int or takes <= 0 for takes in given.get("ended_takes", {}).values()):
        return "ended_takes has a length that is no whole number above zero"
    if any(set(answer) & {"takes", "cancelled_inside", "token_runs_out"} for answer in given["strategy"]):
        return "an answer of the strategy has a key that these cases do not use"
    return form({**case, "given": {**given, "kind": "get_token"}})


def check(case, kind=Request):
    """What is wrong with a case, or None."""
    given = case["given"]
    if (
        not {"name", "description", "given", "expected"}
        <= set(case)
        <= {"name", "description", "only", "given", "expected"}
    ):
        return "its keys are not the ones that the README names"
    if kind is Request and not GIVEN <= set(given) <= GIVEN | MAY_BE_GIVEN:
        return "the keys of given are not the ones that the README names"
    if fault := form(case) if kind is Request else renewal_form(case):
        return fault
    want = case["expected"]
    for entry in [*want["calls"], *want["tries"], want["end"]]:
        if any(type(entry[key]) is not int and entry[key] is not None for key in NUMBERS & set(entry)):
            return f"a value in expected is no whole number: {entry}"
    for pause in PAUSES:
        request = kind(given, pause)
        try:
            found = request.run()
        except (IndexError, KeyError) as error:
            return f"its events do not suffice: {error!r}"
        if (
            request.answers
            or request.events
            or not {*given.get("ended_throws", {}), *given.get("ended_takes", {})}
            <= {str(n) for n in range(1, request.told + 1)}
        ):
            return "not all of its events are used"
        if request.renewed != sum("token_runs_out" in event for event in given["tries"]):
            return "a token runs out during a try that no other question follows"
        if kind is Renewal and request.found_run_out != sum("new_token_until" in event for event in given["tries"]):
            return "a new token with new_token_until is still valid when the request looks at it"
        told = [call["result"] for call in found["calls"] if call["call"] == "ended"]
        if any(told[int(number) - 1] != "answered" for number in given.get("ended_takes", {})):
            return "ended_takes is there for a call about no new token"
        if kind is Renewal and request.stopped_in_ended:
            return "the limit or a cancellation comes during a call of ended"
        if request.by_ended and "only" not in case:
            return "the exception of ended comes out, which is for .NET alone"
        below_zero = any(answer.get("wait", 0) < 0 for answer in given["strategy"])
        signs_in = any("sign_in" in event for event in given["tries"])
        if signs_in and "only" not in case:
            return "a token is fetched in the middle of a try, which is for .NET alone"
        if request.signed_in != sum("sign_in" in event for event in given["tries"]):
            return "a sign_in begins only when its try is over"
        if "only" in case and not request.by_ended and not below_zero and not signs_in:
            return "nothing in it is for .NET alone"
        expected = with_pauses(case["expected"], pause)
        for part in ("calls", "tries"):
            for number, (want, have) in enumerate(zip(expected[part], found[part], strict=False), 1):
                if not same(want, have):
                    return f"with a pause of {pause} ms, {part} {number} should be {have}"
            if len(expected[part]) != len(found[part]):
                return f"with a pause of {pause} ms, there should be {len(found[part])} {part}"
        if not same(expected["end"], found["end"]):
            return f"with a pause of {pause} ms, end should be {found['end']}"
    return None


class Looks:
    """One request and the fetches of its token (looks.json), played by the rules, with the strategy of the case."""

    LIMIT = 5_000
    PAUSE = 100

    def __init__(self, given):
        self.tokens, self.wait, self.breaker = list(given["tokens"]), given["wait"], given.get("breaker")
        self.gives_up_on = given.get("gives_up_on")
        self.now, self.fetches, self.picked, self.calls = 0, 0, None, []

    def says(self, call, about, result=None):
        """A call to the strategy. `about` is the number of a fetch, or 0 for the request."""
        entry = {"call": call, "about": "fetch", "fetch": about} if about else {"call": call, "about": "request"}
        if call == self.breaker and self.picked is None:
            self.picked = about
        if call == "may_send":
            entry["says"] = self.breaker is None or self.picked == about
        elif call == "ended" and self.picked == about:
            self.picked = None
        if result:
            entry["result"] = result
        self.calls.append(entry)
        return entry.get("says")

    def goes_out(self, about):
        while not self.says("may_send", about):
            self.says("ended", about, "abandoned")
            self.now += self.PAUSE
            if self.now >= self.LIMIT:
                raise Over("time_up")
            self.says("wait_before", about)

    def is_good(self, token):
        return token is None or token > self.now

    def look(self):
        """Fetch a token, and once more if it has run out when it comes."""
        for _ in range(2):
            self.fetches += 1
            number = self.fetches
            self.says("wait_before", number)
            if number == self.gives_up_on:
                raise Over("no_token")
            self.goes_out(number)
            token = self.tokens.pop(0)
            self.says("ended", number, "answered")
            if self.is_good(token):
                break
        return token

    def run(self):
        try:
            return self.answered()
        except Over as over:
            if over.end["outcome"] != "no_token":
                raise
        if self.is_granted:
            self.says("ended", 0, "abandoned")
        return {"calls": self.calls, "sent": None, "end": "no_token"}

    def answered(self):
        self.is_granted = False
        token = self.look()
        was_good = self.is_good(token)
        self.says("wait_before", 0)
        if self.now + self.wait >= self.LIMIT:
            raise Over("time_up")
        self.is_granted = True
        self.now += self.wait
        if was_good and not self.is_good(token):
            self.look()
        self.goes_out(0)
        self.says("ended", 0, "answered")
        return {"calls": self.calls, "sent": self.fetches, "end": "answered"}


def check_looks(case, _kind):
    """What is wrong with a case of looks.json, or None."""
    given = case["given"]
    if set(case) != {"name", "description", "given", "expected"} or not {"tokens", "wait"} <= set(given) <= {
        "tokens",
        "wait",
        "breaker",
        "gives_up_on",
    }:
        return "its keys are not the ones that the README names"
    whole = [given["wait"], *(token for token in given["tokens"] if token is not None)]
    if any(type(number) is not int or number < 0 for number in whole) or given.get("breaker", "may_send") not in (
        "wait_before",
        "may_send",
    ):
        return "a value in given is not one that the README names"
    if "gives_up_on" in given and (type(given["gives_up_on"]) is not int or "breaker" in given):
        return "gives_up_on is no whole number, or it is there beside a breaker"
    played = Looks(given)
    try:
        found = played.run()
    except IndexError:
        return "it has too few tokens"
    except Over as over:
        return f"the request ends with {over}"
    if played.tokens:
        return "it has more tokens than are fetched"
    if "gives_up_on" in given and found["end"] != "no_token":
        return "the fetch on which the strategy gives up never comes"
    for part in ("calls", "sent", "end"):
        if part not in case["expected"] or not same(case["expected"][part], found[part]):
            return f"{part} should be {found[part]}"
    return None if set(case["expected"]) == set(found) else "expected has another key"


def main():
    wrong = 0
    for file, kind, what, checks in (
        ("cases.json", Request, "one request to storage", check),
        ("renewals.json", Renewal, "a new token while an old one is valid", check),
        ("looks.json", Looks, "a look for a token before a try", check_looks),
    ):
        cases = json.loads((FOLDER / file).read_text(encoding="utf-8"))
        names = [case["name"] for case in cases]
        here = 0
        if not cases or len(set(names)) != len(names):
            here += 1
            print(f"{file}: no case, or two with the same name")
        for case in cases:
            if fault := checks(case, kind):
                here += 1
                print(f"{case['name']}: {fault}")
        print(f"{len(cases)} cases of {what}, {here} wrong")
        wrong += here
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
