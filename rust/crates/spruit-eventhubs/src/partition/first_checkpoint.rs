//! The checkpoint in front of the first event of a read (ITEM-19, decisions 0066 and 0197).
//!
//! It is a start: that of a later read, if the program stops before this one has given it an event. Most of it follows from the start of this read and from its first item. Only at the newest
//! event, and behind an offset, does a reader have to say what it has found.

use super::files_error::copied;
use super::resume::{Reference, Resume, Side};
use super::search::Start;
use crate::capture::batch::BatchError;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;

/// What the checkpoint still waits for.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Until {
    /// For the event at the end, at a start at the newest event.
    TheEndIsKnown,
    /// It is a start to make again. If the first item has an event, it becomes one *at* that event.
    TheFirstItem,
    /// For nothing. It stays.
    Settled,
    /// Somebody else has it, and nothing is noted here.
    KeptElsewhere,
}

/// See the module. It says nothing of how the next read treats files that can't be read, unless it is the start of this read.
#[derive(Debug)]
pub(crate) struct FirstCheckpoint {
    /// `None` if the event at the end isn't known, or the reader can't name it.
    start: Option<Start>,
    until: Until,
    /// A test sets it, since it cannot use up the memory.
    #[cfg(test)]
    pub(crate) lacks_memory: bool,
}

impl FirstCheckpoint {
    /// Of a read that has this start.
    pub(crate) fn of(start: Start) -> Self {
        let until = match start {
            Start::Newest => return Self::unknown(),
            // It names an event, and stays until the program has had one.
            Start::Resume(_) => Until::Settled,
            Start::Earliest
            | Start::AtNumber(_)
            | Start::AtTime(_)
            | Start::AtOffset { .. }
            | Start::AfterOffset { .. } => Until::TheFirstItem,
        };
        Self {
            start: Some(start),
            until,
            #[cfg(test)]
            lacks_memory: false,
        }
    }

    /// Of a read from the newest event, which nobody has named yet.
    fn unknown() -> Self {
        Self {
            start: None,
            until: Until::TheEndIsKnown,
            #[cfg(test)]
            lacks_memory: false,
        }
    }

    /// Whether the event at the end is still to be named.
    pub(crate) fn is_unknown(&self) -> bool {
        self.until == Until::TheEndIsKnown
    }

    /// The read begins right behind this event, which the program hasn't had.
    pub(crate) fn is_behind(&mut self, event: Reference) {
        *self = Self::of(Start::Resume(Resume {
            event,
            side: Side::After { merge_time: None },
            past_unreadable: false,
        }));
    }

    /// The same with a copy of this event, if the checkpoint is kept here.
    ///
    /// # Errors
    ///
    /// There is no memory for the copy.
    #[cfg(feature = "storage")]
    pub(crate) fn is_behind_a_copy_of(&mut self, event: &Reference) -> Result<(), BatchError> {
        if self.until != Until::KeptElsewhere {
            #[cfg(test)]
            if self.lacks_memory {
                return Err(BatchError::Allocation(1));
            }
            self.is_behind(Reference {
                position: event.position,
                offset: own(&event.offset)?,
            });
        }
        Ok(())
    }

    /// There is no event at the end, since there is none at all.
    pub(crate) fn is_at_the_earliest(&mut self) {
        *self = Self::of(Start::Earliest);
    }

    /// The reader can't name the event at the end.
    pub(crate) fn is_nowhere(&mut self) {
        self.until = Until::Settled;
    }

    /// Of a read whose items somebody else gives out, and keeps the checkpoint of.
    pub(crate) fn kept_elsewhere() -> Self {
        Self {
            start: None,
            until: Until::KeptElsewhere,
            #[cfg(test)]
            lacks_memory: false,
        }
    }

    /// For whoever has begun this read and gives its items out.
    #[cfg(feature = "storage")]
    pub(crate) fn take(&mut self) -> Self {
        std::mem::replace(self, Self::kept_elsewhere())
    }

    /// An item comes out: these events, or none of them if it is a gap item. It is to be told of each item, and only the first one counts.
    ///
    /// # Errors
    ///
    /// There is no memory for a copy of the offset.
    pub(crate) fn sees(&mut self, events: Option<&EventBatch>) -> Result<(), BatchError> {
        if self.until != Until::TheFirstItem {
            return Ok(());
        }
        if let Some(event) = events.and_then(|events| events.events().next()) {
            #[cfg(test)]
            if self.lacks_memory {
                return Err(BatchError::Allocation(1));
            }
            self.start = Some(Start::Resume(Resume {
                event: Reference {
                    position: EventPosition {
                        sequence_number: event.sequence_number(),
                        enqueued_time: event.enqueued_time(),
                    },
                    offset: own(event.offset())?,
                },
                side: Side::At,
                past_unreadable: false,
            }));
        }
        self.until = Until::Settled;
        Ok(())
    }

    /// As it is now. `None` if there is none, or none yet.
    pub(crate) fn start(&self) -> Option<&Start> {
        self.start.as_ref()
    }
}

fn own(offset: &str) -> Result<String, BatchError> {
    copied(offset).map_err(|_| BatchError::Allocation(offset.len()))
}
