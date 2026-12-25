# Stream cases

> *Small Capture files, each with the stream that a reader has to give for it, shared by the .NET and Rust
> implementations. The events are invented and the expected streams are written by hand from the specification. There is
> no finished reader yet. The tests in both languages run the parts that exist on the cases.*

The cases in [`testdata/capture/`](../capture/README.md) stop at what a file stores. These begin there: what the stored
values mean, and what a program gets. So far they cover the values of an event
([the event model](../../spec/event-model.md)), and what one file gives: its blocks, and what comes out of a damaged file. Reads of several files are in
[`testdata/partition/`](../partition/README.md).

## A case

Each folder is a case:

| File | What it holds |
| --- | --- |
| `case.json` | What is asked of the reader |
| `events.json` | The events of the Capture file, block by block, before any damage is applied, in a form for people. Written by hand |
| `blobs/` | The Capture file. [`make_stream_cases.py`](../../spikes/capture-cases/make_stream_cases.py) makes it from `events.json`, and applies the `damage` in `case.json` |
| `expected.jsonl` | The stream that the reader has to give, in the [canonical form](../../spec/stream-items.md#canonical-form) with [the event's own keys](../../spec/event-model.md#canonical-form). Written by hand |

After a change to an `events.json`, or to the `damage` in a `case.json`, run `python3 spikes/capture-cases/make_stream_cases.py`, and commit the Capture file too.
With `--check` it reports a Capture file that is out of date. Either way it also checks the form of the other files. Of an
expected stream, it checks the numbers, enqueued times and merge times of the events, the gap items, and how the read ends. Of the other values it checks only the form.

`expected.jsonl` is stricter than the canonical form in how it is written. Each line, the last one
included, ends in a line feed alone. Hex digits are lowercase, and base64 has its padding.

### `case.json`

| Key | Meaning |
| --- | --- |
| `about` | What the case shows. It does not affect the result |
| `rules` | A list of the rules of the [specification](../../spec/README.md) that it tests |
| `wrong_reader` | A list of mistakes that the case is there to find. They do not affect the result |
| `open` | Present when a part of the expected result is not settled yet. It names that part, which may change |
| `damage` | Present when the Capture file is damaged: what the script does to the file that it makes from `events.json` ([Damage](#damage)) |
| `stopped_at` | Present when the read stops at an event that it cannot use: the sequence number of the event at fault, which the error has to name |
| `read` | `file`: the read of one file in memory ([decision 0039](../../docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md)) |
| `include_offset` | Whether the program asked for the offset ([EVENT-5](../../spec/event-model.md#fields)) |
| `asks_hub` | `false`: the reader asks the hub nothing |
| `files` | A list of the files to read, as paths from the case's folder: `blobs/` and a name of lowercase letters, digits and hyphens that ends in `.avro` |

### `events.json`

An object from the path of each file to its blocks. A block is a list of events, in the order stored. An event has `note`, which says
what is special about it, and then the six keys that [the Capture file cases](../capture/README.md#a-case) use, with the same meaning and in the
order `seq`, `offset`, `enqueued_time_utc`, `system_properties`, `properties`, `body`. The file has the `observed` schema and the `null` codec.

### Damage

`damage` is an object with `kind`, and for damage in a block also `block`, its number from 0. The file then has one fault that a decoder finds:

| `kind` | What is wrong in the file | The error |
| --- | --- | --- |
| `bad-magic` | The fourth byte is 2, not 1 | `bad-magic` |
| `other-codec` | The header names the codec `snappy`, which Spruit does not support. The reader refuses the header, and does not look at the blocks. That is no sign of damage | `unsupported-codec` |
| `cut-after-header` | The file ends after its header. None of the blocks in `events.json` is there | `truncated` |
| `other-sync-marker` | Another sync marker follows the block | `bad-sync-marker` |
| `extra-byte` | A byte of zeros follows the block's last event, inside the block | `block-trailing-bytes` |
| `cut-before-sync-marker` | The file ends before the sync marker of this block, which is the last one | `truncated` |
| `bad-union-index` | The body of the block's last event has the type number 2. The schema has only 0, for `null`, and 1, for `bytes` | `union-index-out-of-range` |

Every other kind of damage is a decoder's matter, and has its case in [`testdata/capture/`](../capture/README.md).

## Running a case

1. Read the file with the read that gives a stream of items (decision 0039, point 3). Each case is a read of its own, from the start of the file.
2. Ask for the offset if `include_offset` says so.
3. The call that opens the stream has to succeed, also for a file with a damaged header: the error comes from the stream (decision 0039, point 4). Write every item that the read gives as lines of the canonical form, and its end as the `end` line. After an error, check that the stream has ended and gives nothing more ([ITEM-21](../../spec/stream-items.md#what-is-not-an-item)). A gap item or a mode change is written too, and then fails the comparison, since no case expects one. For now a watermark also
   fails the test ([Comparison](../../spec/stream-items.md#comparison)).
   A library that has only [the plain read](../../docs/decisions/0074-the-plain-read-of-a-file-in-memory.md) so far runs the cases through that. It gives events and an error and no other items, and in Rust a damaged header shows when the file is opened.
4. Compare the lines with `expected.jsonl`, in order, as [the canonical form](../../spec/stream-items.md#comparison) says: parsed, so that key order and white space do not matter.
5. If the case has `stopped_at`, check that the error names the event that is stored right after the ones that came out: where its block starts in the file, the event's place in that block, counted from 0, and its sequence number, which is `stopped_at`. If there is an `event` line, check that the error also names the last one's sequence number as the last delivered. Otherwise it must name none. The `end` line has no place for them.
6. If the read ends with an error and the case has no `stopped_at`, check the last delivered number in the same way.

A reader may list an event's dropped keys in any order ([EVENT-16](../../spec/event-model.md#when-two-events-are-the-same)). The canonical form sorts them, so sort them before the comparison. What the lines leave out, such as
that no batch is empty, [is checked apart](../../spec/stream-items.md#comparison).

## Errors

The `end` line names the error that stopped the read ([ITEM-22](../../spec/stream-items.md#what-is-not-an-item)). A test maps a name to its language's own error in one place.
The error itself gives no gap item, and none of these cases has a gap.

| Name | The read stops because |
| --- | --- |
| `enqueued-time-unusable` | An event has no usable enqueued time ([EVENT-4](../../spec/event-model.md#fields)) |
| `offset-unusable` | An event has no usable offset ([EVENT-5](../../spec/event-model.md#fields)) |
| `sequence-number-not-rising` | An event's sequence number is not greater than that of the event before it in the file ([decision 0039](../../docs/decisions/0039-a-capture-file-in-memory-and-no-channels-in-the-api.md), point 4) |
| `bad-magic`, `truncated`, `bad-sync-marker`, `block-trailing-bytes`, `union-index-out-of-range` | The file is damaged ([CAP-33](../../spec/capture-file.md#errors)) |
| `unsupported-codec` | The file has a codec that the reader does not have ([CAP-15](../../spec/capture-file.md)) |

The first block with a fault decides. If it cannot be decoded, the decoder's error counts, and no event of that block comes out. If it can, the first event in it that cannot be used gives the error. The good events before that one come out first,
also those of its own block. Nothing at or after the fault comes out ([CAP-3](../../spec/capture-file.md#reading), [decision 0069](../../docs/decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)).

## What the cases do not cover

- **Live events.** Conversions from AMQP types, and an annotation whose value is null, which a Capture file's schema
  does not allow.
- **Warnings and counts,** which are not part of the stream.
- **How a reader is built.** A case gives the lines of the stream, and not how they are divided into batches.
