// The crate documentation starts with the README, so its example is compiled as a doctest and crates.io
// and docs.rs show the same introduction; the design detail below follows it.
#![doc = include_str!("../README.md")]
//!
//! ## In more detail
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

mod attribute_storage;
mod check_value;
mod cloud_event_fields;
mod content_type;
mod crc32c;
mod details;
mod digits;
#[cfg_attr(
    not(test),
    expect(
        dead_code,
        reason = "only the tests call it yet. The object that counts events comes next"
    )
)]
mod earlier_runs;
mod ended;
mod envelope;
mod envelope_failure;
mod field;
mod form;
#[cfg_attr(
    not(test),
    expect(
        dead_code,
        reason = "only the tests call it yet. The object that counts events comes next"
    )
)]
mod look;
mod numbered_event;
mod property;
mod read;
mod refusal;
mod run_name;
mod short_text;
#[cfg_attr(
    not(test),
    expect(
        dead_code,
        reason = "only the tests call it yet. The object that counts events comes next"
    )
)]
mod write;

pub use cloud_event_fields::CloudEventFields;
pub use envelope::Envelope;
pub use envelope_failure::EnvelopeFailure;
pub use numbered_event::NumberedEvent;
pub use property::Property;
pub use read::read;
pub use run_name::RunName;
