# Rust

> **Status:** design, built in part. The [roadmap](../../ROADMAP.md#where-to-start) says what exists.
> Coding conventions are in the [contributor guide for Rust](../contributing/rust.md); this page
> covers design.

## Runtime and transport

- Async runtime: tokio ([decision 0011](../decisions/0011-rust-runtime-and-credentials.md)).
- AMQP: a narrow transport trait hides the implementation
  ([decision 0010](../decisions/0010-amqp-transport.md)). Spruit reads and writes the frames and commands of AMQP
  itself, and the product has no AMQP library ([decision 0160](../decisions/0160-rust-speaks-amqp-itself.md)). That part is
  built, and so is the receiver of one partition: it connects, logs in, renews its token and gives the messages. No program can reach it yet. It has read from a real hub in [one run on Azure](../../spikes/results/rust-second-read-run.md). Before Spruit had that part, our experiments with real hubs used the
  library [`fe2o3-amqp`](https://docs.rs/fe2o3-amqp/): token renewal over CBS (claims-based security, AMQP's token
  exchange) [worked](../../spikes/results/renewal-run.md#token-renewal), and memory, credit and takeover
  were [measured](../../spikes/results/rust-memory-credit-takeover-run.md).
- An internal part of its own opens the connection and gives a stream of
  bytes ([decision 0101](../decisions/0101-how-spruit-connects.md)). It is built for TCP, and no program can reach it yet. WebSockets and the proxy are designed and not built. Which crate brings the WebSockets is open.
- References for Event Hubs protocol details:
  [`azeventhubs`](https://docs.rs/crate/azeventhubs/latest) (unofficial, by the `fe2o3-amqp`
  author) and the official [`azure_messaging_eventhubs`](https://docs.rs/azure_messaging_eventhubs).
  The official crate first shipped in February 2025 and was at 0.10.0 in January 2026. Revisit
  the official crate when it reaches 1.0.
- Tokens: from the `TokenCredential` of `azure_core` that the program gives, usually one of
  `azure_identity`, and from a second one if storage needs its own ([decision 0059](../decisions/0059-a-hubs-settings-are-plain-data.md)).
- Blob access: `azure_storage_blob`, Microsoft's crate, behind an internal interface. Each call fetches
  one part of a file with one request. The crate's retries are off, and one rule of Spruit's decides about every retry
  ([decision 0072](../decisions/0072-the-storage-library.md)). Spruit asks for version 1.1.0 or later. A Cargo feature, `storage`,
  brings it and is on by default. The program decides what it keeps of the crate's logs and traces ([decision 0099](../decisions/0099-storage-dependencies-logs-and-two-rules-for-retries.md)).
- Encryption, for storage and for a hub: on Windows, Spruit uses what Windows brings. On Linux and macOS, it uses `rustls` with the encryption library that is set for the process, and `aws-lc` if none is set. To choose another one, make a `CryptoProvider` of `rustls` with it, and call `install_default` on that early in `main`, before you use Spruit. Your version of `rustls` has to be the one that Spruit and `reqwest` use, today 0.23. Spruit is tested with `aws-lc` alone
  ([decision 0116](../decisions/0116-which-encryption-library-rust-uses.md) and [decision 0159](../decisions/0159-encryption-for-rusts-connection-to-a-hub.md)).

The crate facts above (descriptions, labels, release dates and versions), but for the version of `azure_storage_blob`,
come from search listings dated 16 December 2026. Check them against each crate's documentation before relying on them.

## Events and their memory

An event batch owns its memory, and an event is a view that borrows from its batch, so safe code
cannot use an event after its batch is gone. A consumer that wants to keep one event copies it into
an owned event, or keeps the whole batch ([decision 0036](../decisions/0036-who-owns-an-events-memory.md)).

## Arrow output

The core crates do not use Arrow. The `spruit-arrow` crate makes Arrow arrays and record batches
from Spruit's batches, for a consumer such as a columnar Rust stream-processing engine built on
Arrow; see [Architecture](architecture.md#proposed-packages).

Suggested envelope columns (event metadata and body). The offset and the partition key are Event Hubs
fields that the core does not know ([EVENT-19](../../spec/event-model.md#the-cores-event)):

| Column | Arrow type |
| --- | --- |
| Sequence number | `Int64` |
| Offset | `Utf8` |
| Enqueued time | `Timestamp` |
| Partition key | `Utf8` |
| Body | `Binary` |

An event also has system and application properties. How they map to Arrow (for
example as a map column, or as named columns chosen by the caller) is open; the specification
settles it.

The caller may supply a decoder that turns event bodies into Arrow columns. It runs inside
`spruit-arrow`, as the Arrow data is made ([decision 0036](../decisions/0036-who-owns-an-events-memory.md)).

## API

- The API returns a `Stream`. Its item type is an enum with the same four cases as in .NET:
  event batches, watermarks, mode changes and gaps. [Invariant 9](invariants.md) defines the four
  cases, and [decision 0008](../decisions/0008-pull-based-primary-api.md) records the choice of
  a pull-based API.
- What the API could look like is in [A sketch of the public API](api.md).
- Semantics and golden tests are shared with .NET. The two implementations must produce
  identical item streams from the same inputs, except where the specification states a
  freedom. See [Testing strategy](testing-strategy.md#cross-implementation).
