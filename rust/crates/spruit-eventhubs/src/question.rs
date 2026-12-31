//! How far a partition goes, as the hub answers it (ITEM-26).
//!
//! The question can go to the hub in more than one way. What the reader does with an answer does not depend on the way, so
//! [`PartitionRange`] does not say which it was. So far only an answer over HTTPS can be read, and nothing asks yet.

mod answer;
mod id;
mod names;
mod tag;
mod xml;

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;

use crate::Timestamp;

pub(crate) use answer::{MOST_BYTES, read};

/// The partition that the reader asks about, by its names in the hub.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct PartitionQuestion<'q> {
    pub(crate) hub: &'q str,
    pub(crate) group: &'q str,
    pub(crate) partition: &'q str,
}

/// What a valid answer says.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) enum PartitionRange {
    NeverHadAnEvent,
    /// The partition has had events. That does not show that one can still be read (decision 0077).
    HadEvents {
        oldest: i64,
        newest: i64,
        /// Of the newest event. Nothing is read out of it (EVENT-5).
        offset: String,
        /// Of the newest event.
        enqueued_time: Timestamp,
    },
}

/// Why an answer is not valid. The reader treats all of them alike; the kinds are for whoever looks for the cause.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum NotValid {
    #[error("the hub's answer is longer than an answer can be")]
    TooLong,
    #[error("the hub's answer is not well-formed XML in UTF-8, or has a document type")]
    NotXml,
    #[error("the hub's answer lacks a value, or has one twice or with an element in it")]
    NotInTheForm,
    #[error("the hub's answer is about another partition")]
    AnotherPartition,
    #[error("the hub's answer has a value that cannot be right, or values that do not go together")]
    WrongValue,
}
