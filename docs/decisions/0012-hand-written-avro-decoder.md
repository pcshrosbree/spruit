# 0012. Hand-written Avro decoder with a generic fallback

- **Status:** Superseded in part by [0035](0035-an-unexpected-capture-schema-stops-the-read.md) and [0072](0072-the-storage-library.md)
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Capture writes Apache Avro object container files. According to its documentation, it writes
every record in the same six-field schema
([Platform facts](../design/platform-facts.md#avro-record-schema)). Capture's encoding option is
`Avro` or `AvroDeflate`. Decoding is on the hot path of archive reads, which are
the library's reason to exist ([Performance](../design/performance.md)).

A generic Avro library decodes each record into generic values (datums), allocating for every
field. A decoder specialised to one fixed schema can skip those allocations, and can hand out
body bytes as zero-copy slices. The schema is documented, but each file's header carries the
schema the file was written with (its writer schema). A file written with a different schema
must still be read correctly.

## Decision

- In both languages, Spruit hand-writes an Avro container decoder specialised to the six-field
  Capture schema.
- The decoder compares the writer schema in each file header with the expected schema. If they
  differ, the file is read with a generic Avro library instead.
- The decoder supports the null and deflate codecs.

## Consequences

- When a file's writer schema matches the expected schema, decoding it avoids generic-datum
  allocation, and the event bodies are zero-copy slices.
- The decoder reads untrusted input and must be tested against malformed files as well as
  golden (known-good) ones.
- Each implementation carries a generic Avro library as a fallback dependency.

## Open

- Which generic Avro library each language uses for the fallback.
- The blob access library is not decided. In .NET: `Azure.Storage.Blobs` or plain HTTP. In
  Rust, the three candidates are `object_store`, the official Azure storage crate and plain
  `reqwest`. Ranged GET is the only hard requirement. The spike, an early experiment against the
  real service, decides.
