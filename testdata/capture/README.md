# Capture file cases

> *Small Capture-shaped files, each with the result a decoder is expected to give, shared by the
> .NET and Rust decoders. Every file is generated from invented events: none is a real Capture
> file.*

[`spikes/capture-cases/make_cases.py`](../../spikes/capture-cases/make_cases.py) writes every file
in the four folders below. Do not edit them by hand: change the script, run it, and commit both.
`python3 spikes/capture-cases/make_cases.py --check` reports a file that is out of date.

| Folder | What it holds |
| --- | --- |
| [`valid/`](valid/) | Files of the two Capture schemas, with the `null` and `deflate` codecs, that a decoder reads whole |
| [`malformed/`](malformed/) | Files that a decoder refuses. Each has one fault, except those whose names start with `order-`: they have two, and show which is found first |
| [`departures/`](departures/) | Files that are not in the form seen in real Capture files so far: another schema or codec, another form of time, offset or number, another layout of a file with no events. A decoder refuses some of them. `empty-header-only` and `empty-deflate-no-bytes` are not valid Avro; the rest are |
| [`limits/`](limits/) | Files that reach a limit or go over it, each with the limits that it is read with. Those whose names start with `order-` have two faults, and show which is found first |

## A case

A case shows what Spruit's own decoder gives by itself. It reads the two Capture schemas; anything
the reader does with another file, before or after, is not part of the case. Each case is two
files with the same name. The `.avro` file is the input. The `.json` file holds:

| Key | Meaning |
| --- | --- |
| `about` | What the case shows. It does not affect the result |
| `open` | Present when the expected result rests on a question that is not settled yet, which it names. The result may change with the answer. A question about what the reader does afterwards is in `about` instead |
| `schema` | `observed` or `documented`: which of the two [Capture schemas](../../docs/design/platform-facts.md#avro-record-schema) the file has. `observed` is the one in real files, with `null` in the `Properties` union. `null` if the decoder refuses the file while opening it |
| `codec` | `null` or `deflate`, as a string; JSON's `null` if the decoder refuses the file while opening it |
| `events` | The events delivered, in order. With an error, the ones before it (see [Errors](#errors)) |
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
decoder finds that before it reads any block. The files of these cases are valid Avro all the same, and their records follow the
schema they have. Whether a schema that Avro does not allow can get this name too is open
(`schema-name-not-allowed`).

The events of the blocks before the one at fault are always delivered. Which events of the faulty
block are delivered is not settled. The cases give the result of a decoder that checks a block's
count, size and sync marker first, then delivers each event as it decodes it, and gives the error in
place of the last event if bytes follow the last record. Where another order would change the result,
`open` says so.

## What the cases do not cover

- **The limits' defaults.** They are not settled, so each decoder tests its own.
- **What an event's fields mean.** The cases stop at what is stored.
- **What the reader does about a departure.** They show only what a decoder finds.
