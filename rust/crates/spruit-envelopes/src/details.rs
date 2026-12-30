//! What a program says of an event that gets a number.

use std::fmt;

/// The texts that a program gives for one event. An event needs `event_type` and `source`, and everything else can stay out:
///
/// ```
/// use spruit_envelopes::EnvelopeDetails;
///
/// let details = EnvelopeDetails {
///     event_type: "com.example.reading",
///     source: "/plant-7/line-2",
///     ..EnvelopeDetails::default()
/// };
/// ```
#[derive(Clone, Copy, Default)]
pub struct EnvelopeDetails<'e> {
    /// What kind of event it is: the field `type`. Empty counts as not given.
    pub event_type: &'e str,
    /// Who sends the event, as a URI reference. Empty counts as not given.
    pub source: &'e str,
    /// The event's identifier. Without one, it is made from the run and the number. A program that gives its own sees to it that no
    /// two different events have the same source and identifier.
    pub id: Option<&'e str>,
    /// The key by which the program chose the partition: the field `partitionkey`.
    pub partition_key: Option<&'e str>,
    /// The message's content type. It is looked at, and doesn't become a property. The message has to have this same one, and none if this is
    /// `None`. Nobody notices if it doesn't.
    pub content_type: Option<&'e str>,
    /// Further attributes of CloudEvents, each as its name without a prefix and its value, in any order.
    pub attributes: &'e [(&'e str, &'e str)],
}

/// The name alone. The texts are the event's contents, which a log should not get by accident.
impl fmt::Debug for EnvelopeDetails<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EnvelopeDetails").finish_non_exhaustive()
    }
}
