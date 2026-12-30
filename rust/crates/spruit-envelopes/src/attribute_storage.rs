//! Memory for the names of an event's further attributes, which only the program knows.

use crate::field;

/// What a caller keeps, and lends for each event, so that not every event with attributes takes memory from the heap.
///
/// Each use begins with an empty storage, so it doesn't matter which event had it before. It grows with the greatest event that it was
/// lent for, and keeps that size.
#[derive(Default)]
pub(crate) struct AttributeStorage {
    /// The names with their prefix, one behind the other.
    names: String,
    /// Places in the event's list of attributes.
    places: Vec<usize>,
}

impl AttributeStorage {
    /// The lowest name that comes twice. Names are ordered by their bytes.
    ///
    /// It sorts the places of the names and not the names themselves: those borrow from the event, and the storage outlives it.
    pub(crate) fn first_repeated<'e>(
        &mut self,
        attributes: &[(&'e str, &'e str)],
    ) -> Option<&'e str> {
        let name_at = |place: &usize| attributes.get(*place).map(|(name, _)| *name);
        self.places.clear();
        self.places.extend(0..attributes.len());
        self.places.sort_unstable_by_key(name_at);
        let mut neighbours = self.places.array_windows();
        neighbours
            .find_map(|[place, next]| name_at(place).filter(|name| name_at(next) == Some(name)))
    }

    /// All names with the prefix that a writer uses, one behind the other in the order of the attributes.
    pub(crate) fn names_with_prefix(&mut self, attributes: &[(&str, &str)]) -> &str {
        self.names.clear();
        for (name, _) in attributes {
            self.names.push_str(field::WRITTEN_PREFIX);
            self.names.push_str(name);
        }
        &self.names
    }

    /// How much the two parts can hold before they grow.
    #[cfg(test)]
    pub(crate) fn capacities(&self) -> (usize, usize) {
        (self.names.capacity(), self.places.capacity())
    }
}

#[cfg(test)]
mod tests;
