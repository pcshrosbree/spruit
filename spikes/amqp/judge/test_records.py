"""Tests of records.py: each table's fields one at a time, and logs that break off."""

import json
import tempfile
import unittest
from pathlib import Path

import records

VALUES = {records.INT: 1, records.BOOL: True, records.TEXT: "x", records.MAYBE_TEXT: None}
WRONG = {
    records.INT: [True, "1", None, 1.5],
    records.BOOL: [1, None],
    records.TEXT: ["", None, 1],
    records.MAYBE_TEXT: ["", 0],
}


def filled(fields):
    return {name: VALUES[kind] for name, kind in fields.items()}


def start(mode):
    own = {"kind": "start", "mode": mode, "utc": "2026-12-24T00:00:00.0000000+00:00"}
    return filled(records.START | records.START_OF[mode]) | own


def lines(mode):
    """A log with one record of each event of the mode."""
    events = [
        {"kind": "evidence"} | filled(records.COMMON | fields) | {"event": name, "n": i, "mono": i}
        for i, (name, fields) in enumerate(records.EVENTS[mode].items(), 1)
    ]
    run = {"kind": "run", "result": "evidence recorded", "evidenceRecords": len(events), "evidenceDropped": 0}
    return [start(mode), *events, run]


def encode(content):
    return b"".join(json.dumps(line).encode() + b"\n" for line in content)


class ReadTests(unittest.TestCase):
    def fault(self, content):
        return records.read(encode(content)).fault

    def test_a_log_with_every_record_is_whole(self):
        for mode in records.EVENTS:
            log = records.read(encode(lines(mode)))
            self.assertEqual((log.fault, len(log.events)), ("", len(records.EVENTS[mode])), mode)

    def test_every_field_has_to_be_there_with_its_type(self):
        for mode, events in records.EVENTS.items():
            tables = [records.START | records.START_OF[mode]]
            tables += [{k: v for k, v in (records.COMMON | f).items() if k != "event"} for f in events.values()]
            tables += [records.RUN]
            for i, fields in enumerate(tables):
                for name, kind in fields.items():
                    content = lines(mode)
                    del content[i][name]
                    self.assertIn(f"{name} is missing", self.fault(content), (mode, i))
                    for wrong in WRONG[kind]:
                        content = lines(mode)
                        content[i][name] = wrong
                        self.assertIn(f"{name} isn't {kind}", self.fault(content), (mode, i, wrong))

    def test_kind_mode_and_event_have_to_be_known(self):
        for place, change, why in [
            (0, {"kind": "run"}, "isn't a start"),
            (0, {"mode": "renew"}, "no known mode"),
            (1, {"kind": "raw-message"}, "no evidence"),
            (1, {"event": "delivery-lost"}, "isn't one of this mode"),
            (0, {"mode": ["credit"]}, "no known mode"),
            (1, {"event": []}, "isn't one of this mode"),
            (1, {"event": {}}, "isn't one of this mode"),
        ]:
            content = lines("credit")
            content[place].update(change)
            self.assertIn(why, self.fault(content))

    def test_numbers_and_times_have_to_go_on(self):
        for name, value, why in [("n", 3, "the next one"), ("mono", 0, "goes back")]:
            content = lines("credit")
            content[2][name] = value
            self.assertIn(why, self.fault(content))
        content = lines("credit")
        content[2]["mono"] = content[1]["mono"]
        self.assertEqual(self.fault(content), "")
        content[1]["mono"] = -1
        self.assertIn("goes back", self.fault(content))

    def test_the_run_line_has_to_be_last_and_to_count_right(self):
        content = lines("credit")
        self.assertIn("lines follow", self.fault([*content, content[1]]))
        self.assertIn("no run line", self.fault(content[:-1]))
        for change, why in [
            ({"evidenceRecords": 1}, "counts other"),
            ({"evidenceDropped": 1}, "counts other"),
            ({"result": "inconclusive"}, "the tool says"),
        ]:
            self.assertIn(why, self.fault([*content[:-1], content[-1] | change]))

    def test_what_came_before_a_break_stands(self):
        whole = encode(lines("credit"))
        place = whole.index(b"\n", whole.index(b"\n") + 1) + 1
        for rest in (b'{"kind": "evi', b"\xc3", b"[]\n", b"null\n", b"\n"):
            log = records.read(whole[:place] + rest)
            self.assertIn("line 3: not a JSON object", log.fault, rest)
            self.assertEqual((log.start is not None, len(log.events)), (True, 1))
        for data in (b"", b"\xff\n", b"\n"):
            log = records.read(data)
            self.assertEqual((log.start, log.events, bool(log.fault)), (None, [], True), data)


class ListTests(unittest.TestCase):
    def read(self, text):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "list.json"
            path.write_text(text, encoding="utf-8")
            return records.read_list(path)

    def test_a_rising_list_with_holes_is_read(self):
        self.assertEqual(self.read('{"partition": "0", "sequences": [1, 5, 6]}')["sequences"], [1, 5, 6])

    def test_anything_else_is_refused(self):
        for text in (
            "",
            "[]",
            '{"partition": "0"}',
            '{"sequences": [1]}',
            '{"partition": 0, "sequences": [1]}',
            '{"partition": "0", "sequences": 5}',
            '{"partition": "0", "sequences": [1, 1]}',
            '{"partition": "0", "sequences": [2, 1]}',
            '{"partition": "0", "sequences": [1, true]}',
            '{"partition": "0", "sequences": [null]}',
            '{"partition": "0", "sequences": [1, 2',
        ):
            self.assertIsNone(self.read(text), text)


if __name__ == "__main__":
    unittest.main()
