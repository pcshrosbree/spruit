//! Reads the files of a list one after the other, each fetched in its turn and part by part: all of them from the earliest event, or those that have come since behind the last event.
//!
//! The rules are those of any step from one file to the next (`steps.rs`). What is different: each file belongs to the read, is fetched only once the one
//! before it is over, and goes when it is over itself. So a read never has more than one of them, however many there are, and of that one no more than a block and a part.

use std::ops::Range;

use super::begun::Begun;
use super::files_error::FilesError;
use super::listed_file::Unavailable;
use super::new_files::FileInTheList;
use super::sought::Sought;
use super::walk::{Next, Walk};
use super::which_error::Rank;
use super::{Gap, Item};
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::names::partition_names::FileOrder;

/// The event behind which the files are read.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Behind {
    pub(crate) event: EventPosition,
    /// In milliseconds since 1970. `None` if the read knows none.
    pub(crate) merge_time: Option<i64>,
    /// Whether the program has had it from this read. If not, it is a checkpoint's.
    pub(crate) has_come_out: bool,
}

/// What is to be done now.
#[derive(Debug)]
pub(crate) enum ListedStep<F> {
    /// Say with [`ListedRead::opens`] how long this file is, or with [`ListedRead::cannot_be_had`] why it can't be read.
    Open(FileInTheList<F>),
    /// Fetch these bytes of this file, and hand them to [`ListedRead::takes`]. If there are fewer, [`ListedRead::cannot_be_had`] hears why, but only once this asks for the
    /// rest.
    Fetch(FileInTheList<F>, Range<usize>),
    /// Hand this to the program.
    Give(Item),
    /// The read ends with this.
    Fail(FilesError),
    /// There is no further file.
    End,
}

/// Which files of the list are read.
enum Places {
    All,
    These(Vec<usize>),
}

impl Places {
    /// The place of the file that is read as this one. The walk asks only for as many as there are.
    fn get(&self, which: usize) -> Option<usize> {
        match self {
            Self::All => Some(which),
            Self::These(places) => places.get(which).copied(),
        }
    }
}

/// Goes over files of a list, in their order. After an error it is at its end.
pub(crate) struct ListedRead {
    files: Places,
    /// Which of them was opened last.
    open: usize,
    walk: Walk<'static>,
    limits: Limits,
}

impl ListedRead {
    /// Over all files of a list with so many. It starts at the first event.
    pub(crate) fn from_the_earliest(count: usize, limits: Limits) -> Self {
        Self {
            walk: Walk::from_the_earliest(count),
            files: Places::All,
            open: 0,
            limits,
        }
    }

    /// Over all files of a list, behind a search for the start.
    pub(super) fn begun(sought: &Sought, begun: Begun<'static>, limits: Limits) -> Self {
        Self {
            walk: Walk::begun(sought, begun),
            files: Places::All,
            open: sought.next.saturating_sub(1),
            limits,
        }
    }

    /// Over the files at these places of a list. It goes on behind this event.
    pub(crate) fn behind(behind: Behind, files: Vec<usize>, limits: Limits) -> Self {
        Self {
            walk: Walk::behind(behind, files.len()),
            files: Places::These(files),
            open: 0,
            limits,
        }
    }

    /// The next step. The program has had what was given before, or it wouldn't ask for more. `list` is the one that the files came with, and no other one comes before
    /// this read has ended. `name_of` is for an error.
    pub(crate) fn next<F: Clone>(
        &mut self,
        list: &[FileInTheList<F>],
        name_of: impl Fn(&FileOrder) -> String,
    ) -> ListedStep<F> {
        self.walk.is_asked();
        loop {
            let files = &self.files;
            let listed = |file: usize| files.get(file).and_then(|place| list.get(place));
            let name = |file: usize| {
                listed(file)
                    .map_or_else(String::new, |file| name_of(&file.order))
                    .into()
            };
            match self.walk.next(name) {
                Next::Open(file) => {
                    self.open = file;
                    let Some(file) = listed(file) else {
                        debug_assert!(false, "the walk knows how many there are");
                        return ListedStep::End;
                    };
                    // clone: the list stays, to be compared with the next one.
                    return ListedStep::Open(file.clone());
                }
                Next::Block => {
                    let Some(part) = self.walk.reads_as_far_as_it_goes() else {
                        continue;
                    };
                    let Some(file) = listed(self.open) else {
                        debug_assert!(false, "the file has been opened");
                        return ListedStep::End;
                    };
                    // clone: as above, and once for a request.
                    return ListedStep::Fetch(file.clone(), part);
                }
                Next::Give(item) => return ListedStep::Give(item),
                Next::Fail(error) => return ListedStep::Fail(error),
                Next::End => return ListedStep::End,
            }
        }
    }

    /// The file is so long, and one request asks for so many bytes of it at most.
    pub(crate) fn opens(&mut self, length: usize, part: usize) {
        self.walk.opened_in_parts(length, part, self.limits);
    }

    /// The bytes that were asked for, or the first of them.
    pub(crate) fn takes(&mut self, bytes: &[u8]) {
        self.walk.takes(bytes);
    }

    /// The file can't be read, or no further bytes of it can be had.
    pub(crate) fn cannot_be_had(&mut self, why: Unavailable) {
        self.walk.file_fails(FilesError::unavailable(why));
    }

    /// A request for the file has failed. `true` if the read had failed before, and only looked for the place where a new one can start. Then its own error
    /// stands, and comes next.
    pub(crate) fn has_only_searched(&mut self) -> bool {
        let has_failed = self.walk.has_failed();
        if has_failed {
            self.cannot_be_had(Unavailable::Gone);
        }
        has_failed
    }

    /// As [`Walk::take_the_unproven`].
    pub(crate) fn take_the_unproven(&mut self) -> Option<Gap> {
        self.walk.take_the_unproven()
    }

    /// As [`Walk::unusable_event`].
    pub(crate) fn unusable_event(&self) -> Option<(i64, Option<Timestamp>)> {
        self.walk.unusable_event()
    }

    /// As [`Walk::failed_as`].
    pub(crate) fn failed_as(&self) -> Option<Rank> {
        self.walk.failed_as()
    }

    /// As [`Walk::take_the_sign`].
    pub(crate) fn take_the_sign<F>(
        &mut self,
        list: &[FileInTheList<F>],
        name_of: impl Fn(&FileOrder) -> String,
    ) -> Option<FilesError> {
        let files = &self.files;
        self.walk.take_the_sign(|file| {
            let listed = files.get(file).and_then(|place| list.get(place));
            listed
                .map_or_else(String::new, |file| name_of(&file.order))
                .into()
        })
    }

    #[cfg(test)]
    pub(super) fn holds_a_file(&self) -> bool {
        self.walk.holds_something()
    }

    /// The file out of which the last item came, as its place in the list.
    pub(crate) fn file(&self) -> Option<usize> {
        self.files.get(self.open)
    }
}
