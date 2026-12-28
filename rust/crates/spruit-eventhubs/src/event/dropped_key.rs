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
/// not fit the field that it is for. In a live message, the contents of the key or of the value can also be wrong.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[non_exhaustive]
pub struct DroppedKey<'b> {
    /// Where it was.
    pub place: DroppedPlace,
    /// The key, or `None` for one that is no text or has wrong contents. One such entry stands for all of them in its place. An
    /// event from a file has none.
    pub key: Option<&'b str>,
}
