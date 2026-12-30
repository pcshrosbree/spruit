//! Puts a message together that comes in several frames (part 2, section 2.6.14). A link sends one at a time.

use super::Fault;
use super::session::Session;
use crate::live::amqp::read::Transfer;
use crate::live::hub::EndingKind;

/// The only format of a message that has sections as the standard knows them.
const MESSAGE_FORMAT: u32 = 0;

/// The messages of one link of the hub's.
pub(super) struct Pieces {
    /// So many bytes one may have.
    most: usize,
    /// What it is if one has more.
    too_large: EndingKind,
    under_way: Option<Begun>,
}

/// A message of which more is to come. It has no `Debug`: it has the program's data.
struct Begun {
    number: u32,
    tag: Vec<u8>,
    is_settled: bool,
    bytes: Vec<u8>,
}

/// A message that has come whole.
pub(super) struct Whole {
    pub(super) number: u32,
    /// The hub waits for no word on it.
    pub(super) is_settled: bool,
    pub(super) bytes: Vec<u8>,
}

impl Pieces {
    pub(super) fn new(most: usize, too_large: EndingKind) -> Self {
        Self {
            most,
            too_large,
            under_way: None,
        }
    }

    /// Whether the next piece is the first one of a message. That one needs credit.
    pub(super) fn is_empty(&self) -> bool {
        self.under_way.is_none()
    }

    /// The next piece has come. The session has counted its frame. The message, if this was the last one.
    pub(super) fn takes(
        &mut self,
        piece: &Transfer<'_>,
        session: &mut Session,
    ) -> Result<Option<Whole>, Fault> {
        // Nothing is begun on one link and goes on here, and no message is asked for twice.
        if piece.resume || piece.is_aborted {
            return Err(Fault::BROKEN_ANSWER);
        }
        let mut message = match self.under_way.take() {
            Some(begun) => begun.goes_on(piece)?,
            None => Begun::with(piece, session)?,
        };
        let length = message.bytes.len().checked_add(piece.payload.len());
        if length.is_none_or(|length| length > self.most) {
            return Err(Fault::of(self.too_large));
        }
        (message.bytes)
            .try_reserve(piece.payload.len())
            .map_err(|_| Fault::of(EndingKind::OutOfMemory))?;
        message.bytes.extend_from_slice(piece.payload);
        if piece.more {
            self.under_way = Some(message);
            return Ok(None);
        }
        Ok(Some(Whole {
            number: message.number,
            is_settled: message.is_settled,
            bytes: message.bytes,
        }))
    }
}

impl Begun {
    /// The first piece says all that a message has to say of itself.
    fn with(piece: &Transfer<'_>, session: &mut Session) -> Result<Self, Fault> {
        let (Some(number), Some(tag), Some(MESSAGE_FORMAT)) =
            (piece.delivery_id, piece.delivery_tag, piece.message_format)
        else {
            return Err(Fault::BROKEN_ANSWER);
        };
        session.begins_a_delivery(number)?;
        Ok(Self {
            number,
            tag: tag.to_vec(),
            is_settled: piece.settled.unwrap_or_default(),
            bytes: Vec::new(),
        })
    }

    /// A later piece says the same again, or nothing.
    fn goes_on(mut self, piece: &Transfer<'_>) -> Result<Self, Fault> {
        let is_another = piece
            .delivery_id
            .is_some_and(|number| number != self.number)
            || piece.delivery_tag.is_some_and(|tag| tag != self.tag)
            || (piece.message_format).is_some_and(|format| format != MESSAGE_FORMAT);
        if is_another {
            return Err(Fault::BROKEN_ANSWER);
        }
        self.is_settled |= piece.settled.unwrap_or_default();
        Ok(self)
    }
}
