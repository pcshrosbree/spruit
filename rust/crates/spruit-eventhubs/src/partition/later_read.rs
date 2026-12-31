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
    Fetch(F),
    /// Hand this to the program.
    Give(Item),
    /// The read ends with this.
    Fail(FilesError),
    /// There is no further file.
    End,
}

/// Goes over new files, in their order. After an error it is at its end.
pub(crate) struct LaterRead<F> {
    files: Vec<LaterFile<F>>,
    /// The place of the file that was opened last.
    open: usize,
    walk: Walk<'static>,
    limits: Limits,
}

struct LaterFile<F> {
    name: String,
    order: FileOrder,
    /// `None` once it was asked for.
    fetch: Option<F>,
}

impl<F> LaterRead<F> {
    pub(crate) fn new(files: Vec<FileInTheList<F>>, behind: Behind, limits: Limits) -> Self {
        let files: Vec<_> = files
            .into_iter()
            .map(|file| LaterFile {
                name: file.name,
                order: file.order,
                fetch: Some(file.file),
            })
            .collect();
        Self {
            walk: Walk::behind(behind, files.len()),
            files,
            open: 0,
            limits,
        }
    }

    /// The next step. The program has had what was given before, or it wouldn't ask for more.
    pub(crate) fn next(&mut self) -> LaterStep<F> {
        self.walk.is_asked();
        loop {
            let files = &mut self.files;
            let name = |file: usize| files.get(file).map_or("", |file| file.name.as_str());
            match self.walk.next(name) {
                Next::Open(file) => {
                    self.open = file;
                    let Some(fetch) = files.get_mut(file).and_then(|file| file.fetch.take()) else {
                        debug_assert!(false, "each file is asked for once");
                        return LaterStep::End;
                    };
                    return LaterStep::Fetch(fetch);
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

    /// The file out of which the last item came.
    pub(crate) fn file(&self) -> Option<&FileOrder> {
        self.files.get(self.open).map(|file| &file.order)
    }
}
