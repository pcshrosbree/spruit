"""Tests of judge.py: which logs belong together, and each check from its files to the printed outcome."""

import contextlib
import io
import json
import tempfile
import unittest
from pathlib import Path

import judge
from test_check3 import LISTED, credit, takeover
from test_memory import LARGE, memory, steady


def named(run, name, second, **settings):
    run.start |= {"run": name, "utc": f"2026-12-24T00:00:0{second}.0000000+00:00", **settings}
    return run


class CommandTests(unittest.TestCase):
    def call(self, check, *runs):
        with tempfile.TemporaryDirectory() as folder:
            paths = []
            for i, run in enumerate(runs):
                path = Path(folder) / f"{i}.jsonl"
                path.write_bytes(run if isinstance(run, bytes) else run.data())
                paths.append(str(path))
            listed = Path(folder) / "list.json"
            listed.write_text(json.dumps(LISTED), encoding="utf-8")
            extra = ["--list", str(listed)] if check == "credit" else []
            out, err = io.StringIO(), io.StringIO()
            with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
                code = judge.main([check, *extra, *paths])
        return code, json.loads(out.getvalue()) if code == 0 else err.getvalue()

    def outcome(self, check, *runs):
        code, said = self.call(check, *runs)
        self.assertEqual(code, 0, said)
        return said["outcome"]

    def refused(self, why, *runs, check="memory"):
        code, said = self.call(check, *runs)
        self.assertEqual(code, 2)
        self.assertIn(why, said)

    def test_one_sound_run_of_each_check_is_enough(self):
        self.assertEqual(self.outcome("memory", memory(LARGE)), "no growth")
        self.assertEqual(self.outcome("credit", credit()), "clear")
        self.assertEqual(self.outcome("takeover", takeover()), "distinguishable")

    def test_a_repeat_is_asked_for_and_read(self):
        def leak(name, utc):
            return named(memory(LARGE, managed=steady(9, LARGE)), name, utc)

        self.assertIn("unfinished", self.outcome("memory", leak("a", "1")))
        self.assertEqual(self.outcome("memory", leak("a", "1"), leak("b", "2")), "evidence of a leak")
        excess = [named(credit(extra_in=2), name, name) for name in "12"]
        self.assertIn("unfinished", self.outcome("credit", excess[0]))
        self.assertEqual(self.outcome("credit", *excess), "a blocker")
        short = [named(takeover(), name, name).drop(event="case-end") for name in "12"]
        self.assertIn("unfinished", self.outcome("takeover", short[0]))
        self.assertEqual(self.outcome("takeover", *short), "open")

    def test_logs_that_do_not_belong_together(self):
        first, second = named(memory(), "a", "1").drop(reading=40), named(memory(), "b", "2")
        self.assertEqual(self.outcome("memory", first, second), "no growth")
        self.refused("one repeat", first, second, named(memory(), "c", "3"))
        self.refused("no start", first, b"")
        self.refused("different kinds", first, named(takeover(), "b", "2", bodyBytes=1024))
        self.refused("differ in library", first, named(memory(), "b", "2", library="other"))
        self.refused("a run and then its repeat", first, named(memory(), "a", "2"))
        self.refused("a run and then its repeat", second, first)
        self.refused("a run and then its repeat", first, named(memory(), "b", "1"))

    def test_a_time_in_another_form_is_refused(self):
        for utc in ("2026-12-24T00:00:00Z", "2026-12-24T00:00:00.500Z", "2026-12-24T01:00:00.0000000+01:00"):
            run = memory()
            run.start["utc"] = utc
            self.refused("utc", run)

    def test_a_repeat_has_the_settings_of_its_own_kind_too(self):
        excess = named(credit(extra_in=2), "a", "1")
        elsewhere = named(credit(), "b", "2", partition="1")
        self.refused("differ in partition", excess, elsewhere, check="credit")
        self.refused("differ in autoCredit", excess, named(credit(), "b", "2", autoCredit=True), check="credit")

    def test_a_repeat_that_the_rules_do_not_ask_for_is_refused(self):
        stolen = named(takeover(network="amqp:link:stolen"), "b", "2")
        self.refused("knows no repeat", named(takeover(), "a", "1"), stolen, check="takeover")
        self.refused("knows no repeat", named(memory(), "a", "1"), named(memory(), "b", "2"))
        self.refused("knows no repeat", named(credit(), "a", "1"), named(credit(), "b", "2"), check="credit")

    def test_a_planted_leak_gives_no_verdict_on_the_library(self):
        self.refused("planted", memory(leak="managed steady 9"))

    def test_a_file_that_is_not_there(self):
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(judge.main(["memory", "/nowhere/at/all"]), 2)


if __name__ == "__main__":
    unittest.main()
