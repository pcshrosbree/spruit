"""Check the cases in testdata/settings/ against decision 0059, points 4 and 5: which addresses of a container and which
names of a hub Spruit refuses, by the text as the program gave it.

Usage: python3 spikes/capture-cases/check_setting_cases.py [FOLDER]

It opens no connection.
"""

import json
import pathlib
import re
import sys

FOLDER = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "settings"
KEYS = {"description", "value", "refused"}
# Without a port and without capital letters in the scheme: the decision names neither, so no case may depend on them.
ADDRESS = re.compile(r"https://[A-Za-z0-9.-]+(?:/\$?[A-Za-z0-9-]+)+")
HUB = re.compile(r"[A-Za-z0-9._-]+")
# The same with those two. A case that only this one takes would settle what the decision leaves open.
LEFT_OPEN = re.compile(r"[Hh][Tt][Tt][Pp][Ss]://[A-Za-z0-9.-]+(?::[0-9]+)?(?:/\$?[A-Za-z0-9-]+)+")
RULES = {"addresses.json": (ADDRESS, LEFT_OPEN), "hubs.json": (HUB, HUB)}


def fault(case, rule, left_open):
    """What is wrong with a case."""
    if set(case) != KEYS:
        return "its keys are not the ones that the README names"
    if [type(case[key]) for key in ("description", "value", "refused")] != [str, str, bool]:
        return "a key has a value of another kind than the README says"
    is_right = bool(rule.fullmatch(case["value"]))
    if not is_right and left_open.fullmatch(case["value"]):
        return "it depends on something that decision 0059 leaves open"
    return None if case["refused"] is not is_right else f"refused should be {not is_right}"


def main():
    folder = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else FOLDER
    wrong = 0
    for name, (rule, left_open) in RULES.items():
        cases = json.loads((folder / name).read_text(encoding="utf-8"))
        if {case.get("refused") for case in cases} != {True, False}:
            wrong += 1
            print(f"{name}: it needs cases that are refused and cases that are not")
        if len({case.get("value") for case in cases}) != len(cases):
            wrong += 1
            print(f"{name}: two cases have the same value")
        for case in cases:
            if why := fault(case, rule, left_open):
                wrong += 1
                print(f"{name}: {case.get('description')}: {why}")
        print(f"{len(cases)} cases in {name}")
    print(f"{wrong} wrong")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
