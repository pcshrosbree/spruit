# Recorded pairs

> *Fifty-nine events, each recorded twice: as the AMQP message that a hub sent, and in a file that Capture wrote. Both have to give the same event. What we sent is invented. The rest is what Azure made of it, byte for byte. The tests of both libraries, .NET and Rust, read both.*

They come from four runs on Azure in December 2026, three with Standard namespaces and one with a Premium one. The other messages in the test data, in [`live/`](../live/README.md) and [`message-limits/`](../message-limits/README.md), are made up.

## A file and its messages

There are 22 files of Capture, and 59 messages, one for each event in those files:

| File | What it holds |
| --- | --- |
| `NAME.avro` | The file that Capture wrote |
| `NAME.NUMBER.bin` | The message of the event with this sequence number, as the hub sent it: all its sections one after another, without the frames in which AMQP carries them |
| `NAME.json` | What the file shows, and the events that both have to give |

The `.json` file has two keys:

| Key | Meaning |
| --- | --- |
| `about` | What was sent |
| `events` | All events of the file in their order, in [the canonical form](../../spec/stream-items.md#canonical-form), with their offsets. `origin` and `merge_time` are left out: the first differs between the two, and the second comes from the read as a whole |

## What they show

| Files | Events | What they show | Run |
| --- | --- | --- | --- |
| `consecutive-1`, `-2`, `-3` | 12 each | Three files of one partition, one right after the other: the numbers 3 to 38 without a hole, sent five seconds apart. A test can go from the files to the hub in the middle of a file or at its end | [Renewing a token](../../spikes/results/renewal-run.md) |
| `partition-key` | 1 | An event with a partition key | [Premium](../../spikes/results/premium-run.md) |
| `property-null` | 2 | A property whose value is null, beside a string, a binary value and an int | the same |
| `types-and-fields` | 4 | Properties of the types ubyte, int, binary, symbol, string and timestamp. A list, two maps and a described value, which Capture cannot store, and which both libraries drop. Annotations of the sender. All 13 fields of the properties section | [Fidelity](../../spikes/results/fidelity-run.md) |
| `body-value-string` | 1 | A body that is a single string. It holds the encoded section | the same |
| `body-two-data-sections` | 1 | A body in two data sections, which are joined | the same |
| `property-…`, the other ten | 1 each | One property each, always called `value`, of ten AMQP types. Capture stores another type for most of them, and [EVENT-9](../../spec/event-model.md#property-values) makes both the same. The `decimal128` is dropped | [A hub made again](../../spikes/results/hub-made-again-run.md) |
| `body-sequence`, `body-value-long` | 1 each | A body that is an AMQP sequence or a single value. Both hold the encoded section | the same |
| `no-property`, `body-data` | 1 each | Ordinary events, sent beside the others for comparison | the same |

**Three bodies hold an encoded section.** Their bytes are the same in the message and in the file. For a string, [EVENT-6](../../spec/event-model.md#body) says that this is always so. For other values and for sequences, it leaves that open.

## How they are checked

[`check_pairs.py`](../../spikes/capture-cases/check_pairs.py) knows the 81 recorded files by their hashes. It works each event out again from its message, and makes Capture's file again from the messages, byte for byte. Only the marker, 16 bytes that Capture chooses for each file, is taken from the file itself. `just spikes-cases-check` runs it. The expected events were written from what was sent and from the event model. The numbers, the offsets and the times at which they were enqueued are the hub's.

Do not edit or replace a recorded file. A new recording gets a new name.

## What is in the bytes

- **From us:** properties, annotations and fields with invented values, such as `subject-1`; bodies such as `{"id":"seam-1-000003","n":3}`; and in some events a label of the test run, such as `r20261223t005206z2fe4`.
- **From Azure:** each event's number, offset and enqueued time, the epoch of the sequence number in the message, and Capture's schema and marker in the file. In place of a value that it cannot store, Capture writes a text about the type. The `PublicKeyToken` in one of these texts is no secret: it is Microsoft's public mark for a part of .NET.
- **Not in them:** a name of a hub, a namespace, an account or a person, an address, a secret key or a token for signing in. The files had names of their own in storage, which are left out.

## What the pairs do not cover

- Events sent through Kafka's endpoint or over HTTPS.
- The property types `double` and `float`, and an array.
