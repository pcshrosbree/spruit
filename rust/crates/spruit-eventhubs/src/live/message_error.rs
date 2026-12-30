//! Why a message cannot be read.

/// What is wrong with a message, and where.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("the message cannot be read at byte {position}: {fault}")]
pub(crate) struct MessageError {
    pub(crate) fault: MessageFault,
    /// The place in the message of the value or the section that is wrong.
    pub(crate) position: usize,
}

/// What is wrong with it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
pub(crate) enum MessageFault {
    /// The bytes run out before the value does.
    #[error("the bytes end inside a value")]
    Truncated,
    /// There is no such type code.
    #[error("unknown type code")]
    UnknownType,
    /// The bytes of a string are no UTF-8, those of a symbol no ASCII, or a boolean is neither 0 nor 1.
    #[error("a value breaks a rule of its type")]
    InvalidValue,
    /// The count of a list or a map is missing, or cannot be true, or is odd in a map.
    #[error("the count of a list or a map is wrong")]
    InvalidCount,
    /// The count of a list or a map is used up, and its size is not.
    #[error("a list or a map is longer than its values")]
    BytesLeftOver,
    /// The standard gives this section another type.
    #[error("a section is of the wrong type")]
    WrongType,
    /// Where a section should begin, there is no descriptor of one.
    #[error("unknown section")]
    UnknownSection,
    /// The sections are repeated or shuffled in a way that the standard forbids.
    #[error("a section is in the wrong place")]
    SectionOutOfOrder,
    /// There are more application properties or annotations than the reader takes (EVENT-22). The bytes can be wrong as well.
    /// The position is that of the first key.
    #[error("more entries than the reader takes")]
    TooManyEntries,
    /// Not in a message, but in a command of the hub's.
    #[error("a field that has to be there is missing")]
    MissingField,
    /// Where a command should begin, there is none that a hub sends to a receiver.
    #[error("unknown command")]
    UnknownCommand,
}

impl MessageFault {
    pub(super) fn at(self, position: usize) -> MessageError {
        MessageError {
            fault: self,
            position,
        }
    }
}
