//! A frame of ours on its way to the hub.

use zeroize::Zeroizing;

use super::Fault;
use crate::live::amqp::frame::FrameKind;
use crate::live::amqp::write::{self, NotWritten, Values};
use crate::live::hub::EndingKind;

/// The bytes of one frame, in one piece of memory that never grows. One frame has a token in it, so each is overwritten as it is dropped. For
/// the same reason it has no `Debug`.
pub(crate) struct Written(Zeroizing<Vec<u8>>);

impl Written {
    pub(in crate::live) fn plain(bytes: &[u8]) -> Self {
        Self(Zeroizing::new(bytes.to_vec()))
    }

    /// A frame of `most` bytes at most.
    pub(super) fn frame(
        kind: FrameKind,
        channel: u16,
        most: usize,
        contents: impl Fn(&mut Values),
    ) -> Result<Self, Fault> {
        match write::frame(kind, channel, most, contents) {
            Ok(bytes) => Ok(Self(Zeroizing::new(bytes))),
            // The hub allows less than an answer needs. No byte has gone out.
            Err(NotWritten::TooLarge) => Err(Fault::BROKEN_ANSWER),
            Err(NotWritten::OutOfMemory) => Err(Fault::of(EndingKind::OutOfMemory)),
        }
    }

    pub(crate) fn bytes(&self) -> &[u8] {
        &self.0
    }
}
