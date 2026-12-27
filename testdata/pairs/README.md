# Recorded pairs

> *Fourteen events, each recorded twice: as the AMQP message that a hub sent, and as the file that Capture wrote. Both have to give the same event. What we sent is invented. The rest is what Azure made of it, byte for byte. The tests of both libraries, .NET and Rust, read the files. So far, only the .NET tests read the messages.*

They come from [a run on Azure](../../spikes/results/hub-made-again-run.md) on 27 December 2026, with one Standard namespace. The other messages in the test data, in [`live/`](../live/README.md), are made up.

## A pair

Each pair is three files with the same name:

| File | What it holds |
| --- | --- |
| `.avro` | The file that Capture wrote. It holds this one event |
| `.bin` | The message as the hub sent it: all its sections one after another, without the frames in which AMQP carries them |
| `.json` | What the pair shows, and the event that both have to give |

The `.json` file has two keys:

| Key | Meaning |
| --- | --- |
| `about` | What was sent |
| `event` | The event in [the canonical form](../../spec/stream-items.md#canonical-form), with its offset. `origin` and `merge_time` are left out: the first differs between the two, and the second comes from the read as a whole |

The property is always called `value`.

| Pairs | What they show |
| --- | --- |
| `property-…` | One property each, of ten AMQP types. Capture stores another type for most of them, and [EVENT-9](../../spec/event-model.md#property-values) makes both the same. The `decimal128` is dropped |
| `body-sequence`, `body-value-long` | A body that is an AMQP sequence or a single value. Both hold the encoded section |
| `no-property`, `body-data` | Ordinary events, sent beside the others for comparison |

**There is one body of each of the two kinds.** Its bytes are the same in the message and in the file. [EVENT-6](../../spec/event-model.md#body) leaves open whether that is always so.

## How they are checked

[`check_pairs.py`](../../spikes/capture-cases/check_pairs.py) knows the 28 recorded files by their hashes. It works each event out again from the message, and makes Capture's file again from the event, byte for byte. `just spikes-cases-check` runs it. The expected events were written from what was sent and from the event model. The numbers, offsets and times in them are the hub's.

Do not edit or replace a recorded file. A new recording is a new pair.

## What is in the bytes

- **From us:** the property, and a body such as `a 1 p0 000000`, filled up with dots to 48 bytes.
- **From Azure:** the event's number and offset, which are both 0 since each event was the first on its partition, its time, the epoch of the sequence number in the message, and Capture's schema and marker in the file.
- **Not in them:** a name of a hub, a namespace, an account or a person, an address, a key or a token. The files had names of their own in storage, which are left out.

## What the pairs do not cover

- A partition key, annotations of the sender, and the fields of the properties section.
- Several events in one file.
- Events sent through Kafka's endpoint or over HTTPS.
- The property types `int`, `string`, `double`, `float`, `binary`, `timestamp` and `symbol`, and a value that is null.
