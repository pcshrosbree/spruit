"""Apply the rules for checks 2 (memory) and 3 (credit and takeover) of decision 0018 to the tool's logs.

    judge.py memory LOG [LOG]
    judge.py credit --list LIST LOG [LOG]
    judge.py takeover LOG [LOG]

Logs are given in the order in which the runs were made: the first run, and its repeat if the rules ask
for one. The rules are in RULES.md beside this file; this program adds none of its own. It prints one JSON
object: the outcome, how each run was read, and the numbers behind it. If the rules ask for a repeat that
isn't there, the outcome is "unfinished". Exit code 0: an outcome. 2: the logs can't belong together, or
can't be read.
"""

import argparse
import json
import re
import sys

import records
from check3 import credit_outcome, credit_run, takeover_outcome, takeover_run
from memory import memory_outcome, memory_run

# With a fixed width and no other offset, the order of two texts is that of their times.
UTC = re.compile(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}\+00:00")


class Misuse(Exception):
    """The logs given can't belong together."""


def together(logs):
    """The logs are two runs with the same settings, given in the order in which they were made."""
    if len(logs) > 2:
        raise Misuse("the rules know a first run and one repeat")
    starts = [log.start for log in logs]
    if None in starts:
        raise Misuse("a log has no start that can be read, so nothing says what it belongs to")
    if len({s["mode"] for s in starts}) > 1:
        raise Misuse("the logs are of different kinds")
    for name in (*records.SHARED, *records.START_OF[starts[0]["mode"]]):
        if len({s[name] for s in starts}) > 1:
            raise Misuse(f"the logs differ in {name}")
    if not all(UTC.fullmatch(s["utc"]) for s in starts):
        raise Misuse("a start's utc isn't in the form that the page of rules gives")
    if len(starts) == 2 and (starts[0]["run"] == starts[1]["run"] or starts[0]["utc"] >= starts[1]["utc"]):
        raise Misuse("the logs aren't a run and then its repeat")


def read_runs(check, logs, listed):
    """How each run is read, and the outcome of all of them together: None if a repeat is due."""
    if check == "takeover":
        read = [takeover_run(log) for log in logs]
        runs = [{"valid": [(k, sorted(c)) for k, c in valid], "invalid": invalid} for valid, invalid in read]
        return runs, takeover_outcome([case for valid, _ in read for case in valid])
    if check == "credit":
        runs = [credit_run(log, listed) for log in logs]
        return runs, credit_outcome([run["outcome"] for run in runs])
    runs = [memory_run(log) for log in logs]
    return runs, memory_outcome(runs)


def judge(check, logs, listed=None):
    together(logs)
    if check == "memory" and any(log.start.get("leak", "none") != "none" for log in logs):
        raise Misuse("a run with a planted leak says nothing about the library")
    if len(logs) == 2 and read_runs(check, logs[:1], listed)[1] is not None:
        raise Misuse("the first run has an outcome of its own, and the page of rules knows no repeat for it")
    runs, outcome = read_runs(check, logs, listed)
    if check == "takeover" and outcome is None and len(logs) == 2:
        outcome = "open"
    start = logs[0].start
    return {
        "check": check,
        "library": f"{start['library']} {start['version']}",
        "bodyBytes": start["bodyBytes"],
        "outcome": outcome or "unfinished: the run has to be repeated",
        "runs": runs,
    }


def main(argv):
    parser = argparse.ArgumentParser(description="Apply the rules for checks 2 and 3 to the tool's logs.")
    commands = parser.add_subparsers(dest="check", required=True)
    for name in ("memory", "credit", "takeover"):
        command = commands.add_parser(name)
        command.add_argument("logs", nargs="+")
        if name == "credit":
            command.add_argument("--list", required=True)
    args = parser.parse_args(argv)
    try:
        listed = records.read_list(args.list) if args.check == "credit" else None
        result = judge(args.check, [records.read_file(p) for p in args.logs], listed)
    except (Misuse, OSError) as e:
        print(f"judge.py: {e}", file=sys.stderr)
        return 2
    print(json.dumps(result, indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
