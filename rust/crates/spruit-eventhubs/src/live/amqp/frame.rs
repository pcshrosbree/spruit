//! Cuts the bytes of a connection into frames (part 2, section 2.3).

/// The eight bytes with which each side begins the login.
pub(crate) const SASL_HEADER: [u8; 8] = *b"AMQP\x03\x01\x00\x00";
/// The eight bytes with which each side begins AMQP itself, behind the login.
pub(crate) const AMQP_HEADER: [u8; 8] = *b"AMQP\x00\x01\x00\x00";

/// The size, the place of the contents, the kind and the channel.
pub(super) const HEADER_LENGTH: usize = 8;
/// The place of the contents is counted in words of so many bytes.
const WORD: usize = 4;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum FrameKind {
    Amqp,
    Sasl,
}

impl FrameKind {
    pub(super) fn code(self) -> u8 {
        match self {
            Self::Amqp => 0,
            Self::Sasl => 1,
        }
    }
}

/// A whole frame. It has no `Debug`: anything can stand in it.
#[derive(Clone, Copy)]
pub(crate) struct Frame<'b> {
    pub(crate) kind: FrameKind,
    /// Without a meaning during the login.
    pub(crate) channel: u16,
    /// A command, and behind a `transfer` a piece of a message. Without any, the frame is a sign of life.
    pub(crate) contents: &'b [u8],
}

/// What is wrong with a frame. No later one can be found behind it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum FrameFault {
    #[error("a frame says that it is shorter than its own beginning")]
    TooShort,
    #[error("a frame is larger than Spruit allows")]
    TooLarge,
    #[error("the contents of a frame begin outside of it")]
    WrongPlace,
    #[error("a frame is of an unknown kind")]
    UnknownKind,
}

/// The first frame of `bytes`, and how long it is. `None` if it hasn't come whole. Its size is held against `most` as soon as it is there,
/// so nobody waits for the rest of a frame that is too large.
pub(crate) fn first_frame(
    bytes: &[u8],
    most: usize,
) -> Result<Option<(Frame<'_>, usize)>, FrameFault> {
    let Some((size, _)) = bytes.split_first_chunk() else {
        return Ok(None);
    };
    let size = usize::try_from(u32::from_be_bytes(*size)).unwrap_or(usize::MAX);
    if size > most {
        return Err(FrameFault::TooLarge);
    }
    let Some(frame) = bytes.get(..size) else {
        return Ok(None);
    };
    let Some(([_, _, _, _, place, kind, channel @ ..], _)) =
        frame.split_first_chunk::<HEADER_LENGTH>()
    else {
        return Err(FrameFault::TooShort);
    };
    let place = usize::from(*place).saturating_mul(WORD);
    let contents = frame
        .get(place..)
        .filter(|_| place >= HEADER_LENGTH)
        .ok_or(FrameFault::WrongPlace)?;
    let kind = [FrameKind::Amqp, FrameKind::Sasl]
        .into_iter()
        .find(|known| known.code() == *kind)
        .ok_or(FrameFault::UnknownKind)?;
    let frame = Frame {
        kind,
        channel: u16::from_be_bytes(*channel),
        contents,
    };
    Ok(Some((frame, size)))
}
