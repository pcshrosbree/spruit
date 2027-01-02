//! The event with exactly this offset, from the first file on. Nothing else of the events before it counts, and a file that can't be read doesn't end the search.

use std::borrow::Cow;

use crate::ReadError;
use crate::capture::batch::push_row;
use crate::partition::by_steps::{Search, Wants, behind};
use crate::partition::files_error::{FilesError, MOST_UNREAD_FILES, safe_names};
use crate::partition::search::Place;

pub(in crate::partition) struct AtOffset {
    offset: String,
    /// If one is given, only an event that has both counts.
    number: Option<i64>,
    files: usize,
    /// The file that is open, or was the last one.
    at: usize,
    /// The places in the list of the first files that can't be read. They cost little, since most searches find the event.
    unread: Vec<usize>,
    /// How many there are of them in all.
    count: usize,
    /// Of the first event with this offset and another number. It counts also if a later block of its file is damaged.
    other_number: Option<i64>,
}

impl AtOffset {
    /// For a list of so many files.
    pub(in crate::partition) fn begins(
        offset: String,
        number: Option<i64>,
        files: usize,
    ) -> (Self, Wants<bool>) {
        let search = Self {
            offset,
            number,
            files,
            at: 0,
            unread: Vec::new(),
            count: 0,
            other_number: None,
        };
        let wants = if files == 0 {
            Wants::Nothing(false)
        } else {
            Wants::File(0)
        };
        (search, wants)
    }

    pub(in crate::partition) fn into_offset(self) -> String {
        self.offset
    }

    /// The error if no file has it. `name` gives the name of a file by its place in the list.
    pub(in crate::partition) fn not_found<'n>(
        self,
        name: impl Fn(usize) -> Option<Cow<'n, str>>,
    ) -> Result<FilesError, ReadError> {
        Ok(FilesError::OffsetNotFound {
            unread: safe_names(self.unread.into_iter().filter_map(name))?,
            count: self.count,
            other_number: self.other_number,
        })
    }
}

impl Search for AtOffset {
    /// Whether the event is there. The place is at it then.
    type Found = bool;

    fn has_read(&mut self, place: &mut Place<'_>) -> Result<Wants<bool>, FilesError> {
        let found = place.stored().events().position(|event| {
            if event.offset() != self.offset {
                return false;
            }
            let found = event.sequence_number();
            let has_both = self.number.is_none_or(|number| number == found);
            if !has_both {
                self.other_number.get_or_insert(found);
            }
            has_both
        });
        Ok(found.map_or(Wants::Block, |event| {
            place.go_to_event(event);
            place.needs_its_event();
            Wants::Nothing(true)
        }))
    }

    fn file_is_over(&mut self) -> Wants<bool> {
        behind(&mut self.at, self.files).unwrap_or(Wants::Nothing(false))
    }

    fn has_failed(&mut self, error: FilesError) -> Result<Wants<bool>, FilesError> {
        error.passed_over()?;
        self.count = self.count.saturating_add(1);
        if self.unread.len() < MOST_UNREAD_FILES {
            push_row(&mut self.unread, self.at).map_err(|_| ReadError::OutOfMemory)?;
        }
        Ok(self.file_is_over())
    }
}
