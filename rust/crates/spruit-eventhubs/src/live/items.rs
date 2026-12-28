//! The contents of a list or a map, one at a time.

use super::cursor::Cursor;
use super::message_error::{MessageError, MessageFault};
use super::value::{Compound, Value};

/// Hands out what is there, in place and unmerged, so repeated keys stay visible.
#[derive(Debug)]
pub(super) struct Items<'m> {
    cursor: Cursor<'m>,
    left: u32,
}

impl<'m> Items<'m> {
    pub(super) fn new(compound: Compound<'m>) -> Self {
        Self {
            cursor: Cursor::new(compound.bytes, compound.position),
            left: compound.count,
        }
    }

    /// Those of a message that has none.
    pub(super) fn none() -> Self {
        Self {
            cursor: Cursor::new(&[], 0),
            left: 0,
        }
    }

    /// The next value, `None` once as many have come as the count says. Then no byte may be left.
    pub(super) fn next(&mut self) -> Result<Option<Value<'m>>, MessageError> {
        if let Some(left) = self.left.checked_sub(1) {
            self.left = left;
            return self.cursor.read().map(Some);
        }
        if self.cursor.at_end() {
            Ok(None)
        } else {
            Err(MessageFault::BytesLeftOver.at(self.cursor.position()))
        }
    }

    /// The next key of a map with its value, or `None` after the last one.
    pub(super) fn next_entry(&mut self) -> Result<Option<(Value<'m>, Value<'m>)>, MessageError> {
        let Some(key) = self.next()? else {
            return Ok(None);
        };
        Ok(self.next()?.map(|value| (key, value)))
    }
}
