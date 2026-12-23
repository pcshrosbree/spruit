# The Capture file

> *How both decoders read an Event Hubs Capture file: the container's header, its schema, its blocks and codecs, and the
> six stored fields of each record. It gives the checks a decoder makes, their order, and the error each one ends in, so that
> .NET and Rust read the same files and refuse the same files. The decoder returns each field as stored: the event model
> defines what it means, and the reader decides what to do after an error. Rules marked open name the issue that settles them.*

> **Status:** specified, with open points ([#20](https://github.com/pcshrosbree/spruit/issues/20),
> [#114](https://github.com/pcshrosbree/spruit/issues/114)). Neither library has a decoder yet. Two prototypes follow most of
> these rules, and the shared [Capture file cases](../testdata/capture/README.md) test them.

A Capture file is an [Avro object container
file](https://avro.apache.org/docs/1.12.0/specification/#object-container-files). Spruit reads it with a decoder of its
own ([decision 0012](../docs/decisions/0012-hand-written-avro-decoder.md)). This page does not repeat Avro's
specification. It says which parts of it a decoder must handle, and settles what Avro leaves to the reader.

## Terms

- **Decoder:** the code that turns a file's bytes into stored events. It knows nothing of storage, of the hub, or of
  where the bytes came from.
- **Reader:** the archive reader that uses the decoder ([the reader design](../docs/design/reader.md)).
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
- **CAP-3. What comes before a fault.** The stored events of every block before the one at fault are delivered. *Open*
  (#20): which events of the faulty block are delivered before the error, and whether a decoder may decode a block's
  records before it has checked the sync marker after them, which would change CAP-2's order. The cases check the marker
  first, then deliver each event as it is decoded. If they find bytes after the last record (CAP-20), the error takes
  the last event's place: the count, the last record or the bytes after it are wrong, and nothing shows which.
- **CAP-4. Part of a file.** The end of a range of bytes that the reader asked for is not the end of the file, and says
  nothing about whether the file is sound. *Open* (#20): how seeking finds the first event when the first block has no
  records, and what a decoder may return from the start of a block before it has the rest, which
  [Seeking](../docs/design/reader.md#seeking) needs. *Proposed* (#20): the reader may use that to seek. A read gives the
  same events and the same error however the file was cut into ranges.
- **CAP-5. A file cut at the end of a block looks whole.** An Avro file does not say where it ends, so a decoder cannot
  tell that blocks are missing after a whole one. The reader has to compare the bytes it read with the length that
  storage gives for the file, or events are lost without a sign ([invariant 7](../docs/design/invariants.md)). If the
  file in storage already ends there, not even that shows it.

## The header

- **CAP-6. The first four bytes** are `Obj` and the byte 1. Fewer than four bytes is `truncated`, and four others are
  `bad-magic`.
- **CAP-7. The metadata** is an Avro map from strings to bytes, read by CAP-23, CAP-26 and CAP-27. Every key must be
  valid UTF-8, or the file is refused with `invalid-utf8`.
- **CAP-8. `avro.schema` must be there** (`missing-schema`), once. A second `avro.schema` or `avro.codec` is
  `duplicate-metadata-key`. The files examined so far had only these two keys. *Proposed* (#114): any other entry is
  read and checked by CAP-7, and then passed over, even if its key is repeated. The cases do that.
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
- **CAP-11. A file whose schema is not expected is refused** with `unexpected-schema`, before any of its records is read
  ([decision 0035](../docs/decisions/0035-an-unexpected-capture-schema-stops-the-read.md)). *Open* (#114): which schemas
  are expected. The cases expect the two of CAP-10.
- **CAP-12. How schemas are compared.** *Open* (#114): by their exact text, or by Avro's [Parsing Canonical
  Form](https://avro.apache.org/docs/1.12.0/specification/#parsing-canonical-form-for-schemas), which ignores white
  space, the order of attributes, and attributes such as `doc`. The cases use the second. Either way, the match must be
  of what the schema says: the record's name, and the fields, types and union members in their order. A schema that Avro
  does not allow must never match because its text comes out the same. *Open* (#20): what a decoder does with a schema
  in which a JSON object has the same member twice.
- **CAP-13. Logical types.** A logical type says how a stored value is to be read, such as a `long` that is a time. It
  is the attribute `logicalType` of a type, including a type inside a map or a union. The same attribute on a field,
  beside the field's name, means nothing. The canonical form leaves logical types out, so a decoder that compares by it
  looks for them separately.
  - *Proposed* (#114): a logical type that [Avro
    defines](https://avro.apache.org/docs/1.12.0/specification/#logical-types), and that is valid where it stands, makes
    the schema unexpected, because it changes what the value means.
  - *Proposed* (#114): any other logical type is ignored, and the schema counts as the one it would be without it. Avro
    says that a reader must ignore one that it does not know, and should ignore an invalid one, such as `date` on a
    `long`, or a `decimal` whose scale is greater than its precision.
  - If CAP-12 settles on exact text, any of these makes the schema unexpected.
  - The cases follow both proposals. The prototypes parse schemas with general Avro libraries. Both refuse the two cases
    with `timestamp-millis`. Rust reads `schema-logical-type-unknown` and `schema-logical-type-misplaced`, and .NET
    refuses both as `invalid-schema`.
- **CAP-14. A schema that cannot be read** is `invalid-utf8` if its bytes are not UTF-8, and `invalid-schema` if its
  text is not JSON. *Open* (#20): whether JSON that Avro does not allow as a schema is `invalid-schema` or
  `unexpected-schema`. For a field named `Off-set`, the Rust prototype and the case give the first, and the .NET
  prototype the second. Either way the file is refused.

## Codecs

- **CAP-15. Two codecs:** `null`, and `deflate`, which is raw deflate with no zlib header or checksum. A header without
  `avro.codec` means `null`, as Avro says. The metadata holds the codec's name as bytes, and a decoder compares those
  bytes: anything but these two names is `unsupported-codec`. No real file with `deflate` has been seen.
- **CAP-16. A `deflate` block** holds one whole stream. If the bytes show that it is not valid deflate, that is
  `deflate-corrupt`. If they end before the stream does, and nothing before that was wrong, that is `deflate-truncated`.
  *Proposed* (#20): bytes after the stream's end are refused, with `deflate-trailing-data`.

## Blocks

- **CAP-17. A file holds one or more blocks,** each of any number of records, within the [limits](#limits). An empty
  window's file, as seen so far, is a header and one block of no records. Files written under load held dozens of
  blocks. *Proposed* (#20): a header with no block after it is refused with `truncated`, as in the cases. Avro does not
  allow it, though some general libraries write it for a file of no records. A file cut just after its header looks the
  same: read as a file with no events, it would pass for proof that Capture had nothing to store.
- **CAP-18. A block's framing** is its record count, its size in bytes, that many bytes of data, and the file's sync
  marker. A negative count is `negative-block-count`. The size is a length, by CAP-23. A marker that is cut short is
  `truncated`, and another marker is `bad-sync-marker`.
- **CAP-19. The count must fit the data.** With either schema of CAP-10, a record takes at least six bytes. A count
  larger than the number of whole six-byte pieces in the decompressed data is `block-count-exceeds-data`. A block that
  passes can still hold fewer records than it claims. Reading the first missing one then fails, by the rule for the
  value that is not there.
- **CAP-20. The records must fill the block.** *Proposed* (#20): bytes left after the last record are refused, with
  `block-trailing-bytes`. They can mean that the count is wrong and that records would be lost.
- **CAP-21. A block of no records** is no fault, and the decoder reads on after it: later blocks count. *Proposed*
  (#20): its data, once decompressed, is empty, and anything in it is `block-trailing-bytes`, by CAP-20. With `deflate`,
  its data is a stream that decompresses to nothing. No bytes at all is not a deflate stream, and is
  `deflate-truncated`.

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
     block with a size, those are the bytes of the size (CAP-27).
- **CAP-27. A map block with a size** ends where its size says. *Proposed* (#20): the size bounds the count check of
  CAP-26 and every read of an entry, and the entries fill it exactly.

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
  Capture ever writes one is not known. *Open* ([#16](https://github.com/pcshrosbree/spruit/issues/16)): what a repeated
  key means for the event.
- **CAP-30. How long a value lives.** A decoder may hand out a value that points into memory it does not own, instead of
  a copy. Such a value is valid only until that memory is released or used again: a decoder that decompresses every
  block into the same buffer ends the values of one block when it reads the next. Whoever keeps values for longer has to
  take over the memory they point into, or copy them. Each language's documentation says how long a value lives. What a
  consumer gets, and for how long, is [decision 0036](../docs/decisions/0036-who-owns-an-events-memory.md)'s.

What the fields mean, among them the types of property values, message bodies that are not plain data, and Capture's
error texts, is the event model's: #16 and proposed [decision
0019](../docs/decisions/0019-event-fidelity-across-capture-and-the-hub.md).

## Limits

- **CAP-31. A decoder has limits,** and refuses a file that goes over one. *Open* (#20): which limits, their values,
  their names as errors, and which of them a user can change. The prototypes' values are guesses:

  | Limit | Prototypes |
  | --- | --- |
  | Entries in the header's metadata | 64 |
  | Bytes in one metadata key or value, the schema included | 64 KiB |
  | Bytes in one block, as stored | 128 MiB |
  | Bytes in one block, decompressed | 128 MiB |
  | Records in one block | 1,048,576 |
  | Entries in one property map | 16,384 |
  | Decompressed bytes in one `deflate` file | 1 GiB |
  | Decompressed size of a block against its stored size | 1,032 to 1 |
  | Bytes in a whole file | 512 MiB in .NET, none in Rust |

  A limit must let through every file that Capture can write with the schemas and codecs that Spruit supports. The
  largest event is 1 MB, or 20 MB on the Dedicated tier, and the size at which a window closes can be set to 524,288,000
  bytes ([Platform facts](../docs/design/platform-facts.md)). How large Capture makes a block is not documented, so the
  values still need evidence.
- **CAP-32. When a limit is checked.** *Open* (#20): when a limit on the whole file is checked, if there is one. .NET
  checks it before the magic bytes. *Proposed* (#20) for the others, as both prototypes do:
  - A length is compared with the bytes left first, and with its limit after that.
  - A block's record count is compared with its limit before the block's size is read.
  - A map's entries are counted over all its blocks, and compared with their limit before CAP-26's third check.
  - Decompression stops as soon as it goes over the smallest limit that applies, or if it can go no further and has not
    ended. A buffer that an earlier block made larger does not raise the limit.

## Errors

- **CAP-33. Each error has one name,** used by the shared cases. Each language maps it to its own type. An error never
  holds an event's contents: no body, property key or property value. *Proposed* (#20): it also says where the fault is.
  For the header or a block's framing, that is a position in the file; for a record, it is the block's position in the
  file and a position in the block's decompressed data. Some faults, such as a missing schema, have no position. The
  cases do not check this.

This table lists every error in the shared cases. The errors for limits are open (CAP-31).

| Error | Rules |
| --- | --- |
| `bad-magic` | CAP-6 |
| `truncated` | CAP-6, CAP-9, CAP-17, CAP-18, CAP-22, CAP-27: the bytes end before or inside a count, a length, another number or a sync marker, or before the first block |
| `missing-schema`, `duplicate-metadata-key` | CAP-8 |
| `invalid-schema` | CAP-14 |
| `unexpected-schema` | CAP-11 to CAP-13 |
| `unsupported-codec` | CAP-15 |
| `deflate-corrupt`, `deflate-trailing-data` | CAP-16 |
| `deflate-truncated` | CAP-16, CAP-21 |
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

- **CAP-34. Who can notice a departure.** The table says where each one can be seen. *Open* (#114): what a decoder tells
  the reader about the container, and what the reader reports and does. Decision 0035 settles one of them: the decoder
  refuses an unexpected schema, and the reader reports it and stops. That record leaves open what the reader does if the
  file has no events, what the report holds, and when a gap item comes first.

  | Departure | Who can notice it |
  | --- | --- |
  | Another schema or codec | The decoder, by CAP-11 and CAP-15 |
  | A schema with the same meaning but other text, or with a logical type that is ignored | Only the decoder |
  | `deflate`, which is supported but not yet seen | Only the decoder |
  | Another header key | Only the decoder. The prototypes pass over it |
  | Another layout of a file with no events | Only the decoder, by CAP-17 and CAP-21 |
  | An offset that is not decimal digits | The reader, from the stored event |
  | An `x-opt-enqueued-time` that is missing or is not a `long` | The reader, from the stored event. What it means for the event is #16's |
  | An `EnqueuedTimeUtc` not in the form `12/17/2026 10:21:14 PM`, or that does not agree with `x-opt-enqueued-time` | Only a reader that reads that text. Whether Spruit's does is open (#16) |

Some changes leave no sign in a file. An ordinary-looking value may be stored in a new way, and an optional system
property that is no longer written looks like one that was never sent.
