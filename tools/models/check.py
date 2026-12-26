"""Check a model in spec/models/ with TLC, the model checker of TLA+.

usage: check.py --jar TLA2TOOLS.JAR [--short] LIST.json [name-prefix ...]

A list names the cases of a model. Each case has a name, a module, the values of its
constants, and the promises to check, and it says what has to come out: "pass", or the name of
the promise that has to be reported as broken. A case that is broken on purpose shows that the
promise can fail at all. A case that takes longer than about 15 seconds is marked "slow", and
--short leaves it out.

The cases run one after another. The exit code is 0 if each came out as expected, 1 if one did
not, and 2 if a run could not be judged.
"""

import argparse
import hashlib
import json
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path

JAR_SHA256 = "936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88"
JAR_URL = "https://github.com/tlaplus/tlaplus/releases/download/v1.7.4/tla2tools.jar"


def judge(log, code, properties):
    """Say what a log of TLC reports: "pass", the broken promise, or None if it says neither.

    TLC ends with 0, or with 12 (an invariant) or 13 (a property) after a complete
    counterexample. A log that breaks off does not end with "Finished", and counts as neither. So
    does one that says two things at once, or something else than its exit code.
    """
    lines = log.strip().splitlines()
    if not lines or not re.fullmatch(r"Finished in .+ at \(.+\)", lines[-1]) or "threw an unexpected" in log:
        return None
    results = {("pass", 0)} if "No error has been found" in log else set()
    results |= {(name, 12) for name in re.findall(r"Invariant (\w+) is violated", log)}
    results |= {(name, 13) for name in re.findall(r"Action property (\w+) is violated", log)}
    if "Temporal properties were violated" in log:
        # TLC does not name a property about what happens in the end, so a case has only one.
        results.add((properties[0] if len(properties) == 1 else None, 13))
    if len(results) != 1:
        return None
    name, expected_code = results.pop()
    # A pass is one only if the last count says that no state was left to look at.
    left = re.findall(r"distinct states found, ([\d,]+) states left on queue", log)
    if name == "pass" and left[-1:] != ["0"]:
        return None
    return name if code == expected_code else None


def settings(case, constants):
    """Write TLC's settings file for one case."""
    lines = ["SPECIFICATION Spec", "CHECK_DEADLOCK FALSE", "CONSTANTS"]
    lines += [f"  {k} {v}" if str(v).startswith("<-") else f"  {k} = {v}" for k, v in constants.items()]
    lines += [f"INVARIANT {name}" for name in case["invariants"]]
    lines += [f"PROPERTY {name}" for name in case["properties"]]
    return "\n".join(lines) + "\n"


def run(case, constants, folder, jar, memory, workers):
    """Run TLC on one case and return its log and its exit code."""
    with tempfile.TemporaryDirectory(prefix="spruit-model-") as scratch:
        config = Path(scratch, "case.cfg")
        config.write_text(settings(case, constants), encoding="utf-8")
        # In a case that has to fail, TLC looks for the failure along the way. In a case that has
        # to pass, looking once at the end is enough, and far quicker.
        when = "final" if case["expect"] == "pass" else "default"
        command = ["java", f"-Xmx{memory}", "-XX:+UseParallelGC", f"-Djava.io.tmpdir={scratch}"]
        command += ["-cp", str(jar.resolve()), "tlc2.TLC", "-workers", str(workers), "-lncheck", when]
        command += ["-metadir", str(Path(scratch, "states")), "-config", str(config)]
        command += [f"{case['module']}.tla"]
        # TLC runs in the model's folder: given a path to the model that begins at the root, it does not
        # find settings that are elsewhere.
        done = subprocess.run(
            command, cwd=folder, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, check=False
        )
        return done.stdout, done.returncode


def main(arguments=None):
    """Run the chosen cases and return the exit code."""
    parser = argparse.ArgumentParser(description="Check a model in spec/models/ with TLC.")
    parser.add_argument("--jar", type=Path, required=True, help=f"TLC 1.7.4, from {JAR_URL}")
    parser.add_argument("--memory", default="4g", help="the most memory for Java's heap (default: 4g)")
    parser.add_argument("--workers", type=int, default=4, help="threads of TLC (default: 4)")
    parser.add_argument("--short", action="store_true", help="leave out the cases that the list marks as slow")
    parser.add_argument("--log", action="store_true", help="show TLC's own report, with the steps to a broken promise")
    parser.add_argument("list", type=Path, help="the list of cases, such as spec/models/retry/waits.json")
    parser.add_argument("prefix", nargs="*", help="run only the cases whose names begin like this")
    chosen = parser.parse_args(arguments)

    if hashlib.sha256(chosen.jar.read_bytes()).hexdigest() != JAR_SHA256:
        print(f"{chosen.jar} is not TLC 1.7.4 from {JAR_URL}")
        return 2
    cases = json.loads(chosen.list.read_text(encoding="utf-8"))
    if any(case.get("slow", True) is not True for case in cases["cases"]):
        print("a case is marked slow with true, or not at all")
        return 2
    chosen_cases = [case for case in cases["cases"] if not (chosen.short and case.get("slow"))]
    names = [case["name"] for case in chosen_cases]
    unknown = [p for p in chosen.prefix if not any(name.startswith(p) for name in names)]
    if unknown or not names:
        kind = "short case" if chosen.short else "case"
        print(f"no {kind} begins with {', '.join(unknown)}" if unknown else f"the list has no {kind}s")
        return 2

    different = 0
    for case in chosen_cases:
        if chosen.prefix and not case["name"].startswith(tuple(chosen.prefix)):
            continue
        promises = case["invariants"] + case["properties"]
        if not promises or case["expect"] not in ["pass", *promises]:
            print(f"{case['name']}: it checks nothing, or not what it expects")
            return 2
        constants = {**cases["constants"][case["module"]], **case["constants"]}
        begun = time.monotonic()
        log, code = run(case, constants, chosen.list.parent, chosen.jar, chosen.memory, chosen.workers)
        result = judge(log, code, case["properties"])
        if result is None or chosen.log:
            print(log)
        if result is None:
            print(f"{case['name']}: TLC ended with {code}, and its log has no result")
            return 2
        found = re.findall(r"([\d,]+) distinct states found", log)
        as_expected = result == case["expect"]
        different += not as_expected
        print(
            f"{'as expected' if as_expected else 'DIFFERENT  '} {case['name']:36}"
            f" expected {case['expect']:12} got {result:12}"
            f" {found[-1] if found else '?':>10} states {time.monotonic() - begun:5.0f} s",
            flush=True,
        )
    print(f"different from expected: {different}")
    return 1 if different else 0


if __name__ == "__main__":
    sys.exit(main())
