//! The properties or the annotations of an event.

use std::fmt;

use super::EventHubsEvent;
use super::rows::Meaning;
use super::text;
use crate::capture::PropertyValue;

/// The properties or the annotations of an event: each key once, in no promised order. Keys are compared exactly.
#[derive(Clone, Copy)]
pub struct EventProperties<'b> {
    event: EventHubsEvent<'b>,
    which: Which,
}

#[derive(Clone, Copy)]
enum Which {
    Properties,
    Annotations,
}

impl<'b> EventProperties<'b> {
    pub(super) fn of(event: EventHubsEvent<'b>) -> Self {
        Self {
            event,
            which: Which::Properties,
        }
    }

    pub(super) fn annotations_of(event: EventHubsEvent<'b>) -> Self {
        Self {
            event,
            which: Which::Annotations,
        }
    }

    /// The value of a key, if it is there. It looks at one entry after the other, since most events have few.
    #[must_use]
    pub fn get(&self, key: &str) -> Option<PropertyValue<'b>> {
        self.iter()
            .find_map(|(name, value)| (name == key).then_some(value))
    }

    /// The keys with their values.
    pub fn iter(&self) -> impl Iterator<Item = (&'b str, PropertyValue<'b>)> + use<'b> {
        let event = self.event;
        // One of the two lists is empty, so that both sorts have one type.
        let (properties, system) = match self.which {
            Which::Properties => (event.properties, [].as_slice()),
            Which::Annotations => ([].as_slice(), event.system),
        };
        let properties = properties
            .iter()
            .filter_map(move |index| event.stored.property(*index));
        let annotations = system
            .iter()
            .filter(|row| matches!(row.meaning, Meaning::Annotation))
            .filter_map(move |row| event.stored.system_property(row.index))
            .map(|(key, value)| (key, text::replaced(value)));
        properties.chain(annotations)
    }

    /// How many there are.
    #[must_use]
    pub fn len(&self) -> usize {
        self.iter().count()
    }

    /// Whether there are none.
    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.iter().next().is_none()
    }
}

/// How many there are, and no key or value: those are the event's contents.
impl fmt::Debug for EventProperties<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EventProperties")
            .field("len", &self.len())
            .finish_non_exhaustive()
    }
}
