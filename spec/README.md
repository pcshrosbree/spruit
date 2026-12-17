# Specification

This directory will hold Spruit's specification: the source of truth that both the .NET and
the Rust implementations follow.

It will be written after the first spikes (short experiments) against real Capture files and a
real hub, so that it records observed behaviour rather than assumptions. Planned contents:

- **Event model.** The fields of a Spruit event, and how a Capture record and an AMQP message
  are each normalised to those fields.
- **Stream items.** Event batches, watermarks, mode changes and gaps. A mode change is the item
  that reports a switch between the Capture archive and the live hub.
- **Seam rules.** A seam is a switch between the archive and the live hub, in either direction.
  These rules say how continuity is proven at a seam, and what is reported when it cannot be
  proven.
- **Merge rules.** A partition group is a set of partitions whose streams are merged into one.
  These rules give the deterministic order of the events in the merged stream, and say when the
  merged stream may release an event.

A change to the specification lands in the same commit as the matching changes to both
implementations. The one exception is this first specification, written before any
implementation exists ([roadmap](../ROADMAP.md), stage 2).
