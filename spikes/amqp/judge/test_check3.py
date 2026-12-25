"""Tests of check3.py. The runs are written out here from RULES.md, not from the program's constants."""

import json
import unittest

import check3
import records
from test_records import start

SECOND = 1_000_000
SEQUENCES = [i + i // 50 for i in range(1000)]  # with holes, as a hub can have them
LISTED = {"partition": "x", "sequences": SEQUENCES}


class Run:
    """A run's records. Every one goes through the strict reader, as the tool's will."""

    def __init__(self, mode, **settings):
        self.start = start(mode) | settings
        self.events, self.now = [], 0

    def add(self, event, after=0, **fields):
        self.now += round(after * SECOND)
        self.events.append({"kind": "evidence", "event": event, "utc": "t", "mono": self.now, **fields})
        return self.events[-1]

    def find(self, **fields):
        return next(e for e in self.events if all(e.get(k) == v for k, v in fields.items()))

    def drop(self, **fields):
        self.events.remove(self.find(**fields))
        return self

    def data(self, cut=None):
        events = [{**e, "n": i} for i, e in enumerate(self.events, 1)]
        run = {"kind": "run", "result": "evidence recorded", "evidenceRecords": len(events), "evidenceDropped": 0}
        lines = [self.start, *events, run][:cut]
        return b"".join(json.dumps(line).encode() + b"\n" for line in lines)

    def log(self, cut=None):
        return records.read(self.data(cut))


def credit(extra_in=None, arrival=0.01, window=10, overlap=None, **settings):
    """A credit run. The hub sends one event more in quiet window `extra_in`."""
    run = Run("credit", autoCredit=False, **settings)
    run.add("link-attach", link=0, partition="x")
    run.add("link-open", link=0, partition="x")
    got = 0

    def deliver(after):
        nonlocal got
        got += 1
        run.add("delivery", after, ordinal=got, sequence=SEQUENCES[got - 1])

    def quiet(number):
        run.add("window-start", window=number)
        if number == extra_in:
            deliver(1)
        run.add("window-end", window - (number == extra_in), window=number)

    quiet(0)
    for number, size in enumerate((1, 10, 100, 1, 10, 100, 1), 1):
        run.add("grant-start", grant=number, credit=size)
        if number == overlap:
            deliver(0)
        run.add("grant-end", grant=number, ok=True, exception=None)
        for i in range(size - (number == overlap)):
            deliver(arrival if i == 0 else 0)
        quiet(number)
    run.add("next-event", sequence=SEQUENCES[got])
    run.add("link-close", link=0, afterObservation=True, condition=None, exception=None)
    run.add("connection-close", afterObservation=True, condition=None, exception=None)
    return run


class CreditTests(unittest.TestCase):
    def outcome(self, run, cut=None, listed=LISTED):
        return check3.credit_run(run.log(cut), listed)["outcome"]

    def why(self, run, listed=LISTED):
        result = check3.credit_run(run.log(), listed)
        self.assertEqual(result["outcome"], "no verdict", result)
        return " ".join(result["why"])

    def test_the_procedure_with_no_excess_is_clear(self):
        run = credit()
        self.assertEqual(sum(e["event"] == "delivery" for e in run.events), 223)
        self.assertEqual(self.outcome(run), "clear")

    def test_one_event_too_many_in_any_window_is_an_excess(self):
        for window in range(8):
            result = check3.credit_run(credit(extra_in=window).log(), LISTED)
            allowed = [0, 1, 11, 111, 112, 122, 222, 223][window]
            self.assertEqual((result["outcome"], result["delivery"]["allowed"]), ("excess", allowed))

    def test_an_excess_counts_whatever_comes_after_it(self):
        run = credit(extra_in=2)
        place = [e["event"] for e in run.events].index("delivery", 0)
        extra = next(i for i, e in enumerate(run.events) if e.get("ordinal") == 12)
        self.assertGreater(extra, place)
        self.assertEqual(self.outcome(run, cut=extra + 2), "excess")  # the start line and that delivery
        self.assertEqual(self.outcome(run, cut=extra + 1), "no verdict")
        self.assertEqual(check3.credit_run(records.read(run.data(extra + 2) + b"\xc3"), LISTED)["outcome"], "excess")

    def test_an_excess_counts_though_a_later_record_names_another_partition(self):
        run = credit(extra_in=2)
        extra = next(i for i, e in enumerate(run.events) if e.get("ordinal") == 12)
        run.events.insert(extra + 1, run.events[extra] | {"event": "link-open", "link": 0, "partition": "y"})
        self.assertEqual(self.outcome(run), "excess")

    def test_the_run_has_one_link_and_it_is_link_0(self):
        for event in ("link-attach", "link-open", "link-close"):
            run = credit()
            run.find(event=event)["link"] = 1
            self.assertEqual(self.outcome(run), "no verdict", event)

    def test_an_excess_needs_the_right_experiment_and_a_whole_beginning(self):
        automatic = credit(extra_in=0)
        automatic.start["autoCredit"] = True
        self.assertIn("automatic credit", self.why(automatic))
        lost = credit(extra_in=2).drop(ordinal=3)
        self.assertIn("ordinal", self.why(lost))
        again = credit(extra_in=2)
        again.find(ordinal=2)["ordinal"] = 1
        self.assertIn("delivery 2 has the ordinal 1", self.why(again))
        no_start = check3.credit_run(records.read(b"\n" + credit(extra_in=0).data()), LISTED)
        self.assertEqual(no_start["outcome"], "no verdict")
        other = credit(extra_in=0)
        other.start = start("takeover")
        self.assertIn("line 2", self.why(other))
        whole = Run("takeover").log()
        self.assertIn("not a credit run", check3.credit_run(whole, LISTED)["why"])

    def test_a_delivery_in_the_window_before_its_grant_is_an_excess(self):
        run = credit()
        moved = run.find(ordinal=2)
        run.events.remove(moved)
        end = run.events.index(run.find(event="window-end", window=1))
        run.events.insert(end, moved | {"mono": run.events[end]["mono"]})
        self.assertEqual(self.outcome(run), "excess")

    def test_every_step_has_to_be_there_once_and_in_order(self):
        steps = [e for e in credit().events if e["event"] not in ("delivery", "link-close", "connection-close")]
        self.assertEqual(len(steps), 33)
        for step in steps:
            key = {k: step[k] for k in ("event", "grant", "window") if k in step}
            self.assertNotEqual(self.outcome(credit().drop(**key)), "clear", key)
            run = credit()
            run.events.insert(run.events.index(run.find(**key)), dict(run.find(**key)))
            self.assertNotEqual(self.outcome(run), "clear", key)
        run = credit()
        run.find(event="grant-start", grant=2)["credit"] = 11
        self.assertIn("another size", self.why(run))
        late = credit()
        late.events.append(late.find(event="next-event") | {"mono": late.now})
        self.assertIn("after the last step", self.why(late))

    def test_a_grant_that_failed_or_was_not_used_up_gives_no_verdict(self):
        run = credit()
        run.find(event="grant-end", grant=3)["ok"] = False
        self.assertIn("grant 3 failed", self.why(run))
        self.assertIn("grant 7: 222 deliveries in place of 223", self.why(credit().drop(ordinal=223)))

    def test_the_times_hold_to_the_microsecond(self):
        self.assertEqual(self.outcome(credit(arrival=30)), "clear")
        self.assertIn("too late", self.why(credit(arrival=30.000001)))
        self.assertEqual(self.outcome(credit(window=10)), "clear")
        self.assertIn("too short", self.why(credit(window=9.999999)))

    def test_an_overlap_gives_no_verdict_and_all_are_reported(self):
        result = check3.credit_run(credit(overlap=3).log(), LISTED)
        self.assertEqual((result["outcome"], result["overlaps"][0]["grant"]), ("no verdict", 3))
        self.assertEqual(self.outcome(credit(overlap=1)), "no verdict")

    def test_the_deliveries_have_to_be_the_lists_first(self):
        run = credit()
        run.find(ordinal=5)["sequence"] += 1
        self.assertIn("delivery 5 isn't the list's", self.why(run))
        run = credit()
        run.find(event="next-event")["sequence"] += 1
        self.assertIn("next event", self.why(run))

    def test_the_link_has_to_be_on_the_partition_of_the_run(self):
        for event in ("link-attach", "link-open"):
            run = credit()
            run.find(event=event)["partition"] = "1"
            self.assertIn("on another partition", self.why(run))

    def test_the_list_has_to_be_long_enough_and_of_the_partition(self):
        self.assertIn("no list", self.why(credit(), None))
        self.assertIn("no list", self.why(credit(), LISTED | {"partition": "1"}))
        self.assertIn("no list", self.why(credit(), LISTED | {"sequences": SEQUENCES[:999]}))

    def test_a_run_that_stops_early_or_starts_with_a_delivery_gives_no_verdict(self):
        run = credit()
        del run.events[-3:]  # the second reading and both endings
        self.assertIn("ended early", self.why(run))
        run = credit(extra_in=0)
        run.events.insert(0, run.find(ordinal=1) | {"mono": 0})
        self.assertIn("before the link began to open", self.why(run))

    def test_a_delivery_while_the_link_opens_is_an_excess(self):
        run = credit(extra_in=0)
        early = run.find(ordinal=1)
        run.events.remove(early)
        run.events.insert(1, early | {"mono": 0})
        self.assertEqual([e["event"] for e in run.events[:3]], ["link-attach", "delivery", "link-open"])
        self.assertEqual(self.outcome(run), "excess")

    def test_an_ending_in_the_run_gives_no_verdict(self):
        for event in ("link-close", "connection-close"):
            run = credit()
            run.find(event=event)["afterObservation"] = False
            self.assertIn(f"{event} during the run", self.why(run))
            run = credit()
            close = run.find(event=event)
            run.events.remove(close)
            run.events.insert(5, close | {"mono": run.events[5]["mono"]})
            self.assertIn(f"{event} before the last step", self.why(run))

    def test_only_the_links_own_word_says_that_it_got_too_much(self):
        for event, expected in (("link-close", True), ("connection-close", False)):
            run = credit(extra_in=1)
            run.find(event=event)["condition"] = "amqp:link:transfer-limit-exceeded"
            self.assertEqual(check3.credit_run(run.log(), LISTED)["transferLimitExceeded"], expected)

    def test_the_table_of_two_runs(self):
        table = {
            ("clear",): "clear",
            ("excess",): None,
            ("no verdict",): None,
            ("excess", "excess"): "a blocker",
            ("excess", "clear"): "open",
            ("excess", "no verdict"): "open",
            ("no verdict", "clear"): "clear",
            ("no verdict", "excess"): "open",
            ("no verdict", "no verdict"): "open",
        }
        for outcomes, expected in table.items():
            self.assertEqual(check3.credit_outcome(list(outcomes)), expected, outcomes)


def takeover(
    displaced=("amqp:link:stolen",) * 3, network=None, silent=None, origin="link", failed=(), after=1, network_after=1
):
    """A takeover run. `failed` maps a case to the event that did not work, if any."""
    run = Run("takeover")
    failed = dict(failed)
    for number in (1, 2, 3):
        for kind in ("displaced", "reset", "closed", "silent"):
            case = f"{kind} {number}"
            condition = {"displaced": displaced[number - 1], "silent": silent}.get(kind, network)
            one_case(
                run, kind, case, condition, kind != "silent" or silent, origin, failed.get(case), after, network_after
            )
    return run


def one_case(run, kind, case, condition, notice, origin, fails, after, network_after):
    place = {"group": "g", "partition": "3"}
    run.add(
        "connect", case=case, receiver="first", via="hub" if kind == "displaced" else "relay", ok=fails != "connect"
    )
    if fails == "connect":
        run.add("case-end", case=case, fault=None)
        return
    run.add("open-start", case=case, receiver="first", epoch=10, **place)
    if fails == "open-end":
        run.add("open-end", case=case, receiver="first", ok=False)
        run.add("case-end", case=case, fault=None)
        return
    run.add("open-end", case=case, receiver="first", ok=True)
    run.add("first-delivery", case=case, receiver="first", came=True)
    if kind == "displaced":
        run.add("connect", case=case, receiver="challenger", via="hub", ok=True)
    run.add("still-open", case=case, open=True)
    wait = 300 if kind == "silent" else 60
    if kind == "displaced":
        run.add("open-start", case=case, receiver="challenger", epoch=11, **place)
        run.add("open-end", case=case, receiver="challenger", ok=True)
        run.add("first-delivery", case=case, receiver="challenger", came=True)
    else:
        error = "refused" if fails == "relay" else None
        run.add("relay", case=case, action=kind, connections=1, passedBytes=900, error=error)
        if fails == "relay":
            run.add("case-end", case=case, fault=None)
            return
    silent = ["link", "connection"]
    if notice:
        after = after if kind == "displaced" else network_after
        run.add("notice", after, case=case, receiver="first", origin=origin, condition=condition, exception=None)
        silent.remove(origin)
        wait -= after
    run.add("no-notice", max(wait, 0), case=case, receiver="first", origin=silent[0])
    for name in silent[1:]:
        run.add("no-notice", case=case, receiver="first", origin=name)
    if kind == "silent":
        run.add("relay-end", case=case, passedBytes=0, endedReceiver=False)
    run.add("case-end", case=case, fault=None)


class TakeoverTests(unittest.TestCase):
    def outcome(self, *runs):
        valid = [case for run in runs for case in check3.takeover_run(run.log())[0]]
        return check3.takeover_outcome(valid)

    def valid(self, run):
        cases, why = check3.takeover_run(run.log())
        return len(cases), " ".join(why)

    def test_the_sign_three_times_and_never_elsewhere_is_distinguishable(self):
        self.assertEqual(self.valid(takeover()), (12, ""))
        self.assertEqual(self.outcome(takeover()), "distinguishable")

    def test_displacements_that_say_nothing_of_their_own_are_a_blocker(self):
        self.assertEqual(self.outcome(takeover([None] * 3)), "a blocker")
        self.assertEqual(self.outcome(takeover(["amqp:link:stolen", None, None])), "a blocker")
        self.assertEqual(self.outcome(takeover(["x"] * 3, network="x")), "a blocker")
        self.assertEqual(self.outcome(takeover(["x", None, "x"])), "a blocker")
        self.assertEqual(self.outcome(takeover(origin="connection")), "a blocker")

    def test_the_sign_in_a_network_case_is_no_sign(self):
        self.assertEqual(self.outcome(takeover(silent="amqp:link:stolen")), "a blocker")
        self.assertEqual(self.outcome(takeover(network="amqp:link:stolen")), "a blocker")

    def test_other_conditions_of_their_own_leave_it_open(self):
        self.assertEqual(self.outcome(takeover(["x", "y", "x"], network="z")), "open, another sign")

    def test_one_failed_displacement_or_a_missing_kind_asks_for_the_repeat(self):
        one = takeover(["amqp:link:stolen", "amqp:link:stolen", None])
        self.assertIsNone(self.outcome(one))
        self.assertIsNone(self.outcome(one, takeover()))
        for conditions in (("amqp:link:stolen",) * 3, (None,) * 3, ("x",) * 3):
            no_closed = takeover(conditions, failed={f"closed {i}": "relay" for i in (1, 2, 3)})
            self.assertEqual(self.valid(no_closed)[0], 9)
            self.assertIsNone(self.outcome(no_closed))
        no_closed = takeover(failed={f"closed {i}": "relay" for i in (1, 2, 3)})
        self.assertEqual(self.outcome(no_closed, takeover()), "distinguishable")
        no_displaced = takeover(failed={"displaced 1": "open-end"})
        self.assertIsNone(self.outcome(no_displaced))

    def test_a_record_that_is_lost_voids_the_run_and_not_just_its_case(self):
        for event in {e["event"] for e in takeover().events}:
            self.assertEqual(self.valid(takeover().drop(event=event))[0], 0, event)
        run = takeover()
        run.events.pop()
        self.assertIn("silent 3 has no end", self.valid(run)[1])
        run = takeover()
        run.events.append(dict(run.events[0]) | {"mono": run.now})
        self.assertIn("after the last case", self.valid(run)[1])
        self.assertEqual(check3.takeover_run(takeover().log(cut=-1))[0], [])
        self.assertEqual(check3.takeover_run(Run("credit").log())[0], [])

    def test_a_step_that_failed_voids_only_its_case(self):
        self.assertEqual(self.valid(takeover(failed={"reset 1": "relay"}))[0], 11)
        self.assertEqual(self.valid(takeover(failed={"reset 1": "open-end"}))[0], 11)
        steps = [
            ({"event": "first-delivery", "receiver": "first"}, {"came": False}),
            ({"event": "still-open"}, {"open": False}),
            ({"event": "open-end", "receiver": "challenger"}, {"ok": False}),
            ({"event": "first-delivery", "receiver": "challenger"}, {"came": False}),
        ]
        for fields, change in steps:
            run = takeover()
            step = run.find(case="displaced 1", **fields)
            step.update(change)
            # It went on after the failure, unless that was the last step before the end.
            last = fields == {"event": "first-delivery", "receiver": "challenger"}
            self.assertEqual(self.valid(run)[0], 11 if last else 0, fields)
            end = run.events.index(run.find(case="displaced 1", event="case-end"))
            del run.events[run.events.index(step) + 1 : end]
            self.assertEqual(self.valid(run)[0], 11, fields)

    def test_the_steps_have_to_come_in_order(self):
        own = [e for e in takeover().events if e["case"] == "displaced 1" and "notice" not in e["event"]]
        for i in range(len(own) - 1):
            run = takeover()
            a, b = (run.events.index(run.find(**{k: v for k, v in e.items() if k != "n"})) for e in own[i : i + 2])
            run.events[a], run.events[b] = (
                run.events[b] | {"mono": run.events[a]["mono"]},
                run.events[a] | {"mono": run.events[b]["mono"]},
            )
            self.assertEqual(self.valid(run)[0], 0, own[i])

    def test_an_ending_before_the_case_began_is_not_the_cases(self):
        run = takeover()
        notice = run.find(case="reset 1", event="notice")
        run.events.remove(notice)
        begin = run.events.index(run.find(case="reset 1", event="still-open"))
        run.events.insert(begin, notice | {"mono": run.events[begin]["mono"]})
        count, why = self.valid(run)
        self.assertEqual(count, 11)
        self.assertIn("ended before the case began", why)
        opening = run.events.index(run.find(case="reset 1", event="open-end"))
        run.events.insert(opening, run.events.pop(begin) | {"mono": run.events[opening]["mono"]})
        self.assertEqual(self.valid(run)[0], 0)

    def test_an_ending_may_come_before_the_relays_own_record(self):
        for kind in ("reset", "closed", "silent"):
            for before, count in (("relay", 12), ("still-open", 11)):
                run = takeover(silent="amqp:connection:forced")
                case = f"{kind} 2"
                early = [e for e in run.events if e["event"] == "notice" and e["case"] == case]
                self.assertTrue(early, case)
                run.events = [e for e in run.events if e not in early]
                place = run.events.index(run.find(case=case, event=before))
                run.events[place:place] = [e | {"mono": run.events[place]["mono"]} for e in early]
                self.assertEqual(self.valid(run)[0], count, (kind, before))

    def test_silence_is_noted_only_when_the_wait_is_over(self):
        for case, wait in (("displaced 1", 60), ("reset 1", 60), ("silent 1", 300)):
            for early, expected in ((0, 12), (1, 0)):
                run = takeover()
                base = run.find(case=case, event="open-end" if "displaced" in case else "relay")
                record = run.find(case=case, event="no-notice")
                self.assertEqual(record["mono"], base["mono"] + wait * SECOND)
                record["mono"] -= early
                self.assertEqual(self.valid(run)[0], expected, (case, early))

    def test_the_wait_and_the_relays_silence_have_to_last(self):
        for event in ("case-end", "relay-end"):
            run = takeover()
            for e in run.events[run.events.index(run.find(case="silent 3", event="no-notice")) :]:
                e["mono"] -= 1
            self.assertEqual(self.valid(run)[0], 0, event)
        run = takeover()
        run.find(case="silent 1", event="relay-end")["passedBytes"] = 1
        self.assertEqual(self.valid(run)[0], 11)

    def test_the_wait_has_to_last_though_both_gave_notice(self):
        for early, expected in ((0, 12), (1, 0)):
            run = takeover()
            silence = run.find(case="silent 3", event="case-end")
            both = run.find(case="reset 1", event="no-notice")
            both.update(event="notice", condition=None, exception=None)
            end = run.find(case="reset 1", event="case-end")
            for e in (both, end):
                e["mono"] -= early
            self.assertGreater(silence["mono"], end["mono"])
            self.assertEqual(self.valid(run)[0], expected, early)

    def test_the_relay_has_to_hold_until_the_wait_is_over(self):
        run = takeover()
        held = run.find(case="silent 1", event="relay-end")
        run.events.remove(held)
        place = run.events.index(run.find(case="silent 1", event="no-notice"))
        relay = run.find(case="silent 1", event="relay")
        run.events.insert(place, held | {"mono": relay["mono"] + 299 * SECOND})
        self.assertEqual(self.valid(run)[0], 0)

    def test_a_record_of_another_case_in_between_voids_the_run(self):
        run = takeover()
        place = run.events.index(run.find(case="reset 2", event="no-notice"))
        run.events.insert(place, run.events[place] | {"case": "reset 1"})
        self.assertIn("reset 2: a record of another case", self.valid(run)[1])

    def test_the_challengers_times_hold_to_the_microsecond(self):
        for event in ("open-end", "first-delivery"):
            for more, expected in ((0, 12), (1, 11)):
                run = takeover()
                place = run.events.index(run.find(case="displaced 1", event=event, receiver="challenger"))
                for e in run.events[place:]:
                    e["mono"] += 60 * SECOND + more
                self.assertEqual(self.valid(run)[0], expected, (event, more))

    def test_the_sign_counts_until_a_minute_after_the_opening(self):
        self.assertEqual(self.outcome(takeover(after=60)), "distinguishable")
        self.assertEqual(self.outcome(takeover(after=60.000001)), "a blocker")

    def test_a_network_ending_counts_until_the_wait_is_over(self):
        self.assertEqual(self.valid(takeover(network_after=60))[0], 12)
        late = takeover(network="amqp:link:stolen", network_after=60.000001)
        count, why = self.valid(late)
        self.assertEqual(count, 6)  # the displaced and the silent ones
        self.assertIn("no notice of an ending in time", why)
        for after, expected in ((300, {"x"}), (300.000001, set())):
            run = takeover(silent="x", network_after=after)
            cases = [c for kind, c in check3.takeover_run(run.log())[0] if kind == "silent"]
            self.assertEqual(cases, [expected] * 3, after)

    def test_who_was_connected_where_has_to_be_what_the_case_is_about(self):
        for case, fields, change, expected in [
            ("displaced 1", {"event": "open-start", "receiver": "challenger"}, {"partition": "4"}, 11),
            ("displaced 1", {"event": "open-start", "receiver": "challenger"}, {"group": "h"}, 11),
            ("displaced 1", {"event": "connect", "receiver": "challenger"}, {"via": "relay"}, 0),
            ("displaced 1", {"event": "connect", "receiver": "first"}, {"via": "relay"}, 0),
            ("reset 1", {"event": "connect", "receiver": "first"}, {"via": "hub"}, 0),
            ("reset 1", {"event": "relay"}, {"connections": 2}, 11),
            ("reset 1", {"event": "relay"}, {"connections": 0}, 11),
            ("reset 1", {"event": "relay"}, {"passedBytes": 0}, 11),
        ]:
            run = takeover()
            run.find(case=case, **fields).update(change)
            self.assertEqual(self.valid(run)[0], expected, (case, fields, change))

    def test_a_lost_record_voids_the_run_though_its_case_is_not_valid_either(self):
        run = takeover()
        run.find(case="displaced 1", event="open-start", receiver="challenger")["partition"] = "4"
        self.assertEqual(self.valid(run)[0], 11)
        run.drop(case="displaced 1", event="no-notice")
        self.assertEqual(self.valid(run)[0], 0)
        run = takeover()
        run.find(case="reset 1", event="relay")["connections"] = 2
        run.drop(case="reset 1", event="no-notice")
        self.assertEqual(self.valid(run)[0], 0)

    def test_a_case_may_have_notices_of_all_four_kinds(self):
        run = takeover()
        end = run.events.index(run.find(case="displaced 1", event="case-end"))
        for origin in ("link", "connection"):
            notice = {
                "event": "notice",
                "receiver": "challenger",
                "origin": origin,
                "condition": None,
                "exception": None,
            }
            run.events.insert(end, run.events[end] | notice)
        self.assertEqual(self.valid(run)[0], 12)

    def test_a_relay_that_ended_the_connection_was_not_silent(self):
        run = takeover()
        run.find(case="silent 2", event="relay-end")["endedReceiver"] = True
        count, why = self.valid(run)
        self.assertEqual(count, 11)
        self.assertIn("the relay ended the connection", why)

    def test_a_case_that_broke_off_voids_only_itself(self):
        run = takeover()
        end = run.events.index(run.find(case="silent 3", event="case-end"))
        begin = run.events.index(run.find(case="silent 3", event="open-end"))
        run.events[end]["fault"] = "SocketException"
        del run.events[begin:end]
        count, why = self.valid(run)
        self.assertEqual(count, 11)
        self.assertIn("it broke off: SocketException", why)

    def test_a_challenger_that_cannot_connect_voids_only_its_case(self):
        run = takeover()
        step = run.find(case="displaced 1", event="connect", receiver="challenger")
        step["ok"] = False
        end = run.events.index(run.find(case="displaced 1", event="case-end"))
        del run.events[run.events.index(step) + 1 : end]
        self.assertEqual(self.valid(run)[0], 11)
        self.assertEqual(self.valid(takeover(failed={"reset 1": "connect"}))[0], 11)

    def test_the_epochs_have_to_follow_each_other(self):
        for epoch in (10, 12):
            run = takeover()
            run.find(case="displaced 1", receiver="challenger", event="open-start")["epoch"] = epoch
            self.assertEqual(self.valid(run)[0], 0)

    def test_a_challengers_notice_is_not_the_displaced_receivers(self):
        run = takeover([None] * 3)
        for number in (1, 2, 3):
            place = run.events.index(run.find(case=f"displaced {number}", event="case-end"))
            notice = {"receiver": "challenger", "origin": "link", "condition": "amqp:link:stolen", "exception": None}
            run.events.insert(place, run.events[place] | {"event": "notice"} | notice)
        self.assertEqual((self.valid(run)[0], self.outcome(run)), (12, "a blocker"))
        run.find(event="notice", receiver="challenger")["receiver"] = "somebody"
        self.assertEqual(self.valid(run)[0], 0)

    def test_a_network_case_needs_the_relays_own_action_and_a_notice(self):
        run = takeover()
        run.find(case="reset 1", event="relay")["action"] = "closed"
        self.assertEqual(self.valid(run)[0], 0)
        run = takeover()
        notice = run.find(case="reset 1", event="notice")
        run.events.remove(notice)
        other = run.find(case="reset 1", event="no-notice")
        run.events.insert(run.events.index(other), other | {"origin": "link"})
        self.assertEqual(self.valid(run)[0], 11)


if __name__ == "__main__":
    unittest.main()
