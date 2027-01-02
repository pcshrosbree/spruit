//! A start for which the hub has to be asked before it is opened: at a sequence number, at the newest event, or at a time (ITEM-19).
//!
//! Until the first event has come out, a read goes by one of two machines. They have the same calls, so the read needn't know which one it is.

use super::hub::Place;
use super::jump_check::Heard;
use super::number_start::{Comes, NumberStart, SoughtStart, Unusable, Wanted};
use super::reader::LiveError;
use super::silence::Newest;
use super::time_start::{MetInTheFiles, TimeStart};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::Gap;
use crate::partition::known_events::PassedOver;
use crate::partition::resume::Reference;
use crate::question::PartitionRange;

/// A start for which no useful answer of the hub has come yet.
#[derive(Debug, Clone, Copy)]
pub(crate) enum SoughtHubStart {
    Number(SoughtStart),
    /// With the first event of this time or later.
    Time(Timestamp),
}

impl SoughtHubStart {
    pub(crate) fn wanted(self) -> Wanted {
        match self {
            Self::Number(start) => start.wanted(),
            Self::Time(time) => Wanted::Time(time),
        }
    }

    /// The first answer that counts. `None` if no event can follow (see [`SoughtStart::found`]).
    pub(crate) fn found(self, range: PartitionRange) -> Option<HubStart> {
        match self {
            Self::Number(start) => start.found(range).map(HubStart::Number),
            Self::Time(time) => Some(HubStart::Time(TimeStart::found(time, &range))),
        }
    }

    /// The same for a read that has looked into the files. At a number, what they hold changes nothing here.
    pub(crate) fn found_beside(
        self,
        files: MetInTheFiles,
        range: PartitionRange,
    ) -> Option<HubStart> {
        match self {
            Self::Number(_) => self.found(range),
            Self::Time(time) => Some(HubStart::Time(TimeStart::beside(files, time, &range))),
        }
    }
}

/// See the module, and for each call the two machines.
#[derive(Debug, Clone)]
#[expect(
    clippy::large_enum_variant,
    reason = "a read has one at most, so its size costs less than an allocation"
)]
pub(crate) enum HubStart {
    Number(NumberStart),
    Time(TimeStart),
}

impl HubStart {
    pub(crate) fn wanted(&self) -> Wanted {
        match self {
            Self::Number(start) => start.wanted(),
            Self::Time(start) => Wanted::Time(start.time()),
        }
    }

    /// The read begins with this number or a higher one. A time doesn't say which number that is.
    pub(super) fn first_number(&self) -> Option<i64> {
        match self {
            Self::Number(start) => Some(start.first_number()),
            Self::Time(_) => None,
        }
    }

    pub(crate) fn hears(&mut self, range: &PartitionRange) {
        match self {
            Self::Number(start) => start.hears(range),
            Self::Time(start) => start.hears(range),
        }
    }

    /// The same before the hub is opened for the first time. No look can refute the answer then, so it counts at once.
    pub(crate) fn hears_unopened(&mut self, range: &PartitionRange) {
        match self {
            Self::Number(start) => start.hears(range),
            Self::Time(start) => start.hears_unopened(range),
        }
    }

    /// The hub has come as far as the files, by this answer. It was told to [`Self::hears_unopened`] already.
    pub(crate) fn goes_by(&mut self, range: PartitionRange) {
        match self {
            Self::Number(start) => start.goes_by(range),
            Self::Time(start) => start.goes_by(&range),
        }
    }

    /// The gap item before the first event of the files, if the hub isn't opened in front of it. `is_before_them` says whether the files hold nothing below the number of
    /// the start.
    pub(crate) fn gap_by_the_files(
        &self,
        first: EventPosition,
        is_before_them: bool,
    ) -> Option<Gap> {
        match self {
            Self::Number(start) => start.gap_by_the_files(first, is_before_them),
            Self::Time(start) => start.gap_by_the_files(first),
        }
    }

    /// Whether this event can be the first one of the read, by where it lies. One from before that is passed over.
    pub(super) fn can_begin_with(&self, event: EventPosition) -> bool {
        match self {
            Self::Number(start) => event.sequence_number >= start.first_number(),
            Self::Time(start) => start.has(event),
        }
    }

    /// The gap item before the first event of the read, if the answers so far settle it. `number` is that event's, and `place` is `None` if its time can't be used.
    pub(crate) fn known_gap(&self, number: i64, place: Option<EventPosition>) -> Option<Gap> {
        match self {
            Self::Number(start) => start.known_gap(number, place),
            Self::Time(start) => start.known_gap(place?),
        }
    }

    /// The greatest oldest number that the hub has named.
    pub(crate) fn oldest(&self) -> Option<i64> {
        match self {
            Self::Number(start) => start.oldest(),
            Self::Time(start) => start.oldest(),
        }
    }

    /// Whether the hub has to say what it has removed in front of the files' first event. At a number, that one always lies behind the start.
    pub(crate) fn needs_the_hubs_word(&self, first: i64) -> bool {
        match self {
            Self::Number(_) => true,
            Self::Time(start) => start.needs_the_hubs_word(first),
        }
    }

    /// What the answers have named, as far as it counts for the first event. At a number, that is `all`.
    pub(super) fn heard(&self, all: &Heard) -> Heard {
        match self {
            Self::Number(_) => *all,
            Self::Time(start) => start.heard(),
        }
    }

    /// The events that were passed over and still belong to the read. At a number, there are none.
    pub(crate) fn passed_over_behind(&self, first: EventPosition) -> PassedOver {
        match self {
            Self::Number(_) => PassedOver::default(),
            Self::Time(start) => start.passed_over_behind(first),
        }
    }

    pub(crate) fn place(&self) -> Place {
        match self {
            Self::Number(start) => start.place(),
            Self::Time(start) => start.place(),
        }
    }

    pub(crate) fn is_opened(&mut self) {
        match self {
            Self::Number(start) => start.is_opened(),
            Self::Time(start) => start.is_opened(),
        }
    }

    pub(crate) fn comes(&mut self, event: EventPosition, offset: &str) -> Result<Comes, LiveError> {
        match self {
            Self::Number(start) => Ok(start.comes(event)),
            Self::Time(start) => start.comes(event, offset),
        }
    }

    pub(crate) fn comes_unusable(&mut self, number: i64, time: Option<Timestamp>) -> Unusable {
        match self {
            Self::Number(start) => start.comes_unusable(number, time),
            Self::Time(start) => start.comes_unusable(number, time),
        }
    }

    /// A message behind the event that has settled a look, from the same delivery. At a number, it isn't remembered.
    pub(super) fn lets_go(&mut self, message: &[u8]) -> Result<(), LiveError> {
        match self {
            Self::Number(_) => Ok(()),
            Self::Time(start) => start.lets_go(message),
        }
    }

    pub(super) fn judges(&self, answer: &PartitionRange) -> Newest {
        match self {
            Self::Number(start) => start.judges(answer),
            Self::Time(start) => start.judges(answer),
        }
    }

    /// At a time, a look at the event settles that, so there is never an answer here (decision 0180).
    pub(crate) fn is_another_history(
        &self,
        answer: &PartitionRange,
    ) -> Option<(Reference, Reference)> {
        match self {
            Self::Number(start) => start.is_another_history(answer),
            Self::Time(_) => None,
        }
    }

    pub(crate) fn doubts(&mut self, answer: PartitionRange) {
        match self {
            Self::Number(start) => start.doubts(answer),
            Self::Time(start) => start.doubts(answer),
        }
    }

    pub(crate) fn is_looking(&self) -> Option<Option<EventPosition>> {
        match self {
            Self::Number(start) => start.is_looking(),
            Self::Time(start) => start.is_looking(),
        }
    }

    pub(crate) fn doubts_no_more(&mut self) {
        match self {
            Self::Number(start) => start.doubts_no_more(),
            Self::Time(start) => start.doubts_no_more(),
        }
    }

    pub(crate) fn is_refused(&mut self) -> Option<(Reference, Option<Reference>)> {
        match self {
            Self::Number(start) => start.is_refused(),
            Self::Time(start) => start.is_refused(),
        }
    }

    pub(crate) fn everything_has_gone(&mut self) -> Gap {
        match self {
            Self::Number(start) => start.everything_has_gone(),
            Self::Time(start) => start.everything_has_gone(),
        }
    }

    /// `next_found` is `None` if this event's time can't be used. At a time, there is no first event then.
    pub(crate) fn gap(&self, number: i64, next_found: Option<EventPosition>) -> Option<Gap> {
        match self {
            Self::Number(start) => start.gap(number, next_found),
            Self::Time(start) => start.gap(next_found?),
        }
    }
}
