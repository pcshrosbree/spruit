"""The records that the tool writes for checks 2 and 3, and the reader that refuses anything else.

A log is JSON lines: a `start`, then records of the kind `evidence`, then a `run`. `read` checks each
line against the tables in records.json: its fields, their types, its number and its time. It stops at the
first that doesn't fit. What came before stands, because a log that breaks off can still show an
excess delivery; everything else needs the log to be whole.
"""

import json
from dataclasses import dataclass, field
from pathlib import Path

INT, BOOL, TEXT = "int", "bool", "text"
MAYBE_TEXT = "text or null"  # the field has to be there: null says that there was none

TABLES = json.loads((Path(__file__).parent / "records.json").read_text(encoding="utf-8"))
START, START_OF, RUN = TABLES["start"], TABLES["startOf"], TABLES["run"]
COMMON, EVENTS = TABLES["common"], TABLES["events"]
# The settings that all the logs judged together have in common.
SHARED = [name for name in START if name not in TABLES["own"]]


@dataclass
class Log:
    """What could be read of a log. `fault` says why it isn't whole; it is empty if it is."""

    start: dict | None = None
    events: list = field(default_factory=list)
    fault: str = ""


def misfit(line, fields):
    """Why the line lacks one of the fields, or has it in another type; empty if it fits."""
    for name, kind in fields.items():
        if name not in line:
            return f"{name} is missing"
        value = line[name]
        fits = {
            INT: isinstance(value, int) and not isinstance(value, bool),
            BOOL: isinstance(value, bool),
            TEXT: isinstance(value, str) and value != "",
            MAYBE_TEXT: value is None or (isinstance(value, str) and value != ""),
        }[kind]
        if not fits:
            return f"{name} isn't {kind}"
    return ""


def start_fault(line):
    if line.get("kind") != "start":
        return "the first line isn't a start"
    if not isinstance(line.get("mode"), str) or line["mode"] not in START_OF:
        return "the start has no known mode"
    return misfit(line, START | START_OF[line["mode"]])


def event_fault(line, log):
    known = EVENTS[log.start["mode"]]
    if line.get("kind") != "evidence":
        return "it is no evidence"
    if not isinstance(line.get("event"), str) or line["event"] not in known:
        return "its event isn't one of this mode"
    if why := misfit(line, COMMON | known[line["event"]]):
        return why
    if line["n"] != len(log.events) + 1:
        return "its number isn't the next one"
    before = log.events[-1]["mono"] if log.events else 0
    return "its time goes back" if line["mono"] < before else ""


def run_fault(line, log):
    if why := misfit(line, RUN):
        return f"the run line: {why}"
    if line["result"] != "evidence recorded":
        return f"the tool says: {line['result']}: {line.get('why')}"
    if (line["evidenceRecords"], line["evidenceDropped"]) != (len(log.events), 0):
        return "the run line counts other records than there are"
    return ""


def read(data):
    """Read a log from its bytes."""
    log = Log()
    lines = data.split(b"\n")
    if lines and lines[-1] == b"":
        lines.pop()
    for number, raw in enumerate(lines, 1):
        try:
            line = json.loads(raw.decode("utf-8"))
        except ValueError:  # neither UTF-8 nor JSON: UnicodeDecodeError is one too
            line = None
        if not isinstance(line, dict):
            log.fault = f"line {number}: not a JSON object"
        elif log.start is None:
            log.fault = start_fault(line)
            if not log.fault:
                log.start = line
        elif line.get("kind") == "run":
            log.fault = run_fault(line, log)
            if not log.fault and number != len(lines):
                log.fault = "lines follow the run line"
            return log
        else:
            why = event_fault(line, log)
            if why:
                log.fault = f"line {number}: {why}"
            else:
                log.events.append(line)
        if log.fault:
            return log
    log.fault = "there is no run line"
    return log


def read_file(path):
    return read(Path(path).read_bytes())


def read_list(path):
    """The credit run's list: a partition and its events' sequence numbers, rising, holes allowed."""
    try:
        value = json.loads(Path(path).read_bytes().decode("utf-8"))
        partition, numbers = value["partition"], value["sequences"]
    except (ValueError, KeyError, TypeError):
        return None
    rising = isinstance(numbers, list) and all(isinstance(n, int) and not isinstance(n, bool) for n in numbers)
    if not isinstance(partition, str) or not rising or any(b <= a for a, b in zip(numbers, numbers[1:], strict=False)):
        return None
    return {"partition": partition, "sequences": numbers}
