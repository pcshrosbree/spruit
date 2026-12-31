"""Check the cases in testdata/names/ against ITEM-23: which names are Capture files of a partition, in which order,
which formats are refused, and how a warning writes a name that almost fits. And against CAP-33: how much of a name an
error keeps. And which entries of a listing are folders.

Usage: python3 spikes/capture-cases/check_name_cases.py

It needs no storage and no Capture file. It reads names one by one with regular expressions, and is no model for a
library: a name from storage is untrusted input, and some of these expressions can be slow for a crafted one.
"""

import json
import pathlib
import re
import string
import sys
import unicodedata
from collections import deque

NAMES = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "names"
DEFAULT = "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}"
TIME = {"Year": 4, "Month": 2, "Day": 2, "Hour": 2, "Minute": 2, "Second": 2}
FIELDS = {"Namespace", "EventHub", "PartitionId", *TIME}
ANY_HUB = "[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?"
ANY_PARTITION = "(?:0|[1-9][0-9]*)"
ENDING = r"(?:_(?P<ending>[1-9][0-9]*))?\.avro"
PLAIN = r"\.avro"
# A format can end in one of these fields. If a name goes on with such a character, it is another source's. A format that
# ends in the hub is refused.
GOES_ON = {"Namespace": "[A-Za-z0-9-]", "PartitionId": "[0-9]"}
# The last four are decision 0059's.
FORBIDDEN = set("{}?&;%")
FILE_KEYS = {"name", "description", "wrong_reader", "namespace", "hub", "partition", "listed", "files", "almost"}
FORMAT_KEYS = {"description", "format", "namespace", "hub", "refused"}
WARNING_KEYS = {"name", "description", "wrong_reader", "namespace", "hub", "partition", "listed", "warning"}
FOLDER_KEYS = FILE_KEYS - {"almost"} | {"folders", "asked"}
ERROR_KEYS = {"name", "description", "wrong_reader", "file", "field", "text"}
WINDOWS_PREFIX = "\\\\?\\"


def pieces(name_format):
    """The format in parts: a field as its name and None, fixed text as None and the text."""
    fields = {f"{{{field}}}": field for field in FIELDS}
    parts = [part for part in re.split("(" + "|".join(fields) + ")", name_format) if part]
    return [(fields[part], None) if part in fields else (None, part) for part in parts]


def is_well_formed(name_format):
    parts = pieces(name_format)
    once = sorted(field for field, _ in parts if field) == sorted(FIELDS)
    # An address with such a part means another blob. Behind the last slash, .avro follows.
    dots = {".", ".."} & set(name_format.split("/")[:-1])
    controls = any(unicodedata.category(character) == "Cc" for character in name_format)
    return once and not dots and not controls and not any(FORBIDDEN & set(text) for _, text in parts if text)


def pattern(name_format, namespace, hub, partition, behind_second=""):
    """The format as a regular expression; hub and partition are expressions too."""
    values = {"Namespace": re.escape(namespace), "EventHub": hub, "PartitionId": partition}
    out = ""
    for field, text in pieces(name_format):
        if field is None:
            out += re.escape(text)
        else:
            out += f"(?P<{field}>{values.get(field) or '[0-9]{%d}' % TIME[field]})"
            out += behind_second if field == "Second" else ""
    return out


def place(name_format, namespace, hub, partition, listed):
    """The files of the partition in their order, and the names that almost fit in the order of the listing."""
    mine = pattern(name_format, namespace, re.escape(hub), partition)
    this_hubs = pattern(name_format, namespace, re.escape(hub), ANY_PARTITION) + ENDING
    anyones = pattern(name_format, namespace, ANY_HUB, ANY_PARTITION)
    behind_second = pattern(name_format, namespace, re.escape(hub), partition, "_[0-9]+") + ENDING
    last = pieces(name_format)[-1][0]
    # No partition's number begins with 0 and goes on.
    goes_on = GOES_ON.get(last) if (last, partition) != ("PartitionId", "0") else None
    files, almost = [], []
    for name in listed:
        if found := re.fullmatch(mine + ENDING, name):
            when = [int(found[field]) for field in TIME]
            files.append(((when, int(found["ending"] or 0)), name))
        elif re.fullmatch(this_hubs, name):
            continue
        elif re.fullmatch(behind_second, name):
            almost.append(name)
        elif re.fullmatch(anyones + ENDING, name):
            continue
        elif (found := re.match(mine, name)) and not (goes_on and re.match(goes_on, name[found.end() :])):
            almost.append(name)
    return [name for _, name in sorted(files)], almost


def warning(name_format, namespace, hub, partition, name):
    """The name as the warning writes it, or None if it does not almost fit."""
    if place(name_format, namespace, hub, partition, [name])[1] != [name]:
        return None
    found = re.match(pattern(name_format, namespace, re.escape(hub), partition), name)
    last = pieces(name_format)[-1][0]
    goes_on = GOES_ON.get(last) if (last, partition) != ("PartitionId", "0") else None
    elsewhere = re.fullmatch(pattern(name_format, namespace, ANY_HUB, ANY_PARTITION) + ENDING, name)
    if not found or elsewhere or (goes_on and re.match(goes_on, name[found.end() :])):
        # It almost fits by the second point of ITEM-23 alone, so nothing in it is foreign.
        whole = name.encode()
        text = whole[:1024].decode(errors="ignore")
        return text + ("..." if len(whole) > 1024 else "")
    rest = name[found.end() :].encode()
    shown = re.split(rb"[?#]", rest)[0][:32]
    signs = {9: "\\t", 13: "\\r", 10: "\\n", 39: "\\'", 34: '\\"', 92: "\\\\"}
    text = "".join(signs.get(byte) or (chr(byte) if 32 <= byte <= 126 else f"\\x{byte:02x}") for byte in shown)
    return found.group() + text + ("..." if len(shown) < len(rest) else "")


def late(files, read):
    """The files that the stream has not read, and that come before one from which it has yielded an event."""
    return [name for name in files if name not in read and files.index(name) < max(map(files.index, read))]


# ---- Whether two sources can have one name ----

DIGITS = frozenset(string.digits)
HUB_ENDS = DIGITS | frozenset(string.ascii_letters)
HUB = HUB_ENDS | set("._-")


def steps(name_format, namespace, hub, ending):
    """The names of a source as a machine that reads one character at a time, with any hub if hub is None.

    ending is "last" for a name that can have one before .avro, "behind the second" for one that has it there, or None.
    Gives the steps of each state, as (characters, next state, field that ends with this step or None), and the states
    in which a name can be whole.
    """
    machine = []

    def one(characters, ends=None):
        machine.append([(characters, len(machine) + 1, ends)])

    def many(first, middle, last, alone, ends):
        """One character of alone, or one of first, any number of middle and one of last."""
        start = len(machine)
        machine.append([(alone, start + 2, ends), (first, start + 1, None)])
        machine.append([(middle, start + 1, None), (last, start + 2, ends)])

    for field, text in pieces(name_format):
        if field in TIME:
            for _ in range(TIME[field]):
                one(DIGITS)
            if field == "Second" and ending == "behind the second":
                one({"_"})
                many(DIGITS - {"0"}, DIGITS, DIGITS, DIGITS - {"0"}, None)
        elif field == "PartitionId":
            many(DIGITS - {"0"}, DIGITS, DIGITS, DIGITS, "partition")
        elif field == "EventHub" and hub is None:
            many(HUB_ENDS, HUB, HUB_ENDS, HUB_ENDS, "hub")
        else:
            value = {"Namespace": namespace, "EventHub": hub}.get(field, text)
            for at, character in enumerate(value, 1):
                one({character}, "hub" if field == "EventHub" and at == len(value) else None)
    whole = len(machine)
    if ending != "last":
        machine.append([])
        return machine, {whole}
    machine.append([({"_"}, whole + 1, None)])
    machine.append([(DIGITS - {"0"}, whole + 2, None)])
    machine.append([(DIGITS, whole + 2, None)])
    return machine, {whole, whole + 2}


def shared_name(name_format, namespace, hub):
    """A name that fits a partition of this hub and another source of the namespace, or None if there is none.

    The ending counts right before .avro. That it stands there was seen in formats that end with the second or with the
    partition. In case it stands behind the second in another one, two more names are refused, unless the format ends
    with the second: a plain name of this hub that is one of another source with the ending there, and a name with an
    ending before .avro that is such a one of another hub.
    """
    name = search(name_format, namespace, hub, "last", "last")
    if not name and pieces(name_format)[-1][0] != "Second":
        name = search(name_format, namespace, hub, None, "behind the second")
        name = name or search(name_format, namespace, hub, "last", "behind the second", hubs_only=True)
    return name


def search(name_format, namespace, hub, my_ending, other_ending, hubs_only=False):
    """A name of this hub, with the first kind of ending, that is also one of another source, with the second kind.

    It reads the format twice side by side, once with this hub and once with any. Up to the first place at which a
    hub's name or a partition's number ends in one reading alone, both readings stand for the same source. If one reading
    alone has an ending, they never do: the same source would have a longer name there. With hubs_only, only another
    hub counts as another source.
    """
    mine, mine_whole = steps(name_format, namespace, hub, my_ending)
    other, other_whole = steps(name_format, namespace, None, other_ending)
    start = (0, 0, my_ending != other_ending and not hubs_only)
    came_from = {start: None}
    waiting = deque([start])
    while waiting:
        state = waiting.popleft()
        here, there, parted = state
        if parted and here in mine_whole and there in other_whole:
            name = ""
            while came_from[state]:
                state, character = came_from[state]
                name = character + name
            return name + ".avro"
        for characters, next_here, ends_here in mine[here]:
            for others, next_there, ends_there in other[there]:
                if hubs_only:
                    apart = (ends_here == "hub") != (ends_there == "hub")
                else:
                    apart = ends_here != ends_there
                following = (next_here, next_there, parted or apart)
                if (both := characters & others) and following not in came_from:
                    came_from[following] = (state, min(both))
                    waiting.append(following)
    return None


# ---- The cases ----


def check_files(case):
    """What is wrong with a case of files.json."""
    if not FILE_KEYS <= set(case) <= FILE_KEYS | {"format", "read", "late"} or ("read" in case) != ("late" in case):
        return "its keys are not the ones that the README names"
    if len(set(case["listed"])) != len(case["listed"]):
        return "a name is listed twice"
    name_format = case.get("format", DEFAULT)
    if not is_well_formed(name_format) or shared_name(name_format, case["namespace"], case["hub"]):
        return "its format is one that Spruit refuses"
    files, almost = place(name_format, case["namespace"], case["hub"], case["partition"], case["listed"])
    if case["files"] != files:
        return f"files should be {files}"
    if sorted(case["almost"]) != sorted(almost):
        return f"almost should be {almost}"
    if "read" in case:
        if not case["read"] or not set(case["read"]) <= set(files):
            return "read holds a name that is no file of the partition, or none"
        if case["late"] != late(files, case["read"]):
            return f"late should be {late(files, case['read'])}"
    return None


def shares(name, name_format, namespace, mine, other):
    """Whether two sources, each a hub and a partition, share the name in one of the ways that shared_name looks for."""

    def fits(source, behind_second, ending):
        hub, partition = source
        return re.fullmatch(pattern(name_format, namespace, re.escape(hub), partition, behind_second) + ending, name)

    if not all(re.fullmatch(ANY_HUB, hub) and re.fullmatch(ANY_PARTITION, number) for hub, number in (mine, other)):
        return False
    if fits(mine, "", ENDING) and fits(other, "", ENDING):
        return True
    second_last = pieces(name_format)[-1][0] == "Second"
    my_ending = PLAIN if mine[0] == other[0] else ENDING
    return bool(not second_last and fits(mine, "", my_ending) and fits(other, "_[1-9][0-9]*", PLAIN))


def check_format(case):
    """What is wrong with a case of formats.json."""
    if not FORMAT_KEYS <= set(case) <= FORMAT_KEYS | {"shared"} or ("shared" in case and not case["refused"]):
        return "its keys are not the ones that the README names"
    if not is_well_formed(case["format"]):
        return None if case["refused"] and "shared" not in case else "it is no format: it is refused, without shared"
    found = shared_name(case["format"], case["namespace"], case["hub"])
    if bool(found) != case["refused"]:
        return f"refused should be {bool(found)}: {found}"
    if case["refused"]:
        if "shared" not in case:
            return "it does not say which name is shared"
        shared = case["shared"]
        sources = [(source["hub"], source["partition"]) for source in shared["sources"]]
        if len(set(sources)) != 2 or sources[0][0] != case["hub"]:
            return "shared does not name two sources, this hub's first"
        if not shares(shared["name"], case["format"], case["namespace"], *sources):
            return "the two sources do not share the name"
    return None


def check_warning(case):
    """What is wrong with a case of warnings.json."""
    if not WARNING_KEYS <= set(case) <= WARNING_KEYS | {"format"}:
        return "its keys are not the ones that the README names"
    name_format = case.get("format", DEFAULT)
    if not is_well_formed(name_format) or shared_name(name_format, case["namespace"], case["hub"]):
        return "its format is one that Spruit refuses"
    text = warning(name_format, case["namespace"], case["hub"], case["partition"], case["listed"])
    if text is None:
        return "the name does not almost fit"
    return None if case["warning"] == text else f"warning should be {text!r}"


def check_folders(case):
    """What is wrong with a case of folders.json."""
    if not FOLDER_KEYS <= set(case) <= FOLDER_KEYS | {"format"}:
        return "its keys are not the ones that the README names"
    listed = case["listed"]
    names = {entry["name"] for entry in listed}
    if any(set(entry) != {"name", "length"} for entry in listed) or not set(case["folders"]) <= names:
        return "its entries are not as the README says"
    source = (case.get("format", DEFAULT), case["namespace"], case["hub"], case["partition"])
    ours = set(place(*source, sorted(names))[0])
    # The last entry of a name counts. If its length shows a file, the answer would change nothing.
    last = {entry["name"]: entry["length"] for entry in listed}
    asked = {name for name, length in last.items() if name in ours and not length}
    left = {entry["name"] for entry in listed if entry["length"] or entry["name"] not in asked & set(case["folders"])}
    if sorted(case["asked"]) != sorted(asked):
        return f"asked should be {sorted(asked)}"
    files = place(*source, sorted(left))[0]
    return None if case["files"] == files else f"files should be {files}"


def written_out(name):
    """A name of errors.json: a text, or pieces with how often each comes."""
    return name if name is None or isinstance(name, str) else "".join(text * count for text, count in name)


def without_secrets(name):
    """What CAP-33 leaves of a name, or None."""
    prefix = WINDOWS_PREFIX if name.startswith(WINDOWS_PREFIX) else ""
    rest = re.split("[?#]", name[len(prefix) :])[0]
    controls = any(unicodedata.category(character) == "Cc" for character in rest)
    if not rest or "@" in rest or controls or re.search(r":[0-9]*[^0-9/\\]", rest):
        return None
    return prefix + rest


def check_error(case):
    """What is wrong with a case of errors.json."""
    if set(case) != ERROR_KEYS:
        return "its keys are not the ones that the README names"
    name = without_secrets(written_out(case["file"]))
    field = text = name
    if name is not None:
        size = len(name.encode())
        field = name if size <= 100_000 else None
        text = name if size <= 1024 else name.encode()[:1024].decode(errors="ignore") + "..."
    for key, right in (("field", field), ("text", text)):
        if written_out(case[key]) != right:
            return f"{key} should be {right and right[:40]!r}, with {right and len(right)} characters"
    return None


def main():
    wrong = 0
    for file, check, title in (
        ("files.json", check_files, "name"),
        ("folders.json", check_folders, "name"),
        ("formats.json", check_format, "format"),
        ("warnings.json", check_warning, "name"),
        ("errors.json", check_error, "name"),
    ):
        cases = json.loads((NAMES / file).read_text(encoding="utf-8"))
        titles = [(case[title], case.get("hub")) for case in cases]
        if not cases or len(set(titles)) != len(titles):
            wrong += 1
            print(f"{file}: no case, or two with the same {title}")
        for case in cases:
            if fault := check(case):
                wrong += 1
                print(f"{file}: {case[title]}: {fault}")
        print(f"{file}: {len(cases)} cases")
    return 1 if wrong else 0


if __name__ == "__main__":
    sys.exit(main())
