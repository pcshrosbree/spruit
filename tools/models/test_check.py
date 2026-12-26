"""Tests of check.py: what it takes for a result, and what it refuses. They need no Java."""

import contextlib
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check

END = (
    "\n9 states generated, 5 distinct states found, 0 states left on queue.\nFinished in 03s at (2026-12-25 20:00:00)\n"
)


class Judge(unittest.TestCase):
    """A log counts only if it is whole and says what its exit code says."""

    def test_a_whole_log_without_an_error_passes(self):
        self.assertEqual(check.judge("No error has been found." + END, 0, []), "pass")

    def test_a_log_that_breaks_off_is_no_result(self):
        self.assertIsNone(check.judge("No error has been found.", 0, []))
        self.assertIsNone(check.judge("Error: Invariant P1 is violated.", 12, []))

    def test_a_search_that_is_not_complete_is_no_result(self):
        self.assertIsNone(
            check.judge("No error has been found." + END.replace("found, 0 states", "found, 3 states"), 0, [])
        )

    def test_only_the_last_count_says_that_the_search_is_complete(self):
        unfinished = END.replace("found, 0 states", "found, 3 states")
        self.assertIsNone(check.judge("No error has been found." + END.splitlines()[1] + unfinished, 0, []))

    def test_a_wrong_exit_code_is_no_result(self):
        self.assertIsNone(check.judge("No error has been found." + END, 1, []))
        self.assertIsNone(check.judge("Error: Invariant P1 is violated." + END, 1, []))
        self.assertIsNone(check.judge("Error: Invariant P1 is violated." + END, 0, []))

    def test_a_broken_promise_is_named(self):
        self.assertEqual(check.judge("Error: Invariant P1 is violated." + END, 12, []), "P1")
        self.assertEqual(check.judge("Error: Action property P15 is violated." + END, 13, ["P15"]), "P15")

    def test_a_property_without_a_name_counts_only_if_it_is_alone(self):
        log = "Error: Temporal properties were violated." + END
        self.assertEqual(check.judge(log, 13, ["P11"]), "P11")
        self.assertIsNone(check.judge(log, 13, ["P11", "P12"]))

    def test_a_log_that_says_two_things_is_no_result(self):
        both = "No error has been found.\nError: Invariant P1 is violated." + END
        self.assertIsNone(check.judge(both, 0, []))
        self.assertIsNone(check.judge(both, 12, []))

    def test_a_promise_has_the_exit_code_of_its_kind(self):
        self.assertIsNone(check.judge("Error: Invariant P1 is violated." + END, 13, []))
        self.assertIsNone(check.judge("Error: Action property P15 is violated." + END, 12, ["P15"]))

    def test_a_line_after_the_end_is_no_result(self):
        self.assertIsNone(check.judge("No error has been found." + END + "Killed", 0, []))

    def test_an_exception_is_no_result(self):
        self.assertIsNone(check.judge("TLC threw an unexpected exception.\nNo error has been found." + END, 0, []))


class Run(unittest.TestCase):
    """TLC finds the model, the settings and itself, wherever the list and the jar are."""

    def test_tlc_starts_in_the_folder_of_the_model(self):
        started = {}

        def start(command, cwd, **_):
            started.update(command=command, cwd=cwd, settings=Path(command[command.index("-config") + 1]).read_text())
            return check.subprocess.CompletedProcess(command, 0, stdout="log")

        real, check.subprocess.run = check.subprocess.run, start
        self.addCleanup(setattr, check.subprocess, "run", real)
        case = {"module": "M", "invariants": ["P1"], "properties": ["P2"], "expect": "pass"}
        self.assertEqual(check.run(case, {"A": 1, "B": "<- C"}, Path("/models"), Path("x.jar"), "1g", 1), ("log", 0))
        self.assertEqual((started["command"][-1], started["cwd"]), ("M.tla", Path("/models")))
        self.assertTrue(Path(started["command"][started["command"].index("-cp") + 1]).is_absolute())
        self.assertIn("  A = 1\n  B <- C\nINVARIANT P1\nPROPERTY P2\n", started["settings"])


class Main(unittest.TestCase):
    """The program refuses what it could not judge."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.jar = Path(folder.name, "tla2tools.jar")
        self.jar.write_bytes(b"not the tool")
        self.list = Path(folder.name, "list.json")
        self.hash, self.run = check.JAR_SHA256, check.run
        self.addCleanup(setattr, check, "JAR_SHA256", self.hash)
        self.addCleanup(setattr, check, "run", self.run)

    def start(
        self, *prefixes, expect="pass", log="No error has been found." + END, code=0, cases=1, trusted=True, **more
    ):
        case = {
            "name": "one",
            "module": "M",
            "constants": {},
            "invariants": ["P1"],
            "properties": [],
            "expect": expect,
            **more,
        }
        self.list.write_text(json.dumps({"constants": {"M": {}}, "cases": [case] * cases}), encoding="utf-8")
        if trusted:
            check.JAR_SHA256 = check.hashlib.sha256(self.jar.read_bytes()).hexdigest()
        check.run = lambda *_: (log, code)
        with contextlib.redirect_stdout(io.StringIO()):
            return check.main(["--jar", str(self.jar), str(self.list), *prefixes])

    def test_a_result_as_expected_is_0_and_another_is_1(self):
        self.assertEqual(self.start(), 0)
        self.assertEqual(self.start(expect="P1"), 1)

    def test_another_jar_is_refused(self):
        self.assertEqual(self.start(trusted=False), 2)

    def test_an_empty_list_is_refused(self):
        self.assertEqual(self.start(cases=0), 2)

    def test_short_leaves_out_the_slow_cases_and_no_other(self):
        case = {"module": "M", "constants": {}, "invariants": ["P1"], "properties": [], "expect": "pass"}
        cases = [{"name": "quick", **case}, {"name": "long", **case, "slow": True}, {"name": "last", **case}]
        self.start()  # sets the checksum
        self.list.write_text(json.dumps({"constants": {"M": {}}, "cases": cases}), encoding="utf-8")
        for options, names in (([], ["quick", "long", "last"]), (["--short"], ["quick", "last"])):
            ran = []

            def run(case, *_, ran=ran):
                ran.append(case["name"])
                return "No error has been found." + END, 0

            check.run = run
            with contextlib.redirect_stdout(io.StringIO()):
                self.assertEqual(check.main(["--jar", str(self.jar), *options, str(self.list)]), 0)
            self.assertEqual(ran, names)

    def test_a_list_of_slow_cases_has_no_short_ones(self):
        self.assertEqual(self.start("--short", slow=True), 2)

    def test_a_mark_that_is_not_true_is_refused(self):
        self.assertEqual(self.start(slow="false"), 2)
        self.assertEqual(self.start(slow=False), 2)

    def test_a_prefix_that_no_case_has_is_refused(self):
        self.assertEqual(self.start("two"), 2)

    def test_a_case_that_expects_a_promise_it_does_not_check_is_refused(self):
        self.assertEqual(self.start(expect="P2"), 2)

    def test_a_log_without_a_result_is_refused(self):
        self.assertEqual(self.start(log="", code=0), 2)


if __name__ == "__main__":
    unittest.main()
