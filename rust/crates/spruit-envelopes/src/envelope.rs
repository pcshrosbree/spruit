//! What a reader makes of an event.

use crate::{CloudEventFields, EnvelopeFailure, NumberedEvent};

/// What the properties of an event say about its identifier and its number. The event itself is the same in every case.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Envelope<'e> {
    /// The event has a number, and its fields have the right check value and the right form.
    Numbered(NumberedEvent<'e>),
    /// A CloudEvent without Spruit's fields. It can still have a `sequence` of somebody else's, whose form is ignored.
    OtherCloudEvent(CloudEventFields<'e>),
    /// The event has at least one of the fields that only Spruit's format has, and something is wrong. So its number isn't known.
    Failed(EnvelopeFailure),
    /// Any other event. A CloudEvent in the structured mode, which has its fields in the body, is one of these too.
    Ordinary,
}
