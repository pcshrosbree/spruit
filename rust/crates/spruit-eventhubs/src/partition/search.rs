//! Finds the event at which a read starts (ITEM-19). For a checkpoint that names an event, `resume.rs` does.
//!
//! The search goes by the events as they are stored, since a fault in one before the start does no harm, unless it is one that
//! the search has to judge. The event that is due is then judged in full, like every one behind it.

#[cfg(feature = "storage")]
use std::fmt;
use std::time::SystemTime;

pub(super) use self::at_number::AtNumber;
use self::at_number::Due;
pub(super) use self::at_offset::AtOffset;
use self::at_the_end::Deciding;
pub(super) use self::at_the_end::FaultsAtTheEnd;
pub(super) use self::at_time::AtTime;
use super::begun::Begun;
use super::by_steps::Over;
#[cfg(feature = "storage")]
use super::files_error::copied;
use super::files_error::{FilesError, Group};
use super::listed_file::{Content, ListedFile};
use super::open_file::Open;
use super::resume::Resume;
#[cfg(feature = "storage")]
use super::resume::{Reference, Side};
use super::sought::Sought;
use super::{FilesRead, Gap, GapReason};
#[cfg(feature = "storage")]
use crate::Timestamp;
use crate::capture::batch::{Batch, Event as StoredEvent};
use crate::capture::limits::Limits;
#[cfg(feature = "storage")]
use crate::capture_file::FileInParts;
use crate::capture_file::{FileEvents, Stored};
use crate::event::batch::EventBatch;
use crate::event::error::{EventError, EventFault};
use crate::event::position::{EventPosition, enqueued_time};
use crate::event::time::rounded_up;
use crate::{CaptureFile, ReadError};

mod at_number;
mod at_offset;
mod at_the_end;
mod at_time;

/// Where a read starts.
#[derive(Debug, Clone)]
pub(crate) enum Start {
    /// At the first event of the first file that holds one.
    Earliest,
    /// After the last event in the files.
    Newest,
    /// At the first event with this sequence number or a greater one. A start after a number is one at the next number.
    AtNumber(i64),
    /// At the first event, in the order of the files, that was enqueued at this time or later. The time is rounded up to a
    /// whole millisecond.
    AtTime(SystemTime),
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

/// The last event of the files, or of what is in hand of them. The hub has had it too, if the two have one history.
#[cfg(feature = "storage")]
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

#[cfg(feature = "storage")]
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
}

impl<'f> FilesRead<'f> {
    /// Goes to the start.
    pub(super) fn begin(&mut self, start: Start) -> Result<Begun<'f>, FilesError> {
        match start {
            Start::Earliest => Ok(Begun::default()),
            Start::Newest => self.begin_at_the_end(),
            Start::AtNumber(number) => self.begin_at_number(number),
            Start::AtTime(time) => self.begin_at_time(rounded_up(time)),
            Start::AtOffset {
                offset,
                sequence_number,
            } => {
                let place = self.finds_offset(&offset, sequence_number)?;
                Ok(Begun::at(place))
            }
            Start::AfterOffset {
                offset,
                sequence_number,
            } => {
                let place = self.finds_offset(&offset, sequence_number)?;
                Begun::after(place)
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
        let deciding = self.finds_faults_at_the_end()?;
        self.sought.begins_at_the_end(deciding)
    }

    fn finds_faults_at_the_end(&mut self) -> Result<Deciding, FilesError> {
        Ok(self.runs(FaultsAtTheEnd::begins(self.files.len()))?.found)
    }

    fn finds_offset(&mut self, offset: &str, number: Option<i64>) -> Result<Place<'f>, FilesError> {
        let Over {
            search,
            found,
            place,
        } = self.runs(AtOffset::begins(
            offset.to_owned(),
            number,
            self.files.len(),
        ))?;
        if let Some(place) = place.filter(|_| found) {
            return Ok(place);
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
        deciding: Deciding,
    ) -> Result<Begun<'f>, FilesError> {
        self.next = self.files;
        match deciding {
            None => Ok(Begun::default()),
            // The end of the files is unknown, and so is every event before the next one.
            Some((Group::CannotBeRead, ..)) => Ok(Begun {
                gap: Some(Gap {
                    reason: GapReason::FileUnreadable,
                    last_known: None,
                    next_found: None,
                }),
                ..Begun::default()
            }),
            Some((_, index, error)) => {
                self.next = index.saturating_add(1);
                Err(error)
            }
        }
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
        }
    }

    /// The bytes that the file has asked for, or the first of them.
    #[cfg(feature = "storage")]
    pub(super) fn takes(&mut self, bytes: &[u8]) -> Result<(), ReadError> {
        match &mut self.file {
            Open::InParts(file) => file.takes(bytes),
            Open::Whole(_) => {
                debug_assert!(false, "a whole file lacks nothing");
                Ok(())
            }
        }
    }

    /// Reads the next block, also one without events. `false` is the end of the file.
    pub(super) fn read_block(&mut self) -> Result<bool, ReadError> {
        self.read_stored().map(|read| read == Stored::Block)
    }

    /// The same, or which bytes have to come first. Then nothing has happened.
    pub(super) fn read_stored(&mut self) -> Result<Stored, ReadError> {
        self.event = 0;
        self.file.read_stored(&mut self.block)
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
