# The decoder boundary

> *How the archive reader is to call its Capture file decoder, so that another decoder can take the place of Spruit's
> own. There are three calls, for a file, for the start of a block and for a whole block, and none for a single event of
> the stream. Spruit reads the container and checks what it can; the rest it has to trust.*

> **Status:** design; the boundary is not implemented yet. Spruit's own decoder is, and the read of one Capture file in memory
> calls it directly.

[Decision 0037](../decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md) says that there is such
a boundary in both languages, and that it is internal at first. This page says how it is meant to work. It can change
without a new record, as long as the points of that record hold. The rules for the file itself are in [the
specification](../../spec/capture-file.md), and win over this page. What is marked *proposed* here changes what a
user sees, and becomes a rule only in the specification.

## Who does what

- **Spruit** reads the header, the codec, the framing and the sync markers, decompresses the blocks, and applies the
  limits on all of these. It turns stored events into the events that a consumer gets.
- **The decoder** turns a block's data into stored events: the six fields as CAP-28 and CAP-29 of the specification
  describe them.
- **A replacement** is supplied by the user: in .NET as an interface, which ordinary dependency injection can supply,
  and in Rust as a trait object. It is given Spruit's decoder itself and the limits that apply. For a file that it does
  not want to decode, it returns what Spruit's decoder returns. It decides that by the schema, when the file is opened.

## The three calls

| Call | Goes in | Comes out |
| --- | --- | --- |
| **Open,** for each file | The schema's text | A decoder for this file, or a refusal: it does not accept the schema |
| **First event,** when a search looks at a file | The start of the data of the first block that has records, and whether that is the whole block | The first stored event, in a batch, or "more bytes needed" |
| **Decode,** for each block that has records | The block's data, its number of records, and a batch to add to | The stored events, added in their order, and the number of bytes used |

Each call can also give an error (see [Errors](#errors)).

- **Before Open,** Spruit refuses a file whose schema cannot be read, by
  [CAP-14](../../spec/capture-file.md#the-schema). It reports a schema that it does not know, and one whose text differs
  from a known one. So a replacement cannot hide it. For a schema that Spruit does not know, the replacement decides
  whether it accepts it. It need not check that Avro allows it ([decision
  0042](../decisions/0042-schema-parts-that-do-not-affect-reading-are-not-checked.md)).
- **Another decoder in use** is reported too, and the documentation says what that means. *Proposed.*
- **Files can be opened at the same time.** What Open returns is used by one call at a time, and remembers nothing from
  one block to the next: blocks can come in any order. To decode two blocks at once, the reader opens the file twice. It
  still takes their events and errors in the order of the file.
- **How the calls are made.** Through an interface in .NET and through `dyn` in Rust, so that a reader can hold a
  decoder chosen at run time. Decode is called for each block, so it is on a hot path, where the
  [.NET](../contributing/dotnet.md#hot-paths) and [Rust](../contributing/rust.md#hot-paths) guides ask the design to
  name such a call. This names that one call. The call itself allocates nothing, and what 0036 allows for a default .NET
  event stays allowed.

## Adding events

The batch is a type of Spruit's own, and adding to it is not a call through an interface.

- **The decoder hands over borrowed values:** spans in .NET, slices in Rust. In .NET it can also give text that it
  already has as a string. The decoder keeps nothing of a block after the call.
- **The batch decides where a value lives.** It copies the value, or refers to the block's memory if the value lies
  there and the batch keeps that memory. So one way of adding serves every form of memory in [decision
  0036](../decisions/0036-who-owns-an-events-memory.md).
- **An event counts only once the decoder has ended it.** What a fault leaves half added is dropped.
- **The batch refuses** more events than the block says it has, and more memory than its limit. It remembers that it
  did: the block then fails, even if the decoder says that all went well.
- **The reader takes no event of a block** until the call has ended and Spruit has made its checks.
- **What the batch, the blocks and the copies take counts in the reader's budget** ([invariant 13](invariants.md)). What
  a replacement allocates for itself does not, and Spruit cannot bound it.

## Finding a starting place

The [index search](performance.md) looks at the start of many files, about 64 KB of each by the present estimate, while
blocks of 2 MB have been seen. "First event" serves only this, and its result is never delivered. The search passes over
blocks of no records. This is the proposed answer to CAP-4; the [reader page](reader.md#seeking) still speaks of the
file's first block.

- **More bytes.** The reader can call again with a longer start. A decoder may ask for more until it has the whole
  block, which costs reading it. Asking for more than the whole block is an error of the decoder.
- **Errors.** If the bytes look faulty, the reader reads the whole block, and what Decode says counts. *Proposed.*
- **The same event later.** When the block is read whole, its first event has to have the values that the search used,
  or the reader stops with an error. *Proposed.* This is no protection for a file that the search passes over: that file
  is never read whole.
- **The index.** An index entry is good only for the decoder that gave it, in the same version and with the same
  settings. An index that is kept from one run to the next leaves out what a replacement gave, unless it can tell all of
  that.

## Errors

| Kind | What the reader does |
| --- | --- |
| The schema is refused | Reports it and stops. A file with no events is open ([#114](https://github.com/pcshrosbree/spruit/issues/114)) |
| The block is faulty | Stops with an error, after the events of the blocks before it, and delivers nothing of that block |
| The decoder failed, or broke a rule on this page | Stops with an error, and delivers nothing of that block. *Proposed* |

- **No error is taken for the end of the file,** and none that a user sees holds an event's contents.
- **A decoder returns an error for bad input.** In .NET, the reader also treats any exception from a decoder as a
  failure of the decoder, except those that no code should catch. In Rust, a panic is not caught.

## What Spruit checks, and what it cannot

**Whoever decodes, Spruit checks:**

- the container, the limits outside records, and the file's length against the length that storage gives;
- that a block of no records has no data once it is decompressed, as CAP-21 proposes;
- that a block gives as many events as it says, and that the decoder says it used all the block's bytes;
- that sequence numbers rise, from one block and one file to the next too;
- that the values the reader needs are there.

With a schema that Spruit does not know, a count that is within its limit but too high for the data shows only after
decoding, because the least size of a record is not known.

**A replacement has to do the rest right, and Spruit cannot check that it does:**

- give every record of the block, and no other;
- give each value as stored, and refuse damaged ones;
- keep every property in its stored order, a repeated one included;
- give the same events for the same bytes every time;
- bound the memory and the time that it takes itself;
- keep within limits inside a record, such as the entries of one map.

**When it does not,** the worst cases are:

- **A search starts too late.** If the first sequence number of a file comes out too low, events before that file can be
  skipped with no gap item.
- **The check at a switch between archive and live is wrong.** A wrong sequence number, offset or time can give a gap
  item where nothing is missing. It can also make two different events look the same, and then one is lost without a
  sign.
- **A time that is too late raises the merge time** until the partition catches up ([invariant 10](invariants.md)). A
  checkpoint can keep it, so it can outlive a restart.

## What was tried

A trial put three decoders behind an earlier form of the boundary, in private copies of the prototypes, on the 115
shared Capture cases:

| Decoder | Lines of code, Rust and .NET | Cases as expected, Rust and .NET | What differs |
| --- | --- | --- | --- |
| Spruit's prototype | 71 and 95 | 115 and 111 | The four in .NET, which the prototype also has without the boundary |
| One written by hand, for a schema with an added field, that leaves the rest to Spruit's | 99 and 118 | 114 and 110 | The same as for Spruit's prototype, and the added schema, which it is meant to read |
| One on a general Avro library: `apache-avro` 0.23, `Apache.Avro` 1.12.1 | 82 and 95 | 84 and 81 | See below |

Wherever both calls gave an event, "first event" gave the same one as Decode. In .NET, all three added their events from
borrowed values, to a batch in the default form of decision 0036 and to one in pooled memory. Both forms gave the same
results. Decoding the blocks of the 24 files in `valid/`, 33 small events, again and again on .NET 11 showed:

- **In the default form,** Spruit's decoder allocated as much as when it made the records itself.
- **In the pooled form,** it allocated nothing once its buffers had grown, and every value stayed in the block's memory.
  The decoder on `Apache.Avro` still allocated, inside the library.

What the libraries showed:

- **Both read damaged files that Spruit's decoder refuses.** `Apache.Avro` gave changed text for bytes that are not
  UTF-8, and read a union index of more than 32 bits as another type. The counts and the bytes used were right, so
  Spruit could not have noticed.
- **Both kept only the last of a repeated property,** and the Rust one lost the order of properties.
- **Neither can say whether more bytes would help.** That is why "first event" is told when it has the whole block.

**Not tried yet:** giving pooled memory back, and keeping a block's memory after the next block is read; a batch's
memory limit in .NET; two blocks at once; a decoder that fails; hostile files beyond the shared cases; real files; and
speed.

## When it comes

Spruit's own reader is to use the boundary for its default decoder. The change that brings the boundary puts that decoder
behind it, with a test in which a replacement decodes one schema itself and leaves the others to Spruit's decoder.
