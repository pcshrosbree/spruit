//! Reads files that have come since the read began, behind the last event that it had.
//!
//! The rules are those of any step from one file to the next (`steps.rs`). What is different: each file belongs to the read, is fetched only once the one
//! before it is over, and goes when it is over itself. So a read that goes on for days never has more than one of them.

use super::Item;
use super::files_error::FilesError;
use super::listed_file::Unavailable;
use super::new_files::FileInTheList;
use super::walk::{Next, Walk};
use crate::capture::limits::Limits;
use crate::capture_file::CaptureFile;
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
pub(crate) enum LaterStep<F> {
    /// Fetch this file, whole, and say with [`LaterRead::fetched`] what came of it. That is asked for once.
    Fetch(FileInTheList<F>),
    /// Hand this to the program.
    Give(Item),
    /// The read ends with this.
    Fail(FilesError),
    /// There is no further file.
    End,
}

/// Goes over new files, in their order. After an error it is at its end.
pub(crate) struct LaterRead {
    /// Their places in the list that they came with.
    files: Vec<usize>,
    /// Which of them was opened last.
    open: usize,
    walk: Walk<'static>,
    limits: Limits,
}

impl LaterRead {
    pub(crate) fn new(files: Vec<usize>, behind: Behind, limits: Limits) -> Self {
        Self {
            walk: Walk::behind(behind, files.len()),
            files,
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
    ) -> LaterStep<F> {
        self.walk.is_asked();
        loop {
            let files = &self.files;
            let listed = |file: usize| files.get(file).and_then(|place| list.get(*place));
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
                        return LaterStep::End;
                    };
                    // clone: the list stays, to be compared with the next one.
                    return LaterStep::Fetch(file.clone());
                }
                Next::Block => self.walk.reads_block(),
                Next::Give(item) => return LaterStep::Give(item),
                Next::Fail(error) => return LaterStep::Fail(error),
                Next::End => return LaterStep::End,
            }
        }
    }

    /// All bytes of the file that was asked for, or why none can be had.
    pub(crate) fn fetched(&mut self, bytes: Result<Vec<u8>, Unavailable>) {
        self.walk.opened(match bytes {
            Ok(bytes) => CaptureFile::events_of(bytes, self.limits).map_err(FilesError::from),
            Err(why) => Err(FilesError::unavailable(why)),
        });
    }

    /// The file that was asked for can't be fetched. `true` if the read had failed before, and only looked for the place where a new one can start. Then its own error
    /// stands, and comes next.
    pub(crate) fn has_only_searched(&mut self) -> bool {
        let has_failed = self.walk.has_failed();
        if has_failed {
            self.fetched(Err(Unavailable::Gone));
        }
        has_failed
    }

    #[cfg(test)]
    pub(super) fn holds_a_file(&self) -> bool {
        self.walk.holds_something()
    }

    /// The file out of which the last item came, as its place in the list.
    pub(crate) fn file(&self) -> Option<usize> {
        self.files.get(self.open).copied()
    }
}
