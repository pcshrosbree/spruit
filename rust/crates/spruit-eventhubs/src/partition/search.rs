//! Finds the event at which a read starts (ITEM-19). For a checkpoint that names an event, `resume.rs` does.
//!
//! The search goes by the events as they are stored, since a fault in one before the start does no harm, unless it is one that
//! the search has to judge. The event that is due is then judged in full, like every one behind it.

#[cfg(feature = "storage")]
use std::fmt;
use std::time::SystemTime;

use super::files_error::{FilesError, Group, MOST_UNREAD_FILES, safe_names};
use super::listed_file::{Content, ListedFile};
use super::resume::Resume;
#[cfg(feature = "storage")]
use super::resume::{Reference, Side};
use super::{FilesRead, Gap, GapReason, OpenFile, Ready};
#[cfg(feature = "storage")]
use crate::Timestamp;
use crate::capture::batch::{Batch, Event as StoredEvent, push_row};
use crate::capture::limits::Limits;
use crate::capture_file::FileEvents;
use crate::event::batch::EventBatch;
use crate::event::error::{EventError, EventFault};
use crate::event::position::{EventPosition, enqueued_time};
use crate::event::time::rounded_up;
use crate::{CaptureFile, ReadError};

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
    fn of(event: StoredEvent<'_>) -> Result<Self, FilesError> {
        Self::with(event, String::new())
    }

    /// Takes this event in place of the one before, and uses the memory of that one.
    fn replaces(last: &mut Option<Self>, event: StoredEvent<'_>) -> Result<(), FilesError> {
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
const HOLDS_NONE: FilesError = FilesError::OffsetNotFound {
    unread: Vec::new(),
    count: 0,
    other_number: None,
};

/// An event in a file that is open at its block.
pub(super) struct Place<'f> {
    file: FileEvents<'f>,
    block: EventBatch,
    /// Its place in the block. It can be behind the last one.
    event: usize,
}

impl<'f> FilesRead<'f> {
    /// Goes to the start. What is ready then comes first. If that is nothing, the read goes on with the open file, or with the
    /// next one of the list.
    pub(super) fn begin(&mut self, start: Start) -> Result<Ready, FilesError> {
        match start {
            Start::Earliest => Ok(Ready::default()),
            Start::Newest => self.begin_at_the_end(),
            Start::AtNumber(number) => self.begin_at_number(number),
            Start::AtTime(time) => self.begin_at_time(rounded_up(time)),
            Start::AtOffset {
                offset,
                sequence_number,
            } => {
                let place = self.find_offset(&offset, sequence_number)?;
                self.begin_at(place)
            }
            Start::AfterOffset {
                offset,
                sequence_number,
            } => {
                let place = self.find_offset(&offset, sequence_number)?;
                self.begin_after(place)
            }
            Start::Resume(resume) => self.resume(&resume),
        }
    }

    fn begin_at_number(&mut self, number: i64) -> Result<Ready, FilesError> {
        let is_lower = |first: StoredEvent<'_>| first.sequence_number() <= number;
        let known = self.last_file_that_begins(self.files.len(), is_lower)?;
        // A file that begins with that number or a lower one shows that the start is not before the earliest event.
        let is_before_all = known.is_none();
        let from = match known {
            Some(place) => Some(place),
            None => self.open_next()?,
        };
        let Some(from) = from else {
            return Ok(Ready::default());
        };
        let is_due = |event: StoredEvent<'_>| Ok(event.sequence_number() >= number);
        let Some(place) = self.go_to(from, is_due, |_| Ok(()))? else {
            return Ok(Ready::default());
        };
        let next_found = place.position();
        let mut ready = self.begin_at(place)?;
        if is_before_all {
            ready.gap = Some(Gap {
                reason: GapReason::StartUnavailable { requested: number },
                last_known: None,
                next_found,
            });
        }
        Ok(ready)
    }

    /// The files are read from the first one on: enqueued times can go backwards, so no later file rules out an earlier one.
    fn begin_at_time(&mut self, unix_milliseconds: i64) -> Result<Ready, FilesError> {
        let Some(from) = self.open_next()? else {
            return Ok(Ready::default());
        };
        let is_due = |event: StoredEvent<'_>| {
            let time = enqueued_time(event).ok_or(EventFault::EnqueuedTimeUnusable)?;
            Ok(time.unix_milliseconds() >= unix_milliseconds)
        };
        #[cfg(not(feature = "storage"))]
        let place = self.go_to(from, is_due, |_| Ok(()))?;
        #[cfg(feature = "storage")]
        let place = {
            let (mut last, mut greatest) = (None, None::<EventPosition>);
            let place = self.go_to(from, is_due, |event| {
                LastInTheFiles::replaces(&mut last, event)?;
                let position = last.as_ref().and_then(LastInTheFiles::position);
                // Of two under one number, the first one stays.
                if greatest
                    .is_none_or(|greatest| event.sequence_number() > greatest.sequence_number)
                {
                    greatest = position;
                }
                Ok(())
            })?;
            self.meets(last, greatest, place.as_ref());
            place
        };
        place.map_or_else(|| Ok(Ready::default()), |place| self.begin_at(place))
    }

    /// Notes what the search for a time has passed over: the last event of that, in the order of the files, and the one with the greatest number.
    #[cfg(feature = "storage")]
    fn meets(
        &mut self,
        last: Option<LastInTheFiles>,
        greatest: Option<EventPosition>,
        first: Option<&Place<'f>>,
    ) {
        let first = (first.and_then(Place::event)).map(|event| event.sequence_number());
        self.met.first = first;
        self.met.greatest = greatest;
        self.met.begins_with_a_step_back = first
            .is_some_and(|first| (last.as_ref()).is_some_and(|last| last.sequence_number >= first));
        if !self.met.begins_with_a_step_back {
            self.met.last = last.and_then(LastInTheFiles::into_reference);
        }
    }

    /// Looks for the last event that can be read, and for faults behind it. No file before the one with that event is needed.
    fn begin_at_the_end(&mut self) -> Result<Ready, FilesError> {
        let mut deciding: Option<(Group, usize, FilesError)> = None;
        for (index, file) in self.files.iter().enumerate().rev() {
            let mut has_events = false;
            let read = self.open(index, file).and_then(|mut place| {
                while place.read_block()? {
                    has_events |= place.first().is_some();
                }
                Ok(())
            });
            if let Err(error) = read {
                let error = error.passed_over()?;
                let group = error.group();
                // Within a group, the first file of the list decides, and the search goes backwards.
                if deciding.as_ref().is_none_or(|(least, ..)| group <= *least) {
                    deciding = Some((group, index, error));
                }
            }
            if has_events {
                break;
            }
        }
        self.next = self.files.len();
        match deciding {
            None => Ok(Ready::default()),
            // The end of the files is unknown, and so is every event before the next one.
            Some((Group::CannotBeRead, ..)) => Ok(Ready {
                gap: Some(Gap {
                    reason: GapReason::FileUnreadable,
                    last_known: None,
                    next_found: None,
                }),
                ..Ready::default()
            }),
            Some((_, index, error)) => {
                self.next = index.saturating_add(1);
                Err(error)
            }
        }
    }

    /// The last event of the files. To be asked once a start at a number has found none from there on.
    #[cfg(feature = "storage")]
    pub(super) fn last_event(&mut self) -> Result<Option<LastInTheFiles>, FilesError> {
        self.finds_the_last().map_err(|error| self.described(error))
    }

    #[cfg(feature = "storage")]
    fn finds_the_last(&mut self) -> Result<Option<LastInTheFiles>, FilesError> {
        for (index, file) in self.files.iter().enumerate().rev() {
            let mut place = self.open(index, file)?;
            let mut last = None;
            while place.read_block()? {
                if let Some(event) = place.stored().events().last() {
                    last = Some(LastInTheFiles::of(event)?);
                }
            }
            if last.is_some() {
                return Ok(last);
            }
        }
        Ok(None)
    }

    /// Begins at the offset for which this read was made, or behind it. This is the event with it. The next item is what comes from there on.
    #[cfg(feature = "storage")]
    pub(super) fn begins_at_its_offset(&mut self) -> Result<(Reference, Side), FilesError> {
        let begun = self.finds_its_offset();
        begun.map_err(|error| self.described(error))
    }

    #[cfg(feature = "storage")]
    fn finds_its_offset(&mut self) -> Result<(Reference, Side), FilesError> {
        let (offset, number, side) = match self.start.take() {
            Some(Start::AtOffset {
                offset,
                sequence_number,
            }) => (offset, sequence_number, Side::At),
            Some(Start::AfterOffset {
                offset,
                sequence_number,
            }) => (offset, sequence_number, Side::After { merge_time: None }),
            Some(
                Start::Earliest
                | Start::Newest
                | Start::AtNumber(_)
                | Start::AtTime(_)
                | Start::Resume(_),
            )
            | None => return Err(HOLDS_NONE),
        };
        let place = self.find_offset(&offset, number)?;
        let event = place.event().ok_or(HOLDS_NONE)?;
        let position = EventPosition::of(event).map_err(|fault| place.unusable(event, fault))?;
        self.last_event_in = self.next.checked_sub(1);
        self.ready = self.begin_on(place, side)?;
        Ok((Reference { position, offset }, side))
    }

    /// The event with exactly this offset, and with this number if one is given. Nothing else of the events before it counts, and a
    /// file that cannot be read does not end the search.
    fn find_offset(&mut self, offset: &str, number: Option<i64>) -> Result<Place<'f>, FilesError> {
        // The places of the first ones in the list, which cost little, since most searches find the event.
        let mut unread = Vec::new();
        let mut count: usize = 0;
        // It counts also if a later block of its file is damaged.
        let mut other_number = None;
        let mut is_it = |event: StoredEvent<'_>| {
            if event.offset() != offset {
                return false;
            }
            let found = event.sequence_number();
            let has_both = number.is_none_or(|number| number == found);
            if !has_both {
                other_number.get_or_insert(found);
            }
            has_both
        };
        for (index, file) in self.files.iter().enumerate() {
            let found = self.open(index, file).and_then(|mut place| {
                while place.read_block()? {
                    let found = place.stored().events().position(&mut is_it);
                    if let Some(event) = found {
                        place.event = event;
                        return Ok(Some(place));
                    }
                }
                Ok(None)
            });
            match found {
                Ok(Some(place)) => return Ok(place),
                Ok(None) => {}
                Err(error) => {
                    error.passed_over()?;
                    count = count.saturating_add(1);
                    if unread.len() < MOST_UNREAD_FILES {
                        push_row(&mut unread, index).map_err(|_| ReadError::OutOfMemory)?;
                    }
                }
            }
        }
        let files = unread.into_iter().filter_map(|index| self.files.get(index));
        Err(FilesError::OffsetNotFound {
            unread: safe_names(files.map(|file| file.name))?,
            count,
            other_number,
        })
    }

    /// The last of the first `among` files with a first event that is `early` enough, open at that event. It rules out every file
    /// before it. If there is none, the read is at the first file. A fault in a file does not count here: if the file is needed, the
    /// read meets it again.
    pub(super) fn last_file_that_begins(
        &mut self,
        among: usize,
        early: impl Fn(StoredEvent<'_>) -> bool,
    ) -> Result<Option<Place<'f>>, FilesError> {
        for (index, file) in self.files.iter().enumerate().take(among).rev() {
            let found = self.open(index, file).and_then(|mut place| {
                while place.read_block()? {
                    if let Some(is_early) = place.first().map(&early) {
                        return Ok(is_early.then_some(place));
                    }
                }
                Ok(None)
            });
            match found {
                Ok(Some(place)) => return Ok(Some(place)),
                Ok(None) => {}
                Err(error) => {
                    error.passed_over()?;
                }
            }
        }
        self.next = 0;
        Ok(None)
    }

    /// Goes forward from `place` to the first event that is due, in this file or in a later one. In each file, the numbers
    /// have to rise. So of the events that it passes over in a block, `passes` gets the last one, which has the greatest number of them.
    fn go_to(
        &mut self,
        mut place: Place<'f>,
        is_due: impl Fn(StoredEvent<'_>) -> Result<bool, EventFault>,
        mut passes: impl FnMut(StoredEvent<'_>) -> Result<(), FilesError>,
    ) -> Result<Option<Place<'f>>, FilesError> {
        loop {
            if place.go_to(&is_due, &mut passes)? {
                return Ok(Some(place));
            }
            let Some(next) = self.open_next()? else {
                return Ok(None);
            };
            place = next;
        }
    }

    /// Begins with this event, which is judged in full.
    pub(super) fn begin_at(&mut self, place: Place<'f>) -> Result<Ready, FilesError> {
        let Place { file, block, event } = place;
        let block = FileEvents::resolve(block, event, &mut self.read)?;
        let ready = block.map_or_else(Ready::default, |block| {
            Ready::block(None, block, &file, &self.read)
        });
        self.open = Some(OpenFile {
            events: file,
            begun: true,
        });
        Ok(ready)
    }

    /// Begins behind this event, with which the next one is compared.
    pub(super) fn begin_after(&mut self, mut place: Place<'f>) -> Result<Ready, FilesError> {
        if let Some(event) = place.event() {
            let position =
                EventPosition::of(event).map_err(|fault| place.unusable(event, fault))?;
            self.read.go_on_after(position);
        }
        place.event = place.event.saturating_add(1);
        self.begin_at(place)
    }

    /// The next file of the list, from its beginning.
    pub(super) fn open_next(&mut self) -> Result<Option<Place<'f>>, FilesError> {
        let next = self.files.get(self.next);
        next.map(|file| self.open(self.next, file)).transpose()
    }

    /// This file of the list, at `index`, from its beginning. If anything fails until another file is opened, that is this file's fault.
    fn open(&mut self, index: usize, file: &'f ListedFile<'f>) -> Result<Place<'f>, FilesError> {
        self.next = index.saturating_add(1);
        Ok(Place {
            file: events_of(file, self.limits)?,
            block: EventBatch::new(),
            event: 0,
        })
    }
}

impl Place<'_> {
    /// Reads the next block, also one without events. `false` is the end of the file.
    pub(super) fn read_block(&mut self) -> Result<bool, ReadError> {
        self.event = 0;
        self.file.read_stored(&mut self.block)
    }

    pub(super) fn stored(&self) -> &Batch {
        self.block.stored()
    }

    /// The event itself. `None` if the place is behind the last one.
    pub(super) fn event(&self) -> Option<StoredEvent<'_>> {
        self.stored().events().nth(self.event)
    }

    /// Goes to another event of the block.
    pub(super) fn go_to_event(&mut self, place: usize) {
        self.event = place;
    }

    /// The first event of the block.
    fn first(&self) -> Option<StoredEvent<'_>> {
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

    /// Goes to the first event that is due, from the first one of this block to the end of the file.
    fn go_to(
        &mut self,
        is_due: &impl Fn(StoredEvent<'_>) -> Result<bool, EventFault>,
        passes: &mut impl FnMut(StoredEvent<'_>) -> Result<(), FilesError>,
    ) -> Result<bool, FilesError> {
        let mut last = None;
        loop {
            let due = self.first_due(&mut last, is_due)?;
            let passed = match due {
                Some(due) => due
                    .checked_sub(1)
                    .and_then(|place| self.stored().events().nth(place)),
                None => self.stored().events().last(),
            };
            passed.map(&mut *passes).transpose()?;
            if let Some(event) = due {
                self.event = event;
                return Ok(true);
            }
            if !self.read_block()? {
                return Ok(false);
            }
        }
    }

    /// The same in this block. `last` is the number of the event before it in the file, and then that of its last one.
    fn first_due(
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
        self.file.unusable(&error, None)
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
