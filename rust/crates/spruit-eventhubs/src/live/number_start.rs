//! The rules for a read of the hub that starts at a sequence number (ITEM-19, decision 0161), as a machine: it is told what the hub says of itself and
//! which events come, and says what follows. It asks nobody, and knows nothing of clocks.
//!
//! A start at the newest event is one at the number behind that event. Only the hub can say which one that is. So a start is a [`SoughtStart`] until a
//! useful answer has come, and that answer makes it a [`NumberStart`]. From then on its number stands: if it moved on with a later answer, the events between the two
//! would be missing without a sign.
//!
//! Numbers have holes. So if the first event has a higher number than the one asked for, the answers of the hub decide whether events may be missing. They
//! can't always tell: if the number was in a hole, and the hub has since removed everything before that, a gap item comes although nothing is missing.

use std::cmp::Ordering;
use std::fmt;

use super::hub::Place;
use super::silence::{Newest, newest_of};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::resume::Reference;
use crate::partition::{Gap, GapReason, Start};
use crate::question::PartitionRange;

/// Where the program wants the read to start.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Wanted {
    /// With the first event that has this number or a higher one.
    Number(i64),
    /// With the first event behind the newest one.
    Newest,
    /// With the first event of this time or later. `time_start.rs` has the rules for it.
    Time(Timestamp),
}

impl Wanted {
    /// The same start, as one that a read of files has too.
    pub(crate) fn start(self) -> Start {
        match self {
            Self::Number(number) => Start::AtNumber(number),
            Self::Newest => Start::Newest,
            Self::Time(time) => Start::AtTime(time.unix_milliseconds()),
        }
    }
}

impl fmt::Display for Wanted {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Number(number) => write!(f, "the sequence number {number}"),
            Self::Newest => f.write_str("the newest event"),
            Self::Time(time) => write!(f, "the time {time}"),
        }
    }
}

/// A start for which no useful answer of the hub has come yet.
#[derive(Debug, Clone, Copy)]
pub(crate) struct SoughtStart(Sought);

#[derive(Debug, Clone, Copy)]
enum Sought {
    Number(i64),
    Newest,
}

impl SoughtStart {
    /// `None` if no event can have that number, so the hub needn't be asked. A start behind a number is one at the next.
    pub(crate) fn at(number: Option<i64>) -> Option<Self> {
        (number.filter(|&number| number >= 0)).map(|number| Self(Sought::Number(number)))
    }

    pub(crate) fn newest() -> Self {
        Self(Sought::Newest)
    }

    pub(crate) fn wanted(self) -> Wanted {
        match self.0 {
            Sought::Number(number) => Wanted::Number(number),
            Sought::Newest => Wanted::Newest,
        }
    }

    /// The first answer that counts. It decides where the hub is opened, for the whole look. `None` if the start lies behind the newest event, and that one has
    /// the highest possible number.
    pub(crate) fn found(self, range: PartitionRange) -> Option<NumberStart> {
        let asked_for = match (self.0, &range) {
            (Sought::Number(number), _) => number,
            (Sought::Newest, PartitionRange::HadEvents { newest, .. }) => newest.checked_add(1)?,
            (Sought::Newest, PartitionRange::NeverHadAnEvent) => 0,
        };
        let mut start = NumberStart {
            wanted: self.wanted(),
            asked_for,
            newest: None,
            oldest: None,
            named: None,
            doubt: None,
            before: None,
            is_covered: false,
        };
        start.hears(&range);
        start.newest = reference_of(range);
        Some(start)
    }
}

/// See the module. It ends with the first event from the number on.
#[derive(Debug, Clone)]
pub(crate) struct NumberStart {
    wanted: Wanted,
    /// The number that the program has asked for, or the one behind the newest event.
    asked_for: i64,
    /// The newest event that the hub named when the reader looked for the start. `None` if the partition never had one.
    newest: Option<Reference>,
    /// The greatest oldest number of all answers. Within one history it never falls, so a lower one is older.
    oldest: Option<i64>,
    /// The least number that any answer has named, as the oldest or the newest, of those from the number asked for on. The hub had an event there.
    named: Option<i64>,
    /// The hub has named less than its newest event from before. So it is opened at that one, which shows whether it is still the same hub. This stays until
    /// something has settled it, also over failed tries: at the start itself, another hub could give events of its own without a sign. Under an open gap item
    /// they aren't without a sign, so there it ends with a receiver that brings nothing.
    doubt: Option<Doubt>,
    /// The number of the last event that the open receiver has given.
    before: Option<i64>,
    /// A gap item has said that all has gone up to the next event, whichever that is.
    is_covered: bool,
}

/// What the hub has named in the place of its newest event from before. `None` if it says that the partition never had one.
#[derive(Debug, Clone)]
pub(super) struct Doubt(pub(super) Option<Reference>);

impl Doubt {
    pub(super) fn named(&self) -> Option<EventPosition> {
        self.0.as_ref().map(|named| named.position)
    }
}

/// What follows from an event.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Comes {
    /// It is from before the start. It gives no item, repairs nothing, and doesn't count for the merge time.
    PassOver,
    /// The read begins with it, behind this gap item if there is one. At a number, there is none here.
    First(Option<Gap>),
    /// The read begins with it, but first the hub has to say how far it has removed events. An answer helps only if its newest number reaches this event, and
    /// the greatest that an earlier answer has named.
    FirstOnceTheHubIsAsked,
    /// It can't stand beside this one, which the reader knows. So the hub has another history. That is so too if the hub was opened at this one and gives one from
    /// before it (decision 0180, point 2).
    AnotherHistory(Reference),
    /// The hub is the same as before, or nobody can tell. It has to be opened at the place of the start again: it can still hold events before this one.
    BackToTheStart,
    /// Its number isn't greater than that of the event before it.
    NotRising,
}

/// What follows from an event whose time or offset can't be used.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Unusable {
    /// As for any other event, but the offset of this one can't be used (decision 0182, point 3).
    AnotherHistory {
        known: Reference,
        found: EventPosition,
    },
    /// Its error ends the read, behind this gap item if there is one. At a number, there is none here.
    Ends(Option<Gap>),
    /// The same, but first the hub has to say how far it has removed events.
    EndsOnceTheHubIsAsked,
    /// As for any other event.
    PassOver,
    /// As for any other event.
    BackToTheStart,
    /// As for any other event.
    NotRising,
}

impl NumberStart {
    /// The number that the program has asked for, or the one behind the newest event.
    pub(super) fn first_number(&self) -> i64 {
        self.asked_for
    }

    pub(crate) fn wanted(&self) -> Wanted {
        self.wanted
    }

    /// Every answer shows what the hub had, also one that is too old for its question (decision 0164, point 8).
    pub(crate) fn hears(&mut self, range: &PartitionRange) {
        let &PartitionRange::HadEvents { oldest, newest, .. } = range else {
            return;
        };
        self.oldest = self.oldest.max(Some(oldest));
        let from_the_start = [oldest, newest]
            .into_iter()
            .filter(|&number| number >= self.asked_for);
        self.named = self.named.into_iter().chain(from_the_start).min();
    }

    /// The answer that counts, if the ones before it were too old for what the read needs. The start goes by its newest event.
    pub(crate) fn goes_by(&mut self, range: PartitionRange) {
        self.newest = reference_of(range);
    }

    /// Where the receiver begins, also after each break. A hub refuses a number that it hasn't come to. So for one that lies ahead, it is opened at its
    /// newest event, which also shows whether the hub is still the same. So it is if there is a doubt about that.
    pub(crate) fn place(&self) -> Place {
        let Some(newest) = &self.newest else {
            return Place::Beginning;
        };
        let newest = newest.position.sequence_number;
        Place::AtNumber(if self.doubt.is_some() {
            newest
        } else {
            newest.min(self.asked_for)
        })
    }

    /// A new receiver is about to open.
    pub(crate) fn is_opened(&mut self) {
        self.before = None;
    }

    /// An event has come whose three fields can be used. Whether the rest can be read makes no difference.
    pub(crate) fn comes(&mut self, event: EventPosition) -> Comes {
        let number = event.sequence_number;
        if self.before.is_some_and(|before| number <= before) {
            return Comes::NotRising;
        }
        self.before = Some(number);
        let is_doubted = self.doubt.is_some();
        if let Some(newest) = &self.newest {
            let is_another = newest.position.sequence_number == number && newest.position != event;
            // At a start that the hub had come to, its newest event is one like any other. That is different if there is a doubt.
            if is_another && (is_doubted || number < self.asked_for) {
                return Comes::AnotherHistory(newest.clone());
            }
            if is_doubted {
                if number < newest.position.sequence_number {
                    return Comes::AnotherHistory(newest.clone());
                }
                self.doubt = None;
                if self.asked_for < newest.position.sequence_number {
                    return Comes::BackToTheStart;
                }
            }
        }
        match number.cmp(&self.asked_for) {
            Ordering::Less => Comes::PassOver,
            Ordering::Greater if !self.is_covered => Comes::FirstOnceTheHubIsAsked,
            Ordering::Equal | Ordering::Greater => Comes::First(None),
        }
    }

    /// An event with this number has come, and its time or its offset can't be used. `time` is `None` if it is the time.
    pub(crate) fn comes_unusable(&mut self, number: i64, time: Option<Timestamp>) -> Unusable {
        let another = self.another_newest(number, time);
        let newest = (self.newest.as_ref()).map(|newest| newest.position.sequence_number);
        if let Some(newest) = newest.filter(|_| self.doubt.is_some()) {
            if let Some(another) = another {
                return another;
            }
            if number <= newest {
                // It is at or before the event that the look is for. So it doesn't show that anything from the start on has gone.
                return Unusable::Ends(None);
            }
            self.doubt = None;
            if self.asked_for < newest {
                return Unusable::BackToTheStart;
            }
        }
        if self.before.is_some_and(|before| number <= before) {
            return Unusable::NotRising;
        }
        self.before = Some(number);
        match number.cmp(&self.asked_for) {
            // Only under the number of the newest event does its time matter.
            Ordering::Less => another.unwrap_or(Unusable::PassOver),
            Ordering::Greater if !self.is_covered => Unusable::EndsOnceTheHubIsAsked,
            Ordering::Equal | Ordering::Greater => Unusable::Ends(None),
        }
    }

    /// What follows if this event has the number of the newest one. `None` if it is that one, or has another number. Without a time, nobody can tell, and its own error
    /// ends the read.
    ///
    /// The newest one always has an offset here: an answer without one is refused (`question/answer.rs`).
    fn another_newest(&self, number: i64, time: Option<Timestamp>) -> Option<Unusable> {
        let known =
            (self.newest.as_ref()).filter(|newest| newest.position.sequence_number == number)?;
        let Some(enqueued_time) = time else {
            return Some(Unusable::Ends(None));
        };
        another_under_its_number(
            known,
            EventPosition {
                sequence_number: number,
                enqueued_time,
            },
        )
    }

    /// Nothing has come for the silence time, and the hub has said this (decision 0166, point 8). `Later`: it has named an event from the start on.
    /// `Unclear`: it has named less than when the reader looked.
    pub(super) fn judges(&self, answer: &PartitionRange) -> Newest {
        let named = newest_of(answer).map(|named| named.sequence_number);
        let newest = (self.newest.as_ref()).map(|newest| newest.position.sequence_number);
        if named < newest {
            Newest::Unclear
        } else if named.is_some_and(|named| named >= self.asked_for) {
            Newest::Later
        } else {
            Newest::Known
        }
    }

    /// The two events, if the hub names another one under the number of its newest one from before.
    pub(crate) fn is_another_history(
        &self,
        answer: &PartitionRange,
    ) -> Option<(Reference, Reference)> {
        let (before, now) = (self.newest.as_ref()?, newest_of(answer)?);
        let is_another =
            before.position.sequence_number == now.sequence_number && before.position != now;
        let now = is_another.then(|| reference_of(answer.clone())).flatten()?;
        Some((before.clone(), now))
    }

    /// The hub has named less than before. From here on, it is opened at its newest event from then.
    pub(crate) fn doubts(&mut self, answer: PartitionRange) {
        self.doubt = Some(Doubt(reference_of(answer)));
    }

    /// If the hub is opened because of a doubt, this is what it had named then. A receiver that brings nothing doesn't settle that, unless
    /// an open gap item covers the start (`doubts_no_more`).
    pub(crate) fn is_looking(&self) -> Option<Option<EventPosition>> {
        self.doubt.as_ref().map(Doubt::named)
    }

    /// A receiver has brought nothing, and that is no failed try, since an item covers everything up to the next event. So nothing has to be found out.
    pub(crate) fn doubts_no_more(&mut self) {
        self.doubt = None;
    }

    /// The hub refuses the place of its newest event from before. If there was a doubt, it hasn't come to that one yet, so it has another history. These are
    /// that event and what it names now.
    pub(crate) fn is_refused(&mut self) -> Option<(Reference, Option<Reference>)> {
        let Doubt(now) = self.doubt.take()?;
        Some((self.newest.take()?, now))
    }

    /// All from the start on that the hub has named has gone. This is the gap item for it. It covers everything up to the next event.
    pub(crate) fn everything_has_gone(&mut self) -> Gap {
        self.is_covered = true;
        self.unavailable(None)
    }

    /// The gap item before the first event, once the hub has been asked. `None` if that event has the number asked for, or if each oldest number is below that
    /// one and no answer has named an event from there up to this one: then nothing shows that the hub has removed it.
    /// `next_found` is `None` if this event's time can't be used.
    pub(crate) fn gap(&self, number: i64, next_found: Option<EventPosition>) -> Option<Gap> {
        // The receiver has gone past the number, so a hub that names just that one no longer holds it either.
        let is_removed = self.oldest.is_some_and(|oldest| oldest >= self.asked_for);
        let was_there = self.named.is_some_and(|named| named < number);
        (number > self.asked_for && (is_removed || was_there)).then(|| self.unavailable(next_found))
    }

    /// The greatest oldest number that the hub has named.
    pub(crate) fn oldest(&self) -> Option<i64> {
        self.oldest
    }

    /// The gap item before the first event of the files, if the hub holds nothing in front of that one. Then the files alone decide, unless an answer has named
    /// an event from the number asked for up to there (decision 0164, points 4 and 8).
    pub(crate) fn gap_by_the_files(
        &self,
        first: EventPosition,
        is_before_them: bool,
    ) -> Option<Gap> {
        let was_there = self
            .named
            .is_some_and(|named| named < first.sequence_number);
        (is_before_them || was_there).then(|| self.unavailable(Some(first)))
    }

    /// The gap item before this first event as far as no other answer is needed for it: the hub had named an event from the number asked for on, and has gone past that one.
    pub(super) fn known_gap(&self, number: i64, next_found: Option<EventPosition>) -> Option<Gap> {
        let was_there = self.named.is_some_and(|named| named < number);
        (was_there && !self.is_covered).then(|| self.unavailable(next_found))
    }

    fn unavailable(&self, next_found: Option<EventPosition>) -> Gap {
        Gap {
            reason: GapReason::StartUnavailable {
                requested: self.asked_for,
            },
            last_known: None,
            next_found,
        }
    }
}

/// What follows from an event whose offset can't be used if it is another one under the number of the known event. Its time shows that, so the error does without the offset.
/// But the known event has to be whole. At a start at a time, its offset is empty if it can't be used.
pub(super) fn another_under_its_number(
    known: &Reference,
    found: EventPosition,
) -> Option<Unusable> {
    let is_another = known.position.sequence_number == found.sequence_number
        && known.position != found
        && !known.offset.is_empty();
    // clone: the error names the known event, and ends the read.
    is_another.then(|| Unusable::AnotherHistory {
        known: known.clone(),
        found,
    })
}

/// The newest event that the hub names.
pub(crate) fn reference_of(range: PartitionRange) -> Option<Reference> {
    let position = newest_of(&range)?;
    let PartitionRange::HadEvents { offset, .. } = range else {
        return None;
    };
    Some(Reference { position, offset })
}
