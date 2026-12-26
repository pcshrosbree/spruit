"""Makes the Capture files that the samples read, in testdata/samples/, or checks that they are up to date.

The events are invented. testdata/samples/README.md says what is in each file.

Usage: python3 make_sample_files.py [--check]
"""

import json
import pathlib
import sys

from make_cases import events_block, header

OUT = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "samples"
# 2026-12-17T22:21:14.123Z, the time of the first event.
FIRST_TIME = 1_797_546_074_123


def reading(seq, sensor, celsius=None, body=None, properties=(), fields=()):
    """One event of a greenhouse. It comes as many seconds after the first event as its number is higher."""
    seconds = seq - 101
    system = [("x-opt-enqueued-time", "long", FIRST_TIME + 1000 * seconds), ("x-opt-partition-key", "string", sensor)]
    if celsius is not None:
        body = json.dumps({"sensor": sensor, "celsius": celsius}).encode()
    return {
        "seq": seq,
        "offset": str(seq * 100),
        "enqueued_time_utc": f"12/17/2026 10:21:{14 + seconds} PM",
        "system_properties": [*system, *fields],
        "properties": list(properties),
        "body": body,
    }


JSON_BODY = [("content-type", "string", "application/json")]
FIRST_BLOCK = [
    reading(
        101,
        "north",
        21.5,
        properties=[
            ("firmware", "string", "2.4"),
            ("uptime-hours", "long", 1200),
            ("battery", "double", 0.75),
            ("checksum", "bytes", b"\x5a\x00\xff"),
        ],
        fields=[("message-id", "string", "north-1"), *JSON_BODY],
    ),
    reading(102, "south", 19.25, fields=JSON_BODY),
    # A sensor that only says that it is alive: once with an empty body, once with none.
    reading(103, "north", body=b"", properties=[("kind", "string", "heartbeat")]),
    reading(104, "south", body=None, properties=[("kind", "string", "heartbeat")]),
]
# The numbers 105 and 106 are missing. Numbers rise, but not always by one.
SECOND_BLOCK = [
    reading(107, "north", 22.0, properties=[("calibrated", "null", None)], fields=JSON_BODY),
    reading(108, "south", 18.75, fields=JSON_BODY),
]


def files():
    first = header() + events_block(*FIRST_BLOCK)
    whole = first + events_block(*SECOND_BLOCK)
    # As after a download that stopped too early: the second block has its first 100 bytes and no more.
    return {"readings.avro": whole, "readings-cut.avro": whole[: len(first) + 100]}


def main():
    if sys.argv[1:] not in ([], ["--check"]):
        sys.exit(__doc__)
    stale = []
    for name, data in files().items():
        path = OUT / name
        if not sys.argv[1:]:
            OUT.mkdir(exist_ok=True)
            path.write_bytes(data)
        elif not path.exists() or path.read_bytes() != data:
            stale.append(name)
    if stale:
        sys.exit(f"testdata/samples: not what make_sample_files.py makes: {', '.join(stale)}")


if __name__ == "__main__":
    main()
