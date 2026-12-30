//! Why the number of an event can't be used.

/// Why an event with a field of Spruit's format has no number that can be used. If several reasons apply, it is the first in this order.
///
/// A later version of the format can bring other reasons.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[non_exhaustive]
pub enum EnvelopeFailure {
    /// A field is there under more than one of the three prefixes.
    TwoPrefixes,
    /// A field that an event with a number must have is absent.
    MissingField,
    /// A field is there and is no text.
    NotText,
    /// The check value doesn't begin with `1-`.
    UnknownVersion,
    /// The check value isn't the right one for the fields. Something was damaged on the way, or the sender works it out wrongly.
    WrongCheckValue,
    /// The check value is right, and a field doesn't have its form. The sender wrote it so, or `specversion` or `type` was changed on
    /// the way, which the check value doesn't cover.
    WrongForm,
}
