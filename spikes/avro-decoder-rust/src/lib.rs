//! A prototype Avro object container decoder specialised to the Event Hubs Capture schema
//! (issue #20, decision 0012). It is a spike, not Spruit's decoder.
//!
//! [`ContainerReader`] decodes files whose writer schema is the documented Capture schema or the
//! observed one (decision 0019), with the `null` or `deflate` codec, into [`CaptureRecord`]s that
//! borrow from the read buffer: no generic value per record, and the body is a slice. [`read_file`]
//! opens a valid file of any other writer schema, with the same two codecs, with
//! [`GenericReader`], which hands each record's bytes to `apache-avro`.
//!
//! All input is untrusted. Both readers check the header, and every block's framing (its record
//! count, size and sync marker) and decompression, against the bytes present and against
//! [`Limits`]. The specialised reader also checks every length and count inside a record that
//! way.
//!
//! Inside a generic record, only `apache-avro`'s own allocation limit applies. This prototype
//! sets no bound of its own on a generic datum's lengths, counts or nesting, and
//! [`Limits::max_map_entries`] does not apply there. Issue #20's requirement to bound every
//! length and count remains open for generic records. What bounds the generic reader is the block: each record is
//! decoded from the block's data alone, and a block's record count is bounded.
//!
//! This crate's own code ends malformed input in a [`DecodeError`], not a panic. Inside a generic
//! record, `apache-avro`'s errors come back as [`DecodeError::Generic`]; whether the library can
//! panic there is not checked here.
#![deny(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    clippy::cast_possible_truncation,
    clippy::panic_in_result_fn
)]

mod batch;
mod batches;
mod blocks;
mod container;
mod cursor;
mod error;
mod fallback;
mod header;
mod inflate;
mod limits;
mod map_blocks;
mod record;
mod schema;

pub use batch::{Batch, Event};
pub use batches::BatchReader;
pub use container::{Block, ContainerReader, Records};
pub use error::DecodeError;
pub use fallback::{FileReader, GenericReader, read_file};
pub use header::Codec;
pub use limits::Limits;
pub use record::{CaptureRecord, PropertyIter, PropertyMap, PropertyValue};
pub use schema::{DOCUMENTED_CANONICAL, OBSERVED_CANONICAL, SchemaForm, ValueKind};
