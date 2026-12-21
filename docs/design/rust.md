# Rust

> **Status:** design; not implemented yet. Coding conventions are in the
> [contributor guide for Rust](../contributing/rust.md); this page covers design.

## Runtime and transport

- Async runtime: tokio ([decision 0011](../decisions/0011-rust-runtime-and-credentials.md)).
- AMQP: a narrow transport trait hides the implementation
  ([decision 0010](../decisions/0010-amqp-transport.md)). The transport implementation builds
  directly on [`fe2o3-amqp`](https://docs.rs/fe2o3-amqp/) and its companion crates for CBS
  (claims-based security, AMQP's token exchange) and for the management link. Both companion
  crates are labelled experimental. The maturity of CBS support in the `fe2o3-amqp` stack
  remains to be assessed.
- References for Event Hubs protocol details:
  [`azeventhubs`](https://docs.rs/crate/azeventhubs/latest) (unofficial, by the `fe2o3-amqp`
  author) and the official [`azure_messaging_eventhubs`](https://docs.rs/azure_messaging_eventhubs).
  The official crate first shipped in February 2025 and was at 0.10.0 in January 2026. Revisit
  the official crate when it reaches 1.0.
- Tokens: `azure_identity` ([decision 0011](../decisions/0011-rust-runtime-and-credentials.md)).
- Blob access: one of three options, `object_store`, the official Azure Storage crate, or plain
  `reqwest`. The choice is made in the spike, an early experiment against the real service. The hard
  requirements are support for ranged GETs and running on tokio
  ([decision 0011](../decisions/0011-rust-runtime-and-credentials.md)).

The crate facts above (descriptions, labels, release dates and versions) come from search listings
dated 16 December 2026. Check them against each crate's documentation before relying on them.

## Columnar output

The main intended Rust consumer is a columnar Rust stream-processing engine built on Arrow,
which works entirely on Arrow buffers. Spruit's Rust output is therefore columnar from the
start: Avro blocks and AMQP messages are decoded straight into Arrow arrays, with no row structs
in between ([decision 0009](../decisions/0009-rust-output-is-columnar.md)). The `spruit-arrow`
crate groups those arrays into Arrow record batches for such an engine; see
[Architecture](architecture.md#proposed-packages).

Suggested envelope columns (event metadata and body):

| Column | Arrow type |
| --- | --- |
| Sequence number | `Int64` |
| Offset | `Utf8` |
| Enqueued time | `Timestamp` |
| Partition key | `Utf8` |
| Body | `Binary` |

The event type also holds system and application properties. How they map to Arrow (for
example as a map column, or as named columns chosen by the caller) is open; the specification
settles it.

The caller may supply a decoder that turns event bodies into Arrow columns. It runs inside the
reader.

## API

- The API returns a `Stream`. Its item type is an enum with the same four cases as in .NET:
  event batches, watermarks, mode changes and gaps. [Invariant 9](invariants.md) defines the four
  cases, and [decision 0008](../decisions/0008-pull-based-primary-api.md) records the choice of
  a pull-based API.
- Semantics and golden tests are shared with .NET. The two implementations must produce
  identical item streams from the same inputs, except where the specification states a
  freedom. See [Testing strategy](testing-strategy.md#cross-implementation).
