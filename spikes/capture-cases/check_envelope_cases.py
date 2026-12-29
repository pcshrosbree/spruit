"""Check the cases in testdata/envelopes/ against ENV-1 to ENV-8: what a reader makes of an event that may carry a number,
and what a writer makes of a program's event, or why it refuses it.

Usage: python3 spikes/capture-cases/check_envelope_cases.py [FOLDER]

The expected results were written by hand, but for the check values, which were calculated. This works all of them out
again from spec/envelopes.md.
"""

import json
import pathlib
import re
import sys

FOLDER = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "envelopes"
GREATEST = 2**63 - 1
LONGEST_ENDED = 5708
PREFIXES = ("cloudEvents:", "cloudEvents_", "ce_")
# The order of ENV-1.
FIELDS = (
    "specversion type source id sequence partitionkey spruitrun spruitconfirmed spruitcheck spruitended spruitclosing"
).split()
OURS = [name for name in FIELDS if name.startswith("spruit")]
MAY_BE_ABSENT = {"partitionkey", "spruitended", "spruitclosing"}
# The order of ENV-5.
COVERED = "source id sequence partitionkey spruitrun spruitconfirmed spruitended spruitclosing".split()
READ_KEYS = {"name", "rules", "about", "contentType", "properties", "result", "reason", "closing"}
WRITE_KEYS = {"name", "rules", "about", "given", "run", "sequence", "confirmed", "properties", "refused"}
GIVEN_KEYS = {"type", "source", "id", "partitionkey", "contentType", "attributes", "properties"}
VALUES = {"text": str, "bytes": str, "long": int, "boolean": bool, "timestamp": int, "null": bool, "dropped": bool}


def crc32c(data):
    crc = 0xFFFFFFFF
    for byte in data:
        crc ^= byte
        for _ in range(8):
            crc = (crc >> 1) ^ (0x82F63B78 if crc & 1 else 0)
    return crc ^ 0xFFFFFFFF


def check_value(values):
    """The check value of ENV-5, from the bytes of each field that is there."""
    lines = [b"1\n"]
    lines += [b"%s:%d:%s\n" % (name.encode(), len(values[name]), values[name]) for name in COVERED if name in values]
    return b"1-%08x" % crc32c(b"".join(lines))


# What a reader makes of an event


def as_text(value):
    """The bytes of a value that is text by ENV-2, or None."""
    if "text" in value:
        return value["text"].encode()
    if "bytes" not in value:
        return None
    raw = bytes.fromhex(value["bytes"])
    try:
        raw.decode()
    except UnicodeDecodeError:
        return None
    return raw


def is_structured(content_type):
    return content_type.lstrip(b" \t").lower().startswith(b"application/cloudevents")


def number(text):
    """A number in the form that it has in `spruitended`, or None."""
    if not re.fullmatch(rb"0|[1-9][0-9]{0,18}", text) or int(text) > GREATEST:
        return None
    return int(text)


def is_run(text):
    return bool(re.fullmatch(rb"[0-9a-f]{32}", text))


def ranges_fit(texts, confirmed, last):
    """Whether these are the ranges of a run whose numbers were confirmed up to one and used up to the other (ENV-4)."""
    if len(texts) > 16 or bool(texts) != (confirmed < last):
        return False
    before = None
    for text in texts:
        ends = [number(end) for end in text.split(b"-")]
        if len(ends) != 2 or None in ends or not ends[0] <= ends[1] <= last:
            return False
        if ends[0] != confirmed + 1 if before is None else ends[0] < before + 2:
            return False
        before = ends[1]
    return True


def ended_fits(text, own_run):
    """Whether `spruitended` has the form of ENV-4."""
    if len(text) > LONGEST_ENDED:
        return False
    first, *runs = text.split(b";")
    if first not in (b"all", b"more") or not 1 <= len(runs) <= 8:
        return False
    named = {own_run}
    for run in runs:
        name, *entries = run.split(b",")
        if not is_run(name) or name in named or len(entries) < 2:
            return False
        named.add(name)
        confirmed, last = number(entries[0]), number(entries[1])
        if confirmed is None or not last or confirmed > last:
            return False
        if not ranges_fit(entries[2:], confirmed, last):
            return False
    return True


def forms_fit(values):
    """Whether each field but the check value has its form in ENV-1 and ENV-4."""
    if values["specversion"] != b"1.0" or not is_run(values["spruitrun"]):
        return False
    if not all(values.get(name, b"x") for name in ("type", "source", "id", "partitionkey")):
        return False
    if not all(re.fullmatch(rb"[0-9]{20}", values[name]) for name in ("sequence", "spruitconfirmed")):
        return False
    sequence = int(values["sequence"])
    if not 1 <= sequence <= GREATEST or int(values["spruitconfirmed"]) >= sequence:
        return False
    if values.get("spruitclosing", b"true") != b"true":
        return False
    return "spruitended" not in values or (sequence == 1 and ended_fits(values["spruitended"], values["spruitrun"]))


def read(case):
    """The result of ENV-3, with the reason if it is `failed`."""
    properties = {each["name"]: each for each in case["properties"]}
    content_types = [case.get("contentType", "").encode(), as_text(properties.get("content-type", {})) or b""]
    if any(is_structured(each) for each in content_types):
        return "ordinary", None
    found = {}
    for name in FIELDS:
        there = [properties[prefix + name] for prefix in PREFIXES if prefix + name in properties]
        if there := [each for each in there if "null" not in each]:
            found[name] = there
    values = {name: as_text(there[0]) for name, there in found.items()}
    twice = [name for name in FIELDS if len(found.get(name, [])) > 1]
    if not found.keys() & set(OURS):
        sound = all(values.get(name) for name in ("type", "source", "id")) and values.get("specversion") == b"1.0"
        return "another-cloud-event" if sound and not set(twice) & set(FIELDS[:6]) else "ordinary", None
    if twice:
        return "failed", "two-prefixes"
    if set(FIELDS) - MAY_BE_ABSENT - values.keys():
        return "failed", "missing-field"
    if None in values.values():
        return "failed", "not-text"
    if not values["spruitcheck"].startswith(b"1-"):
        return "failed", "unknown-version"
    if values["spruitcheck"] != check_value(values):
        return "failed", "wrong-check-value"
    return ("ours", None) if forms_fit(values) else ("failed", "wrong-form")


# What a writer refuses, and what it makes

# RFC 3986, appendix A.
HEX = "%[0-9A-Fa-f]{2}"
PLAIN = r"A-Za-z0-9\-._~!$&'()*+,;="
CHAR = f"(?:[{PLAIN}:@]|{HEX})"
H16 = "[0-9A-Fa-f]{1,4}"
BYTE = "(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])"
IPV4 = rf"{BYTE}(?:\.{BYTE}){{3}}"
LAST32 = f"(?:{H16}:{H16}|{IPV4})"
IPV6 = "|".join(
    [f"(?:{H16}:){{6}}{LAST32}", f"::(?:{H16}:){{5}}{LAST32}"]
    + [f"(?:(?:{H16}:){{0,{n}}}{H16})?::(?:{H16}:){{{4 - n}}}{LAST32}" for n in range(5)]
    + [f"(?:(?:{H16}:){{0,5}}{H16})?::{H16}", f"(?:(?:{H16}:){{0,6}}{H16})?::"]
)
HOST = rf"(?:\[(?:{IPV6}|[vV][0-9A-Fa-f]+\.[{PLAIN}:]+)\]|(?:[{PLAIN}]|{HEX})*)"
AUTHORITY = f"(?:(?:[{PLAIN}:]|{HEX})*@)?{HOST}(?::[0-9]*)?"
ROOTED = f"//{AUTHORITY}(?:/{CHAR}*)*|/(?:{CHAR}+(?:/{CHAR}*)*)?"
SCHEME = f"[A-Za-z][A-Za-z0-9+.-]*:(?:{ROOTED}|{CHAR}+(?:/{CHAR}*)*|)"
RELATIVE = f"(?:{ROOTED}|(?:[{PLAIN}@]|{HEX})+(?:/{CHAR}*)*|)"
QUERY = f"(?:{CHAR}|[/?])*"
URI_REFERENCE = re.compile(rf"(?:{SCHEME}|{RELATIVE})(?:\?{QUERY})?(?:#{QUERY})?")
ABSOLUTE_URI = re.compile(rf"{SCHEME}(?:\?{QUERY})?")
# RFC 2045, section 5.1.
TOKEN = r"[!#$%&'*+.0-9A-Z^_`a-z{|}~-]+"
QUOTED = r'"(?:[^"\\\r\x80-\U0010ffff]|\\[\x00-\x7f])*"'
SPACE = r"[ \t]*"
PARAMETER = f"{SPACE};{SPACE}{TOKEN}{SPACE}={SPACE}(?:{TOKEN}|{QUOTED})"
MEDIA_TYPE = re.compile(f"{TOKEN}{SPACE}/{SPACE}{TOKEN}(?:{PARAMETER})*")
# RFC 3339, section 5.6.
TIME = re.compile(
    r"([0-9]{4})-([0-9]{2})-([0-9]{2})[Tt]([0-9]{2}):([0-9]{2}):([0-9]{2})(?:\.[0-9]+)?"
    r"(?:[Zz]|[+-]([0-9]{2}):([0-9]{2}))"
)


def is_time(text):
    if not (found := TIME.fullmatch(text)):
        return False
    year, month, day, hour, minute, second, *offset = (int(part or 0) for part in found.groups())
    leap = year % 4 == 0 and (year % 100 != 0 or year % 400 == 0)
    days = (0, 31, 29 if leap else 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31)
    in_day = hour <= 23 and minute <= 59 and second <= 60 and offset[0] <= 23 and offset[1] <= 59
    if not (1 <= month <= 12 and 1 <= day <= days[month] and in_day):
        return False
    if second < 60:
        return True
    # A leap second comes only at the end of a month in UTC. So the next minute there has to begin its first day.
    ahead = offset[0] * 60 + offset[1]
    next_minute = hour * 60 + minute + 1 + (ahead if "-" in text[19:] else -ahead)
    return (next_minute == 0 and day == 1) or (next_minute == 24 * 60 and day == days[month])


def is_forbidden(char):
    code = ord(char)
    if code <= 0x1F or 0x7F <= code <= 0x9F or 0xD800 <= code <= 0xDFFF:
        return True
    return 0xFDD0 <= code <= 0xFDEF or code & 0xFFFF >= 0xFFFE


def reads_as_an_error(text):
    dates = "0001-01-01T00:00:00.0000000", "9999-12-31T23:59:59.9999999"
    return text in dates or text.endswith(" cannot be converted to an Avro type")


# An attribute can have the name of a field or of the content type, and these checks are not for it then.
FORMATS = {
    ("field", "source"): URI_REFERENCE.fullmatch,
    ("attribute", "dataschema"): ABSOLUTE_URI.fullmatch,
    ("attribute", "time"): is_time,
    ("attribute", "subject"): bool,
    ("message", "contentType"): MEDIA_TYPE.fullmatch,
}


def is_no_name(name):
    """Whether an attribute can't have this name (ENV-7)."""
    taken = name in FIELDS or name in ("sequencetype", "datacontenttype") or name.startswith("spruit")
    return taken or not re.fullmatch("[a-z0-9]+", name)


def refusal(given):
    """The field and the reason of ENV-8, or None."""
    attributes, own = (dict(sorted(given.get(key, {}).items(), key=by_bytes)) for key in ("attributes", "properties"))
    # Each text with its kind and name, in the order in which the refusal names the first.
    texts = [("field", name, given[name]) for name in FIELDS if name in given]
    texts += [("attribute", name, text) for name, text in attributes.items()]
    texts += [("message", "contentType", given["contentType"])] if "contentType" in given else []
    for name in ("type", "source", "id", "partitionkey"):
        if not given.get(name, "x" if name in ("id", "partitionkey") else ""):
            return name, "empty"
    for reason, applies in (
        ("forbidden-character", lambda *_, text: any(map(is_forbidden, text))),
        ("above-the-basic-plane", lambda *_, text: any(ord(char) > 0xFFFF for char in text)),
        ("reads-as-an-error", lambda *_, text: reads_as_an_error(text)),
        ("wrong-format", lambda *of, text: of in FORMATS and not FORMATS[of](text)),
    ):
        for kind, name, text in texts:
            if applies(kind, name, text=text):
                return name, reason
    for name, text in ("contentType", given.get("contentType", "")), ("content-type", own.get("content-type", "")):
        if is_structured(text.encode()):
            return name, "other-mode"
    wrong = [name for name in attributes if is_no_name(name)] + [name for name in own if name.startswith(PREFIXES)]
    return (wrong[0], "name-not-allowed") if wrong else None


def by_bytes(item):
    return item[0].encode()


def write(case):
    """The properties that the writer makes, by ENV-7."""
    given, sequence = case["given"], f"{case['sequence']:020}"
    fields = {"specversion": "1.0", "sequence": sequence, "id": f"{case['run']}-{sequence}", "spruitrun": case["run"]}
    fields["spruitconfirmed"] = f"{case['confirmed']:020}"
    fields |= {name: given[name] for name in FIELDS if name in given}
    fields["spruitcheck"] = check_value({name: text.encode() for name, text in fields.items()}).decode()
    fields |= given.get("attributes", {})
    return given.get("properties", {}) | {f"cloudEvents:{name}": text for name, text in fields.items()}


# The cases


def common_fault(case, keys):
    if not {"name", "rules", "about"} <= set(case) <= keys:
        return "its keys are not the ones that the README names"
    if not case["rules"] or not all(re.fullmatch("ENV-[1-8]", rule) for rule in case["rules"]):
        return "it names a rule that is none"
    names = [each["name"] for each in case.get("properties", [])]
    if len(set(names)) != len(names):
        return "it has a property twice; that stands as `dropped`"
    if not all(has_one_value(each) for each in case.get("properties", [])):
        return "a property doesn't have exactly one value of a kind that the README names"
    return None


def has_one_value(prop):
    kinds = set(prop) - {"name"}
    if len(kinds) != 1 or not kinds <= set(VALUES):
        return False
    (kind,) = kinds
    return type(prop[kind]) is VALUES[kind] and (kind not in ("null", "dropped") or prop[kind])


def read_fault(case):
    if why := common_fault(case, READ_KEYS):
        return why
    if ("reason" in case) != (case["result"] == "failed"):
        return "a reason stands with `failed`, and only there"
    result, reason = read(case)
    if (case["result"], case.get("reason")) != (result, reason):
        return f"expected should be {result}, {reason}"
    if "closing" in case:
        there = {each["name"] for each in case["properties"] if "null" not in each}
        closing = any(prefix + "spruitclosing" in there for prefix in PREFIXES)
        if result != "ours" or case["closing"] is not closing:
            return f"closing should be {closing}, and only for an event that is ours"
    return None


def write_fault(case):
    if why := common_fault(case, WRITE_KEYS):
        return why
    if not set(case["given"]) <= GIVEN_KEYS or ("properties" in case) == ("refused" in case):
        return "it gives something that the README doesn't name, or has both results or none"
    numbers = case["confirmed"], case["sequence"]
    if not all(type(each) is int for each in numbers) or not 0 <= numbers[0] < numbers[1] <= GREATEST:
        return "its numbers can't be"
    if not is_run(case["run"].encode()):
        return "its run can't be"
    refused = refusal(case["given"])
    if refused:
        found = {"field": refused[0], "reason": refused[1]}
        return None if case.get("refused") == found else f"refused should be {found}"
    if "refused" in case:
        return "it should not be refused"
    made = {each["name"]: each["text"] for each in case["properties"]}
    return None if made == write(case) else f"properties should be {write(case)}"


def main():
    folder = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else FOLDER
    if crc32c(b"123456789") != 0xE3069283:
        sys.exit("this script's CRC-32C is wrong")
    wrong = 0
    for file, fault in ("read.json", read_fault), ("write.json", write_fault):
        cases = json.loads((folder / file).read_text(encoding="utf-8"))
        if not cases or len({case["name"] for case in cases}) != len(cases):
            wrong += 1
            print(f"{file}: no case, or two with the same name")
        for case in cases:
            if why := fault(case):
                wrong += 1
                print(f"{file}, {case['name']}: {why}")
        print(f"{len(cases)} cases in {file}")
    print(f"{wrong} wrong")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
