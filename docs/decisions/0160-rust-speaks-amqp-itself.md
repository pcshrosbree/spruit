# 0160. Rust speaks AMQP itself, as far as a receiver needs it

> *In Rust, Spruit reads and writes the frames and commands of AMQP 1.0 with code of its own. No AMQP library is in the product. So the event reader is to get the bytes of a message as the hub sent them. The price is that nobody else tests this code, so four conditions come with it.*

- **Status:** Accepted
- **Date:** 2026-12-30
- **Deciders:** Peter Shrosbree
- **Supersedes in part:**
  - [0010](0010-amqp-transport.md), for Rust: that the transport is built directly on `fe2o3-amqp`, with its crates for CBS and management;
  - [0101](0101-how-spruit-connects.md) (points 5 and 19), for Rust: that WebSockets come from the crate `fe2o3-amqp-ws`, and that the type of a connection is one of the AMQP library
- **Issue:** [#34](https://github.com/pcshrosbree/spruit/issues/34)

## Context

**Spruit needs the bytes of a message, and not a decoded one.** Its reader makes the events from the bytes, since a decoded message no longer shows a key that came twice, or a value that is wrong inside ([0019](0019-event-fidelity-across-capture-and-the-hub.md), [0113](0113-a-live-message-that-is-wrong-inside.md)). The receiver of `fe2o3-amqp` decodes every message before a program gets it.

**A receiver of one partition needs little of AMQP:** the login, one connection, two sessions, three links, credit, and the exchange of a token. That is about ten commands to read and as many to write. Spruit already has a reader for the values of AMQP. It borrows from the bytes, takes no memory by a length that it was told, and is tried with random input.

## Decision

1. **Spruit's Rust code reads and writes the frames and commands of AMQP 1.0 itself,** as far as a receiver of a partition needs them. The product has no AMQP library.
2. **What stands in [0010](0010-amqp-transport.md) for .NET doesn't change** ([0018](0018-dotnet-amqp-transport-microsoft-azure-amqp.md)). The narrow interface in front of the transport stays in both languages, and is not public.
3. **Four conditions:**
   - The design of the receiver is reviewed for correctness and for security before it is written.
   - A fuzz target covers the frames and the commands that a hub sends.
   - Every command that Spruit writes is compared in tests with what an AMQP library writes for the same values. The library is needed only where that test data is made.
   - A run against a real hub comes before Spruit says that its Rust code reads from one.
4. **WebSockets in Rust are open again.** They need a stream of bytes in both directions, and nothing else of the AMQP code changes for them. Which crate brings it is decided with the code that uses it.

## Consequences

- **Every byte from the hub meets Spruit's own bounds before anything is kept.** The same rules hold as for a Capture file.
- **A mistake in this code is Spruit's alone.** No other program uses it and finds it. The comparison with a library shows a command that is written wrongly, but only a real hub shows whether it takes ours. The conditions in point 3 are there for that.
- **It is more code to keep,** and Rust's first read from a real hub comes later than with a library.
- **A program that uses `fe2o3-amqp` itself, or Microsoft's client for Event Hubs, can't get into a conflict of versions with Spruit over it.**
- **A writer in Rust has to be thought about anew.** Sending needs more of AMQP than receiving. Whether a library is better for it is decided then ([0125](0125-spruit-can-send-events-and-number-them.md)).

## Alternatives considered

- **The library's receiver.** It decodes each message, so what Spruit has to report would be gone.
- **A receiver of Spruit's own on the library's frames.** The bytes would come through untouched, and part of the reading and writing would be the library's. But the state of the connection, the sessions and the links would be Spruit's own code all the same. That is the larger part.
- **Another library for AMQP.** Microsoft's client for Rust stands on `fe2o3-amqp` too.
