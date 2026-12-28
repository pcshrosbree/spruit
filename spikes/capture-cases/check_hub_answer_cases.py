"""Check the cases in testdata/hub-answers/ against ITEM-26: what Spruit reads out of the hub's answer over HTTPS to the
question how far a partition goes.

Usage: python3 spikes/capture-cases/check_hub_answer_cases.py

It needs no hub. The expected values were written by hand; this works them out again from the body.
"""

import json
import pathlib
import re
import sys
import string
import urllib.parse
import xml.parsers.expat

CASES = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "hub-answers" / "range.json"
ATOM = "http://www.w3.org/2005/Atom"
HUB = "http://schemas.microsoft.com/netservices/2010/10/servicebus/connect"
ENTRY = f"{ATOM} entry"
FIELDS = f"{ATOM} content", f"{HUB} PartitionDescription"
WANTED = {
    (ENTRY, f"{ATOM} id"): "id",
    (ENTRY, f"{ATOM} title"): "title",
    (ENTRY, *FIELDS, f"{HUB} BeginSequenceNumber"): "oldest",
    (ENTRY, *FIELDS, f"{HUB} EndSequenceNumber"): "newest",
    (ENTRY, *FIELDS, f"{HUB} LastEnqueuedOffset"): "offset",
    (ENTRY, *FIELDS, f"{HUB} LastEnqueuedTimeUtc"): "time",
}
AROUND = {(ENTRY, FIELDS[0]), (ENTRY, *FIELDS)}
NUMBER = re.compile(r"[0-9]+|-0*[1-9][0-9]*")
TIME = re.compile(r"([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2}):([0-9]{2})(?:\.([0-9]{1,3})0*)?Z")
# Scheme and host are not looked at any closer. The names between the slashes are judged below.
ID = re.compile(r"[^:/?#]+://[^/?#]+/([^/?#]+)/consumergroups/([^/?#]+)/partitions/([^/?#]+)(?:\?.*)?", re.DOTALL)
SMALL = str.maketrans(string.ascii_uppercase, string.ascii_lowercase)
NEVER = (-1, -1, "-1", "0001-01-01T00:00:00.000Z")
DAYS = (31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31)


class NotValid(Exception):
    """Why an answer does not count."""


def need(condition, why):
    if not condition:
        raise NotValid(why)


def texts(body):
    """The text of each element that counts."""
    found, path, around = {}, [], set()

    def no_types(*_):
        raise NotValid("a document type")

    def declared(version, encoding, _alone):
        need(version == "1.0", "another version of XML")
        need(encoding is None or encoding.lower() == "utf-8", "another encoding")

    def start(name, _):
        need(tuple(path) not in WANTED, "an element inside a value")
        path.append(name)
        if tuple(path) in AROUND:
            need(tuple(path) not in around, "two of an element around the values")
            around.add(tuple(path))
        if key := WANTED.get(tuple(path)):
            need(key not in found, f"{key} twice")
            found[key] = ""

    def data(text):
        if key := WANTED.get(tuple(path)):
            found[key] += text

    parser = xml.parsers.expat.ParserCreate("UTF-8", namespace_separator=" ")
    parser.StartDoctypeDeclHandler, parser.XmlDeclHandler = no_types, declared
    parser.StartElementHandler, parser.EndElementHandler = start, lambda _: path.pop()
    parser.CharacterDataHandler = data
    try:
        parser.Parse(body.encode(), True)
    except xml.parsers.expat.ExpatError as fault:
        raise NotValid(f"XML: {fault}") from None
    return found


def number(text):
    need(NUMBER.fullmatch(text), "a sequence number is written in digits")
    # Python refuses to read a number of many thousand digits.
    digits = text.lstrip("-0") or "0"
    need(len(digits) < 20, "a sequence number has 64 bits")
    value = -int(digits) if text[0] == "-" else int(digits)
    need(-(2**63) <= value < 2**63, "a sequence number has 64 bits")
    return value


def time(text):
    """The time with three digits after the second."""
    parts = TIME.fullmatch(text)
    need(parts, "the time is not in the form that counts")
    year, month, day, hour, minute, second = (int(parts[i]) for i in range(1, 7))
    leap = month == 2 and year % 4 == 0 and (year % 100 != 0 or year % 400 == 0)
    need(year >= 1 and 1 <= month <= 12 and 1 <= day <= DAYS[month - 1] + leap, "no such day")
    need(hour < 24 and minute < 60 and second < 60, "no such time of day")
    return f"{text[:19]}.{(parts[7] or '').ljust(3, '0')}Z"


def names_the_question(text, asked):
    """Whether the id names the hub, the group and the partition of the question. Scheme, host and query do not count."""
    parts = ID.fullmatch(text)
    need(parts, "the id is not in its form")
    try:
        hub, group, partition = (urllib.parse.unquote(part, errors="strict") for part in parts.groups())
    except UnicodeDecodeError:
        raise NotValid("a name that is not UTF-8") from None
    need(hub.translate(SMALL) == asked["hub"].translate(SMALL), "another hub")
    need(group.translate(SMALL) == asked["group"].translate(SMALL), "another group")
    need(partition == asked["partition"], "another partition")


def read(body, asked):
    """The result as range.json writes it: an answer, "never-had-an-event", or None if it is not valid."""
    try:
        found = texts(body)
        need({"id", "oldest", "newest", "offset", "time"} <= set(found), "something is missing")
        names_the_question(found["id"], asked)
        need(found.get("title", asked["partition"]) == asked["partition"], "the title names another partition")
        oldest, newest, offset = number(found["oldest"]), number(found["newest"]), found["offset"]
        when = time(found["time"])
        if (oldest, newest, offset, when) == NEVER:
            return "never-had-an-event"
        need(offset not in ("", NEVER[2]) and when != NEVER[3], "a mixture, or no offset")
        need(0 <= oldest <= newest, "the numbers do not fit together")
    except NotValid:
        return None
    return {"oldest": oldest, "newest": newest, "offset": offset, "time": when}


def main():
    wrong = 0
    cases = json.loads(CASES.read_text(encoding="utf-8"))
    if not cases or len({case["name"] for case in cases}) != len(cases):
        wrong += 1
        print("no case, or two with the same name")
    for case in cases:
        if set(case) != {"name", "description", "asked", "body", "result"}:
            wrong += 1
            print(f"{case['name']}: its keys are not the ones that the README names")
        # As text, since Python takes 1, 1.0 and true for equal.
        elif json.dumps(case["result"]) != json.dumps(right := read(case["body"], case["asked"])):
            wrong += 1
            print(f"{case['name']}: result should be {json.dumps(right)}")
    print(f"range.json: {len(cases)} cases")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
