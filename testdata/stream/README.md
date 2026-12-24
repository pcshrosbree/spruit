# Stream cases

> *Small Capture files, each with the stream that a reader has to give for it, shared by the .NET and Rust
> implementations. The events are invented and the expected streams are written by hand from the specification. No
> reader exists yet, so no reader has been tried on them.*

The cases in [`testdata/capture/`](../capture/README.md) stop at what a file stores. These begin there: what the stored
values mean, and what a program gets. So far they cover the values of an event
([the event model](../../spec/event-model.md)). Cases for faults in the file itself, reads of several files, starts and
resumes are to follow ([#19](https://github.com/pcshrosbree/spruit/issues/19)).

## A case

Each folder is a case:

| File | What it holds |
| --- | --- |
| `case.json` | What is asked of the reader |
| `events.json` | The events that the Capture file stores, in a form for people. Written by hand |
| `blobs/` | The Capture file. [`make_stream_cases.py`](../../spikes/capture-cases/make_stream_cases.py) makes it from `events.json` |
| `expected.jsonl` | The stream that the reader has to give, in the [canonical form](../../spec/stream-items.md#canonical-form) with [the event's own keys](../../spec/event-model.md#canonical-form). Written by hand |

After a change to an `events.json`, run `python3 spikes/capture-cases/make_stream_cases.py`, and commit both files.
With `--check` it reports a Capture file that is out of date. Either way it also checks the form of the other files. It
does not check that the values in an expected stream are right.

`expected.jsonl` is stricter than the canonical form in how it is written. Each line, the last one
included, ends in a line feed alone. Hex digits are lowercase, and base64 has its padding.

### `case.json`

| Key | Meaning |
| --- | --- |
| `about` | What the case shows. It does not affect the result |
| `rules` | A list of the rules of the [specification](../../spec/README.md) that it tests |
| `wrong_reader` | A list of mistakes that the case is there to find. They do not affect the result |
| `open` | Present when a part of the expected result is not settled yet. It names that part, which may change |
| `stopped_at` | Present when the read stops at an event that it cannot use: the sequence number of the event at fault, which the error has to name |
| `read` | `file`: the read of one file in memory ([decision 0039](../../docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)) |
| `include_offset` | Whether the program asked for the offset ([EVENT-5](../../spec/event-model.md#fields)) |
| `asks_hub` | `false`: the reader asks the hub nothing |
| `files` | A list of the files to read, as paths from the case's folder: `blobs/` and a name of lowercase letters, digits and hyphens that ends in `.avro` |

### `events.json`

An object from the path of each file to its blocks. A block is a list of events, in the order stored. An event has `note`, which says
what is special about it, and then the six keys that [the Capture file cases](../capture/README.md#a-case) use, with the same meaning and in the
order `seq`, `offset`, `enqueued_time_utc`, `system_properties`, `properties`, `body`. The file has the `observed` schema and the `null` codec.

## Running a case

1. Read the file with the read that gives a stream of items (decision 0039, point 3). Each case is a read of its own, from the start of the file.
2. Ask for the offset if `include_offset` says so.
3. Write every item that the read gives as lines of the canonical form, and its end as the `end` line. A gap item or a mode change is written too, and then fails the comparison, since no case expects one. For now a watermark also
   fails the test ([Comparison](../../spec/stream-items.md#comparison)).
4. Compare the lines with `expected.jsonl`, in order, as [the canonical form](../../spec/stream-items.md#comparison) says: parsed, so that key order and white space do not matter.
5. If the case has `stopped_at`, check that the error names the event that is stored right after the ones that came out: its block, its place in that block, and its sequence number, which is `stopped_at`. If there is an `event` line, check that the error also names the last one's sequence number as the last delivered. Otherwise it must name none. The `end` line has no place for them.

A reader may list an event's dropped keys in any order ([EVENT-16](../../spec/event-model.md#when-two-events-are-the-same)). The canonical form sorts them, so sort them before the comparison. What the lines leave out, such as
that no batch is empty, [is checked apart](../../spec/stream-items.md#comparison).

## Errors

The `end` line names the error that stopped the read. These names are provisional until
[#27](https://github.com/pcshrosbree/spruit/issues/27) settles them. That issue also has to settle whether a gap item comes before such an error; for now none does. Each case with an error says so in `open`. A
test maps a name to its language's own error in one place, so that a new name changes one line.

| Name | The read stops because |
| --- | --- |
| `enqueued-time-unusable` | An event has no usable enqueued time ([EVENT-4](../../spec/event-model.md#fields)) |
| `offset-unusable` | An event has no usable offset ([EVENT-5](../../spec/event-model.md#fields)) |
| `sequence-number-not-rising` | An event's sequence number is not greater than that of the event before it in the file ([decision 0039](../../docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), point 4) |

The good events stored before the one at fault come out first, also those of its own block. The event at fault and those after it never do ([decision 0069](../../docs/decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)).

## What the cases do not cover

- **Live events.** Conversions from AMQP types, and an annotation whose value is null, which a Capture file's schema
  does not allow.
- **Warnings and counts,** which are not part of the stream.
- **How a reader is built.** A case gives the lines of the stream, and not how they are divided into batches.
