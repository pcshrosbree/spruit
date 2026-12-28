"""Check the cases in testdata/answers/ against ITEM-24: which wait an answer of storage asks for, which error codes
Spruit knows, in which form it keeps the id of a request, what an answer to a request for a part of a file means,
whether an entry of a listing is a folder, and what follows for a file without a listed length or with the length 0.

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
TAG = re.compile(r'"([!#-~]+)"')
# The numbers without the zeros before them, so that they can be compared as texts, however long they are.
RANGE = re.compile(r"(?i:bytes) 0*([0-9]+)-0*([0-9]+)/(?:0*([0-9]+)|\*)")
# A length in an answer has 19 digits at most, and is no larger than this.
LENGTH = re.compile("[0-9]{1,19}")
LARGEST_LENGTH = 2**63 - 1
# As Spruit writes it, without zeros before a number.
ASKED = re.compile("bytes=(0|[1-9][0-9]*)-(0|[1-9][0-9]*)")
BODY = re.compile("([0-9a-fA-F]{2})*")
LENGTH_KEYS = {"name", "description", "listed", "headers", "result", "length"}
PART_KEYS = {"name", "description", "listed", "asked", "status", "headers", "body", "result", "counts"}
CODES = {
    "BlobNotFound",
    "BlobArchived",
    "BlobBeingRehydrated",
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


def has_invalid_length(headers):
    """Whether HTTP cannot say where the answer ends. No case has the header Transfer-Encoding, with which the length would say nothing."""
    values = [value for name, value in headers if name.lower() == "content-length"]
    return any(not LENGTH.fullmatch(value) or int(value) > LARGEST_LENGTH for value in values)


def success(listed, asked, status, headers, came):
    """What an answer with a status of success means, and how many of its bytes count (decision 0111)."""
    # Any other form of an ETag counts as none, a weak one too.
    etag, named = TAG.fullmatch(only(headers, "etag") or ""), RANGE.fullmatch(only(headers, "content-range") or "")
    if etag and etag[1] != listed["etag"]:
        return "file-changed", 0
    if status != 206 or not etag or not named or any(name.lower() == "x-ms-structured-body" for name, _ in headers):
        return "not-what-was-asked-for", 0
    size = asked[1] - asked[0] + 1
    if (named[1], named[2]) != tuple(map(str, asked)) or named[3] not in (None, str(listed["length"])) or came > size:
        return "not-what-was-asked-for", 0
    if came < size:
        return "broken-off", came
    # HTTP knows by this header whether the answer is over. Before that, one more byte could follow, so the last one does not count.
    length = next((int(value) for name, value in headers if name.lower() == "content-length"), came)
    return ("broken-off", came - 1) if came < length else ("part", came)


def refusal(status, code):
    """What an answer without success means for the file."""
    if status in AGAIN:
        return "tried-again"
    if status != 401 and code == "BlobArchived":
        return "file-in-archive-tier"
    if status == 412:
        return "file-changed"
    if status == 404 and code == "BlobNotFound":
        return "file-gone"
    return "refused"


def check_part(case):
    """What is wrong with a case of parts.json, or None."""
    if set(case) != PART_KEYS or set(case["listed"]) != {"etag", "length"}:
        return "its keys are not the ones that the README names"
    asked = ASKED.fullmatch(case["asked"])
    if not asked:
        return "asked is not in the form of the header Range"
    if not BODY.fullmatch(case["body"]):
        return "its body is not in hexadecimal digits, two for each byte"
    if type(case["counts"]) is not int:
        return "counts is not a whole number"
    first, last = int(asked[1]), int(asked[2])
    if not 0 <= first <= last < case["listed"]["length"]:
        return "it asks for a range outside of the file"
    status, headers, came = case["status"], case["headers"], len(case["body"]) // 2
    if has_invalid_length(headers):
        right = "broken-off", 0
    elif any(int(value) < came for name, value in headers if name.lower() == "content-length"):
        return "its body has more bytes than Content-Length names, and HTTP hands over no more than that"
    elif 200 <= status < 300:
        right = success(case["listed"], (first, last), status, headers, came)
    else:
        right = refusal(status, only(headers, "x-ms-error-code")), 0
    return None if (case["result"], case["counts"]) == right else f"result and counts should be {right}"


def check_folder(case):
    """What is wrong with a case of folders.json, or None."""
    if set(case) != {"name", "description", "status", "headers", "result"}:
        return "its keys are not the ones that the README names"
    status = case["status"]
    if status == 200:
        right = "folder" if (only(case["headers"], "x-ms-resource-type") or "").lower() == "directory" else "file"
    elif 200 < status < 300:
        right = "not-what-was-asked-for"
    elif status == 404:
        right = "file-gone"
    else:
        right = "tried-again" if status in AGAIN else "refused"
    return None if case["result"] == right else f"result should be {right}"


def check_page_length(case):
    """What is wrong with a case of page-lengths.json, or None."""
    if set(case) != {"name", "description", "status", "headers", "page", "result"}:
        return "its keys are not the ones that the README names"
    length = only(case["headers"], "content-length")
    if has_invalid_length(case["headers"]):
        right = "broken-off"
    elif case["status"] == 200 and length is not None and int(length) == len(case["page"].encode()):
        right = "page"
    else:
        return "it shows something else than what an invalid length means"
    return None if case["result"] == right else f"result should be {right}"


def check_length(case):
    """What is wrong with a case of lengths.json, or None."""
    if set(case) != LENGTH_KEYS or set(case["listed"]) != {"etag", "length"}:
        return "its keys are not the ones that the README names"
    listed, headers = case["listed"], case["headers"]
    if listed["length"] not in (None, 0):
        return "Spruit asks about no file with a length above 0"
    text = only(headers, "content-length")
    named = int(text) if text and LENGTH.fullmatch(text) and int(text) <= LARGEST_LENGTH else None
    etag = TAG.fullmatch(only(headers, "etag") or "")
    length = listed["length"] if listed["length"] is not None else named
    if length is None:
        right = "somebody-has-to-act", None
    elif length > 0:
        right = "read", length
    elif not etag:
        right = "somebody-has-to-act", None
    elif etag[1] != listed["etag"]:
        right = "file-changed", None
    else:
        right = ("somebody-has-to-act" if named else "damaged"), None
    return None if (case["result"], case["length"]) == right else f"result and length should be {right}"


def main():
    wrong = 0
    checks = {
        "waits.json": check_wait,
        "codes.json": check_code,
        "ids.json": check_id,
        "parts.json": check_part,
        "folders.json": check_folder,
        "lengths.json": check_length,
        "page-lengths.json": check_page_length,
    }
    for file, check in checks.items():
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
