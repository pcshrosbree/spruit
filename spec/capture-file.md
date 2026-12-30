# The Capture file

> *How both decoders read an Event Hubs Capture file: the container's header, its schema, its blocks and codecs, and the
> six stored fields of each record. It gives the checks a decoder makes, their order, and the error each one ends in, so that
> .NET and Rust read the same files and refuse the same files. The decoder returns each field as stored: the event model
> defines what it means, and the reader decides what to do after an error. Rules marked open name the issue that settles them.*

> **Status:** specified, with open points ([#20](https://github.com/pcshrosbree/spruit/issues/20),
> [#114](https://github.com/pcshrosbree/spruit/issues/114)). Both libraries read a file
> that is in memory or on a local disk by these rules. In both, an internal reader of files in storage uses them too, in Rust only for a small partition. No program can call it yet. The shared [Capture file cases](../testdata/capture/README.md) test them.

A Capture file is an [Avro object container
file](https://avro.apache.org/docs/1.12.0/specification/#object-container-files). Spruit reads it with a decoder of its
own ([decision 0012](../docs/decisions/0012-hand-written-avro-decoder.md)). This page does not repeat Avro's
specification. It says which parts of it a decoder must handle, and settles what Avro leaves to the reader.

Another decoder can take the place of Spruit's own ([decision
0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).
The rules on this page are for a file that Spruit's own decoder reads. With a replacement, Spruit still reads the
container and checks it by these rules, compares the schema with the ones that it knows (CAP-12), and reports what it
finds (CAP-34). What CAP-3 says about delivery and about the three faults in an event holds as well. The replacement answers for the schemas that it accepts, and for the records ([The decoder
boundary](../docs/design/decoder-boundary.md)).

## Terms

- **Decoder:** the code that turns a file's bytes into stored events. It knows nothing of storage, of the hub, or of
  where the bytes came from.
- **Reader:** the file reader that uses the decoder ([the reader design](../docs/design/reader.md)).
- **Stored event:** one Avro record of the file, with its six fields as stored.
- **Refuse:** to end the reading of a file with one of the [errors](#errors) below.
- **Known form:** what real Capture files have looked like so far ([Platform facts](../docs/design/platform-facts.md)).
- ***Open:*** no record settles this yet; the issue named tracks it. Where the rule says what the shared cases expect, a
  decoder does that until then.
- ***Proposed:*** not settled either, but the rule says what this page suggests, and a decoder follows it until then.

## Reading

- **CAP-1. All input is untrusted.** Whatever the bytes, a decoder ends with stored events or an error. It never
  crashes, never loops without end, and never allocates by a number read from the file before checking that number.
- **CAP-2. The first fault decides.** A decoder refuses a file at the first fault it meets, and does not look for
  others. It checks a file in this order; CAP-32 says where the limits come in:
  1. The four magic bytes.
  2. The metadata: before the entries of each map block, its count and size, by CAP-26. Then entry by entry: the key,
     the value, and whether it is a second `avro.schema` or `avro.codec`.
  3. That there is a schema, and that it is UTF-8. Then the codec, then that the header's sync marker is whole.
  4. The schema: whether it can be read, and whether it is expected.
  5. Each block in turn: its record count, its size, its data, the sync marker after it, its decompression, its count
     against its data, and then its records in order. The fields of a record are read in the schema's order, and each is
     checked as it is read. In a map, that is each block's count and size, and then for each entry the key and the
     value.
- **CAP-3. What comes before a fault.** A normal read, which is any read that this page describes, delivers no event of a
  block that it cannot decode, because of a fault or a limit. The events of earlier blocks that are due in this read are delivered.
  A block has no checksum, so once one thing in it is wrong, nothing shows which of its events are sound. It follows
  that no event is delivered before its whole block has been read. If there is no memory for a block's data or for its events, the read ends with
  the language's own error for that, and no event of the block is delivered. The shared cases have no name for that error, since they
  cannot show it. It is different if the block is decoded without an error, but an event
  in it stops the read: one without a usable enqueued time or offset ([EVENT-4 and EVENT-5](event-model.md#fields)), or one whose sequence number does not rise, in the file or from one file to the next with events ([ITEM-18](stream-items.md#gap-items), "From blob to blob"). Then the events stored before
  that one, those of its own block included, are delivered if they are due in this read. That event and those after it are not ([decision 0069](../docs/decisions/0069-the-good-events-before-a-bad-one-are-delivered.md)). If a file has several faults, the first block that has one decides. If that block cannot be decoded, that error counts. Otherwise its first event at fault does, in the order stored, and in it the sequence number first, then the time, then the offset. While the reader looks for a start, [ITEM-19](stream-items.md#starts-and-resumes) says which of these faults count. *Open* (#20): whether a decoder may decode a block's
  records before it has checked the sync marker after them, which would change CAP-2's order. The cases check the
  marker first.
- **CAP-4. Part of a file.** The end of a range of bytes that the reader asked for is not the end of the file, and says
  nothing about whether the file is sound. *Open* (#20): how seeking finds the first event when the first block has no
  records, and what a decoder may return from the start of a block before it has the rest, which
  [Seeking](../docs/design/reader.md#seeking) needs. *Proposed* (#20): the reader may use that to
  seek, and passes over blocks of no records ([Finding a starting
  place](../docs/design/decoder-boundary.md#finding-a-starting-place)). A read gives the
  same events and the same error however the file was cut into ranges.
- **CAP-5. A file cut at the end of a block looks whole.** An Avro file does not say where it ends, so a decoder cannot
  tell that blocks are missing after a whole one. The reader has to compare the bytes it read with the length that
  storage gives for the file, or events are lost without a sign ([invariant 7](../docs/design/invariants.md)). If the
  file in storage already ends there, not even that shows it.

## Where the bytes come from

A *source* brings a file's bytes to the decoder: from memory, from a local disk or from storage. The decoder asks for so many bytes
from a place in the file, and touches no disk and no network itself ([decision 0080](../docs/decisions/0080-a-capture-file-is-read-from-a-local-disk.md), point 9).
Every source on this page, but for a stream in CAP-38, knows the file's length before it brings the first byte.

- **CAP-35. One result for every source.** With the same limits, the same bytes give the same events and the same error about the file, at the same position if it has one, whatever source brings them
  and in whatever pieces. The one choice that CAP-32 leaves for `deflate` stays. A source that fails is CAP-36's matter, and a lack of memory is CAP-3's.
  - **The source tells apart** the end of the file, which its length gives, and bytes that have not arrived yet. Bytes that have not arrived yet are never a reason for `truncated` or `length-exceeds-input`.
  - **What has been read ahead changes nothing** until the decoder comes to it.
  - **Checks come before bytes.** Before the decoder asks for the bytes of a value or for memory to hold them, it compares the value's length with the bytes left in what holds it, and then with the limit, if there is one (CAP-23, CAP-32).
  - **Spruit's own memory does not grow with a file that it reads piece by piece.** Each loop holds what it needs for the header and for one block, and in .NET the event that came out last. What it reads ahead beyond that is never more than `block-bytes`, the limit for one stored block. What a program keeps is its own.
- **CAP-36. When a source fails,** that is no error about the file, and has no name in [the table of errors](#errors). From a local disk it is an I/O error, in the language's own form. The reader does not try that read again, and the error ends the loop. For files in storage, [ITEM-22](stream-items.md#what-is-not-an-item) says which errors there are. Whether a failed request is tried again there is for Spruit's retry rule to decide ([ITEM-24](stream-items.md#requests-to-storage)).
  - **A failure in reading ahead waits** until the decoder needs the bytes that are missing. From a local disk, if a read that also asked for bytes ahead fails, the reader asks once more for the needed bytes alone. That is not the same read again. From then on, that loop reads nothing ahead. For files in storage, Spruit's retry rule decides whether such a request is tried again, and how. A block that has arrived in full is decoded and checked as from memory, and the events that are due from it by CAP-3 come out first. If a fault in it ends the read, the later failure is never reported.
  - **A block that has not arrived in full** gives no event.
  - **An I/O error** need not say where in the file it happened, and does not name the last event that came out.
- **CAP-37. A file on a local disk** (decision 0080, points 3, 5, 6 and 7).
  - **Only a regular file can be read.** The reader checks the file that it has opened, and not its path alone. A folder, a pipe or a device gives an I/O error, and opening one must not wait for the other end of a pipe. An empty file is a file of no bytes: `truncated`, by CAP-6.
  - **The length is the one that the file had when it was opened.** The reader reads nothing beyond it, also if the file has grown since.
  - **A read that brings some bytes, but fewer than were asked for,** is no fault, and the reader asks for the rest. If a read brings none before that length, and the decoder needs them, that is an I/O error: the file has changed.
  - **Before the reader reports an error about the file, it asks for the file's length again.** If the length is the same, it reports the error. If it is another one, the file has changed, and the reader reports an I/O error instead. If the length cannot be had, it reports the I/O error that it got. In all three cases, the good events that are due before the fault come out first. After a read without a fault, it does not ask again. For the asynchronous reads, CAP-38 says what comes out if there is no answer in time.
  - **The file must not change while it is read,** and in Rust not as long as the program uses the opened file. The reader notices a change only in the two cases above, and then gives an `IOException` in .NET and a `ReadError::Io` in Rust. Any other can go unnoticed, or look like damage.
  - **Several loops can run side by side.** Each begins at the first event, and has its own place in the file and its own buffers. Which file each one reads is in the decision, since the languages differ in it.
  - **Rust's `open`** can fail as it opens or checks the file, asks for its length, or reads the header. If it fails to read further ahead than the header, it does not report that failure. Each loop reads the blocks that it needs itself.
- **CAP-38. The asynchronous reads in .NET,** of a file on a disk and of a stream of the program's own ([decision 0085](../docs/decisions/0085-how-long-spruit-waits-for-storage.md)). The first one is built, the second is not yet. A stream of the program's own need not know its length: then every comparison with the bytes left in the file falls away (CAP-23, CAP-26, CAP-27, CAP-32 and CAP-35), and a fault can have another name or place (decision 0082, point 6). The checks against known sizes and against the limits stay.
  - **Each step has a limit:** opening, checking, each read, and for a path also asking for the length after a fault, and closing. It is five minutes, unless the program gives another time or none. Another time has to be longer than zero, or it is refused, and so is one that .NET's timers cannot take, of more than about 49 days.
  - **When the limit is over,** the loop ends with a `TimeoutException`, unless the step's answer has arrived in full before the reader acts on the limit: then the answer counts. The exception names the step, the limit, and the file if its name can be shown (CAP-33). Closing has a rule of its own, below. That is no I/O error, and the smaller read of CAP-36 does not follow. If the block that the reader is working on has fully arrived, the events that are due from it come first (CAP-3). For a stream of the program's own, if a fault in that block ends the loop, that is the only error.
  - **A fault in a file on a disk** ([decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md), point 28) is reported only after the reader has looked at the file's length again and found it unchanged (CAP-37). The good events before it come out first, and the reader asks only after that. Before it asks, the reader looks whether the program has cancelled. If it has, or if the reader has already acted on the limit of another step, it does not ask, and the loop ends with that. Otherwise the answer counts, also if it is an I/O error, unless the reader acts on a cancellation or on the limit of this step before the answer has arrived. Then the loop ends with the cancellation, or with a `TimeoutException` that names this step. Between the two, the cancellation counts, as long as the error has not come out. If the loop ends like that, the fault is not reported. That holds for every fault, also in the header and in an event that cannot be used. For a stream of the program's own that gives its length, a fault goes before a cancellation, and no limit covers the second question for the length, which the reader cannot interrupt.
  - **For a file on a disk,** the loop ends at once, also when the program cancels, and the step that hangs stays behind until the system gives it back. The loop counts once until that step has come back and the closing of any file that it opened has come back too, also if the closing failed. While 16 or more loops in the process that have ended still have a step or a closing that has not come back, a new loop over a path fails with a `TooManyPendingReadsException`, which is an I/O error, when it is asked for its first item, before it opens the file ([decision 0087](../docs/decisions/0087-when-a-file-read-is-refused-and-how-long-a-success-counts.md)). If the program has cancelled already, the loop ends with that instead. Loops that are under way go on.
  - **Closing a file on a disk** ([decision 0090](../docs/decisions/0090-corrections-to-how-spruit-waits-and-tries-again.md)). However the loop ends, also for a file without events, after a fault, or if the program leaves it early, it waits until the closing has come back. If the closing fails, the loop ends as it would have, and the program hears nothing of it: the file may still be open ([decision 0093](../docs/decisions/0093-more-exact-rules-for-waiting-and-trying-again.md), point 26). If the limit for that step is over first, the loop also ends as it would have, without a `TimeoutException`, and counts among the 16 until the closing has come back. After a cancellation, or if the limit of another step was over, the loop does not wait, whatever error it ends with. If the program cancels during the closing, the wait ends at once, and nothing else changes.
  - **For a stream of the program's own,** the reader asks the step to stop, also after a cancellation, and the loop ends only when it has. If that step still completes the block that the reader is working on, the events that are due from it come first, and a fault in it that ends the loop is the only error. Otherwise a cancellation goes before a limit whose error has not come out. An error that this step brings after the reader has asked it to stop is not reported.
  - **The plain reads** have no limit.

## The header

- **CAP-6. The first four bytes** are `Obj` and the byte 1. Fewer than four bytes is `truncated`, and four others are
  `bad-magic`.
- **CAP-7. The metadata** is an Avro map from strings to bytes, read by CAP-23, CAP-26 and CAP-27. Every key must be
  valid UTF-8, or the file is refused with `invalid-utf8`.
- **CAP-8. `avro.schema` must be there** (`missing-schema`), once. A second `avro.schema` or `avro.codec` is
  `duplicate-metadata-key`. The files examined so far had only these two keys. An entry with another key is read and
  checked by CAP-7, and then passed over if its key appears once ([decision
  0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).
  *Proposed* (#114): a repeated one is passed over too, each time. The cases do that.
- **CAP-9. The sync marker** is the 16 bytes after the metadata. If fewer are left, that is `truncated`.

## The schema

- **CAP-10. Two schemas are known.** Both are the record `Microsoft.ServiceBus.Messaging.EventData` with these six
  fields, in this order:

  | Field | Type |
  | --- | --- |
  | `SequenceNumber` | `long` |
  | `Offset` | `string` |
  | `EnqueuedTimeUtc` | `string` |
  | `SystemProperties` | map of the union `long`, `double`, `string`, `bytes` |
  | `Properties` | *Documented:* map of the union `long`, `double`, `string`, `bytes`. *Observed:* the same with `null` as a fifth member |
  | `Body` | the union `null`, `bytes` |

  Microsoft gives the *documented* one ([Platform facts](../docs/design/platform-facts.md#avro-record-schema)). Every
  real file whose whole schema was checked has the *observed* one.
- **CAP-11. Spruit's own decoder refuses a file whose schema is not expected** with `unexpected-schema`, before any of its
  records is read ([decision 0035](../docs/decisions/0035-an-unexpected-capture-schema-stops-the-read.md)). CAP-34 says
  what follows, and what another decoder changes. The two schemas of CAP-10 are expected, and no other ([decision
  0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)).
- **CAP-12. Schemas are compared by what they say,** not by their text ([decision
  0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)). A decoder looks at the
  parts that decide how bytes are read, and at logical types (CAP-13):
  - **The record:** its `type` is the text `record`, and not an object. Its full name is its `name` if that holds a dot, and otherwise its
    `namespace`, a dot and its `name`. Each of the two that is used has to be a text. Its `fields` is an array.
  - **Each field,** in order: its `name` and its `type`.
  - **Each type,** a field's or one inside it, is a name, such as `"long"`; an object whose `type` is `map`, with its `values`; any other object
    whose `type` is a text, which counts as that name; or an array, which is a union and whose members count in their
    order.

  Names are compared character by character, with JSON's escapes read first and without Unicode normalisation. If all
  of this is as in one of the two schemas, the file has that schema. Spacing and the order of attributes do not
  matter. An attribute counts only where this rule or CAP-13 names it: `doc` never does, and `fields` does not in
  `{"type": "long", "fields": 5}`, which is still a `long`. One that does not count is not checked, so its value can
  be one that Avro does not allow ([decision
  0042](../docs/decisions/0042-schema-parts-that-do-not-affect-reading-are-not-checked.md)). The reader reports an
  expected schema whose text differs (CAP-34), so the text has to be compared too. *Open* (#114): which exact text of
  each schema it is compared with.
- **CAP-13. Logical types.** A logical type says how a stored value is to be read, such as a `long` that is a time. It
  is the attribute `logicalType` of a type, including a type inside a map or a union. The same attribute on a field,
  beside the field's name, means nothing.
  - **These make the schema unexpected,** because they change what the value means ([decision
    0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)). The list is that of
    [Avro 1.12](https://avro.apache.org/docs/1.12.0/specification/#logical-types), and grows only when this page does:

    | On | Logical types |
    | --- | --- |
    | `long` | `time-micros`, `timestamp-millis`, `timestamp-micros`, `timestamp-nanos`, `local-timestamp-millis`, `local-timestamp-micros`, `local-timestamp-nanos` |
    | `string` | `uuid` |
    | `bytes` | `decimal`, `big-decimal` |

  - *Proposed* (#114): any other `logicalType` is ignored: a name that is not in the list, one on another type, such as
    `date` on a `long`, and a value that is not a string.
  - *Proposed* (#114): a `decimal` on `bytes` counts whatever its precision and scale are, also if they are missing or
    make no sense. This departs from Avro, which says that a reader should ignore a `decimal` whose scale is greater
    than its precision. Such a schema says that the bytes are a number, and only its details are wrong. So the decoder
    refuses the file and does not take the bytes for a plain body.
- **CAP-14. A schema that cannot be read** is `invalid-utf8` if its bytes are not UTF-8. It is `invalid-schema` if its
  text is not JSON by [RFC 8259](https://www.rfc-editor.org/rfc/rfc8259), or if one of these holds anywhere in it, also
  in an attribute that does not count:
  - an object has the same member twice. The names are compared as in CAP-12: escapes are read first, and nothing is
    normalised. JSON libraries differ on which of the two counts;
  - an escape is half of a surrogate pair and not part of a whole one. A whole pair is a high half and right after it a
    low one, such as `\uD83D\uDE00`. It is one character, and is allowed;
  - objects and arrays are nested more than 64 deep, the outermost counted as 1. This is no limit of CAP-31, and a user
    cannot raise it;
  - the text starts with a byte order mark.

  A number has to be written as RFC 8259 says, and can be of any size: `1e400` is allowed. All of this is checked
  before the schema is compared, so a schema with a member twice and a wrong name is `invalid-schema`.

  Any other JSON is `unexpected-schema` if it is not one of the two schemas, also if Avro would not allow it as a
  schema, such as one with a field named `Off-set`.

## Codecs

- **CAP-15. Two codecs:** `null`, and `deflate`, which is raw deflate with no zlib header or checksum. A header without
  `avro.codec` means `null`, as Avro says. The metadata holds the codec's name as bytes, and a decoder compares those
  bytes: anything but these two names is `unsupported-codec`. No real file with `deflate` has been seen.
- **CAP-16. A `deflate` block** holds one whole stream. If its bytes are not valid deflate, or end before the stream
  does, that is `deflate-corrupt`. That includes a copy from before the start of the data, where some decompressors
  fill in zeros. Bytes after the stream's end are refused, with `deflate-trailing-data` ([decision 0096](../docs/decisions/0096-five-faults-for-which-spruit-refuses-a-capture-file.md)).

## Blocks

- **CAP-17. A file holds one or more blocks,** each of any number of records, within the [limits](#limits). An empty
  window's file, as seen so far, is a header and one block of no records. Files written under load held dozens of
  blocks. A header with no block after it is refused with `truncated` ([decision 0096](../docs/decisions/0096-five-faults-for-which-spruit-refuses-a-capture-file.md)). Avro does not
  allow it, though some general libraries write it for a file of no records. A file cut just after its header looks the
  same: read as a file with no events, it would pass for proof that Capture had nothing to store.
- **CAP-18. A block's framing** is its record count, its size in bytes, that many bytes of data, and the file's sync
  marker. A negative count is `negative-block-count`. The size is a length, by CAP-23. A marker that is cut short is
  `truncated`, and another marker is `bad-sync-marker`.
- **CAP-19. The count must fit the data.** With either schema of CAP-10, a record takes at least six bytes. A count
  larger than the number of whole six-byte pieces in the decompressed data is `block-count-exceeds-data`. A block that
  passes can still hold fewer records than it claims. Reading the first missing one then fails, by the rule for the
  value that is not there.
- **CAP-20. The records must fill the block.** If a block says that it has records, bytes left after the last record are refused, with
  `block-trailing-bytes` ([decision 0096](../docs/decisions/0096-five-faults-for-which-spruit-refuses-a-capture-file.md)). They can mean that the count is wrong and that records would be lost.
- **CAP-21. A block of no records** is no fault, and the decoder reads on after it: later blocks count. Its data,
  once decompressed, is empty. If any bytes are there, the block is refused with `block-trailing-bytes`.
  With `deflate`, its data is a stream that decompresses to nothing. No bytes at all is not a deflate stream,
  and is `deflate-corrupt` ([decision 0096](../docs/decisions/0096-five-faults-for-which-spruit-refuses-a-capture-file.md)).

## Values

- **CAP-22. Numbers.** A `long` is zigzag-encoded in one to ten bytes and must fit in 64 bits: a tenth byte other than 0
  or 1 is `varint-overflow`, whatever follows it. *Open* (#20): whether a `long` must be written in as few bytes as it
  can be. The cases accept a longer form. A `double` is eight bytes, the least significant first, and its bits are kept
  as they are. A number whose bytes run out before that is `truncated`.
- **CAP-23. Lengths.** A string or byte string has a length, then that many bytes. A negative length is
  `negative-length`, and one past the end of what holds it is `length-exceeds-input`. What holds it is the file for the
  header and a block's framing, the block's decompressed data for a record, and the declared size for the entries of a
  map block that has one (CAP-27).
- **CAP-24. Text.** An Avro string is UTF-8, and one that is not is `invalid-utf8`, as in `Offset` and
  `EnqueuedTimeUtc`. *Open* (#20, #16): whether Spruit puts up with that in the key of a property, or in a property's
  value of type `string`, and what the decoder then hands on. If a sender can get other bytes through to a Capture file,
  one such event would stop the read each time. The cases refuse them.
- **CAP-25. Unions.** A value starts with the index of its type in the file's own schema, counted from 0. An index
  outside the union is `union-index-out-of-range`. The index is a `long`, read by CAP-22, and the check is on all of its
  64 bits, before it is made smaller.
- **CAP-26. Maps** come in blocks, each a count and its entries, ended by a count of zero. A negative count means its
  absolute value, and the size of the entries in bytes follows it. A decoder must accept both kinds; whether Capture
  writes the second is not known. The count is checked in this order:
  1. A count of −2⁶³ is `map-count-overflow`, since its absolute value does not fit in a signed 64-bit integer.
  2. The size, if there is one, is a length, by CAP-23.
  3. A count of more entries than the bytes left can hold, at two bytes an entry, is `map-count-exceeds-data`. For a
     block with a size, use that size as the number of bytes left (CAP-27).
- **CAP-27. A map block with a size** ends where its size says. The size bounds the count check of
  CAP-26 and every read of an entry, and the entries fill it exactly ([decision 0096](../docs/decisions/0096-five-faults-for-which-spruit-refuses-a-capture-file.md)).

  | The size | Result |
  | --- | --- |
  | Is negative, or runs past the end of what holds the map | `negative-length` or `length-exceeds-input`, by CAP-23 |
  | Is less than two bytes for each entry that the count claims | `map-count-exceeds-data`, before any entry is read |
  | Ends where the next thing to read is a length, a union index or another number, before it or inside it | `truncated` |
  | Ends where the next thing to read is the bytes of a string or byte string, and there are fewer than its length says | `length-exceeds-input` |
  | Ends exactly after the last entry | The entries |
  | Ends later | `map-block-size-mismatch`, after the last entry |

## Stored events

- **CAP-28. The six fields** are handed on as stored:

  | Field | Handed on as |
  | --- | --- |
  | `SequenceNumber` | a signed 64-bit integer |
  | `Offset`, `EnqueuedTimeUtc` | text, not interpreted |
  | `SystemProperties`, `Properties` | a list of entries, each a key, a type and a value |
  | `Body` | bytes, or null. A null body and an empty one stay different |

- **CAP-29. A map's entries keep their stored order,** and a repeated key is handed on each time it appears. Whether
  Capture ever writes one is not known. What a repeated key means for the event is
  [EVENT-15](event-model.md#what-cannot-be-kept)'s.
- **CAP-30. How long a value lives.** A decoder may hand out a value that points into memory it does not own, instead of
  a copy. Such a value is valid only until that memory is released or used again: a decoder that decompresses every
  block into the same buffer ends the values of one block when it reads the next. Whoever keeps values for longer has to
  take over the memory they point into, or copy them. Each language's documentation says how long a value lives. What a
  consumer gets, and for how long, is [decision 0036](../docs/decisions/0036-who-owns-an-events-memory.md)'s.

What the fields mean, among them the types of property values, message bodies that are not plain data, and Capture's
error texts, is [the event model](event-model.md)'s.

## Limits

- **CAP-31. A decoder has limits,** and refuses a file that goes over one with `limit-exceeded`. A user can raise them
  ([decision 0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)), so the error
  also gives the limit's name and its value. Both languages have the same limits. Each names its settings after this
  table, in its own style:

  | Limit | What it bounds | Default |
  | --- | --- | --- |
  | `metadata-entries` | Entries in the header's metadata | 64 |
  | `metadata-entry-bytes` | Bytes in one metadata key or value, the schema included | 64 KiB |
  | `block-records` | Records in one block | 1,048,576 |
  | `block-bytes` | Bytes in one block, as stored | 128 MiB |
  | `decompressed-block-bytes` | Bytes in one `deflate` block, decompressed | 128 MiB |
  | `decompressed-file-bytes` | Bytes in all blocks of a `deflate` file together, decompressed | 1 GiB |
  | `map-entries` | Entries in one of an event's two property maps | 16,384 |
  | `batch-bytes` | The events of one block, counted as below | 512 MiB |

  - **`batch-bytes` is a count and not the memory in use,** which differs between the languages. A block of many tiny
    properties needs far more memory than its bytes in the file. Each event counts 96, and each entry of its property
    maps 40. Added to that are the bytes of the event's `Offset`, `EnqueuedTimeUtc` and body, and of each entry's key and
    its `string` or `bytes` value, all as stored. Numbers and nulls add nothing more.
  - **There is no limit on the size of a file in storage.** `decompressed-file-bytes` is about what a `deflate` file
    holds once it is decompressed, all blocks together. There is none on how far a block expands either: valid deflate
    never gives more than [1,032 bytes for one](https://www.zlib.net/zlib_tech.html), and the two limits on decompressed
    bytes bound what a small file can cause.
  - **`decompressed-block-bytes` has a highest value: 2,147,483,590,** in both languages. A higher setting is refused when it
    is made, as an error of the program and not of a file. The longest byte array in .NET is one byte longer, and a decoder
    needs that byte to see whether a stream goes on after the limit. So both languages can read a block of exactly the
    limit, if the other limits allow it and there is memory for it.
  - **The limit's name is a value of an enum** in both languages, not a text. A limit can be added later without
    breaking a program: the Rust enum is marked `#[non_exhaustive]`, and the documentation of the .NET one says that it
    can grow. So a program has to cope with a limit that it does not know.
  - *Open* (#20): the defaults. A limit must let through every file that Capture can write with the schemas and codecs
    that Spruit supports. The largest event is 1 MB, or 20 MB on the Dedicated tier, and the size at which a window
    closes can be set to 524,288,000 bytes ([Platform facts](../docs/design/platform-facts.md)). How large Capture makes
    a block is not documented, so the values still need evidence.
- **CAP-32. When a limit is checked.** The first fault decides here too (CAP-2), with one exception for `deflate`:
  - A length is compared with the bytes left first, and with its limit after that.
  - A block's record count is compared with its limit before the block's size is read.
  - A map's entries are counted over all its blocks, and compared with their limit after CAP-26's first two checks and
    before its third.
  - Decompression stops as soon as it goes over the smaller of its two limits. The smaller one is the limit that the
    error names: `decompressed-block-bytes`, or what is left of `decompressed-file-bytes`. If they are equal, it is the
    first. A stream that is valid and whole but goes over a limit is `limit-exceeded`, whether or not bytes follow it. If
    a stream is not valid, or ends too early, and a decoder goes over a limit while it reads it, the decoder may give
    either `limit-exceeded` or `deflate-corrupt`, at the same position. Both are true of it, and not every decompressor
    can say which it met first. A buffer that an earlier block made larger does not raise a limit. The value that an
    error gives is always the one that was set, and not what is left of it.
  - An event is counted towards `batch-bytes` as it is read: after its first three fields, after each property, and
    after its body.

## Errors

- **CAP-33. Each error has one name,** used by the shared cases. Each language maps it to its own type.
  - **It says where the fault is,** as a position in the file. For a fault in a record, that is where its block starts, and
    the record's number in its block and a position in the block's decompressed data are given beside it. All of them
    count from 0. Some faults, such as a missing schema, have no position. The cases do not check positions. That
    position, or for a fault in a record the one in the block's data, is where the thing at fault starts: a number, a
    length, a block or a sync marker. For these errors that needs saying:

    | Error | Position |
    | --- | --- |
    | `invalid-utf8`, `duplicate-metadata-key`, `unsupported-codec` | Where the bytes of the text start, after their length. For a key that appears twice, it is the second one |
    | `invalid-schema`, `unexpected-schema` | Where the schema's text starts, after its length |
    | `map-count-overflow`, `map-count-exceeds-data` | Where the map block starts |
    | `map-block-size-mismatch` | Where the entries ended |
    | `block-count-exceeds-data`, `block-trailing-bytes` | Where the block starts |
    | `deflate-corrupt`, `deflate-trailing-data` | Where the stream starts |
    | `limit-exceeded` | Where the thing that is counted starts, and not where the count went over: the block for `block-records`, the length or size itself for `metadata-entry-bytes` and `block-bytes`, the map block that goes over for `metadata-entries` and `map-entries`, the stream for the two limits on decompressed bytes, and the record for `batch-bytes` |

  - **For the three faults in an event that CAP-3 names,** the reader's error gives instead: where the block starts, the event's place in it, counted from 0, and the event's sequence number. What else the reader's error says is in
    [ITEM-22](stream-items.md#what-is-not-an-item) ([decision 0070](../docs/decisions/0070-a-file-that-cannot-be-read-ends-the-read.md)).
  - **It never holds an event's contents:** no body, property key or property value.
  - **It quotes no text from the file,** except for `unsupported-codec`: at most the first 32 bytes of the codec's name,
    with every byte escaped that is not printable ASCII.
  - **It never holds a secret,** such as a signed URL, a token or a connection string, even in an error that it wraps. This
    binds the reader, which knows where the file came from. It names the file by a blob's name, a path, or a URL without its
    user part, query and fragment. As a second safeguard, both languages cut the name at the first `?` or `#`. A `\\?\`
    that it begins with, as some Windows paths do, stays and is not judged ([decision 0084](../docs/decisions/0084-a-file-name-in-an-error-keeps-its-windows-prefix.md)). That goes for one, and for no other beginning.
    They then keep no name if nothing is left of the rest, or if it has an `@`, a control character (Unicode's category Cc), or a colon followed by anything
    but the digits 0 to 9 before the next `/`, the next `\` or the end. An `@` or such a colon can belong to a password, and
    a control character can break a line of a log.
  - **How much of a long name it keeps** ([decision 0112](../docs/decisions/0112-how-much-of-a-files-name-an-error-keeps.md)). What the point above leaves is the name here, with a `\\?\` at its beginning. All sizes are in UTF-8.
    - *The error's field* holds the name whole, up to 100,000 bytes. If it has more, the field is empty. The field never holds a name that was cut for its length.
    - *The error's text* shows at most 1,024 bytes of the name, up to the last whole character, also if the field is empty for the name's length. If that leaves something out, `...` stands behind them and does not count ([decision 0111](../docs/decisions/0111-when-storage-gives-wrong-answers-or-lists-without-an-end.md), point 8). In Rust, the `Debug` form of an error counts as text.
    - The cases in [`testdata/names/`](../testdata/names/README.md#errors) show both.

This table lists every error in the shared cases.

| Error | Rules |
| --- | --- |
| `limit-exceeded` | CAP-31, CAP-32 |
| `bad-magic` | CAP-6 |
| `truncated` | CAP-6, CAP-9, CAP-17, CAP-18, CAP-22, CAP-27: the bytes end before or inside a count, a length, another number or a sync marker, or before the first block |
| `missing-schema`, `duplicate-metadata-key` | CAP-8 |
| `invalid-schema` | CAP-14 |
| `unexpected-schema` | CAP-11 to CAP-13 |
| `unsupported-codec` | CAP-15 |
| `deflate-corrupt` | CAP-16, CAP-21, CAP-32 |
| `deflate-trailing-data` | CAP-16 |
| `negative-block-count`, `bad-sync-marker` | CAP-18 |
| `block-count-exceeds-data` | CAP-19 |
| `block-trailing-bytes` | CAP-20, CAP-21 |
| `varint-overflow` | CAP-22 |
| `negative-length`, `length-exceeds-input` | CAP-23, and through it CAP-7, CAP-18, CAP-26 and CAP-27 |
| `invalid-utf8` | CAP-7, CAP-14, CAP-24 |
| `union-index-out-of-range` | CAP-25 |
| `map-count-exceeds-data`, `map-count-overflow` | CAP-26 |
| `map-block-size-mismatch` | CAP-27 |

## Departures from the known form

- **CAP-34. Who can notice a departure, and what follows.** The table says where each one can be seen. Decisions 0035 and
  [0037](../docs/decisions/0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)
  settle what the reader does:
  - **A schema that is not expected** is always reported, whoever decodes the file. If the file has events, the reader then
    stops with an error, unless another decoder accepts the schema.
  - **An expected schema with other text** is reported, and the reader goes on.
  - **Any other departure** in a sound file with an expected schema that the reader can notice is reported, and the reader
    goes on. For the three faults in an event that CAP-3 names, that rule and [ITEM-19](stream-items.md#starts-and-resumes) say when it stops with an error instead.

  *Open* (#114): what a decoder tells the reader about the container; what a report holds and how often it comes; what the
  reader does with an unexpected schema in a file with no events; and whether the live hub can supply the events that
  remain after an error. The error itself needs no gap item before it (ITEM-22). When
  an offset or a time counts as missing or not understood is the event model's
  ([EVENT-4 and EVENT-5](event-model.md#fields)).

  | Departure | Who can notice it. "Decoder" here includes Spruit's reading of the container |
  | --- | --- |
  | Another schema or codec | The decoder, by CAP-11 and CAP-15 |
  | A schema with the same meaning but other text (CAP-12), or with a logical type that is ignored (CAP-13) | Only the decoder |
  | `deflate`, which is supported but not yet seen | Only the decoder |
  | Another header key | Only the decoder. The prototypes pass over it |
  | Another layout of a file with no events | Only the decoder, by CAP-17 and CAP-21 |
  | An offset that is not decimal digits | The reader, from the stored event. An empty one cannot be used (EVENT-5) |
  | An `x-opt-enqueued-time` that cannot be used ([EVENT-4](event-model.md#fields)) | The reader, from the stored event |
  | An `EnqueuedTimeUtc` not in the form `12/17/2026 10:21:14 PM`, or that does not agree with `x-opt-enqueued-time` | Only a reader that interprets that text. Spruit's does not (EVENT-4) |

Some changes leave no sign in a file. An ordinary-looking value may be stored in a new way, and an optional system
property that is no longer written looks like one that was never sent.
