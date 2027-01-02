//! Finds the event at which a read starts (ITEM-19). For a checkpoint that names an event, `resume.rs` does.
//!
//! The search goes by the events as they are stored, since a fault in one before the start does no harm, unless it is one that
//! the search has to judge. The event that is due is then judged in full, like every one behind it.

use std::fmt;

pub(super) use self::at_number::AtNumber;
use self::at_number::Due;
pub(super) use self::at_offset::AtOffset;
pub(super) use self::at_the_end::FaultsAtTheEnd;
use self::at_the_end::TheEnd;
pub(super) use self::at_time::AtTime;
use super::begun::Begun;
use super::by_steps::Over;
#[cfg(feature = "storage")]
use super::files_error::copied;
use super::files_error::{FilesError, Group};
use super::listed_file::{Content, ListedFile};
use super::open_file::Open;
use super::resume::{Reference, Resume, Side};
use super::sought::Sought;
use super::{FilesRead, Gap, GapReason};
use crate::capture::batch::{Batch, Event as StoredEvent};
use crate::capture::limits::Limits;
#[cfg(feature = "storage")]
use crate::capture_file::FileInParts;
use crate::capture_file::{FileEvents, Stored};
use crate::event::batch::EventBatch;
use crate::event::error::{EventError, EventFault};
use crate::event::position::{EventPosition, enqueued_time};
use crate::{CaptureFile, ReadError, Timestamp};

mod at_number;
mod at_offset;
mod at_the_end;
mod at_time;
pub(super) mod not_heard;

/// Where a read starts. A checkpoint is one of these too, but never the newest event (ITEM-19).
#[derive(Clone, PartialEq, Eq)]
pub(crate) enum Start {
    /// At the first event of the first file that holds one.
    Earliest,
    /// After the last event in the files.
    Newest,
    /// At the first event with this sequence number or a greater one. A start after a number is one at the next number.
    AtNumber(i64),
    /// At the first event, in the order of the files, that was enqueued at this time or later, in milliseconds since 1970. A program's time is rounded up to that.
    AtTime(i64),
    /// At the event with exactly this offset. Offsets can come again. With a number, only an event that has both counts
    /// (decision 0119).
    AtOffset {
        offset: String,
        sequence_number: Option<i64>,
    },
    /// Right after that event.
    AfterOffset {
        offset: String,
        sequence_number: Option<i64>,
    },
    /// At a checkpoint that names an event.
    Resume(Resume),
}

/// Without the offset: a program can give any text.
impl fmt::Debug for Start {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let mut at_an_offset = |name, number: &Option<i64>| {
            f.debug_struct(name)
                .field("sequence_number", number)
                .finish_non_exhaustive()
        };
        match self {
            Self::AtOffset {
                sequence_number, ..
            } => at_an_offset("AtOffset", sequence_number),
            Self::AfterOffset {
                sequence_number, ..
            } => at_an_offset("AfterOffset", sequence_number),
            Self::Earliest => f.write_str("Earliest"),
            Self::Newest => f.write_str("Newest"),
            Self::AtNumber(number) => f.debug_tuple("AtNumber").field(number).finish(),
            Self::AtTime(time) => f.debug_tuple("AtTime").field(time).finish(),
            Self::Resume(resume) => f.debug_tuple("Resume").field(resume).finish(),
        }
    }
}

/// The last event of the files, or of what is in hand of them. The hub has had it too, if the two have one history.
pub(crate) struct LastInTheFiles {
    pub(crate) sequence_number: i64,
    /// `None` if it can't be used. The number still counts.
    pub(crate) enqueued_time: Option<Timestamp>,
    pub(crate) offset: String,
}

/// Without the offset: it can be any text.
#[cfg(feature = "storage")]
impl fmt::Debug for LastInTheFiles {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("LastInTheFiles")
            .field("sequence_number", &self.sequence_number)
            .field("enqueued_time", &self.enqueued_time)
            .finish_non_exhaustive()
    }
}

impl LastInTheFiles {
    /// Takes this event in place of the one before, and uses the memory of that one.
    pub(super) fn replaces(
        last: &mut Option<Self>,
        event: StoredEvent<'_>,
    ) -> Result<(), FilesError> {
        let offset = last.take().map_or_else(String::new, |last| last.offset);
        *last = Some(Self::with(event, offset)?);
        Ok(())
    }

    /// With the offset in this memory.
    fn with(event: StoredEvent<'_>, mut offset: String) -> Result<Self, FilesError> {
        offset.clear();
        offset
            .try_reserve(event.offset().len())
            .map_err(|_| ReadError::OutOfMemory)?;
        offset.push_str(event.offset());
        Ok(Self {
            sequence_number: event.sequence_number(),
            enqueued_time: enqueued_time(event),
            offset,
        })
    }

    #[cfg(feature = "storage")]
    fn copy(&self) -> Result<Self, FilesError> {
        Ok(Self {
            sequence_number: self.sequence_number,
            enqueued_time: self.enqueued_time,
            offset: copied(&self.offset)?,
        })
    }

    pub(super) fn position(&self) -> Option<EventPosition> {
        Some(EventPosition {
            sequence_number: self.sequence_number,
            enqueued_time: self.enqueued_time?,
        })
    }

    /// `None` if its time can't be used.
    fn into_reference(self) -> Option<Reference> {
        Some(Reference {
            position: self.position()?,
            offset: self.offset,
        })
    }
}

/// No file has the offset, and each could be read.
#[cfg(feature = "storage")]
pub(super) const HOLDS_NONE: FilesError = FilesError::OffsetNotFound {
    unread: Vec::new(),
    count: 0,
    other_number: None,
};

/// An event in a file that is open at its block.
pub(super) struct Place<'f> {
    file: Open<'f>,
    block: EventBatch,
    /// Its place in the block. It can be behind the last one.
    event: usize,
    /// The bytes of the file, or an event that the search needs, can't be used.
    #[cfg_attr(
        not(feature = "storage"),
        allow(
            dead_code,
            reason = "only a file from storage has a failed request beside that"
        )
    )]
    is_unusable: bool,
}

impl<'f> FilesRead<'f> {
    /// Goes to the start.
    pub(super) fn begin(&mut self, start: Start) -> Result<Begun<'f>, FilesError> {
        match start {
            Start::Earliest => Ok(Begun::default()),
            Start::Newest => self.begin_at_the_end(),
            Start::AtNumber(number) => self.begin_at_number(number),
            Start::AtTime(time) => self.begin_at_time(time),
            Start::AtOffset {
                offset,
                sequence_number,
            } => self.begin_at_offset(offset, sequence_number, Side::At),
            Start::AfterOffset {
                offset,
                sequence_number,
            } => {
                let side = Side::After { merge_time: None };
                self.begin_at_offset(offset, sequence_number, side)
            }
            Start::Resume(resume) => self.resume(&resume),
        }
    }

    fn begin_at_number(&mut self, number: i64) -> Result<Begun<'f>, FilesError> {
        let over = self.runs(AtNumber::begins(number, self.files.len()))?;
        Ok(self.sought.begins_at_a_number(number, over))
    }

    fn begin_at_time(&mut self, unix_milliseconds: i64) -> Result<Begun<'f>, FilesError> {
        let over = self.runs(AtTime::begins(unix_milliseconds, self.files.len()))?;
        self.sought.begins_at_a_time(over)
    }

    /// Looks for the last event that can be read, and for faults behind it.
    fn begin_at_the_end(&mut self) -> Result<Begun<'f>, FilesError> {
        let over = self.runs(FaultsAtTheEnd::begins(self.files.len()))?;
        self.sought.begins_at_the_end(over)
    }

    fn begin_at_offset(
        &mut self,
        offset: String,
        number: Option<i64>,
        side: Side,
    ) -> Result<Begun<'f>, FilesError> {
        let Over {
            search,
            found,
            place,
        } = self.runs(AtOffset::begins(offset, number, self.files.len()))?;
        if let Some(place) = place.filter(|_| found) {
            return self.sought.begins_on(side, place, search.into_offset());
        }
        let files = self.files;
        Err(search.not_found(|index| files.get(index).map(|file| file.name.into()))?)
    }

    /// This file of the list, at `index`, from its beginning. If anything fails until another file is opened, that is this file's fault.
    pub(super) fn open(
        &mut self,
        index: usize,
        file: &'f ListedFile<'f>,
    ) -> Result<Place<'f>, FilesError> {
        self.sought.next = index.saturating_add(1);
        Ok(Place {
            file: Open::Whole(events_of(file, self.limits)?),
            block: EventBatch::new(),
            event: 0,
            is_unusable: false,
        })
    }
}

/// What follows from the other searches.
impl Sought {
    pub(super) fn begins_at_a_number<'f>(
        &mut self,
        number: i64,
        over: Over<'f, AtNumber>,
    ) -> Begun<'f> {
        let (Due::Found { is_before_all }, Some(place)) = (over.found, over.place) else {
            #[cfg(feature = "storage")]
            {
                self.last = over.search.passed;
            }
            return Begun::default();
        };
        let next_found = place.position();
        let gap = is_before_all.then_some(Gap {
            reason: GapReason::StartUnavailable { requested: number },
            last_known: None,
            next_found,
        });
        Begun {
            gap,
            ..Begun::at(place)
        }
    }

    pub(super) fn begins_at_a_time<'f>(
        &mut self,
        over: Over<'f, AtTime>,
    ) -> Result<Begun<'f>, FilesError> {
        let place = over.place.filter(|_| over.found);
        #[cfg(feature = "storage")]
        if self.files > 0 {
            self.meets(over.search.passed, over.search.greatest, place.as_ref())?;
        }
        Ok(place.map_or_else(Begun::default, Begun::at))
    }

    /// For a start behind the newest event of the files.
    pub(super) fn begins_at_the_end<'f>(
        &mut self,
        over: Over<'f, FaultsAtTheEnd>,
    ) -> Result<Begun<'f>, FilesError> {
        self.next = self.files;
        match over.found {
            None => {
                match over.search.end() {
                    TheEnd::Behind(event) => self.first_checkpoint.is_behind(event),
                    TheEnd::NoEvent => self.first_checkpoint.is_at_the_earliest(),
                    TheEnd::Unusable => self.first_checkpoint.is_nowhere(),
                }
                Ok(Begun::default())
            }
            // The end of the files is unknown, and so is every event before the next one.
            Some((Group::CannotBeRead, ..)) => {
                self.first_checkpoint.is_nowhere();
                Ok(Begun {
                    gap: Some(Gap {
                        reason: GapReason::FileUnreadable,
                        last_known: None,
                        next_found: None,
                    }),
                    ..Begun::default()
                })
            }
            Some((_, index, error)) => {
                self.next = index.saturating_add(1);
                Err(error)
            }
        }
    }

    /// For a start at an event, or right behind it. The event has this offset.
    pub(super) fn begins_on<'f>(
        &mut self,
        side: Side,
        place: Place<'f>,
        offset: String,
    ) -> Result<Begun<'f>, FilesError> {
        let begun = Begun::on(side, place)?;
        if let (Side::After { .. }, Some(position)) = (side, begun.reference) {
            self.first_checkpoint
                .is_behind(Reference { position, offset });
        }
        Ok(begun)
    }

    /// Notes what the search for a time has passed over: the last event of that, in the order of the files, and the one with the greatest number.
    #[cfg(feature = "storage")]
    fn meets(
        &mut self,
        last: Option<LastInTheFiles>,
        greatest: Option<EventPosition>,
        first: Option<&Place<'_>>,
    ) -> Result<(), FilesError> {
        let first = (first.and_then(Place::event)).map(|event| event.sequence_number());
        if first.is_none() {
            self.last = last.as_ref().map(LastInTheFiles::copy).transpose()?;
        }
        self.met.first = first;
        self.met.greatest = greatest;
        self.met.begins_with_a_step_back = first
            .is_some_and(|first| (last.as_ref()).is_some_and(|last| last.sequence_number >= first));
        if !self.met.begins_with_a_step_back {
            self.met.last = last.and_then(LastInTheFiles::into_reference);
        }
        Ok(())
    }

    /// The event with the offset, and what comes from there on.
    #[cfg(feature = "storage")]
    pub(super) fn begins_at_an_offset<'f>(
        &mut self,
        place: Place<'f>,
        offset: String,
        side: Side,
    ) -> Result<(Reference, Begun<'f>), FilesError> {
        let event = place.event().ok_or(HOLDS_NONE)?;
        let position = EventPosition::of(event).map_err(|fault| place.unusable(event, fault))?;
        self.last_event_in = self.next.checked_sub(1);
        Ok((Reference { position, offset }, Begun::on(side, place)?))
    }
}

impl<'f> Place<'f> {
    /// In front of the first block of a file that is so long, and comes in parts of so many bytes.
    #[cfg(feature = "storage")]
    pub(super) fn in_parts(length: usize, part: usize, limits: Limits) -> Self {
        Self {
            file: Open::InParts(FileInParts::new(length, part, limits)),
            block: EventBatch::new(),
            event: 0,
            is_unusable: false,
        }
    }

    /// The bytes that the file has asked for, or the first of them.
    #[cfg(feature = "storage")]
    pub(super) fn takes(&mut self, bytes: &[u8]) -> Result<(), ReadError> {
        let taken = match &mut self.file {
            Open::InParts(file) => file.takes(bytes),
            Open::Whole(_) => {
                debug_assert!(false, "a whole file lacks nothing");
                Ok(())
            }
        };
        self.is_unusable |= taken.is_err();
        taken
    }

    /// Whether the file has given all that the search needed of it so far.
    #[cfg(feature = "storage")]
    pub(super) fn is_sound(&self) -> bool {
        !self.is_unusable
    }

    /// Reads the next block, also one without events. `false` is the end of the file.
    pub(super) fn read_block(&mut self) -> Result<bool, ReadError> {
        self.read_stored().map(|read| read == Stored::Block)
    }

    /// The same, or which bytes have to come first. Then nothing has happened.
    pub(super) fn read_stored(&mut self) -> Result<Stored, ReadError> {
        self.event = 0;
        let read = self.file.read_stored(&mut self.block);
        self.is_unusable |= read.is_err();
        read
    }

    pub(super) fn stored(&self) -> &Batch {
        self.block.stored()
    }

    /// The file, its block, and the place in that.
    pub(super) fn into_parts(self) -> (Open<'f>, EventBatch, usize) {
        (self.file, self.block, self.event)
    }

    /// The event itself. `None` if the place is behind the last one.
    pub(super) fn event(&self) -> Option<StoredEvent<'_>> {
        self.stored().events().nth(self.event)
    }

    /// The search needs the event that it has come to.
    pub(super) fn needs_its_event(&mut self) {
        let event = self.event();
        self.is_unusable |= event.is_none_or(|event| EventPosition::of(event).is_err());
    }

    /// Goes behind its event.
    pub(super) fn goes_behind(&mut self) {
        self.event = self.event.saturating_add(1);
    }

    /// Goes to another event of the block.
    pub(super) fn go_to_event(&mut self, place: usize) {
        self.event = place;
    }

    /// The first event of the block.
    pub(super) fn first(&self) -> Option<StoredEvent<'_>> {
        self.stored().events().next()
    }

    /// Where the event is, or `None` if its time cannot be used.
    pub(super) fn position(&self) -> Option<EventPosition> {
        let event = self.event()?;
        Some(EventPosition {
            sequence_number: event.sequence_number(),
            enqueued_time: enqueued_time(event)?,
        })
    }

    /// The place of the first event of this block that is due. The numbers have to rise before it. `last` is the number of the event before the block in the file, and then that of its last
    /// one.
    pub(super) fn first_due(
        &mut self,
        last: &mut Option<i64>,
        is_due: &impl Fn(StoredEvent<'_>) -> Result<bool, EventFault>,
    ) -> Result<Option<usize>, ReadError> {
        let due = self.looks_for_the_first_due(last, is_due);
        self.is_unusable |= due.is_err();
        due
    }

    fn looks_for_the_first_due(
        &self,
        last: &mut Option<i64>,
        is_due: &impl Fn(StoredEvent<'_>) -> Result<bool, EventFault>,
    ) -> Result<Option<usize>, ReadError> {
        for (place, event) in self.stored().events().enumerate() {
            let number = event.sequence_number();
            let found = if last.is_some_and(|last| number <= last) {
                Err(EventFault::SequenceNumberNotRising)
            } else {
                is_due(event)
            };
            if found.map_err(|fault| self.unusable_at(place, event, fault))? {
                return Ok(Some(place));
            }
            *last = Some(number);
        }
        Ok(None)
    }

    /// The error for the event itself.
    pub(super) fn unusable(&self, event: StoredEvent<'_>, fault: EventFault) -> ReadError {
        self.unusable_at(self.event, event, fault)
    }

    /// The error for an event of the block. No event has been given yet.
    pub(super) fn unusable_at(
        &self,
        place: usize,
        event: StoredEvent<'_>,
        fault: EventFault,
    ) -> ReadError {
        let error = EventError {
            fault,
            place,
            sequence_number: event.sequence_number(),
            enqueued_time: None,
        };
        self.file.unusable(&error)
    }
}

/// The blocks of a file, none of which has been read yet.
pub(super) fn events_of<'f>(
    file: &ListedFile<'f>,
    limits: Limits,
) -> Result<FileEvents<'f>, FilesError> {
    match file.content {
        Content::Bytes(bytes) => Ok(CaptureFile::open_with(bytes, limits)?.events()),
        Content::Unavailable(why) => Err(FilesError::unavailable(why)),
    }
}
