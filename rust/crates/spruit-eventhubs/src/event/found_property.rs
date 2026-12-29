//! What a look for one application property finds.

use crate::capture::PropertyValue;

/// Whether an event has an application property, as
/// [`EventHubsEvent::find_property`](super::EventHubsEvent::find_property) says it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum FoundProperty<'b> {
    /// The event does not have it, as far as Spruit can tell.
    Absent,
    /// The event has it, with this value, which can be a null that the sender gave.
    Present(PropertyValue<'b>),
    /// The event had it, and has lost its value.
    Dropped,
}
