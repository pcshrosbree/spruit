//! Reads a file from memory as if it arrived in pieces. For the tests and the fuzz targets.

use super::batch::Batch;
use super::error::{BlockError, DecodeError};
use super::header::Header;
use super::header_needs::HeaderNeeds;
use super::limits::Limits;
use super::reader::BlockReader;
use super::window::Window;

/// A source that never fails. It brings what the decoder asks for, and a fixed number of bytes ahead of that. Or it brings
/// one byte at a time, whatever it is asked for, so that the decoder has to ask again within an item.
///
/// The decoder sees no byte that has not been brought, so a step that needs more than was asked for gives another result
/// than the whole file.
#[derive(Debug)]
pub(crate) struct Pieces<'f> {
    file: &'f [u8],
    /// The part that is there.
    start: usize,
    end: usize,
    /// How far it reads ahead. `None` if the file is there from the start, and then stays, as a file from memory does.
    ahead: Option<usize>,
    one_by_one: bool,
}

impl<'f> Pieces<'f> {
    /// A file that is there from the start.
    pub(crate) fn whole(file: &'f [u8]) -> Self {
        Self {
            file,
            start: 0,
            end: file.len(),
            ahead: None,
            one_by_one: false,
        }
    }

    /// A file of which nothing is there yet.
    pub(crate) fn arriving(file: &'f [u8], ahead: usize) -> Self {
        Self {
            file,
            start: 0,
            end: 0,
            ahead: Some(ahead),
            one_by_one: false,
        }
    }

    /// A file that arrives one byte at a time.
    pub(crate) fn one_by_one(file: &'f [u8]) -> Self {
        Self {
            one_by_one: true,
            ..Self::arriving(file, 0)
        }
    }

    /// Where the bytes end that have been brought.
    pub(crate) fn brought(&self) -> usize {
        self.end
    }

    fn window(&self) -> Window<'f> {
        let there = self.file.get(self.start..self.end);
        Window::part(
            there.expect("a part of the file"),
            self.start,
            self.file.len(),
        )
    }

    fn bring(&mut self, to: usize) {
        assert!(to > self.end, "asked for bytes that are there: {to}");
        assert!(to <= self.file.len(), "asked for more than the file: {to}");
        let ahead = self.ahead.expect("a file that is not there yet");
        self.end = if self.one_by_one {
            self.end.saturating_add(1)
        } else {
            to.saturating_add(ahead).min(self.file.len())
        };
    }

    pub(crate) fn read_header(&mut self, limits: &Limits) -> Result<Header<'f>, DecodeError> {
        let mut needs = HeaderNeeds::new(limits);
        while self.ahead.is_some()
            && let Some(to) = needs.next(self.window())
        {
            self.bring(to);
        }
        Header::read(self.window(), limits)
    }

    /// Reads the next block, and lets go of the bytes before it.
    pub(crate) fn read_block(
        &mut self,
        reader: &mut BlockReader,
        batch: &mut Batch,
    ) -> Result<bool, BlockError> {
        if self.ahead.is_some() {
            self.start = reader.blocks().offset();
        }
        while self.ahead.is_some()
            && let Some(to) = reader.blocks().needs(self.window())
        {
            self.bring(to);
        }
        reader.read_block(self.window(), batch)
    }
}
