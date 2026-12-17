# Spruit

**Multiple sources. One continuous stream.**

Spruit is a client library for .NET and Rust that reads each Azure Event Hubs partition as one
continuous stream of events, reaching back as far as the partition's
[Capture](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview) archive goes.
Old events come from the Capture blobs in Azure Storage, recent ones from the hub over AMQP, and
the switch between the two is invisible to the consumer.

> **Status:** design and set-up. Nothing is usable yet. The first milestones are spikes against
> real Capture files, then a written specification, then the per-partition reader in both
> languages.

## Sections

| Section | What it holds |
| --- | --- |
| [Guide](guide/index.md) | How to use Spruit, with every example in C#, F# and Rust. It arrives with the first API. |
| [Concepts](../../design/README.md) | The design: goals, invariants, architecture, the reader, merge and coordination |
| [Specification](../../../spec/README.md) | The exact rules both implementations follow |
| [Decisions](../../decisions/README.md) | Settled design choices, with the reasoning behind each |
| [API reference](api/index.md) | The .NET and Rust API reference, built from `main` |

## The stream model at a glance

These glyphs stand for the ideas Spruit's pages use most.

| | Idea | Meaning |
| --- | --- | --- |
| <img class="glyph only-light" src="../../brand/docs-icons/partition-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/partition-24-dark.svg" alt="" width="24" height="24"> | Partition | An independent lane of events |
| <img class="glyph only-light" src="../../brand/docs-icons/archive-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/archive-24-dark.svg" alt="" width="24" height="24"> | Archive | Stored event history |
| <img class="glyph only-light" src="../../brand/docs-icons/live-stream-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/live-stream-24-dark.svg" alt="" width="24" height="24"> | Live stream | The incoming event feed |
| <img class="glyph only-light" src="../../brand/docs-icons/seam-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/seam-24-dark.svg" alt="" width="24" height="24"> | Seam | The join between archive and live |
| <img class="glyph only-light" src="../../brand/docs-icons/gap-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/gap-24-dark.svg" alt="" width="24" height="24"> | Gap | A missing range of events |
| <img class="glyph only-light" src="../../brand/docs-icons/watermark-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/watermark-24-dark.svg" alt="" width="24" height="24"> | Watermark | A progress boundary in event time |
| <img class="glyph only-light" src="../../brand/docs-icons/group-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/group-24-dark.svg" alt="" width="24" height="24"> | Group | A set of related items |
| <img class="glyph only-light" src="../../brand/docs-icons/merge-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/merge-24-dark.svg" alt="" width="24" height="24"> | Merge | Multiple inputs joined into one |
| <img class="glyph only-light" src="../../brand/docs-icons/checkpoint-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../brand/docs-icons/checkpoint-24-dark.svg" alt="" width="24" height="24"> | Checkpoint | A saved consumer position |

The source of every page is in the [Spruit repository](https://github.com/pcshrosbree/spruit) on
GitHub, where issues and pull requests are welcome.
