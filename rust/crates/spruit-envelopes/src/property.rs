//! What a program says of one application property.

use std::fmt;

/// The value of one application property, as the program's closure gives it to [`read`](crate::read()).
#[derive(Clone, Copy)]
pub enum Property<'e> {
    /// The event has no property with this name, or its value is null.
    Absent,
    /// A string.
    Text(&'e str),
    /// Bytes. They count as a text if they are valid UTF-8, since a value that was sent through Kafka's endpoint arrives as bytes.
    Bytes(&'e [u8]),
    /// The property is there and is neither, such as a number or a boolean. Or the event says that it had the property and lost its
    /// value.
    NotText,
}

/// Which of the four it is. The value is the event's contents, which a log should not get by accident.
impl fmt::Debug for Property<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Absent => f.write_str("Absent"),
            Self::Text(_) => f.debug_tuple("Text").finish_non_exhaustive(),
            Self::Bytes(_) => f.debug_tuple("Bytes").finish_non_exhaustive(),
            Self::NotText => f.write_str("NotText"),
        }
    }
}
