//! The start at a sequence number: from the last file back to one that begins early enough, and from there forward.

use crate::partition::by_steps::{Search, Wants, before, behind};
use crate::partition::files_error::FilesError;
#[cfg(feature = "storage")]
use crate::partition::search::LastInTheFiles;
use crate::partition::search::Place;

/// Whether an event with that number or a greater one is there. The place is at the first one then.
pub(in crate::partition) enum Due {
    Found {
        /// No file begins with that number or a lower one. So the start can be before the earliest event.
        is_before_all: bool,
    },
    NotYet,
}

pub(in crate::partition) struct AtNumber {
    number: i64,
    files: usize,
    /// The file that is open, or was the last one.
    at: usize,
    goes_back: bool,
    is_before_all: bool,
    /// The number of the event before, in this file.
    last: Option<i64>,
    /// The last event that it has passed over on the way forward.
    #[cfg(feature = "storage")]
    pub(in crate::partition) passed: Option<LastInTheFiles>,
}

impl AtNumber {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(number: i64, files: usize) -> (Self, Wants<Due>) {
        let mut search = Self {
            number,
            files,
            at: files,
            goes_back: true,
            is_before_all: false,
            last: None,
            #[cfg(feature = "storage")]
            passed: None,
        };
        let wants = search.goes_back();
        (search, wants)
    }

    fn goes_back(&mut self) -> Wants<Due> {
        before(&mut self.at).unwrap_or_else(|| {
            self.goes_back = false;
            self.is_before_all = true;
            if self.files == 0 {
                Wants::Nothing(Due::NotYet)
            } else {
                Wants::File(0)
            }
        })
    }
}

impl Search for AtNumber {
    type Found = Due;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<Due>, FilesError> {
        let number = self.number;
        if self.goes_back {
            let Some(first) = place.first() else {
                return Ok(Wants::Block);
            };
            if first.sequence_number() > number {
                if self.at > 0 {
                    return Ok(self.goes_back());
                }
                self.is_before_all = true;
            }
            self.goes_back = false;
        }
        let due = place.first_due(&mut self.last, &|event| {
            Ok(event.sequence_number() >= number)
        })?;
        #[cfg(feature = "storage")]
        if due.is_none()
            && let Some(event) = place.stored().events().last()
        {
            LastInTheFiles::replaces(&mut self.passed, event)?;
        }
        Ok(due.map_or(Wants::Block, |due| {
            place.go_to_event(due);
            Wants::Nothing(Due::Found {
                is_before_all: self.is_before_all,
            })
        }))
    }

    fn file_is_over(&mut self) -> Wants<Due> {
        if self.goes_back {
            return self.goes_back();
        }
        self.last = None;
        behind(&mut self.at, self.files).unwrap_or(Wants::Nothing(Due::NotYet))
    }

    /// On the way back, a fault doesn't count: if the file is needed, the search comes to it again.
    fn has_failed(&mut self, error: FilesError) -> Result<Wants<Due>, FilesError> {
        if !self.goes_back {
            return Err(error);
        }
        error.passed_over()?;
        Ok(self.goes_back())
    }
}
