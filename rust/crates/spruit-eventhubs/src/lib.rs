// The crate documentation starts with the README, so its examples run as doctests and crates.io
// and docs.rs show the same introduction; the design detail below follows it.
#![doc = include_str!("../README.md")]
//!
//! ## In more detail
//!
//! This crate will read one Event Hubs partition as a single continuous stream.
//! Old events will come from the blobs that Event Hubs Capture writes to Azure
//! Storage, and recent events from the hub over AMQP 1.0. The reader will move
//! from the files to the live source and back, any number of times, and the
//! consumer will see one stream of [`spruit-core`] items.
//!
//! [`spruit-core`]: https://github.com/pcshrosbree/spruit/tree/main/rust/crates/spruit-core
//!
//! So far the crate reads one Capture file, from a local disk with [`LocalCaptureFile`]
//! or from bytes that a program supplies with [`CaptureFile`]. Both use the Avro
//! decoder of the first part below. None of the three parts is finished. Some of their
//! code is in the crate already, with tests, and no program can call it yet. The .NET and
//! Rust implementations share a specification in the repository's `spec/` directory.
//! Some rules are still open.
//!
//! - **The file reader.** Blob listing by date prefix, an index of each
//!   blob's first sequence number and enqueued time, ranged reads, and an Avro
//!   container decoder specialised to the Capture record schema.
//! - **The live reader.** An AMQP 1.0 receiver on one partition, opened at a
//!   sequence number, with explicit link credit and the receiver epoch.
//! - **The seam logic.** When the reader moves from files to live it opens
//!   the receiver at the last delivered sequence number, inclusive, and checks
//!   that the first event back is that same event. Moving back to the files
//!   uses the same check in reverse. Sequence numbers increase but may skip
//!   values, so continuity is proven by overlap, never by `last + 1`. If the
//!   check fails, the reader stays with the source that it has, or gives a gap item
//!   before it goes on, or ends the read with an error.
//!
//! The boundary between this connector and `spruit-core` stays internal until
//! a second connector exists. The connector interface will be extracted from
//! two real implementations, not designed in advance.

#![doc(
    html_logo_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/icon/spruit-icon-128-dark.png",
    html_favicon_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/icon/spruit-icon-32-dark.png"
)]
#![forbid(unsafe_code)]
// This crate reads bytes that others wrote, so nothing here may panic on them or lose part of a number
// (docs/contributing/rust.md, "Untrusted input"). A module that handles neither them nor
// sizes taken from them can allow a lint, with that as its reason.
#![deny(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable,
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::cast_possible_wrap,
    clippy::cast_sign_loss,
    clippy::panic_in_result_fn
)]

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod canonical_form;
mod capture;
mod capture_file;
#[cfg(feature = "storage")]
#[cfg_attr(not(test), expect(dead_code, reason = "nothing asks for a token yet"))]
mod credential_call;
#[cfg(feature = "storage")]
mod date_clock;
mod event;
#[cfg(feature = "storage")]
#[cfg_attr(
    not(any(test, spruit_first_read)),
    expect(dead_code, reason = "nothing sends a request over HTTP yet")
)]
mod http_client;
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "nothing receives messages from a hub yet")
)]
mod live;
mod local_capture_file;
#[cfg_attr(
    not(any(test, all(feature = "storage", spruit_first_read))),
    expect(dead_code, reason = "no public read lists the files in storage yet")
)]
mod names;
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "no public read goes over several files yet")
)]
mod partition;
#[cfg(feature = "storage")]
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "nothing asks the hub a question yet")
)]
mod question;
mod read_error;
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "nothing sends a request to storage yet")
)]
mod retry;
#[cfg(feature = "storage")]
#[cfg_attr(
    not(any(test, spruit_first_read)),
    expect(dead_code, reason = "no public read has such a setting yet")
)]
mod setting;
#[cfg(feature = "storage")]
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "no public read goes to storage yet")
)]
mod storage;
#[cfg(feature = "storage")]
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "nothing connects to storage or to a hub yet")
)]
mod threads;
mod timestamp;

pub use capture::{CaptureErrorKind, CaptureFormatError, CaptureLimitName, PropertyValue};
pub use capture_file::{CaptureBlock, CaptureBlocks, CaptureFile};
pub use event::{
    DroppedKey, DroppedPlace, EventHubsEvent, EventProperties, FoundProperty, MessageFields,
};
pub use local_capture_file::LocalCaptureFile;
pub use read_error::ReadError;
pub use timestamp::Timestamp;

/// For the project's own trial runs against a real account. Only a build with `--cfg spruit_first_read` has it.
#[cfg(all(feature = "storage", spruit_first_read))]
#[doc(hidden)]
pub use storage::first_read::{
    FirstReadCounts, FirstReadError, FirstReadItem, FirstReadSource, first_read,
};

/// The same for a real hub.
#[cfg(all(feature = "storage", spruit_first_read))]
#[doc(hidden)]
pub use live::first_hub_read::{
    FirstHubEnd, FirstHubItem, FirstHubOutcome, FirstHubSource, FirstHubStart, HeardFromTheHub,
    first_hub_read, first_joined_read,
};

#[cfg(fuzzing)]
#[doc(hidden)]
pub use capture::{FuzzDecompressor, fuzz_inflate_flags};

/// Reads a Capture file's header for the fuzz target, and returns where the header ends. cargo-fuzz sets
/// `cfg(fuzzing)`; no other build has this function.
///
/// # Panics
///
/// If the same header in pieces gives another result.
#[cfg(fuzzing)]
#[doc(hidden)]
#[must_use]
pub fn fuzz_capture_header(input: &[u8]) -> Option<usize> {
    capture::header_end(input)
}

/// Reads `input` as a whole Capture file for the fuzz target, once with each expected schema, and returns how many
/// events each gave.
///
/// # Panics
///
/// If a fault comes with events of its own block, or does not come again when the reader is asked again. Or if the same file
/// in pieces gives another result for a block, or another number of events. So a run that
/// is short of memory can panic too.
#[cfg(fuzzing)]
#[doc(hidden)]
#[must_use]
pub fn fuzz_capture_file(input: &[u8]) -> [usize; 2] {
    capture::count_events(input)
}

#[cfg(fuzzing)]
#[doc(hidden)]
pub use live::FuzzedMessage;

/// Reads `input` as a live message for the fuzz target, and returns what came of it.
///
/// # Panics
///
/// If another message before it changes the result. Or if a byte behind a sound message does not make the same event
/// unreadable. So a run that is short of memory can panic too.
#[cfg(fuzzing)]
#[doc(hidden)]
#[must_use]
pub fn fuzz_live_message(input: &[u8]) -> FuzzedMessage {
    live::check_message(input)
}

/// Reads `input` as the frames that a hub sends one after another, for the fuzz target. Returns how many commands there were.
///
/// # Panics
///
/// If a part of a frame counts as a whole one. Or if a byte behind a sound command doesn't make it unreadable, or doesn't
/// belong to the message behind a `transfer`.
#[cfg(fuzzing)]
#[doc(hidden)]
#[must_use]
pub fn fuzz_amqp_frames(input: &[u8]) -> usize {
    live::check_frames(input)
}

/// Plays `input` as a row of steps against the rules for a connection to a hub, for the fuzz target.
///
/// # Panics
///
/// If more messages come out than were asked for, or if anything but one `close` goes out once the connection can't go on. Or if there is always one
/// more frame to write.
#[cfg(fuzzing)]
#[doc(hidden)]
#[must_use]
pub fn fuzz_hub_talk(input: &[u8]) -> live::PlayedRow {
    live::check_row(input)
}
