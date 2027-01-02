//! The start at a time. It goes over the files from the first one on: enqueued times can go backwards, so no later file rules out an earlier one.

use crate::event::error::EventFault;
#[cfg(feature = "storage")]
use crate::event::position::EventPosition;
use crate::event::position::enqueued_time;
use crate::partition::by_steps::{Search, Wants, behind};
use crate::partition::files_error::FilesError;
#[cfg(feature = "storage")]
use crate::partition::search::LastInTheFiles;
use crate::partition::search::Place;

pub(in crate::partition) struct AtTime {
    unix_milliseconds: i64,
    files: usize,
    /// The file that is open, or was the last one.
    at: usize,
    /// The number of the event before, in this file.
    last: Option<i64>,
    /// The last event that it has passed over, in the order of the files.
    #[cfg(feature = "storage")]
    pub(in crate::partition) passed: Option<LastInTheFiles>,
    /// Of those, the one with the greatest number.
    #[cfg(feature = "storage")]
    pub(in crate::partition) greatest: Option<EventPosition>,
}

impl AtTime {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(
        unix_milliseconds: i64,
        files: usize,
    ) -> (Self, Wants<bool>) {
        let search = Self {
            unix_milliseconds,
            files,
            at: 0,
            last: None,
            #[cfg(feature = "storage")]
            passed: None,
            #[cfg(feature = "storage")]
            greatest: None,
        };
        let wants = if files == 0 {
            Wants::Nothing(false)
        } else {
            Wants::File(0)
        };
        (search, wants)
    }

    /// In each file, the numbers have to rise. So of the events that the search passes over in a block, the last one has the greatest number. `due` is the place of the first one
    /// that it doesn't pass over.
    #[cfg(feature = "storage")]
    fn passes(&mut self, place: &Place<'_>, due: Option<usize>) -> Result<(), FilesError> {
        let mut events = place.stored().events();
        let passed = match due {
            Some(due) => due.checked_sub(1).and_then(|last| events.nth(last)),
            None => events.last(),
        };
        let Some(event) = passed else {
            return Ok(());
        };
        LastInTheFiles::replaces(&mut self.passed, event)?;
        // Of two under one number, the first one stays.
        let number = event.sequence_number();
        if (self.greatest).is_none_or(|greatest| number > greatest.sequence_number) {
            self.greatest = self.passed.as_ref().and_then(LastInTheFiles::position);
        }
        Ok(())
    }
}

impl Search for AtTime {
    /// Whether an event of that time or later is there. The place is at the first one then.
    type Found = bool;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<bool>, FilesError> {
        let from = self.unix_milliseconds;
        let due = place.first_due(&mut self.last, &|event| {
            let time = enqueued_time(event).ok_or(EventFault::EnqueuedTimeUnusable)?;
            Ok(time.unix_milliseconds() >= from)
        })?;
        #[cfg(feature = "storage")]
        self.passes(place, due)?;
        Ok(due.map_or(Wants::Block, |due| {
            place.go_to_event(due);
            Wants::Nothing(true)
        }))
    }

    fn file_is_over(&mut self) -> Wants<bool> {
        self.last = None;
        behind(&mut self.at, self.files).unwrap_or(Wants::Nothing(false))
    }

    fn has_failed(&mut self, error: FilesError) -> Result<Wants<bool>, FilesError> {
        Err(error)
    }
}
