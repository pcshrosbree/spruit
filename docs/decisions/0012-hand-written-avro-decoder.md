# 0012. Hand-written Avro decoder with a generic fallback

- **Status:** Accepted
- **Date:** 2026-12-16
- **Deciders:** Peter Shrosbree

## Context

Capture writes Apache Avro object container files, every record in the same six-field schema
([Platform facts](../design/platform-facts.md#avro-record-schema)). Encoding is `Avro` or
`AvroDeflate`. Decoding is on the hot path of archive reads, which are the library's reason to
exist ([Performance](../design/performance.md)).

A generic Avro library decodes into generic datums, allocating per field. A decoder specialised
to one fixed schema can skip that, and can hand out body bytes as zero-copy slices. The schema
is documented, but a file's own header carries its writer schema, and a file written with a
different schema must still be read correctly.

## Decision

- In both languages, Spruit hand-writes an Avro container decoder specialised to the six-field
  Capture schema.
- The decoder validates the writer schema in each file header. If it differs from the expected
  schema, the file is read with a generic Avro library instead.
- The decoder supports the null and deflate codecs.

## Consequences

- Archive decoding avoids generic-datum allocation, and body bytes are zero-copy slices.
- The decoder reads untrusted input and must be tested against malformed files as well as
  golden ones.
- Each implementation carries a generic Avro library as a fallback dependency.

## Open

- Which generic Avro library each language uses for the fallback.
- The blob access library is not decided. In .NET: `Azure.Storage.Blobs` or plain HTTP. In
  Rust: `object_store`, the official storage crate, or plain `reqwest`. Ranged GET is the only
  hard requirement. The spike decides.
