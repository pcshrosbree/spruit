# Capture file cases

> *Small Capture-shaped files, each with the result a decoder is expected to give, shared by the
> .NET and Rust decoders. A script makes almost all of them from invented events. Two are real files
> that Capture wrote.*

[`spikes/capture-cases/make_cases.py`](../../spikes/capture-cases/make_cases.py) writes every file
in the first five folders below. Do not edit them by hand: change the script, run it, and commit both.
`python3 spikes/capture-cases/make_cases.py --check` reports a file that is out of date. It also makes the two files in `real/` again, from the events that they should give and each file's own sync marker, and compares every byte. It knows the two by their hashes, so nothing else can take their place.

| Folder | What it holds |
| --- | --- |
| [`valid/`](valid/) | Files of the two Capture schemas, with the `null` and `deflate` codecs, that a decoder reads whole |
| [`malformed/`](malformed/) | Files that a decoder refuses. Each has one fault, except those whose names start with `order-`: they have two, and show which is found first |
| [`departures/`](departures/) | Files that are not in the form seen in real Capture files so far: another schema or codec, another form of time, offset or number, another layout of a file with no events. A decoder refuses some of them. `empty-header-only` and `empty-deflate-no-bytes` are not valid Avro; the rest are |
| [`schemas/`](schemas/) | Files whose schema is not JSON that every program reads in the same way, says something else than the two Capture schemas, or says the same in other words. A decoder refuses most of them. Those whose names start with `order-` have two faults, and show which is found first. The prototypes do not read these cases: they leave schemas to general Avro libraries, which judge some of them in another way |
| [`limits/`](limits/) | Files that reach a limit or go over it, each with the limits that it is read with. Those whose names start with `order-` have two faults, and show which is found first |
| [`real/`](real/) | Two files that Capture wrote for a test hub of this project, as they were: one for a window without events, and one with a single event, whose body is one byte. They come from the [capture files run](../../spikes/results/capture-files-run.md) of 25 December 2026. The second holds the time of its event. Neither names a person or a resource |

## A case

A case shows what Spruit's own decoder gives by itself. It reads the two Capture schemas; anything
the reader does with another file, before or after, is not part of the case. Each case is two
files with the same name. The `.avro` file is the input. The `.json` file holds:

| Key | Meaning |
| --- | --- |
| `about` | What the case shows. It does not affect the result |
| `open` | Present when the expected result rests on a question that is not settled yet, which it names. The result may change with the answer. What the reader does afterwards is in `about` instead, with the rule of the [event model](../../spec/event-model.md) |
| `schema` | `observed` or `documented`: which of the two [Capture schemas](../../docs/design/platform-facts.md#avro-record-schema) the file has. `observed` is the one in real files, with `null` in the `Properties` union. `null` if the decoder refuses the file while opening it |
| `codec` | `null` or `deflate`, as a string; JSON's `null` if the decoder refuses the file while opening it |
| `events` | The events delivered, in order. None if opening the file fails. For a block error, only those from earlier blocks (see [Errors](#errors)) |
| `error` | The kind of error with which the decoder refuses the file, or `null` |
| `limits` | Present in `limits/` only: the limits to read the file with, by their names in [the specification](../../spec/capture-file.md#limits). The others keep their defaults |
| `limit` | Present with the error `limit-exceeded` only: the name of the limit. The error also gives its value, which is the one in `limits` |

An event has the record's six fields, as stored:

- `seq`: a JSON integer in the range of a signed 64-bit integer. Never parse it through a
  floating-point number.
- `offset` and `enqueued_time_utc`: strings, not interpreted.
- `system_properties` and `properties`: lists of `[key, value]` pairs in the order stored, so that
  a repeated key stays visible. A value is an object whose one key is its type: `long` (a JSON
  integer), `string`, `bytes` (lowercase hex), `double` (the 64 bits as 16 hex digits, most
  significant first, so that a NaN and a negative zero can be compared) or `null`.
- `body`: lowercase hex, or `null` for a null body, which is not the same as an empty one.

## Errors

An error's name says what the decoder found. Each language maps the name to its own error type.
Where a value is read from too few bytes there are two: `length-exceeds-input` when a stored length
is more than the bytes left, and `truncated` when the bytes end before or inside a value that has no
stored length, such as a number or a sync marker.

`unexpected-schema` means that the decoder does not accept the file's schema as one of the two, for
example because the type of `SequenceNumber`, a `long`, has the logical type `timestamp-millis`. The
decoder finds that before it reads any block. The files of these cases in
`departures/` are valid Avro all the same. In both `departures/` and `schemas/`, the records follow the schema they have,
if it can be read.

In `schemas/`, some files have a schema that Avro does not allow, and `about` says so. If the rule that it breaks is
about a name or a type, as in `field-name-not-allowed`, the schema is unexpected. If it is about an attribute that
decides nothing about the stored bytes, as in `unknown-order`, the file is read all the same.

The events of the blocks before the one at fault are always delivered, and those of the faulty block
never. The cases give the result of a decoder that checks a block's count, size and sync marker before
its records. Where another order would change the result, `open` says so.

## Running the cases from several sources

A file gives the same result wherever its bytes come from ([CAP-35](../../spec/capture-file.md#where-the-bytes-come-from)). So once a library can read a file from another source than memory, its tests run every case from three, with the same bytes and the same limits:

1. **From memory.**
2. **From a source that brings no more than it was asked for.**
3. **From a source that reads ahead,** within the bound of CAP-35.

All three know the file's length, and none of them fails. The end of a piece before that length is not the end of the file. Each run has to give what the case expects, as described above. Each case has one expected result. The choice of error that [CAP-32](../../spec/capture-file.md#limits) leaves for a faulty `deflate` stream is in no case, and each language tests it by itself.

## What the cases do not cover

- **The limits' defaults.** They are not settled, so each decoder tests its own.
- **What an event's fields mean.** The cases stop at what is stored.
- **What the reader does about a departure.** They show only what a decoder finds.
- **Faults of a source,** such as a disk that cannot be read, or a file that changes while it is read ([CAP-36 and CAP-37](../../spec/capture-file.md#where-the-bytes-come-from)). Each language has tests of its own for them.
