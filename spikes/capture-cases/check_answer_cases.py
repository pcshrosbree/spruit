"""Check the cases in testdata/answers/ against ITEM-24: which wait an answer of storage asks for, which error codes
Spruit knows, and in which form it keeps the id of a request.

Usage: python3 spikes/capture-cases/check_answer_cases.py

It needs no storage. The expected values were written by hand; this works them out again from the headers.
"""

import datetime
import json
import pathlib
import re
import sys

ANSWERS = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "answers"
COUNTED = (("retry-after-ms", 1), ("x-ms-retry-after-ms", 1), ("retry-after", 1000))
# The longest wait, in each of the two units: what fits into .NET's 64-bit number of 100 nanoseconds.
MOST = {1: (2**63 - 1) // 10_000, 1000: (2**63 - 1) // 10_000_000}
DAYS = ("Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun")
MONTHS = ("Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")
MOMENT = re.compile(r"(\w{3}), ([0-9]{2}) (\w{3}) ([0-9]{4}) ([0-9]{2}):([0-9]{2}):([0-9]{2}) GMT")
ID = re.compile("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")
# After an answer with one of these, there may be another try.
AGAIN = {408, 429, 500, 502, 503, 504}
CODES = {
    "BlobNotFound",
    "ContainerNotFound",
    "ContainerBeingDeleted",
    "ResourceNotFound",
    "AuthenticationFailed",
    "AuthorizationFailure",
    "AuthorizationPermissionMismatch",
    "InsufficientAccountPermissions",
    "InvalidAuthenticationInfo",
    "NoAuthenticationInformation",
    "AccountIsDisabled",
    "ContainerDisabled",
    "InternalError",
    "OperationTimedOut",
    "ServerBusy",
}


def only(headers, name):
    """The header's value, or None if it is not there or comes more than once."""
    found = [value for key, value in headers if key.lower() == name]
    return found[0] if len(found) == 1 else None


def moment(text):
    """The moment that a text in HTTP's first form names, or None if it is in another form."""
    found = MOMENT.fullmatch(text)
    if not found or found[1] not in DAYS or found[3] not in MONTHS:
        return None
    day, year, *time = (int(found[i]) for i in (2, 4, 5, 6, 7))
    try:
        when = datetime.datetime(year, MONTHS.index(found[3]) + 1, day, *time, tzinfo=datetime.UTC)
    except ValueError:
        return None
    return when if DAYS[when.weekday()] == found[1] else None


def wait(headers, now):
    """The wait in milliseconds, or None if storage asks for none."""
    for name, unit in COUNTED:
        text = only(headers, name)
        if text is not None and re.fullmatch("[0-9]+", text):
            # Python refuses to read a number of many thousand digits.
            digits = text.lstrip("0") or "0"
            return (MOST[unit] if len(digits) > 18 else min(int(digits), MOST[unit])) * unit or None
    text = only(headers, "retry-after")
    until = moment(text) if text is not None else None
    if until is None or until <= now:
        return None
    return (until - now) // datetime.timedelta(milliseconds=1)


def check_wait(case):
    """What is wrong with a case of waits.json, or None."""
    if set(case) != {"name", "description", "now", "status", "headers", "wait"}:
        return "its keys are not the ones that the README names"
    now = datetime.datetime.strptime(case["now"], "%Y-%m-%dT%H:%M:%S.%fZ").replace(tzinfo=datetime.UTC)
    right = wait(case["headers"], now) if case["status"] in AGAIN else None
    return None if case["wait"] == right else f"wait should be {right}"


def check_code(case):
    """What is wrong with a case of codes.json, or None."""
    if set(case) != {"name", "description", "status", "header", "code"}:
        return "its keys are not the ones that the README names"
    right = case["header"] if case["header"] in CODES else None
    return None if case["code"] == right else f"code should be {right}"


def check_id(case):
    """What is wrong with a case of ids.json, or None."""
    if set(case) != {"name", "description", "headers", "id"}:
        return "its keys are not the ones that the README names"
    text = only(case["headers"], "x-ms-request-id")
    right = text.lower() if text is not None and ID.fullmatch(text) else None
    return None if case["id"] == right else f"id should be {right}"


def main():
    wrong = 0
    for file, check in (("waits.json", check_wait), ("codes.json", check_code), ("ids.json", check_id)):
        cases = json.loads((ANSWERS / file).read_text(encoding="utf-8"))
        if not cases or len({case["name"] for case in cases}) != len(cases):
            wrong += 1
            print(f"{file}: no case, or two with the same name")
        for case in cases:
            if fault := check(case):
                wrong += 1
                print(f"{file}: {case['name']}: {fault}")
        print(f"{file}: {len(cases)} cases")
        if check is check_code and (missing := CODES - {case["code"] for case in cases}):
            wrong += 1
            print(f"{file}: no case has {sorted(missing)}")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
