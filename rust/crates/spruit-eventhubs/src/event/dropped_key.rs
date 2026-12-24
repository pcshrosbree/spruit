//! The keys whose values an event has lost.

/// Where a key was whose value an event has lost.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum DroppedPlace {
    /// Among the annotations.
    Annotation,
    /// A field of the properties section, or the partition key.
    Field,
    /// Among the application properties.
    Property,
}

/// A key whose value the event does not have: Capture could not store it, the key was there more than once, or the value does
/// not fit the field that it is for.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct DroppedKey<'b> {
    /// Where it was.
    pub place: DroppedPlace,
    /// The key.
    pub key: &'b str,
}
