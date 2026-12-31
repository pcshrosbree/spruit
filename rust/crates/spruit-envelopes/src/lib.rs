// The crate documentation starts with the README, so its examples are compiled as doctests and crates.io
// and docs.rs show the same introduction; the design detail below follows it. One example needs the feature, so without it
// there is only the detail.
#![cfg_attr(feature = "numbering", doc = include_str!("../README.md"))]
#![cfg_attr(
    not(feature = "numbering"),
    doc = "Reads the identifier and the number that a sender gave an event."
)]
//!
//! ## In more detail
//!
//! The object that numbers a program's events is `EventNumbering`. It has its own page, and needs the feature `numbering`, which is on by
//! default.
//!
//! [`read`] follows the rules ENV-1 to ENV-6 of the [format's page]. The .NET and Rust implementations share that page and its
//! cases.
//!
//! - **It asks for properties by name.** The program gives it a closure that looks for one application property. So this crate
//!   depends on no reader of events, and works with any.
//! - **It asks for few.** It looks up at most 22 names for an event that has none of the fields, and never more than 34.
//! - **It borrows.** The texts that it returns are those of the event. It makes no copy of them and doesn't allocate.
//! - **It never fails, and it doesn't look at the body.** What it can't confirm is an [`EnvelopeFailure`], and the event itself is as good as
//!   before.
//!
//! [format's page]: https://github.com/pcshrosbree/spruit/blob/main/spec/envelopes.md

#![doc(
    html_logo_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/icon/spruit-icon-128-dark.png",
    html_favicon_url = "https://raw.githubusercontent.com/pcshrosbree/spruit/main/assets/icon/spruit-icon-32-dark.png"
)]
#![forbid(unsafe_code)]
// This crate reads values that others wrote, so nothing here may panic on them or lose part of a number
// (docs/contributing/rust.md, "Untrusted input").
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

#[cfg(feature = "numbering")]
mod added;
#[cfg(feature = "numbering")]
mod attribute_storage;
#[cfg_attr(
    not(test),
    expect(dead_code, reason = "only tests call the check so far")
)]
mod check;
#[cfg_attr(
    not(feature = "numbering"),
    allow(dead_code, reason = "a part of it is only for writing")
)]
mod check_value;
#[cfg(feature = "numbering")]
mod closing_event;
mod cloud_event_fields;
mod content_type;
mod crc32c;
#[cfg(feature = "numbering")]
mod details;
#[cfg_attr(
    not(feature = "numbering"),
    allow(dead_code, reason = "a part of it is only for writing")
)]
mod digits;
#[cfg(feature = "numbering")]
mod earlier_runs;
#[cfg(feature = "numbering")]
mod end_run_error;
mod ended;
mod envelope;
mod envelope_failure;
#[cfg(feature = "numbering")]
mod event_numbering;
#[cfg_attr(
    not(feature = "numbering"),
    allow(dead_code, reason = "a part of it is only for writing")
)]
mod field;
#[cfg(feature = "numbering")]
mod form;
#[cfg(feature = "numbering")]
mod look;
#[cfg(feature = "numbering")]
mod not_known;
#[cfg(feature = "numbering")]
mod numbered_batch;
mod numbered_event;
mod property;
mod read;
#[cfg(feature = "numbering")]
mod refusal;
#[cfg_attr(
    not(feature = "numbering"),
    allow(dead_code, reason = "a part of it is only for writing")
)]
mod run_name;
#[cfg(feature = "numbering")]
mod run_name_error;
#[cfg(feature = "numbering")]
mod runs;
#[cfg(feature = "numbering")]
mod send_outcome;
#[cfg_attr(
    not(feature = "numbering"),
    allow(dead_code, reason = "a part of it is only for writing")
)]
mod short_text;
#[cfg(feature = "numbering")]
mod sources;
mod span;
#[cfg(feature = "numbering")]
mod write;

#[cfg(feature = "numbering")]
pub use added::Added;
#[cfg(feature = "numbering")]
pub use closing_event::ClosingEvent;
pub use cloud_event_fields::CloudEventFields;
#[cfg(feature = "numbering")]
pub use details::EnvelopeDetails;
#[cfg(feature = "numbering")]
pub use end_run_error::EndRunError;
pub use envelope::Envelope;
pub use envelope_failure::EnvelopeFailure;
#[cfg(feature = "numbering")]
pub use event_numbering::EventNumbering;
#[cfg(feature = "numbering")]
pub use not_known::NotKnown;
#[cfg(feature = "numbering")]
pub use numbered_batch::NumberedBatch;
pub use numbered_event::NumberedEvent;
pub use property::Property;
pub use read::read;
#[cfg(feature = "numbering")]
pub use refusal::{EnvelopeRefusal, RefusalReason};
pub use run_name::RunName;
#[cfg(feature = "numbering")]
pub use run_name_error::RunNameError;
#[cfg(feature = "numbering")]
pub use send_outcome::SendOutcome;
#[cfg(feature = "numbering")]
pub use write::WrittenEnvelope;
