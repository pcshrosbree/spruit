//! A read of files from storage as an iterator, for the tests that play the same files from memory. Each answer is there at once.

use std::future::Future;
use std::pin::pin;
use std::task::{Context, Poll, Waker};

use tokio::runtime::Runtime;

use super::shelf::Shelf;
use super::{Files, ReadOfFiles};
use crate::capture::limits::Limits;
use crate::partition::Item;
use crate::partition::fetched_files::{FilesNext, NoMoreFiles};
use crate::partition::file_source::FileList;
use crate::partition::files_error::FilesError;
use crate::partition::search::Start;
use crate::partition::stored_files::{FirstStep, StoredFiles};

/// How many bytes one request asks for at most: fewer than a block has, some blocks, or the whole file.
pub(super) const PARTS: [usize; 3] = [50, 700, usize::MAX];

pub(super) struct StoredRead {
    read: StoredFiles,
    shelf: Shelf,
    list: FileList,
}

impl StoredRead {
    /// Over these files, in parts of so many bytes.
    pub(super) fn new(files: &Files, part: usize, start: Start, limits: Limits) -> Self {
        let shelf = Shelf::with(&files.listed());
        shelf.gives_parts_of(part);
        let list = shelf.list();
        Self {
            read: StoredFiles::alone(list.len(), start, limits, &shelf),
            shelf,
            list,
        }
    }

    fn waits(&mut self) {
        let there = pin!(self.read.are_there()).poll(&mut Context::from_waker(Waker::noop()));
        assert_eq!(there, Poll::Ready(()));
    }

    pub(super) fn has_no_memory_for_the_first_checkpoint(&mut self) {
        self.read.has_no_memory_for_the_first_checkpoint();
    }
}

fn of_the_files(error: NoMoreFiles) -> FilesError {
    match error {
        NoMoreFiles::File(error) => error,
        NoMoreFiles::Request(_) => panic!("no request fails"),
    }
}

/// With requests that can fail. Its time is the one of this runtime, which stands still.
pub(super) struct FailingRead<'r>(pub(super) StoredRead, pub(super) &'r Runtime);

impl FailingRead<'_> {
    pub(super) fn shelf(&self) -> &Shelf {
        &self.0.shelf
    }
}

impl Iterator for FailingRead<'_> {
    type Item = Result<Item, NoMoreFiles>;

    fn next(&mut self) -> Option<Self::Item> {
        let StoredRead { read, shelf, list } = &mut self.0;
        self.1.block_on(async {
            loop {
                match read.next(shelf, list) {
                    FilesNext::AfterAPart => read.are_there().await,
                    FilesNext::Give(item) => return Some(Ok(item)),
                    FilesNext::Fail(error) => return Some(Err(error)),
                    FilesNext::End => return None,
                }
            }
        })
    }
}

impl Iterator for StoredRead {
    type Item = Result<Item, FilesError>;

    fn next(&mut self) -> Option<Self::Item> {
        loop {
            match self.read.next(&self.shelf, &self.list) {
                FilesNext::AfterAPart => self.waits(),
                FilesNext::Give(item) => return Some(Ok(item)),
                FilesNext::Fail(error) => return Some(Err(of_the_files(error))),
                FilesNext::End => return None,
            }
        }
    }
}

impl ReadOfFiles for StoredRead {
    fn finds_the_first_checkpoint(&mut self) -> Result<Option<Start>, FilesError> {
        loop {
            match self
                .read
                .finds_the_first_checkpoint(&self.shelf, &self.list)
            {
                FirstStep::AfterAPart => self.waits(),
                FirstStep::Done => return Ok(self.first_checkpoint()),
                FirstStep::Fail(error) => return Err(of_the_files(error)),
            }
        }
    }

    fn first_checkpoint(&self) -> Option<Start> {
        self.read.first_checkpoint().cloned()
    }
}
