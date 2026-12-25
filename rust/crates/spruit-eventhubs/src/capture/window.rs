//! The part of a file that has arrived, and how far the decoder has to see before it can take its next step.

use super::cursor::Cursor;
use super::error::DecodeError;

/// The bytes of a file that are there now. The decoder brings none itself: it says up to where it needs them, and whoever
/// drives it brings them and asks again (CAP-35).
///
/// All places are places in the file, and not in the bytes.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Window<'w> {
    bytes: &'w [u8],
    start: usize,
    file_length: usize,
}

/// Why a look at the next step ends before the step does.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Stop {
    /// The file's bytes up to this place are needed first. It is behind the window's end, and at most the file's.
    Needs(usize),
    /// The decoder can go on with what is there: it needs no more, or it will refuse what it sees.
    Enough,
}

impl<'w> Window<'w> {
    /// A file whose bytes are all there.
    pub(crate) fn whole(file: &'w [u8]) -> Self {
        Self {
            bytes: file,
            start: 0,
            file_length: file.len(),
        }
    }

    /// The bytes from `start` on of a file that is `file_length` long.
    #[cfg_attr(
        not(any(test, fuzzing)),
        expect(
            dead_code,
            reason = "for the read of a file on a local disk (docs/decisions/0080), which is not written yet"
        )
    )]
    pub(crate) fn part(bytes: &'w [u8], start: usize, file_length: usize) -> Self {
        Self {
            bytes,
            start,
            file_length,
        }
    }

    /// Where the bytes that are there end.
    pub(super) fn end(&self) -> usize {
        self.start.saturating_add(self.bytes.len())
    }

    pub(crate) fn file_length(&self) -> usize {
        self.file_length
    }

    /// The decoder's view of the bytes from `place` on.
    pub(super) fn cursor(&self, place: usize) -> Cursor<'w> {
        let behind = self.file_length.saturating_sub(self.end());
        Cursor::in_part(self.bytes, self.start, behind, place)
    }

    /// The bytes from `from` to `to`, if they are there.
    pub(super) fn get(&self, from: usize, to: usize) -> Option<&'w [u8]> {
        self.bytes
            .get(from.checked_sub(self.start)?..to.checked_sub(self.start)?)
    }

    /// The `length` bytes at `place`, in an input that ends at `end`. If it ends before them, the decoder has to see that
    /// end to refuse them. The place is not after the input's end.
    pub(super) fn bytes(&self, place: usize, length: usize, end: usize) -> Result<&'w [u8], Stop> {
        // Not the sum of place and length, which can be too large.
        let left = end.saturating_sub(place);
        let to = place.saturating_add(length.min(left));
        if to > self.end() {
            return Err(Stop::Needs(to));
        }
        if length > left {
            return Err(Stop::Enough);
        }
        self.get(place, to).ok_or(Stop::Enough)
    }

    /// The `long` at `place`, in an input that ends at `end`, and where it ends itself. It asks for one byte at a time, since
    /// only the byte says whether another one belongs to the number.
    pub(super) fn long(&self, place: usize, end: usize) -> Result<(i64, usize), Stop> {
        let there = self.end().min(end);
        if there < place {
            // The window ends before the number starts.
            return Err(Stop::Needs(place.saturating_add(1).min(end)));
        }
        let bytes = self.get(place, there).ok_or(Stop::Enough)?;
        let mut cursor = Cursor::new(bytes);
        match cursor.read_long("") {
            Ok(value) => Ok((value, place.saturating_add(cursor.pos()))),
            Err(DecodeError::Truncated { .. }) if there < end => {
                Err(Stop::Needs(there.saturating_add(1)))
            }
            Err(_) => Err(Stop::Enough),
        }
    }

    /// The length at `place`, in an input that ends at `end`, and where its number ends. The bytes that it counts end with
    /// the input at most.
    pub(super) fn length(&self, place: usize, end: usize) -> Result<(usize, usize), Stop> {
        let (value, after) = self.long(place, end)?;
        let length = usize::try_from(value).map_err(|_| Stop::Enough)?;
        if length > end.saturating_sub(after) {
            return Err(Stop::Enough);
        }
        Ok((length, after))
    }
}
