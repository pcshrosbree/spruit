# 0037. Which Capture files Spruit reads, and a decoder that can be replaced

> *Spruit's planned readers accept Capture files of two known schemas and tolerate differences that do not change how a
> record is read. Another decoder can take the place of Spruit's own, through a boundary that is internal at first. What
> Spruit promises about a stream then rests on that decoder too.*

- **Status:** Superseded in part by [0042](0042-schema-parts-that-do-not-affect-reading-are-not-checked.md)
- **Date:** 2026-12-22
- **Deciders:** Peter Shrosbree
- **Issue:** [#114](https://github.com/pcshrosbree/spruit/issues/114)

## Context

[Decision 0035](0035-an-unexpected-capture-schema-stops-the-read.md) stops the read at a Capture file whose schema
Spruit does not expect. It left open which schemas those are, how they are compared, what happens with other
differences, and whether a user may supply a decoder of their own.

- **What has been seen.** Every real file whose whole schema was checked has one schema. It is the one that Microsoft
  documents, except that an application property may also be null ([Platform
  facts](../design/platform-facts.md#avro-record-schema)).
- **Microsoft can change what Capture writes.** A stopped partition then waits for a release of Spruit, unless its user
  can do something about it.
- **Limits protect a reader from a damaged or hostile file.** The prototypes' values are guesses, and Microsoft gives no
  maximum for the size of a block.

## Decision

### Which files Spruit's own decoder reads

1. **Two schemas are expected:** the one that Microsoft documents and the one in real files. Spruit's decoder gets
   another one only after a review.
2. **The text of a schema need not match.** A file is read if its schema is a valid Avro schema in which the record's
   full name, its fields, their types and the order of all of them are the same, the members of each union included.
   Spacing, the order of attributes and added documentation do not matter, but the reader reports that the text differs.
   A logical type that Avro defines, on a type that it is valid for, changes how a value is to be read, for example as a
   time. So it makes the schema unexpected. Spruit does not aim to support the whole of Avro.
3. **In a file with an expected schema, the reader reports every other difference that it can notice and goes on, unless
   a value that it needs is missing or cannot be understood.** Then it stops with an error. It needs each event's offset
   and its time in milliseconds. This is about sound files: one that breaks the rules of its format, uses an unsupported
   codec or goes over a limit is refused, as [the specification](../../spec/capture-file.md) says.
4. **A user can raise the decoder's limits.**

### A decoder that can be replaced

5. **The decoder can be replaced, in .NET and in Rust.** Spruit's decoder is the default, and the reader uses it through
   the same boundary as any other. A replacement can decode a file itself or leave it to Spruit's decoder. Each language
   offers this in the form that suits it.
6. **Whoever decodes, Spruit keeps the container and its checks, and compares each file's schema with the ones it
   knows.** It reports a schema that it does not know, also when a replacement reads it. Only the stop depends on the
   decoder. Spruit's own refuses every schema that is not expected, so without a replacement nothing changes from
   decision 0035. With one that accepts such a file, this replaces the stop in point 1 of 0035 and its words "It does
   not read the file another way".
7. **A replacement is trusted with the events that it gives.** Spruit applies its rules for a stream to those events,
   but it cannot check that they are the ones in the file, or that their values are right. So these promises then rest
   on the replacement: that no gap is silent and every event is delivered ([invariants](../design/invariants.md) 7 and
   14), that an event is the same from the archive and from the live hub (8), and that a replay from the same
   checkpoints over the same events gives the same order as a live read, unless its group carries on through a stall
   (11). Spruit bounds its own buffers (13), but not the memory or the time that a replacement takes.
8. **The boundary is internal at first,** and not part of the first release's public API. How it works is in [the
   decoder boundary](../design/decoder-boundary.md), a design page that can change as the boundary is used. It is
   published when someone needs it, for example a user with a file whose schema Spruit does not expect.

This is not the connector interface that [decision 0007](0007-connector-interface-stays-internal.md) keeps internal
until a second connector exists. It lies inside the Event Hubs connector, between its archive reader and its decoder,
and knows nothing of brokers or positions.

## Left open

- What is reported, and how often.
- Logical types that Avro does not define, or that are not valid where they stand.
- A file with an unexpected schema and no events, and what an empty `deflate` file looks like.
- Whether the live hub can supply the events that remain after an error, and when a gap item has to come before the
  error.
- When a time or an offset counts as missing or not understood.
- Which limits there are, their names and their default values.

Issues [#114](https://github.com/pcshrosbree/spruit/issues/114), [#16](https://github.com/pcshrosbree/spruit/issues/16),
[#20](https://github.com/pcshrosbree/spruit/issues/20) and [#27](https://github.com/pcshrosbree/spruit/issues/27) are
about these or touch them.

## Consequences

- **A harmless change by Microsoft does not stop a reader,** such as added documentation in the schema. A new field, or
  a new type for a property, still stops Spruit's own decoder.
- **For now, a user with a file of another schema waits for a release:** one that reads the new schema, or one that
  publishes the boundary.
- **A replacement need not know the container format,** and cannot help with a new codec or another container.
- **A raised limit is a user's own risk:** a hostile file can then take that much memory.
- **[The specification page](../../spec/capture-file.md) is still to be updated.** It marks points as open that this
  record settles, and its rules CAP-11 and CAP-34 describe a reader without a replacement.

## Alternatives considered

- **Expect any mix of the five property types.** Fewer files would stop the read, but Spruit would read a form that
  nobody had looked at.
- **Stop at any difference.** It would stop every reader for a change that alters nothing in the events.
- **Give the replacement the whole file.** It could then read any container and codec. But it would have to repeat every
  check that protects against damaged files, and the reader does not always have a whole file.
- **Ask the replacement only about files that Spruit refuses.** It could not then change how a known file is read. One
  that leaves every known schema to Spruit's decoder does the same.
