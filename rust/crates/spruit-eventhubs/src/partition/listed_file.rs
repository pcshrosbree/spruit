//! A file as the listing of a partition gives it.

#[cfg(feature = "storage")]
use crate::storage::answer_head::AnswerHead;

/// One file of a partition, with what the reader gets when it asks for its bytes.
#[derive(Clone, Copy)]
pub(crate) struct ListedFile<'f> {
    /// The blob's name, as the list has it. The reader clears it of secrets before an error gets it.
    pub(crate) name: &'f str,
    pub(crate) content: Content<'f>,
}

#[derive(Clone, Copy)]
pub(crate) enum Content<'f> {
    /// All of the file's bytes.
    Bytes(&'f [u8]),
    /// None of them can be had.
    Unavailable(Unavailable),
}

/// What an error says of the answer with which storage has refused a file. `None` if there was none.
#[cfg(feature = "storage")]
pub(crate) type Answered = Option<AnswerHead>;
/// Without storage, nothing answers.
#[cfg(not(feature = "storage"))]
pub(crate) type Answered = Option<std::convert::Infallible>;

/// Why none of a file's bytes can be had (ITEM-22).
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[cfg_attr(
    not(feature = "storage"),
    allow(dead_code, reason = "some of these only storage can say")
)]
pub(crate) enum Unavailable {
    #[error("the file has changed since it was listed")]
    Changed,
    #[error("the file is no longer there")]
    Gone,
    #[error("the file is in the archive tier, and has to be restored before it can be read")]
    InArchiveTier,
    /// So nobody could tell the listed version from another one, and no byte is asked for (decision 0072, point 7).
    #[error("the list of files has no usable ETag for the file, so it can't be read")]
    WithoutEtag,
    /// No whole Capture file is (decision 0130, point 6).
    #[error("the file is empty, so it is no whole Capture file")]
    Empty,
    /// Somebody has to act (decision 0130, points 5 to 7).
    #[error("storage leaves open how long the listed version of the file is")]
    LengthNotKnown,
    /// Somebody has to act, and the same for each one below.
    #[error("storage has refused to give the file")]
    Refused(Answered),
    /// By decision 0127.
    #[error("storage has answered with something else than what was asked for")]
    NotWhatWasAskedFor(Answered),
    #[error("no address can mean the name of the file")]
    NoAddress,
    /// Only where an address has 32 bits.
    #[error("the file has {length} bytes, and this system can't count so many in memory")]
    TooLong { length: u64 },
}
