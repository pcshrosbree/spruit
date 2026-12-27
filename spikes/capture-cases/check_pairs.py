"""Check the recorded pairs in testdata/pairs/: each is one event, as the message that a hub sent and as the file that
Capture wrote.

Usage: python3 spikes/capture-cases/check_pairs.py

The 28 recorded files are known by their hashes, so no made file can take the place of one. What a pair has to give is
worked out again from the message by read_messages.py, and the file is made again from it, byte for byte, by
make_cases.py. No decoder of a library is used.
"""

import base64
import datetime
import hashlib
import json
import pathlib
import sys

import make_cases
import read_messages

PAIRS = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "pairs"
# The SHA-256 of each pair's file and of its message.
RECORDED = {
    "body-data": (
        "b5d50578b88693ec07e32999d759fe36a647b3a5a88eb0da4698f59ffa082525",
        "f4368c3916264f58019f5c2f60f4a34184aec3b691c97abf53b97c561496105f",
    ),
    "body-sequence": (
        "ebfc88f1412ef050d9fca2b579a34140cfe9eb5911cb3e92800cac03524dac0f",
        "eb1548b72152629adf9bafc378bb90a53ef19c590106267cff5450f287b92e06",
    ),
    "body-value-long": (
        "f61c89815fbd2379f0a89c519dd758cb9b955c3351d0d3e2f3ba57b168fe6c60",
        "45b9eb0b459385af8d1e19beb081a1e115fbd2421bf37d18cd123611af08f1e8",
    ),
    "no-property": (
        "96b4d7b4a23ea2d66de0cb7eab846751858b78bc51fd1c43dfeedebf34c1f131",
        "a742d0bffa3022aa313027077b92677ec040651fb73e07c025efd12b8a71cf3c",
    ),
    "property-boolean": (
        "436f634cbc96c911043d1affb16b65cf1cc27dcd1a1bb8203304c64a37408244",
        "ed268501ee4bc0318aa88adde88ff087fba00e5882b928a0a495586c7915408f",
    ),
    "property-byte": (
        "32184e52b14964b91cc0c5f3921787037a48626b2eb2b122525c496cc69f47c1",
        "376a0eb6dd2b363f87abf717076b7cac2070b440e56a931d6d0d7d9c247b25fb",
    ),
    "property-char": (
        "35f227595e7825740ed34228918b9fbb45dce2d2fdcc84d686faac019fd7b386",
        "3304db5eb49060aa52d4da2c99f5696251b817588b0105026fdb4a61fee6c58a",
    ),
    "property-decimal128": (
        "dfb0346572ccd3bf978723087a6851f0e9aa24943d12534a50b5c7de65853955",
        "06f984e482acf80bd14a54f5eff34b414877d1f61f0b11d7e06a36676d48db5f",
    ),
    "property-long": (
        "8a4a5be88d04431c194482be6cd198498cd1039e1afe64f2e80c541011ad827e",
        "55ec8d0787e005428225713564c73e1f32c61ccc8b418210d6c7770086376d72",
    ),
    "property-short": (
        "32796b8e9e27a5cfc77ca8732115b10918d67c05fb9acd8d5755b427f61c5a49",
        "0ac6b19ae062b3bb6bfc8fd7af749fa08ea0b9fa8d6dc5146f6409ccbf9ff6f9",
    ),
    "property-uint": (
        "9259ca4d73612c567f8a42d1d5d030b7a436c56b51c454c7c60a174fc0ddb7e9",
        "542bfa9610759415e6ecbad4defe8fcd03afa721d132e4dcb2dc2dedff3dd546",
    ),
    "property-ulong": (
        "052f78fcfb29bdfeff5d4433971c0f6cdf8c77b8cb58f6ab7ce6971a97601d1a",
        "cf70a33a617458d28e4e3e515b936e2999acbc4009224cb125ea467483cc3395",
    ),
    "property-ushort": (
        "d2753d190b0fa9c2b8e5437b1a20bd7e7b0aaead6dbc2ef8fd3fcfc91d36b467",
        "cbc173ef324d560a56956e97789a0ffcf75fa5f75fa1c1fc0eb143869028e2e5",
    ),
    "property-uuid": (
        "ded3b803787dfb19ce36a044ab42457f82d5657c28140d8c652f264eb7dda4a0",
        "208861735aeb0ba841cb06b53c2a93532cfc6a9b7c365d8b91298659f3acc4ce",
    ),
}
# What Capture stores in the place of a decimal128.
NO_DECIMAL = "System.Decimal cannot be converted to an Avro type"


def stored(event):
    """The event as Capture stores it: the common view, but for a value that is dropped, and with the time twice."""
    time = datetime.datetime.fromisoformat(event["enqueued"])
    hour = time.hour % 12 or 12
    milliseconds = (time - read_messages.EPOCH) // datetime.timedelta(milliseconds=1)
    properties = [(key, kind, one) for key, value in event["properties"].items() for kind, one in value.items()]
    properties += [(entry["key"], "string", NO_DECIMAL) for entry in event["dropped"]]
    return {
        "seq": event["seq"],
        "offset": event["offset"],
        "enqueued_time_utc": f"{time.month}/{time.day}/{time.year} {hour}:{time:%M:%S %p}",
        "system_properties": [(read_messages.TIME, "long", milliseconds)],
        "properties": properties,
        "body": base64.b64decode(event["body"]),
    }


def problems_of(name):
    """What is wrong with a pair, one line for each fault."""
    file, message = ((PAIRS / f"{name}.{kind}").read_bytes() for kind in ("avro", "bin"))
    for data, wanted, what in zip((file, message), RECORDED[name], ("file", "message"), strict=True):
        if hashlib.sha256(data).hexdigest() != wanted:
            yield f"the {what} is not the recorded one"
    case = json.loads((PAIRS / f"{name}.json").read_text(encoding="utf-8"))
    if set(case) != {"about", "event"}:
        yield "its keys are not the ones that the README names"
    kind, event = read_messages.read(message)
    if kind != "event":
        yield f"the message gives no event: {kind}"
        return
    # Compared as text, since 1 and true are equal in Python.
    right = {**event, "body": base64.b64encode(event["body"]).decode()}
    if json.dumps(case["event"], sort_keys=True) != json.dumps(right, sort_keys=True):
        yield f"the message gives another event: {right}"
    if make_cases.made_file(make_cases.record(stored(case["event"])), file) != file:
        yield "the event gives another file than Capture wrote"


def main():
    wanted = {f"{name}.{kind}" for name in RECORDED for kind in ("avro", "bin", "json")} | {"README.md"}
    present = {path.name for path in PAIRS.iterdir()}
    problems = [f"missing: {name}" for name in sorted(wanted - present)]
    problems += [f"unexpected: {name}" for name in sorted(present - wanted)]
    if not problems:
        problems = [f"{name}: {problem}" for name in RECORDED for problem in problems_of(name)]
    for problem in problems:
        print(problem)
    print(f"pairs: {len(RECORDED)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
