# 0035. A Capture file with an unexpected schema stops the read

> *When a Capture file's schema is not one that Spruit expects, Spruit's planned reader reports it and stops with an error. The core packages carry no
> general Avro library to read such a file another way. This replaces the fallback of decision 0012. Spruit's own decoder and its two codecs stay.*

- **Status:** Superseded in part by [0037](0037-which-capture-files-spruit-reads-and-a-replaceable-decoder.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#20](https://github.com/pcshrosbree/spruit/issues/20)

## Context

[Decision 0012](0012-hand-written-avro-decoder.md) has Spruit write its own decoder for the Capture schema, and read a file with any other schema through a general Avro
library. The reader is not built yet.

- **What has been seen.** All 132 real files whose whole schemas [spike A](../../spikes/results/spike-a.md) compared had the same schema. It differs from the one that Microsoft documents in allowing a null
  application property value ([Platform facts](../design/platform-facts.md#avro-record-schema)). The Rust prototype of #20 recognises both forms. No third form was found in that sample.
- **An unexpected schema may be a sign that Capture has changed what it writes.** Even when a general library can decode the records, that does not establish that Spruit can still interpret their
  fields correctly. Decision 0012 does not require the reader to report such a file.
- **The fallback would add a general Avro dependency** to the Event Hubs package in each language. Spruit can fix faults in its own decoding code directly. A fault in a dependency may
  require a workaround, or a release from its maintainers.

## Decision

1. **When a Capture file has a schema that Spruit does not expect, the reader reports it and stops with an error.** It does not read the file another way, and does not skip it and go on.
2. **The core packages carry no general Avro library.** Tests and tools that do not ship may use one, for example to check Spruit's decoder against it.
3. **This replaces part of decision 0012:** the fallback in its second decision point, the statement in its context that a file with a different schema must still be read, and the
   consequence and the open question about a fallback library. The rest stands. Spruit writes the decoder in both languages, and it supports the `null` and `deflate` codecs.
4. **The generic Avro fallback is no longer an example of a required capability** in point 2 of [decision 0027](0027-core-packages-take-only-needed-dependencies.md). That decision's rule
   does not change.

**Left open.** [#114](https://github.com/pcshrosbree/spruit/issues/114) tracks most of these:

- Which schemas Spruit expects, and whether differences in white space, attribute order or documentation text matter. If it left out the schema found in the files checked, it could not
  read those files.
- What the report and the error say. The schema comes from the file, so its text is untrusted.
- When an unexpected schema prevents the reader from establishing continuity, so that a gap item is required before the error, and what reason that item carries
  ([ITEM-15 to ITEM-18](../../spec/stream-items.md#gap-items)).
- What the reader does with a file that holds no events and has an unexpected schema. [The reader design](../design/reader.md) passes over files with no events.
- What the reader does when a file with an expected schema departs from the known form in another way, such as a time in another format.
- Whether a user may supply a decoder of their own for a file with an unexpected schema. That is not the decoder that a caller supplies for event bodies
  ([decision 0009](0009-rust-output-is-columnar.md)), which this record does not touch.

## Consequences

- A schema that Spruit does not recognise is reported when the reader examines the file.
- The Event Hubs package needs no general Avro library in either language.
- **Even a harmless difference can make a schema unexpected.** The error stops the partition and, in a merged stream, its whole group ([decision 0033](0033-a-group-that-carries-on.md), point 8). Reading
  the same file again with the same expectations fails again. Supporting another schema may require a release of Spruit.
- **Both implementations must recognise the expected schemas consistently,** and handle malformed or very large input within their limits. The Rust prototype uses `apache-avro` to recognise
  schemas, so that part of its approach must change.
- A change that leaves the schema as it is, such as a new way of storing a value, is not noticed by this check.

## Alternatives considered

### Keep the fallback, with or without a report

A reader could keep running when the new schema is compatible, and a report would make the difference visible. Both forms keep the dependency, and both need rules for deciding
which of the decoded records can safely be delivered as events.

### Skip the file and go on

The reader could reach later files that it understands, at the cost of missing events. If the unexpected schema lasted, it could skip the rest of the archive.

## References

- [Decision 0012](0012-hand-written-avro-decoder.md): the decoder, superseded in part by this record.
- [Decision 0027](0027-core-packages-take-only-needed-dependencies.md): what a core package may depend on.
