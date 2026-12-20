// The crate documentation starts with the README, so its examples run as doctests and crates.io
// and docs.rs show the same introduction; the design detail below follows it.
#![doc = include_str!("../README.md")]
//!
//! ## In more detail
//!
//! This crate reads one Event Hubs partition as a single continuous stream.
//! Old events come from the blobs that Event Hubs Capture writes to Azure
//! Storage; recent events come from the hub over AMQP 1.0. The reader moves
//! from the archive to the live source and back, any number of times, and the
//! consumer sees one stream of [`spruit-core`] items.
//!
//! [`spruit-core`]: https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-core
//!
//! The parts below are planned, not written. Their exact rules will be set by
//! the specification in the repository's `spec/` directory, which the .NET and
//! Rust implementations share.
//!
//! - **The archive reader.** Blob listing by date prefix, an index of each
//!   blob's first sequence number and enqueued time, ranged reads, and an Avro
//!   container decoder specialised to the Capture record schema.
//! - **The live reader.** An AMQP 1.0 receiver on one partition, opened at a
//!   sequence number, with explicit link credit and the receiver epoch.
//! - **The seam logic.** When the reader moves from archive to live it opens
//!   the receiver at the last delivered sequence number, inclusive, and checks
//!   that the first event back is that same event. Moving back to the archive
//!   uses the same check in reverse. Sequence numbers increase but may skip
//!   values, so continuity is proven by overlap, never by `last + 1`. A check
//!   that fails becomes a gap item.
//!
//! The boundary between this connector and `spruit-core` stays internal until
//! a second connector exists. The connector interface will be extracted from
//! two real implementations, not designed in advance.

#![doc(
    html_logo_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/docs/brand/icon/spruit-icon-128-dark.png",
    html_favicon_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/docs/brand/icon/spruit-icon-32-dark.png"
)]
#![forbid(unsafe_code)]
