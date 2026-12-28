"""Check the recorded pairs in testdata/pairs/: the events of one file that Capture wrote, and each of them as the message that a
hub sent.

Usage: python3 spikes/capture-cases/check_pairs.py

The recorded files are known by their hashes, so no made file can take the place of one. What each event has to be is
worked out again from its message by read_messages.py, and Capture's file is made again from the messages, byte for byte,
by make_cases.py. No decoder of a library is used.
"""

import base64
import datetime
import hashlib
import json
import pathlib
import sys

import make_cases
import make_stream_cases
import read_messages

PAIRS = pathlib.Path(__file__).resolve().parents[2] / "testdata" / "pairs"
# The SHA-256 of each recorded file: NAME.avro is Capture's, and NAME.NUMBER.bin the message of the event with that number.
RECORDED = {
    "body-data.0.bin": "f4368c3916264f58019f5c2f60f4a34184aec3b691c97abf53b97c561496105f",
    "body-data.avro": "b5d50578b88693ec07e32999d759fe36a647b3a5a88eb0da4698f59ffa082525",
    "body-sequence.0.bin": "eb1548b72152629adf9bafc378bb90a53ef19c590106267cff5450f287b92e06",
    "body-sequence.avro": "ebfc88f1412ef050d9fca2b579a34140cfe9eb5911cb3e92800cac03524dac0f",
    "body-two-data-sections.0.bin": "3639c746523bef76dbca65d345c12267d46d5af0c1f9a32b5e98bed3882f3dc5",
    "body-two-data-sections.avro": "3e0464e8590cb5439d096222f1878f6ccb818577e430154e9030f08d60365c1a",
    "body-value-long.0.bin": "45b9eb0b459385af8d1e19beb081a1e115fbd2421bf37d18cd123611af08f1e8",
    "body-value-long.avro": "f61c89815fbd2379f0a89c519dd758cb9b955c3351d0d3e2f3ba57b168fe6c60",
    "body-value-string.4.bin": "b9af2535c113b5263d73fd0797c5246eed35203140d3ec5ffd248ae4a67c8684",
    "body-value-string.avro": "44c72d1bf273549c9ac577c587dcdac922a7f92f505d4575ad3d95ba798b80e8",
    "consecutive-1.10.bin": "764df659df9a66f101c1e0048e2ac93a13628bc38e970fe99c3e8ae8e96c94ec",
    "consecutive-1.11.bin": "2aa471c7820254a0428f531ade379096fbfa0e9a66c2580c3deb874b11a74a69",
    "consecutive-1.12.bin": "6c0d0a3b3fc7970d90efa112ccb410d4765ec556b14ce0d0ca998df8681187be",
    "consecutive-1.13.bin": "254966ac5a2efc79db36b4c6731b1dde5b9977030ba155e47d00c34b145c5f90",
    "consecutive-1.14.bin": "7e993364064d687b214f90533863d7e29e29c4cdb71a38023b9c78c67db029b7",
    "consecutive-1.3.bin": "695aa2bbbcd0d7911a19531281468e50b8541de26c0ad065adf4383787c6d272",
    "consecutive-1.4.bin": "dac45a02c4558485659f23d24e29cddd2719c4a98ad26c41f3f305d2b17728b5",
    "consecutive-1.5.bin": "d8bbdec04a37879da83392ab98e46cdc6340e3d7e119679558fe4cf5a82d826d",
    "consecutive-1.6.bin": "a68a83877d248c448aec1cde8d2bb993199384e6347f6723f2ab09811ed50f68",
    "consecutive-1.7.bin": "6f4f1af8c73840c8c119a4db6b99e35cc89f20f488d727caa6a37c9697b9954c",
    "consecutive-1.8.bin": "f2f83bf4122c4a24ad8e02194120368c9851d1789be60656b05f513c0336267f",
    "consecutive-1.9.bin": "a27744645d231adc0e6c6fdfe580b5b6f8c5cf088a591ab324a753bf09f96f2e",
    "consecutive-1.avro": "5cd4eabb6e05b22d8fba1ff128c47487af39e0ad031c48cbe1a95b56e660eb65",
    "consecutive-2.15.bin": "fcbeab64d90abc9761b9f8dc7ce313b6afd58f747e32b5a8168b1f653b11fa61",
    "consecutive-2.16.bin": "0adde500c089335f6733bdb3aa577d1aa868fce00fedd334b556ff6ee5edaf16",
    "consecutive-2.17.bin": "496eaba21ce3897e1a83c0a0bc417dc1da67e071cebce97f4b2d33fa72416c34",
    "consecutive-2.18.bin": "8cee5401dedb106b818f1e29cec634593d1ed9fadc5071fffc9398593c496dfa",
    "consecutive-2.19.bin": "bde4b54e151b6aaab5dcb6e35d3bb40b23672519834d557e0fff0b465dc1b83d",
    "consecutive-2.20.bin": "9e0ff82e8c97872e5a5768932cb4724b7ddc1bf945a312082955aac3da48d783",
    "consecutive-2.21.bin": "ecc62aad8107494b197aacc0bd549d34e40f7027853ba89bf8c7ce5da83a57c3",
    "consecutive-2.22.bin": "b9390cb73aa71aca5f03ba0a16c01e72d7a5907ac8f428907c2cca85377b7d68",
    "consecutive-2.23.bin": "48e0f9616adcb19e29f9b1a607b611abbe2a142c8ee2fc2d9928e8b34b20e5df",
    "consecutive-2.24.bin": "a132e64b8c5c83447967aec5202657faf6cc58330cc78fc9011de030039cb0c5",
    "consecutive-2.25.bin": "106c988503c4002182866dfe879371c5cec94c7ca8c2967c46c954621576137d",
    "consecutive-2.26.bin": "54e262f86e58e6e81b73ddaec516898c9b6205aa886f397fff35c984df0350fb",
    "consecutive-2.avro": "a1f80f377488f7b190cce892da1f3a4bd8d2c61377ddf28784d0887c1442f75d",
    "consecutive-3.27.bin": "e9c44ac9c00c093ffe48c039ae1942ba53fb52e5fce43b85cc735a7cf9c21947",
    "consecutive-3.28.bin": "7deff4d8d1ba8296ebf8bb3bec4466eb37069c764c7dc05ef49041cbecb1d53e",
    "consecutive-3.29.bin": "b1e7026e02ddcb95921ca334d5f9d58d1a696e1500591f431749f4db63376674",
    "consecutive-3.30.bin": "f3513ab29a96f2b96ece243121d780379b504c79c80b6fba71546d0d392b9b78",
    "consecutive-3.31.bin": "d03363f9cc0525c99dd4de0590e4d67fcca995cf460380fa8d9792234f964d56",
    "consecutive-3.32.bin": "e23247576fe35f983e70603a5ea196ed35c9bc96ebaefb00dd8d8fd1f6d6a84d",
    "consecutive-3.33.bin": "2bc4d637530ea170964565f3ca34a95a55d5fe79589575a1c5ccf7bd9207d73b",
    "consecutive-3.34.bin": "d33948868c23cf969e277b86175d520fbb0a0c8e5709810f799792402c3e3945",
    "consecutive-3.35.bin": "a64623b3c83aa056931cbafc0c3c7bf9927288c4d69efeb7d014fb5d7a885230",
    "consecutive-3.36.bin": "4ed83b1ba642396f21dbc025d6baee5ab0f086d7309f6eebbd0480e35ccfc77c",
    "consecutive-3.37.bin": "b4c966237d4075233a07c9656c98fc4a65b1a911cca1d815dc516ec41d007f89",
    "consecutive-3.38.bin": "820bcac2b4446a771db103a49c75a2245876f6fc803c7b433be788aea4293ac8",
    "consecutive-3.avro": "4b3d43309e4ebee464455a68465914821171b9da3271c27903c3c5eef623e764",
    "no-property.0.bin": "a742d0bffa3022aa313027077b92677ec040651fb73e07c025efd12b8a71cf3c",
    "no-property.avro": "96b4d7b4a23ea2d66de0cb7eab846751858b78bc51fd1c43dfeedebf34c1f131",
    "partition-key.0.bin": "fb99fb031d1a2fc1131d5beccc0d9e8ced27c7669ab1d9f7176563bcac70e01a",
    "partition-key.avro": "e51385a68e308ff9660273b08fa0b78f3b38e733b141320c7cf51475cd23e3bd",
    "property-boolean.0.bin": "ed268501ee4bc0318aa88adde88ff087fba00e5882b928a0a495586c7915408f",
    "property-boolean.avro": "436f634cbc96c911043d1affb16b65cf1cc27dcd1a1bb8203304c64a37408244",
    "property-byte.0.bin": "376a0eb6dd2b363f87abf717076b7cac2070b440e56a931d6d0d7d9c247b25fb",
    "property-byte.avro": "32184e52b14964b91cc0c5f3921787037a48626b2eb2b122525c496cc69f47c1",
    "property-char.0.bin": "3304db5eb49060aa52d4da2c99f5696251b817588b0105026fdb4a61fee6c58a",
    "property-char.avro": "35f227595e7825740ed34228918b9fbb45dce2d2fdcc84d686faac019fd7b386",
    "property-decimal128.0.bin": "06f984e482acf80bd14a54f5eff34b414877d1f61f0b11d7e06a36676d48db5f",
    "property-decimal128.avro": "dfb0346572ccd3bf978723087a6851f0e9aa24943d12534a50b5c7de65853955",
    "property-long.0.bin": "55ec8d0787e005428225713564c73e1f32c61ccc8b418210d6c7770086376d72",
    "property-long.avro": "8a4a5be88d04431c194482be6cd198498cd1039e1afe64f2e80c541011ad827e",
    "property-null.2.bin": "abe41326b3a04915b8b7b4ddf2baf9ec0b98777a8c1b38a5e31b476a1b971751",
    "property-null.3.bin": "ce81ee4efd4a6c699fd2221337398bb8c8d73828d47af0dbaabe1b5a5c24ad69",
    "property-null.avro": "f863b03284cd12e4ce93f58b40ccf4180a5318a96fc94d2eaf6412cf806543ce",
    "property-short.0.bin": "0ac6b19ae062b3bb6bfc8fd7af749fa08ea0b9fa8d6dc5146f6409ccbf9ff6f9",
    "property-short.avro": "32796b8e9e27a5cfc77ca8732115b10918d67c05fb9acd8d5755b427f61c5a49",
    "property-uint.0.bin": "542bfa9610759415e6ecbad4defe8fcd03afa721d132e4dcb2dc2dedff3dd546",
    "property-uint.avro": "9259ca4d73612c567f8a42d1d5d030b7a436c56b51c454c7c60a174fc0ddb7e9",
    "property-ulong.0.bin": "cf70a33a617458d28e4e3e515b936e2999acbc4009224cb125ea467483cc3395",
    "property-ulong.avro": "052f78fcfb29bdfeff5d4433971c0f6cdf8c77b8cb58f6ab7ce6971a97601d1a",
    "property-ushort.0.bin": "cbc173ef324d560a56956e97789a0ffcf75fa5f75fa1c1fc0eb143869028e2e5",
    "property-ushort.avro": "d2753d190b0fa9c2b8e5437b1a20bd7e7b0aaead6dbc2ef8fd3fcfc91d36b467",
    "property-uuid.0.bin": "208861735aeb0ba841cb06b53c2a93532cfc6a9b7c365d8b91298659f3acc4ce",
    "property-uuid.avro": "ded3b803787dfb19ce36a044ab42457f82d5657c28140d8c652f264eb7dda4a0",
    "types-and-fields.0.bin": "f69d29cede184066c0cc635a7adc53260fdce7afb19e1195ec2106ad3d5348f2",
    "types-and-fields.1.bin": "cd60f4c1f6485ee4fda60bcd788c38c47ca6c361d8f4c580daa7b4a80d2026b6",
    "types-and-fields.2.bin": "63569f045422b016d1045473e0211315df27257752a0df9214fabde66b4792d3",
    "types-and-fields.3.bin": "0d387008819e6080a5ef449da0d609e0876f1ce2368c94c6465d5fb0cc6597ac",
    "types-and-fields.avro": "bf85c7caabfda1d17ce6945740cbe63a1268fedab8565948fd3d108e19307eed",
}
NAMES = [file.removesuffix(".avro") for file in RECORDED if file.endswith(".avro")]
# What Capture stores in the place of a value of these types.
AMQP = "Microsoft.ServiceBus.Messaging.Amqp.Encoding."
OBJECT = "System.Object, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089"
STORED_TYPES = {
    "decimal128": "System.Decimal",
    "described": f"{AMQP}DescribedType",
    "list": f"System.Collections.Generic.List`1[[{OBJECT}]]",
    "map": f"{AMQP}AmqpMap",
}


def message_of(name, number):
    return (PAIRS / f"{name}.{number}.bin").read_bytes()


def numbers_of(name):
    """The numbers of the events in a file, in their order."""
    return sorted(int(file.split(".")[1]) for file in RECORDED if file.startswith(f"{name}.") and file.endswith(".bin"))


def stored_value(value):
    """A value as Capture stores it: its Avro type and the value."""
    content, why = read_messages.converted(value)
    if why:
        return "string", STORED_TYPES[value[0]] + read_messages.LOST
    return next(iter(content.items()))


def stored(message, event):
    """The event as Capture stores it: with the time twice, and with a text in the place of a value that it cannot store."""
    values = {code: content for code, (_, content), _ in read_messages.sections(message)}
    annotations = {
        read_messages.name_of(key): value for key, value in read_messages.pairs(values[read_messages.ANNOTATIONS])
    }
    fields = list(read_messages.entries("list", values.get(read_messages.PROPERTIES, b"")))
    system = [*zip(read_messages.FIELD_ORDER, fields, strict=False)]
    system += [(key, value) for key, value in annotations.items() if key not in read_messages.HUB_NAMES]
    system += [(key, annotations[key]) for key in (read_messages.PARTITION_KEY,) if key in annotations]
    time = datetime.datetime.fromisoformat(event["enqueued"])
    milliseconds = (time - read_messages.EPOCH) // datetime.timedelta(milliseconds=1)
    application = read_messages.pairs(values[read_messages.APPLICATION]) if read_messages.APPLICATION in values else []
    return {
        "seq": event["seq"],
        "offset": event["offset"],
        "enqueued_time_utc": f"{time.month}/{time.day}/{time.year} {time.hour % 12 or 12}:{time:%M:%S %p}",
        "system_properties": [
            *((key, *stored_value(value)) for key, value in system),
            (read_messages.TIME, "long", milliseconds),
        ],
        "properties": [(read_messages.name_of(key), *stored_value(value)) for key, value in application],
        "body": event["body"],
    }


def in_json(value):
    """The event in the canonical form, where bytes are base64."""
    if isinstance(value, bytes):
        return base64.b64encode(value).decode()
    return {key: in_json(inner) for key, inner in value.items()} if isinstance(value, dict) else value


def problems_of(name):
    """What is wrong with a file and its messages, one line for each fault."""
    case = make_stream_cases.parse_file(PAIRS / f"{name}.json")
    if set(case) != {"about", "events"}:
        yield "its keys are not the ones that the README names"
        return
    numbers = numbers_of(name)
    if [event["seq"] for event in case["events"]] != numbers:
        yield f"its events are not those with the numbers {numbers}"
        return
    records = []
    for number, given in zip(numbers, case["events"], strict=True):
        message = message_of(name, number)
        kind, event = read_messages.read(message)
        if kind != "event":
            yield f"the message {number} gives no event: {kind}"
            return
        # Compared as text, since 1 and true are equal in Python.
        right = in_json(event)
        if json.dumps(given, sort_keys=True) != json.dumps(right, sort_keys=True):
            yield f"the message {number} gives another event: {right}"
        records.append(make_cases.record(stored(message, event)))
    file = (PAIRS / f"{name}.avro").read_bytes()
    if make_cases.made_file(b"".join(records), file, len(records)) != file:
        yield "the messages give another file than Capture wrote"


def main():
    wanted = RECORDED.keys() | {f"{name}.json" for name in NAMES} | {"README.md"}
    present = {path.name for path in PAIRS.iterdir()}
    problems = [f"missing: {name}" for name in sorted(wanted - present)]
    problems += [f"unexpected: {name}" for name in sorted(present - wanted)]
    if not problems:
        problems = [
            f"{file}: this is not the recorded one"
            for file, wanted in RECORDED.items()
            if hashlib.sha256((PAIRS / file).read_bytes()).hexdigest() != wanted
        ]
        problems += [f"{name}: {problem}" for name in NAMES for problem in problems_of(name)]
    for problem in problems:
        print(problem)
    print(f"Capture's files: {len(NAMES)}, events: {len(RECORDED) - len(NAMES)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
