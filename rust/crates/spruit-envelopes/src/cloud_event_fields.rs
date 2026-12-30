//! The fields that every CloudEvent has.

use std::fmt;

/// The type, the source and the identifier of a CloudEvent. None of them is empty.
///
/// The sender chose these texts, and they can hold any character. Escape them before you print them, for example with
/// [`str::escape_debug`].
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct CloudEventFields<'e> {
    pub(crate) event_type: &'e str,
    pub(crate) source: &'e str,
    pub(crate) id: &'e str,
}

impl<'e> CloudEventFields<'e> {
    /// What kind of event it is: the field `type`. The check value of a numbered event doesn't cover it.
    #[must_use]
    pub fn event_type(&self) -> &'e str {
        self.event_type
    }

    /// Who sent the event, as the sender says it.
    #[must_use]
    pub fn source(&self) -> &'e str {
        self.source
    }

    /// The event's identifier. CloudEvents asks a sender to give no two different events the same source and identifier.
    #[must_use]
    pub fn id(&self) -> &'e str {
        self.id
    }
}

/// The name alone. The texts are the event's contents, which a log should not get by accident.
impl fmt::Debug for CloudEventFields<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("CloudEventFields").finish_non_exhaustive()
    }
}
