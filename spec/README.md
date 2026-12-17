# Specification

This directory will hold Spruit's specification: the source of truth that both the .NET and
the Rust implementations follow.

It is written after the first spikes against real Capture files and a real hub, so that it
records observed behaviour rather than assumptions. Planned contents:

- **Event model.** The fields of an event, and how a Capture record and an AMQP message are
  each normalised to it.
- **Stream items.** Event batches, watermarks, mode changes and gaps.
- **Seam rules.** How continuity is proven when the reader moves between the archive and the
  live hub, in both directions, and what is reported when it cannot be proven.
- **Merge rules.** The deterministic order of a partition group's merged stream, and when an
  event may be released.

A change to the specification and to both implementations lands in one commit.
