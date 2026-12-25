# Spruit

**Multiple sources. One continuous stream.**

Spruit is a client library for .NET and Rust that will read each Azure Event Hubs partition as one
continuous stream of events, reaching back as far as the partition's
[Capture](https://learn.microsoft.com/azure/event-hubs/event-hubs-capture-overview) archive goes.
Older events will come from the Capture blobs in Azure Storage, recent ones from the hub over AMQP.
The switch between the two sources will be automatic. Every switch will yield a mode-change item,
which the consumer may watch for or ignore.

> **Status:** early development. So far, Spruit reads one Capture file that a program holds in
> memory. Nothing is released yet, and nothing reads from Azure. The first milestones, in order, are
> spikes (short experiments) against real Capture files, a written specification, and the
> per-partition reader in both languages.

## Sections

| Section | What it holds |
| --- | --- |
| [Guide](guide/index.md) | How to use Spruit, with every example in C#, F# and Rust. It will be published with the reader of a partition. |
| [Concepts](../../design/README.md) | The design: goals, invariants, architecture, the per-partition reader, merge and coordination |
| [Specification](../../../spec/README.md) | The exact rules both implementations will follow; being written, page by page |
| [Decisions](../../decisions/README.md) | Design decisions, accepted and proposed, with the reasoning behind each |
| [API reference](api/index.md) | The .NET and Rust API reference, built from `main`; so far, the types for reading one Capture file in memory |

## The stream model at a glance

These glyphs stand for the ideas Spruit's pages use most.

| | Idea | Meaning |
| --- | --- | --- |
| <img class="glyph only-light" src="../../../assets/docs-icons/partition-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/partition-24-dark.svg" alt="" width="24" height="24"> | Partition | An independent lane of events |
| <img class="glyph only-light" src="../../../assets/docs-icons/archive-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/archive-24-dark.svg" alt="" width="24" height="24"> | Archive | Stored event history |
| <img class="glyph only-light" src="../../../assets/docs-icons/live-stream-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/live-stream-24-dark.svg" alt="" width="24" height="24"> | Live stream | The incoming event feed |
| <img class="glyph only-light" src="../../../assets/docs-icons/seam-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/seam-24-dark.svg" alt="" width="24" height="24"> | Seam | The join between the archive and the live stream |
| <img class="glyph only-light" src="../../../assets/docs-icons/gap-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/gap-24-dark.svg" alt="" width="24" height="24"> | Gap | A known or possible break in continuity |
| <img class="glyph only-light" src="../../../assets/docs-icons/watermark-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/watermark-24-dark.svg" alt="" width="24" height="24"> | Watermark | A progress boundary in event time |
| <img class="glyph only-light" src="../../../assets/docs-icons/group-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/group-24-dark.svg" alt="" width="24" height="24"> | Partition group | A set of partitions merged into one stream |
| <img class="glyph only-light" src="../../../assets/docs-icons/merge-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/merge-24-dark.svg" alt="" width="24" height="24"> | Merge | Multiple inputs joined into one |
| <img class="glyph only-light" src="../../../assets/docs-icons/checkpoint-24.svg" alt="" width="24" height="24"><img class="glyph only-dark" src="../../../assets/docs-icons/checkpoint-24-dark.svg" alt="" width="24" height="24"> | Checkpoint | A saved consumer position |

The source of every page is in the [Spruit repository](https://github.com/pcshrosbree/spruit) on
GitHub, where issues and pull requests are welcome.
