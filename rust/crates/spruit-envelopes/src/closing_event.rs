//! The event that ends a run.

use crate::write::{CLOSING_BODY, CLOSING_CONTENT_TYPE, Place, WrittenEnvelope};

/// The event that [`EventNumbering::end_run`](crate::EventNumbering::end_run) gives to the program's function. All three parts go into one
/// message, as they are, and it gets no other properties.
#[derive(Debug)]
pub struct ClosingEvent<'n> {
    /// The message's body.
    pub body: &'n [u8],
    /// The message's content type.
    pub content_type: &'n str,
    /// The message's application properties.
    pub envelope: WrittenEnvelope<'n>,
}

impl<'n> ClosingEvent<'n> {
    pub(crate) fn new(source: &'n str, place: Place<'n>) -> Self {
        Self {
            body: CLOSING_BODY,
            content_type: CLOSING_CONTENT_TYPE,
            envelope: WrittenEnvelope::closing(source, place),
        }
    }
}
