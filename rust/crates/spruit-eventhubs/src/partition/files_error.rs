//! Why a read of a partition's files ends with an error.

use super::listed_file::Unavailable;
use super::resume::Reference;
use super::steps::FailureKind;
#[cfg(feature = "storage")]
use super::which_error::{Rank, Ranked};
use crate::capture::batch::push_row;
use crate::capture::error_name::ErrorName;
use crate::event::position::EventPosition;
use crate::{CaptureErrorKind, ReadError};

/// Why a read of a partition's files gives no more items.
#[derive(Debug, thiserror::Error)]
pub(crate) enum FilesError {
    /// A file cannot be read, or not to its end, or there is not enough memory.
    #[error(transparent)]
    Read(#[from] ReadError),
    #[error(transparent)]
    Unavailable(#[from] UnavailableFile),
    /// The search for an offset has ended without the event (ITEM-19).
    #[error("the offset at which the read is to start was not found{}; {count} of the files could not be read to their end{}", other_of(*.other_number), first_of(.unread))]
    OffsetNotFound {
        /// The first files that could not be read to their end, in their order, no more than [`MOST_UNREAD_FILES`]. The event can be in any
        /// of them. A place is empty if no name may be shown.
        unread: Vec<Option<ErrorName>>,
        /// How many there were in all.
        count: usize,
        /// The number of the first event that has the offset and not the number of the start. `None` if the read has met none
        /// (decision 0119).
        other_number: Option<i64>,
    },
    /// The files hold another event under the number of the checkpoint's event, or another history of the partition (ITEM-18, "A
    /// mismatch" and "Another history").
    #[error(transparent)]
    PositionMismatch(#[from] Box<Mismatch>),
}

/// Of so many files that could not be read, an error has the names (decision 0112). It counts all of them.
pub(super) const MOST_UNREAD_FILES: usize = 100;

fn other_of(number: Option<i64>) -> String {
    number.map_or_else(String::new, |number| {
        format!(" with its sequence number; an event with this offset has the number {number}")
    })
}

fn first_of(unread: &[Option<ErrorName>]) -> String {
    match unread.first() {
        Some(Some(name)) => format!("; the first is {name}"),
        Some(None) | None => String::new(),
    }
}

/// Two events that do not fit together. Under one number, they are two different events. If the one in the files has a lower number, it
/// is so much later that the files seem to hold another history (decision 0097). Of their contents, it has nothing. The words leave
/// the offsets out: one of them is any text that a file holds.
#[derive(Debug, thiserror::Error)]
#[error("{}", words_of(.expected.position, .found.position))]
pub(crate) struct Mismatch {
    /// The checkpoint's.
    pub(crate) expected: Reference,
    /// The one in the files.
    pub(crate) found: Reference,
}

fn words_of(expected: EventPosition, found: EventPosition) -> String {
    let [own, other] = [expected, found].map(|event| event.sequence_number);
    let [own_time, other_time] = [expected, found].map(|event| event.enqueued_time);
    if own == other {
        format!(
            "the files hold another event under the sequence number {own} than the checkpoint: it was enqueued at {other_time}, and the checkpoint's at {own_time}"
        )
    } else {
        format!(
            "the files seem to hold another history of the partition: event {other} was enqueued at {other_time}, and the checkpoint's event {own} at {own_time}, before it"
        )
    }
}

/// None of a file's bytes can be had.
#[derive(Debug, thiserror::Error)]
#[error("{}: {why}", shown(.file.as_ref()))]
pub(crate) struct UnavailableFile {
    pub(crate) why: Unavailable,
    /// Its name. `None` if no name may be shown.
    pub(crate) file: Option<ErrorName>,
    /// The number of the last event that the read has given.
    pub(crate) last_sequence_number: Option<i64>,
    /// The number at which a new read can start behind the file, if the reader found one (ITEM-22).
    pub(crate) new_start: Option<i64>,
}

/// What a fault of a file means at a start that can pass over some files (ITEM-19, "A blob that cannot be read, at a
/// start"). The first group in this order that has a file decides.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub(super) enum Group {
    ChangedOrGone,
    /// The file can be sound, so it is not passed over.
    Refused,
    /// The start can carry on without the file.
    CannotBeRead,
}

#[cfg(feature = "storage")]
impl Ranked for FilesError {
    fn rank(&self) -> Rank {
        match self {
            Self::Read(ReadError::OutOfMemory) => Rank::Memory,
            Self::Read(ReadError::Capture(error))
                if error.kind() == CaptureErrorKind::SequenceNumberNotRising =>
            {
                Rank::Sign
            }
            Self::Read(ReadError::Capture(_) | ReadError::Io(_))
            | Self::Unavailable(_)
            | Self::OffsetNotFound { .. }
            | Self::PositionMismatch(_) => Rank::Other,
        }
    }
}

impl FilesError {
    /// For a file that is not named yet.
    pub(super) fn unavailable(why: Unavailable) -> Self {
        Self::Unavailable(UnavailableFile {
            why,
            file: None,
            last_sequence_number: None,
            new_start: None,
        })
    }

    /// What the program needs to go on (ITEM-22): the file's name, the number of the last event that it has had, and where a new read can start.
    pub(super) fn described(self, name: &str, last: Option<i64>, new_start: Option<i64>) -> Self {
        match self {
            Self::Read(ReadError::Capture(error)) => Self::Read(ReadError::Capture(
                error.in_file(name).after(last).with_new_start(new_start),
            )),
            Self::Unavailable(mut file) => {
                file.file = ErrorName::of(name);
                file.last_sequence_number = last;
                file.new_start = new_start;
                Self::Unavailable(file)
            }
            Self::Read(ReadError::OutOfMemory | ReadError::Io(_))
            | Self::OffsetNotFound { .. }
            | Self::PositionMismatch(_) => self,
        }
    }

    /// The same error of a file, once the program has had another last event.
    #[cfg(feature = "storage")]
    pub(super) fn after(self, last: Option<i64>) -> Self {
        if let Self::Read(ReadError::Capture(error)) = self {
            Self::Read(ReadError::Capture(error.after(last)))
        } else {
            self
        }
    }

    /// What the machine that goes over the files is told of a file's fault.
    pub(super) fn kind(&self) -> FailureKind {
        match self {
            Self::Unavailable(file) => match file.why {
                Unavailable::Changed | Unavailable::Gone => FailureKind::ChangedOrGone,
                Unavailable::InArchiveTier => FailureKind::InArchiveTier,
                Unavailable::WithoutEtag | Unavailable::Empty => FailureKind::Damaged,
                Unavailable::LengthNotKnown
                | Unavailable::Refused(_)
                | Unavailable::NotWhatWasAskedFor(_)
                | Unavailable::NoAddress
                | Unavailable::TooLong { .. } => FailureKind::SomebodyHasToAct,
            },
            Self::Read(ReadError::Capture(error)) => {
                if error.kind() == CaptureErrorKind::LimitExceeded {
                    FailureKind::SomebodyHasToAct
                } else if self.group() == Group::Refused {
                    FailureKind::Refused
                } else {
                    FailureKind::Damaged
                }
            }
            // The last two are no fault of a file.
            Self::Read(ReadError::OutOfMemory | ReadError::Io(_))
            | Self::OffsetNotFound { .. }
            | Self::PositionMismatch(_) => FailureKind::CannotGoOn,
        }
    }

    /// Lets a search go on after the fault of a file, which this gives back. A lack of memory and an I/O error are none: the file
    /// could hold what is looked for, so the search ends.
    pub(super) fn passed_over(self) -> Result<Self, Self> {
        if matches!(self, Self::Read(ReadError::OutOfMemory | ReadError::Io(_))) {
            Err(self)
        } else {
            Ok(self)
        }
    }

    /// The group of a file's fault.
    pub(super) fn group(&self) -> Group {
        match self {
            Self::Unavailable(file) => match file.why {
                Unavailable::Changed | Unavailable::Gone => Group::ChangedOrGone,
                Unavailable::InArchiveTier | Unavailable::WithoutEtag | Unavailable::Empty => {
                    Group::CannotBeRead
                }
                Unavailable::LengthNotKnown
                | Unavailable::Refused(_)
                | Unavailable::NotWhatWasAskedFor(_)
                | Unavailable::NoAddress
                | Unavailable::TooLong { .. } => Group::Refused,
            },
            Self::Read(ReadError::Capture(error)) => match error.kind() {
                CaptureErrorKind::UnexpectedSchema
                | CaptureErrorKind::UnsupportedCodec
                | CaptureErrorKind::LimitExceeded
                | CaptureErrorKind::SequenceNumberNotRising
                | CaptureErrorKind::EnqueuedTimeUnusable
                | CaptureErrorKind::OffsetUnusable => Group::Refused,
                CaptureErrorKind::BadMagic
                | CaptureErrorKind::Truncated
                | CaptureErrorKind::VarintOverflow
                | CaptureErrorKind::NegativeLength
                | CaptureErrorKind::LengthExceedsInput
                | CaptureErrorKind::InvalidUtf8
                | CaptureErrorKind::DuplicateMetadataKey
                | CaptureErrorKind::MissingSchema
                | CaptureErrorKind::InvalidSchema
                | CaptureErrorKind::MapCountOverflow
                | CaptureErrorKind::MapCountExceedsData
                | CaptureErrorKind::MapBlockSizeMismatch
                | CaptureErrorKind::UnionIndexOutOfRange
                | CaptureErrorKind::NegativeBlockCount
                | CaptureErrorKind::BadSyncMarker
                | CaptureErrorKind::DeflateCorrupt
                | CaptureErrorKind::DeflateTrailingData
                | CaptureErrorKind::BlockCountExceedsData
                | CaptureErrorKind::BlockTrailingBytes => Group::CannotBeRead,
            },
            Self::Read(ReadError::OutOfMemory | ReadError::Io(_))
            | Self::OffsetNotFound { .. }
            | Self::PositionMismatch(_) => Group::Refused,
        }
    }
}

fn shown(name: Option<&ErrorName>) -> String {
    name.map_or_else(
        || "a file whose name is left out".to_owned(),
        ErrorName::to_string,
    )
}

/// The names for an error. As a second safeguard, what could hold a secret is left out here too.
pub(super) fn safe_names<N: AsRef<str>>(
    names: impl Iterator<Item = N>,
) -> Result<Vec<Option<ErrorName>>, ReadError> {
    let mut safe = Vec::new();
    for name in names {
        push_row(&mut safe, ErrorName::copied(name.as_ref())?)
            .map_err(|_| ReadError::OutOfMemory)?;
    }
    Ok(safe)
}

/// A copy of a text that can be large, since it comes from a file or from a long list.
pub(super) fn copied(text: &str) -> Result<String, ReadError> {
    let mut copy = String::new();
    copy.try_reserve_exact(text.len())
        .map_err(|_| ReadError::OutOfMemory)?;
    copy.push_str(text);
    Ok(copy)
}
