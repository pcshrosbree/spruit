//! The `source` of the events that were added, which a closing event needs (COUNT-10).

use std::mem;

/// Three texts that change places, so that no event takes memory from the heap once they have grown.
#[derive(Default)]
pub(crate) struct Sources {
    /// That of the last event in the last batch for which the send function was called.
    sent: String,
    /// That of the last event that was added. If the batch has none yet, it is left over from another batch and counts for nothing.
    added: String,
    /// A copy that is made before anybody knows whether the event will be in the batch.
    next: String,
}

/// Whether [`Sources::prepare`] had to make a copy.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum Prepared {
    Copy,
    SameAsBefore,
}

impl Sources {
    /// Makes everything that needs memory, before the program's add function is called.
    pub(crate) fn prepare(&mut self, source: &str) -> Prepared {
        if self.added == source {
            return Prepared::SameAsBefore;
        }
        self.next.clear();
        // clone: the closing event needs the text when the event is gone. The memory is used again.
        self.next.push_str(source);
        Prepared::Copy
    }

    /// The event for which this was prepared is in the batch. This can't fail.
    pub(crate) fn note_added(&mut self, prepared: Prepared) {
        if prepared == Prepared::Copy {
            mem::swap(&mut self.added, &mut self.next);
        }
    }

    /// The send function is about to be called for a batch that has an event.
    pub(crate) fn note_called(&mut self) {
        mem::swap(&mut self.sent, &mut self.added);
    }

    pub(crate) fn sent(&self) -> &str {
        &self.sent
    }

    /// How much the three can hold before they grow.
    #[cfg(test)]
    pub(crate) fn capacity(&self) -> usize {
        [&self.sent, &self.added, &self.next]
            .map(String::capacity)
            .iter()
            .sum()
    }
}
