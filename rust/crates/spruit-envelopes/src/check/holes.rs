//! The numbers of a run that haven't arrived.

use std::{fmt, mem};

use crate::span::Span;

/// How many holes a run keeps after each event (CHECK-6).
pub(super) const HOLES: usize = 16;

/// One more than a run keeps. An event brings at most one, and then the lowest goes before the next event.
const ROOM: usize = HOLES + 1;

/// What stands in a place without a hole. Nothing reads it.
const NO_HOLE: Span = Span { first: 0, last: 0 };

/// The holes from the lowest to the highest. At least one number that has arrived lies between two of them.
///
/// They stand in place and not in a list on the heap. So a run that is taken in where another was forgotten needs no memory of its own.
pub(super) struct Holes {
    spans: [Span; ROOM],
    count: usize,
}

impl Holes {
    pub(super) fn new() -> Self {
        Self {
            spans: [NO_HOLE; ROOM],
            count: 0,
        }
    }

    pub(super) fn as_slice(&self) -> &[Span] {
        self.spans.get(..self.count).unwrap_or_default()
    }

    /// Adds numbers above all holes. If they follow the highest hole without a gap, they become a part of it.
    pub(super) fn append(&mut self, span: Span) {
        if let Some(highest) = self.spans.get_mut(..self.count).and_then(<[_]>::last_mut)
            && highest.last.saturating_add(1) == span.first
        {
            highest.last = span.last;
        } else {
            self.put(self.count, span);
        }
    }

    /// Takes a number that has arrived out of its hole, and says whether it was in one.
    pub(super) fn fill(&mut self, number: i64) -> bool {
        let mut holes = self.spans.iter_mut().take(self.count).enumerate();
        let Some((index, hole)) = holes.find(|(_, hole)| hole.contains(number)) else {
            return false;
        };
        match hole.without(number) {
            (Some(below), Some(above)) => {
                *hole = below;
                self.put(index.saturating_add(1), above);
            }
            (Some(rest), None) | (None, Some(rest)) => *hole = rest,
            (None, None) => {
                self.remove(index);
            }
        }
        true
    }

    /// Takes the lowest hole away if there are more than the limit.
    pub(super) fn remove_lowest_above(&mut self, limit: usize) -> Option<Span> {
        if self.count > limit {
            self.remove(0)
        } else {
            None
        }
    }

    /// Puts a hole into its place, and moves those from there on up by one. There is always room, since the limit is kept after each event.
    fn put(&mut self, index: usize, span: Span) {
        let mut moved = span;
        if let Some(places) = self.spans.get_mut(index..=self.count) {
            for place in places {
                mem::swap(place, &mut moved);
            }
            self.count = self.count.saturating_add(1);
        }
    }

    /// Takes a hole out of its place, and moves those above it down by one.
    fn remove(&mut self, index: usize) -> Option<Span> {
        let mut moved = NO_HOLE;
        let places = self.spans.get_mut(index..self.count)?;
        for place in places.iter_mut().rev() {
            mem::swap(place, &mut moved);
        }
        self.count = self.count.saturating_sub(1);
        Some(moved)
    }
}

/// The holes alone, without the free places.
impl fmt::Debug for Holes {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_list().entries(self.as_slice()).finish()
    }
}
