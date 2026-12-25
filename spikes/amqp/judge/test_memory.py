"""Tests of memory.py. The runs and the limits are written out here from RULES.md, not from its constants."""

import unittest

from memory import memory_outcome, memory_run
from test_check3 import Run

SMALL, LARGE = 1024, 65536
READINGS = {SMALL: 40, LARGE: 20}
WARM = {SMALL: 12, LARGE: 6}


def memory(body=SMALL, managed=None, native=None, links=1, **settings):
    """A run whose series are functions of the reading; without one, memory stays as it is."""
    settings = {"allocator": "glibc", "leak": "none", "bodyBytes": body, "partitions": links} | settings
    run = Run("memory", **settings)
    for link in range(links):
        run.add("link-open", link=link, partition=str(link))
    for i in range(READINGS[body] + 1):
        run.add(
            "memory",
            after=1,
            reading=i,
            leaked=0,
            events=i * 50_000,
            bodyBytes=i * 50_000 * body,
            smallestBody=body if i else 0,
            largestBody=body if i else 0,
            wireBytes=i * 50_000 * (body + 100),
            managedBytes=1_000_000 + round(managed(i) if managed else 0),
            mallocBytes=4_000_000 + round(native(i) if native else 0),
            restBytes=-5,
            allocatedBytes=i * 50_000 * 800,
            residentBytes=1,
            committedBytes=1,
            mallocFreeBytes=1,
            collection=2 * i,
            threads=9,
        )
    for link in range(links):
        run.add("link-close", link=link, afterObservation=True, condition=None, exception=None)
    run.add("connection-close", afterObservation=True, condition=None, exception=None)
    return run


def steady(rate, body):
    return lambda i: rate * 50_000 * max(0, i - WARM[body])


def result(run):
    return memory_run(run.log())


class GrowthTests(unittest.TestCase):
    LIMITS = {(SMALL, "managed"): 0.5, (SMALL, "native"): 0.5, (LARGE, "managed"): 5, (LARGE, "native"): 1}
    FIELD = {"managed": "managedBytes", "native": "mallocBytes"}

    def test_each_series_has_its_own_limit_for_each_body_size(self):
        for (body, series), limit in self.LIMITS.items():
            over = result(memory(body, **{series: steady(limit * 1.01, body)}))
            self.assertEqual((over["outcome"], over["growing"]), ("growing", [self.FIELD[series]]), (body, series))
            at = result(memory(body, **{series: steady(limit, body)}))
            self.assertEqual((at["outcome"], at["growing"]), ("not growing", []), (body, series))
            self.assertAlmostEqual(at["growth"][self.FIELD[series]], limit)

    def test_a_leak_in_steps_or_near_the_end_is_growth(self):
        for body in (SMALL, LARGE):
            n, warm = READINGS[body], WARM[body]
            total = 50_000 * (n - warm) * 6
            steps = memory(body, managed=lambda i, w=warm, m=n, t=total: t * (max(0, i - w) * 5 // (m - w)) / 5)
            late = memory(body, managed=lambda i, m=n, t=total: t if i >= m - 1 else 0)
            self.assertEqual([result(r)["outcome"] for r in (steps, late)], ["growing", "growing"], body)

    def test_what_the_rule_is_blind_to(self):
        for body in (SMALL, LARGE):
            n, warm = READINGS[body], WARM[body]
            last_only = memory(body, managed=lambda i, m=n: 1e9 * (i == m))
            warm_up = memory(body, managed=lambda i, w=warm: 1e7 * min(i, w))
            swings = memory(body, managed=lambda i: 1e7 * (i % 2))
            for run in (last_only, warm_up, swings):
                self.assertEqual(result(run)["outcome"], "not growing", body)

    def test_a_peak_at_the_end_of_the_warm_up_hides_nothing(self):
        for body in (SMALL, LARGE):
            leak, warm = steady(7, body), WARM[body]
            peak = memory(body, managed=lambda i, k=leak, w=warm: k(i) + 1e9 * (i == w))
            self.assertEqual(result(peak)["outcome"], "growing", body)

    def test_the_numbers_beside_the_outcome(self):
        read = result(memory(LARGE, links=3))
        self.assertEqual((read["allocatedForEachEvent"], read["wireForEachEvent"]), (800, LARGE + 100))


class WholeTests(unittest.TestCase):
    def refused(self, run, why):
        read = result(run) if isinstance(run, Run) else memory_run(run)
        self.assertEqual(read["outcome"], "no verdict")
        self.assertTrue(any(why in w for w in read["why"]), read)
        self.assertEqual(len(read["why"]), 1, read)

    def test_a_run_with_several_links_is_read(self):
        self.assertEqual(result(memory(LARGE, links=32))["outcome"], "not growing")

    def test_settings(self):
        self.refused(memory(allocator="musl"), "glibc")
        self.refused(memory(links=0), "one link for each partition")
        self.refused(memory(partitions=2), "one link for each partition")
        run = memory()
        run.start["bodyBytes"] = 2048
        self.refused(run, "no limit for this body size")

    def test_another_kind_of_log_or_none(self):
        self.refused(Run("takeover").log(), "not a memory run")
        self.refused(memory().log(cut=0), "no run line")

    def test_a_log_that_breaks_off(self):
        self.refused(memory().log(cut=-1), "no run line")

    def test_the_readings_are_those_of_the_plan(self):
        for change in ({"reading": 6}, {"events": 250_001, "bodyBytes": 250_001 * SMALL}):
            run = memory()
            run.find(reading=5).update(change)
            self.refused(run, "readings aren't those of the plan")
        self.refused(memory().drop(reading=40), "readings aren't those of the plan")

    def test_the_bodies_have_to_be_of_the_runs_size(self):
        size, total = SMALL, 5 * 50_000 * SMALL
        for change in ({"smallestBody": size - 1}, {"largestBody": size + 1}, {"bodyBytes": total + 1}):
            run = memory()
            run.find(reading=5).update(change)
            self.refused(run, "bodies of another size")

    def test_each_link_has_to_read_a_partition_of_its_own(self):
        run = memory(LARGE, links=3)
        run.find(event="link-open", link=2)["partition"] = "1"
        self.refused(run, "one link for each partition")

    def test_memory_kept_on_purpose_has_to_be_in_the_start(self):
        run = memory()
        run.find(reading=40)["leaked"] = 256
        self.refused(run, "kept memory on purpose")
        self.assertEqual(result(memory(leak="managed steady 1"))["outcome"], "not growing")

    def test_an_ending_during_the_run(self):
        for event in ("link-close", "connection-close"):
            run = memory()
            run.find(event=event)["afterObservation"] = False
            self.refused(run, "ended during the run")

    def test_the_order(self):
        early = memory()
        close = early.find(event="link-close")
        early.events.remove(close)
        early.events.insert(5, close | {"mono": early.events[4]["mono"]})
        self.refused(early, "order of the plan")
        late = memory()
        opened = late.find(event="link-open")
        late.events.remove(opened)
        late.events.insert(1, opened | {"mono": late.events[0]["mono"]})
        self.refused(late, "order of the plan")


class OutcomeTests(unittest.TestCase):
    def test_the_table(self):
        still = {"outcome": "not growing", "growing": []}
        managed = {"outcome": "growing", "growing": ["managedBytes"]}
        native = {"outcome": "growing", "growing": ["mallocBytes"]}
        both = {"outcome": "growing", "growing": ["managedBytes", "mallocBytes"]}
        none = {"outcome": "no verdict"}
        for runs, expected in [
            ([still], "no growth"),
            ([managed], None),
            ([none], None),
            ([managed, managed], "evidence of a leak"),
            ([managed, both], "evidence of a leak"),
            ([managed, native], "open"),
            ([managed, still], "open"),
            ([managed, none], "open"),
            ([none, still], "no growth"),
            ([none, managed], "open"),
            ([none, none], "open"),
        ]:
            self.assertEqual(memory_outcome(runs), expected, runs)


if __name__ == "__main__":
    unittest.main()
