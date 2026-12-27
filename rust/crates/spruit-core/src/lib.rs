// The crate documentation starts with the README, so its examples run as doctests and crates.io
// and docs.rs show the same introduction; the design detail below follows it.
#![doc = include_str!("../README.md")]
//!
//! ## In more detail
//!
//! Spruit reads a partition of an event broker as one continuous stream:
//! history from the broker's stored files, then recent events live, with the
//! switch between the two made automatically. Each switch yields a
//! mode-change item, which the consumer may ignore. This crate holds the parts
//! of that design that know nothing about any particular broker.
//!
//! The types below are planned, not written. Their exact rules will be set by
//! the specification in the repository's `spec/` directory, which the .NET and
//! Rust implementations share.
//!
//! - **The event type.** What this crate knows of an event, because every broker
//!   has it: a position, a time and a body, which can be absent. A connector's
//!   event has more, such as the properties of an Event Hubs event, and this
//!   crate passes it on whole. An event is a view that borrows from its batch,
//!   and the batch owns the memory. A consumer that
//!   wants to keep an event keeps the batch, or copies it into an owned event.
//! - **Stream items.** A stream yields an enum of four cases: event batches,
//!   watermarks, mode changes and gaps. A gap carries its known bounds and its
//!   reason, so a break in continuity that the reader notices is not silent.
//! - **Partition groups.** A named, configured set of partition sources that
//!   yields one merged, watermarked stream.
//! - **The deterministic merge.** Events are ordered by merge time (the
//!   greatest time so far in the partition), then source id, then position,
//!   which for Event Hubs is the sequence number. Watermarks decide only when an event may be released,
//!   never the order, so replaying from the files, from the same checkpoints
//!   over the same events, gives the same order as reading live, unless the
//!   group carries on through a stall.
//! - **Coordination and checkpoints.** The interfaces for assigning groups to
//!   service instances and for storing per-partition checkpoints, committed
//!   together per group.
//!
//! Connectors, such as `spruit-eventhubs`, build on this crate. Adapters build
//! on it too and never talk to a broker.

#![doc(
    html_logo_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/icon/spruit-icon-128-dark.png",
    html_favicon_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/icon/spruit-icon-32-dark.png"
)]
#![forbid(unsafe_code)]
