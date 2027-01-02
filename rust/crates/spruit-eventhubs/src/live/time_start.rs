//! The rules for a read of the hub that starts at a time (ITEM-19, decision 0165), as a machine: it is told what the hub says of itself and which events
//! come, and says what follows. It asks nobody, and knows nothing of clocks.
//!
//! The program names a time and no event. So the place of the start is a number that the read works out: the one behind an event from before the time. That is the
//! files' last one, or if they have a first event of the read, the one right in front of that. Or it is one that the hub has named or given, and that has a lower number than
//! the files' first event. The greater number of the two counts. The place moves on with each of them, until the first
//! event at the time or later has come.
//!
//! The files' first event can have no higher number than the one in front of it. Then the numbers in front of it are from an older history, and say nothing of where the new
//! one begins. So none of theirs counts, and without one of the hub's, the place is 0 (decision 0193).
//!
//! If that event has a higher number than the place, only the hub can say whether something is missing. As long as it still holds an event in front of the first
//! one, that is from before the time, or the receiver would have given it. So everything in front of it was from before the time too, unless the hub's clock has gone
//! back (decision 0165).

use std::time::SystemTime;

use super::hub::Place;
use super::jump_check::Heard;
use super::number_start::{Comes, Doubt, Unusable, another_under_its_number, reference_of};
use super::reader::{LiveError, copied, event_of};
use super::silence::{Newest, newest_of};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::event::time::{FIRST, in_range, rounded_up};
use crate::partition::known_events::{KnownEvent, PassedOver};
use crate::partition::resume::Reference;
use crate::partition::{Gap, GapReason};
use crate::question::PartitionRange;

/// The first event of the read shows another history if it has a lower number than one from before the time and is later by more milliseconds than this
/// (decision 0165, point 4). Otherwise the hub's clock may have gone back.
const ANOTHER_HISTORY: i64 = 10_000;

/// What the search in the files has met, if the read uses them too. The numbers can go back from one file to the next. Then the greatest number can be that of an old event, which
/// says nothing of what is missing in front of the read (decision 0193).
#[derive(Debug, Default, Clone)]
pub(crate) struct MetInTheFiles {
    /// The last event that it has passed over, in the order of the files. So it is right in front of their first one. `None` if that one doesn't have a higher number.
    pub(crate) last: Option<Reference>,
    /// Their first event doesn't have a higher number than the one in front of it.
    pub(crate) begins_with_a_step_back: bool,
    /// Of all that it has passed over, the event with the greatest number.
    pub(crate) greatest: Option<EventPosition>,
    /// The number of their first event at the time or later.
    pub(crate) first: Option<i64>,
}

impl MetInTheFiles {
    /// The newest event from before the time that the search has passed over, if it lies behind the first event of the read and still belongs to it.
    pub(crate) fn passed_over_behind(&self, first: EventPosition) -> PassedOver {
        PassedOver {
            in_the_hub: None,
            in_the_files: (self.greatest)
                .filter(|event| belongs_to_a_read_from(first, *event))
                .map(KnownEvent::Event),
        }
    }
}

/// See the module. It ends with the first event at the time or later.
///
/// In a read that uses the files too, their first event can turn out to be the first one of the read. Whoever has this read opened decides that. So an event of
/// the hub that isn't in front of that one waits.
#[derive(Debug, Clone)]
pub(crate) struct TimeStart {
    /// An event of exactly this time is part of the read.
    time: Timestamp,
    /// Where the hub is opened, also after each break, unless it is opened at the newest known event for a look. The last answer from before the first receiver decides that.
    opens_at: Place,
    /// The newest event that the hub named in the answer that decides where it is opened, if that event is from before the time. The hub is opened there, so its number shows whether it is still the
    /// same hub.
    ahead: Option<Reference>,
    /// The number of the place as long as nothing is in front of it: the oldest number of the first answer, or 0 if the partition never had an event, or if the files begin
    /// with a step back.
    without_one_before: i64,
    /// The event with the greatest number among those before the time that the hub has named, or that were passed over. One that isn't in front of the files' first
    /// event doesn't count: it says nothing of what is missing there. Its offset is empty if it can't be used.
    before: Option<Reference>,
    files: MetInTheFiles,
    /// The event with the greatest number among those that the hub has given and that were passed over.
    passed_over: Option<EventPosition>,
    /// The newest event that the hub has named or given, if that isn't `before`.
    beyond: Option<Reference>,
    /// What the answers have named, without those that a look has refuted (decision 0188, point 2).
    heard: Heard,
    /// The greatest oldest number of the answers from before the open receiver was opened. The hub had removed everything in front of it by then.
    removed: Option<i64>,
    /// The least oldest number of all answers that count. The hub still had something from there on.
    had: Option<i64>,
    /// The least number among the events at the time or later that an answer has named as the newest one, or that a look has let go. The hub had that event.
    shown: Option<i64>,
    /// The hub has named less than it had before. So it is opened at the newest event that is known, which shows whether it is still the same hub. This
    /// stays until something has settled it, also over failed tries (decision 0180).
    doubt: Option<Doubt>,
    /// The oldest number and the newest event of an answer that names another event under the number of the known one. If a look brings the known one, nothing of the
    /// answer counts. Otherwise all of it does.
    disputed: Option<(i64, Reference)>,
    /// The number of the last event that the open receiver has given.
    last: Option<i64>,
    /// The first event at the time or later has come. From then on, no answer moves the place: one could name an event from before the time with a higher
    /// number, if the hub's clock went back.
    is_found: bool,
    /// A gap item has said that all has gone up to the next event, whichever that is.
    is_covered: bool,
}

impl TimeStart {
    /// By the first answer that counts.
    pub(super) fn found(time: Timestamp, range: &PartitionRange) -> Self {
        Self::beside(MetInTheFiles::default(), time, range)
    }

    /// The same for a read that has looked into the files.
    pub(crate) fn beside(files: MetInTheFiles, time: Timestamp, range: &PartitionRange) -> Self {
        let mut start = Self {
            time,
            opens_at: Place::Beginning,
            ahead: None,
            without_one_before: match *range {
                PartitionRange::NeverHadAnEvent => 0,
                PartitionRange::HadEvents { .. } if files.begins_with_a_step_back => 0,
                PartitionRange::HadEvents { oldest, .. } => oldest,
            },
            before: None,
            files,
            passed_over: None,
            beyond: None,
            heard: Heard::default(),
            removed: None,
            had: None,
            shown: None,
            doubt: None,
            disputed: None,
            last: None,
            is_found: false,
            is_covered: false,
        };
        start.hears(range);
        start.goes_by(range);
        start
    }

    /// This answer says where the hub is opened. One before it can have been too old for that.
    ///
    /// If the files have a first event, the hub is opened at the time, also if its newest event is from before that: it can hold some in front of theirs.
    pub(super) fn goes_by(&mut self, range: &PartitionRange) {
        // clone: an error may have to name this event.
        let newest = reference_of(range.clone());
        self.opens_at = if newest.is_some() {
            behind_the_millisecond_before(self.time)
        } else {
            Place::Beginning
        };
        self.ahead =
            newest.filter(|newest| self.files.first.is_none() && !self.has(newest.position));
        if let Some(ahead) = &self.ahead {
            self.opens_at = at(ahead);
        }
    }

    /// An answer from before the hub is opened for the first time. No look can refute it, whatever event it names.
    pub(super) fn hears_unopened(&mut self, range: &PartitionRange) {
        self.hears(range);
        self.is_not_refuted();
    }

    /// The greatest oldest number that the hub has named.
    pub(super) fn oldest(&self) -> Option<i64> {
        self.heard.oldest()
    }

    /// The gap item before this first event of the files, if the hub's oldest number is that or a greater one. Then nobody opens the hub. What it has removed counts
    /// only if an answer shows that it was still there.
    pub(super) fn gap_by_the_files(&self, first: EventPosition) -> Option<Gap> {
        let number = first.sequence_number;
        let was_there = self.shown.is_some_and(|shown| shown < number);
        let has_removed = self.had.is_some_and(|had| had < number) && number > self.number();
        (was_there || has_removed).then(|| self.unavailable(Some(first)))
    }

    pub(crate) fn time(&self) -> Timestamp {
        self.time
    }

    /// Every answer shows what the hub had, also one that is too old for its question.
    pub(crate) fn hears(&mut self, range: &PartitionRange) {
        let PartitionRange::HadEvents { oldest, .. } = *range else {
            return;
        };
        // clone: the answer goes, and an error may have to name this event.
        let Some(newest) = reference_of(range.clone()) else {
            return;
        };
        if !self.is_found && self.is_disputed(newest.position) {
            self.disputed = Some((oldest, newest));
        } else {
            self.takes(oldest, newest);
        }
    }

    /// What an answer says counts.
    fn takes(&mut self, oldest: i64, newest: Reference) {
        let position = newest.position;
        self.heard.has_named(oldest, KnownEvent::Event(position));
        self.had = self.had.into_iter().chain([oldest]).min();
        self.has_been_shown(position.sequence_number, Some(position.enqueued_time));
        if !self.is_found {
            self.meets(newest);
        }
    }

    /// What counts at the start, of all that the answers have named.
    pub(super) fn heard(&self) -> Heard {
        self.heard
    }

    /// Where the receiver begins, also after each break.
    pub(crate) fn place(&self) -> Place {
        self.looks_for().map_or_else(|| self.opens_at.clone(), at)
    }

    /// A new receiver is about to open.
    pub(crate) fn is_opened(&mut self) {
        self.goes_on_without_a_look();
        self.last = None;
        self.removed = self.heard.oldest();
    }

    /// An event has come whose three fields can be used. Whether the rest can be read makes no difference.
    ///
    /// # Errors
    ///
    /// There is no memory for a copy of the offset.
    pub(crate) fn comes(&mut self, event: EventPosition, offset: &str) -> Result<Comes, LiveError> {
        let number = event.sequence_number;
        if !self.rises_to(number) {
            return Ok(Comes::NotRising);
        }
        self.goes_on_without_a_look();
        if let Some(known) = self.looks_for() {
            let known_number = known.position.sequence_number;
            if number < known_number || number == known_number && event != known.position {
                return Ok(Comes::AnotherHistory(known.clone()));
            }
            if self.settles_the_look(number == known_number) {
                let offset = copied(offset)?;
                self.is_let_go(Reference {
                    position: event,
                    offset,
                });
                return Ok(Comes::BackToTheStart);
            }
        }
        if let Some(known) = self.contradicted_by(event) {
            return Ok(Comes::AnotherHistory(known.clone()));
        }
        if !self.has(event) {
            // clone: the message goes, and an error may have to name this event.
            let offset = copied(offset)?;
            self.is_passed_over(event);
            self.meets(Reference {
                position: event,
                offset,
            });
            return Ok(Comes::PassOver);
        }
        self.is_found = true;
        Ok(if self.waits(number) {
            Comes::FirstOnceTheHubIsAsked
        } else {
            Comes::First(self.gap(event))
        })
    }

    /// An event with this number has come, and its time or its offset can't be used. `time` is `None` if it is the time. Then nobody can say on which side
    /// of the start it lies, and the read ends.
    pub(crate) fn comes_unusable(&mut self, number: i64, time: Option<Timestamp>) -> Unusable {
        self.goes_on_without_a_look();
        let event = time.map(|enqueued_time| EventPosition {
            sequence_number: number,
            enqueued_time,
        });
        if let Some(known) = self.looks_for() {
            if let Some(another) = event.and_then(|event| another_under_its_number(known, event)) {
                return another;
            }
            if number <= known.position.sequence_number {
                // It is at or before the event that the look is for. So it doesn't show that anything has gone.
                return Unusable::Ends(None);
            }
            // A later event settles the look, whatever is wrong with it. But the next look, if there is one, needs an event that can be compared, so this one doesn't become the known one.
            if self.settles_the_look(false) {
                self.has_been_shown(number, time);
                return Unusable::BackToTheStart;
            }
        }
        let Some(event) = event else {
            return Unusable::Ends(None);
        };
        if !self.rises_to(number) {
            return Unusable::NotRising;
        }
        if self.contradicted_by(event).is_some() {
            // Without an offset, an event is compared only with one that the hub has named or given under the same number (ITEM-18, decision 0182, point 3). One of the files
            // from before the time, or another number, shows nothing then.
            let mut of_the_hub = [&self.ahead, &self.before].into_iter().flatten();
            return of_the_hub
                .find_map(|known| another_under_its_number(known, event))
                .unwrap_or(Unusable::Ends(None));
        }
        if !self.has(event) {
            self.is_passed_over(event);
            self.meets(Reference {
                position: event,
                offset: String::new(),
            });
            return Unusable::PassOver;
        }
        self.is_found = true;
        if self.waits(number) {
            Unusable::EndsOnceTheHubIsAsked
        } else {
            Unusable::Ends(self.gap(event))
        }
    }

    /// A message behind the event that has settled a look, from the same delivery. The hub has returned it, so its event is known (ITEM-18, "A silent live link").
    /// Nothing of the delivery comes out, so one that can't be used ends nothing here.
    ///
    /// # Errors
    ///
    /// There is no memory for a copy of the offset.
    pub(super) fn lets_go(&mut self, message: &[u8]) -> Result<(), LiveError> {
        match event_of(message) {
            Ok(event) => self.is_let_go(event),
            Err(LiveError::Event {
                sequence_number: Some(number),
                enqueued_time,
                ..
            }) => self.has_been_shown(number, enqueued_time),
            Err(LiveError::Event { .. }) => {}
            Err(error @ LiveError::Memory(_)) => return Err(error),
        }
        Ok(())
    }

    /// Nothing has come for the silence time, and the hub has said this, which [`Self::hears`] has been told already (decision 0165, point 5). `Later`: it has
    /// named an event at the time or later. `Unclear`: it has named less than before, or another event under the same number.
    pub(super) fn judges(&self, answer: &PartitionRange) -> Newest {
        let named = newest_of(answer);
        let is_less = self.known().is_some_and(|Reference { position, .. }| {
            named.is_none_or(|named| {
                named.sequence_number < position.sequence_number
                    || named.sequence_number == position.sequence_number && named != *position
            })
        });
        // An event from before the time has moved the place behind it already, but not if it has the greatest number there is.
        let begins_the_read =
            |named: EventPosition| self.has(named) && named.sequence_number >= self.number();
        if is_less {
            Newest::Unclear
        } else if named.is_some_and(begins_the_read) {
            Newest::Later
        } else {
            Newest::Known
        }
    }

    /// The hub has named less than before. From here on, it is opened at the newest event that is known.
    pub(crate) fn doubts(&mut self, answer: PartitionRange) {
        self.doubt = Some(Doubt(reference_of(answer)));
    }

    /// If the hub is opened because of a doubt, this is what it had named then.
    pub(crate) fn is_looking(&self) -> Option<Option<EventPosition>> {
        self.doubt.as_ref().map(Doubt::named)
    }

    /// A receiver has brought nothing, and that is no failed try, since an item covers everything up to the next event. So nothing has to be found out.
    pub(crate) fn doubts_no_more(&mut self) {
        self.doubt = None;
        self.is_not_refuted();
    }

    /// The hub refuses the place. If there was a doubt, it hasn't come to the newest event that is known, so it has another history. These are that event and
    /// what the hub names now.
    pub(crate) fn is_refused(&mut self) -> Option<(Reference, Option<Reference>)> {
        let Doubt(now) = self.doubt.take()?;
        Some((self.known()?.clone(), now))
    }

    /// All at the time or later that the hub has named has gone. This is the gap item for it. It covers everything up to the next event.
    pub(crate) fn everything_has_gone(&mut self) -> Gap {
        self.is_covered = true;
        self.unavailable(None)
    }

    /// The gap item before the first event, once the hub has been asked, or if it needn't be. `None` if nothing shows that something is missing.
    ///
    /// The hub's oldest number is held against that event, and not against the place: what the hub still holds in front of the event is from before the time.
    pub(crate) fn gap(&self, first: EventPosition) -> Option<Gap> {
        let number = first.sequence_number;
        let holds_nothing_before = (self.heard.oldest()).is_some_and(|oldest| oldest >= number);
        let was_there = self.shown.is_some_and(|shown| shown < number);
        let is_missing = was_there || holds_nothing_before && number > self.number();
        (is_missing && !self.is_covered).then(|| self.unavailable(Some(first)))
    }

    /// As at a number. An event from before the time, or without one, is no first event.
    pub(super) fn known_gap(&self, first: EventPosition) -> Option<Gap> {
        let was_there = (self.shown).is_some_and(|shown| shown < first.sequence_number);
        (was_there && self.has(first) && !self.is_covered).then(|| self.unavailable(Some(first)))
    }

    fn unavailable(&self, next_found: Option<EventPosition>) -> Gap {
        Gap {
            reason: GapReason::StartUnavailable {
                requested: self.number(),
            },
            last_known: None,
            next_found,
        }
    }

    /// The number of the place.
    fn number(&self) -> i64 {
        self.in_front().map_or(self.without_one_before, |before| {
            before.position.sequence_number.saturating_add(1)
        })
    }

    /// The event behind which the place is: the last one of the files, or one that the hub has named or given from before the time and in front of the files' first event, if that has
    /// a greater number.
    fn in_front(&self) -> Option<&Reference> {
        let number = |event: &Reference| event.position.sequence_number;
        let of_the_hub = self.before.as_ref();
        (self.files.last.as_ref())
            .filter(|event| of_the_hub.is_none_or(|before| number(event) > number(before)))
            .or(of_the_hub)
    }

    fn is_in_front_of_the_files(&self, number: i64) -> bool {
        self.files.first.is_none_or(|first| number < first)
    }

    /// Whether the first event of the hub comes out only later, if at all.
    fn waits(&self, number: i64) -> bool {
        self.needs_the_hubs_word(number) || !self.is_in_front_of_the_files(number)
    }

    /// Whether something can be missing in front of a first event with this number.
    pub(super) fn needs_the_hubs_word(&self, number: i64) -> bool {
        number > self.number() && !self.is_covered
    }

    /// Whether an event of this time belongs to the read, if it is the first one.
    pub(super) fn has(&self, event: EventPosition) -> bool {
        event.enqueued_time >= self.time
    }

    fn rises_to(&mut self, number: i64) -> bool {
        let rises = self.last.is_none_or(|last| number > last);
        if rises {
            self.last = Some(number);
        }
        rises
    }

    /// The newest event that the hub has named or given.
    fn known(&self) -> Option<&Reference> {
        let [before, beyond] = [&self.before, &self.beyond].map(Option::as_ref);
        let number = |event: &Reference| event.position.sequence_number;
        // If both have one number, `beyond` was there first.
        beyond
            .filter(|beyond| before.is_none_or(|before| number(beyond) >= number(before)))
            .or(before)
    }

    /// The event at which the hub is opened because of a doubt.
    fn looks_for(&self) -> Option<&Reference> {
        self.known().filter(|_| self.doubt.is_some())
    }

    /// The doubt is over. Whether the hub has to be opened at the place of the start again: not if the look and the read begin at the same event (decision
    /// 0185).
    fn settles_the_look(&mut self, is_the_known_event: bool) -> bool {
        self.doubt = None;
        if is_the_known_event {
            self.disputed = None;
        } else {
            self.is_not_refuted();
        }
        self.known().map(at).as_ref() != Some(&self.opens_at)
    }

    /// An event has come, or a new receiver opens. If an answer was there with the event, or as the last receiver ended, nobody has judged it, and no look
    /// follows. So nothing can refute it.
    fn goes_on_without_a_look(&mut self) {
        if self.doubt.is_none() {
            self.is_not_refuted();
        }
    }

    /// The known event hasn't come, so the disputed answer can have been right.
    fn is_not_refuted(&mut self) {
        if let Some((oldest, newest)) = self.disputed.take() {
            self.takes(oldest, newest);
        }
    }

    /// A look has given this event, and the hub has to give it again. So it is known, but it doesn't move the place.
    fn is_let_go(&mut self, event: Reference) {
        let position = event.position;
        self.has_been_shown(position.sequence_number, Some(position.enqueued_time));
        let number = event.position.sequence_number;
        if (self.known()).is_none_or(|known| number > known.position.sequence_number) {
            self.beyond = Some(event);
        }
    }

    /// The hub has named an event with this number, or given it to a look. If it is from the time on, the first event may not have a higher number without a sign.
    /// The time is `None` if it can't be used. Then nobody can tell, so the event counts if it lies behind the known one (decision 0188, point 1).
    fn has_been_shown(&mut self, number: i64, enqueued_time: Option<Timestamp>) {
        let is_behind_the_known =
            || (self.known()).is_none_or(|known| number > known.position.sequence_number);
        if enqueued_time.map_or_else(is_behind_the_known, |time| time >= self.time) {
            self.shown = self.shown.into_iter().chain([number]).min();
        }
    }

    /// Whether this is another event under the number of the newest known one.
    fn is_disputed(&self, event: EventPosition) -> bool {
        self.known().is_some_and(|Reference { position, .. }| {
            position.sequence_number == event.sequence_number && *position != event
        })
    }

    fn is_passed_over(&mut self, event: EventPosition) {
        if (self.passed_over).is_none_or(|last| event.sequence_number > last.sequence_number) {
            self.passed_over = Some(event);
        }
    }

    /// The same as [`MetInTheFiles::passed_over_behind`], with what the hub has given. What it has only named counts by itself, and pushes none of these out of its place.
    pub(super) fn passed_over_behind(&self, first: EventPosition) -> PassedOver {
        PassedOver {
            in_the_hub: (self.passed_over)
                .filter(|event| belongs_to_a_read_from(first, *event))
                .map(KnownEvent::Event),
            ..self.files.passed_over_behind(first)
        }
    }

    /// The hub has named this event, or it is being passed over.
    fn meets(&mut self, event: Reference) {
        let is_above = |known: Option<&Reference>| {
            known
                .is_none_or(|known| event.position.sequence_number > known.position.sequence_number)
        };
        if !self.has(event.position)
            && self.is_in_front_of_the_files(event.position.sequence_number)
        {
            if is_above(self.before.as_ref()) {
                self.before = Some(event);
            }
        } else if is_above(self.known()) {
            self.beyond = Some(event);
        }
    }

    /// The known event beside which this one can't stand, if the hub has another history now.
    fn contradicted_by(&self, event: EventPosition) -> Option<&Reference> {
        let is_another = |ahead: &&Reference| {
            ahead.position.sequence_number == event.sequence_number && ahead.position != event
        };
        if let Some(ahead) = self.ahead.as_ref().filter(is_another) {
            return Some(ahead);
        }
        if !self.has(event) {
            return None;
        }
        if (self.removed).is_some_and(|removed| event.sequence_number < removed) {
            // The hub had no event with that number any more.
            return self.in_front().or_else(|| self.known());
        }
        self.in_front().filter(|Reference { position, .. }| {
            let [before, now] =
                [*position, event].map(|event| event.enqueued_time.unix_milliseconds());
            event.sequence_number == position.sequence_number
                || event.sequence_number < position.sequence_number
                    && now.saturating_sub(before) > ANOTHER_HISTORY
        })
    }
}

/// The time at which a program wants to start, as the first whole millisecond that isn't before it, or the first one of the year 1 if it is before that. `None`
/// behind the year 9999: no event can have such a time, so the hub needn't be asked.
pub(crate) fn first_millisecond(time: SystemTime) -> Option<Timestamp> {
    let milliseconds = rounded_up(time).max(FIRST);
    in_range(milliseconds).then(|| Timestamp::new(milliseconds))
}

/// Whether an event from before the time belongs to a read that begins with `first`: it lies behind that, as every later event of the read does. But one that is much older is
/// from another history (decision 0191, point 2).
fn belongs_to_a_read_from(first: EventPosition, event: EventPosition) -> bool {
    let [passed, first_at] = [event, first].map(|event| event.enqueued_time.unix_milliseconds());
    event.sequence_number > first.sequence_number
        && first_at.saturating_sub(passed) <= ANOTHER_HISTORY
}

/// The hub is opened at this event.
fn at(event: &Reference) -> Place {
    Place::AtNumber(event.position.sequence_number)
}

/// The hub can leave out an event of exactly the time that it is asked for. It counts from 1970, so for a time up to then it is asked for all that it holds.
fn behind_the_millisecond_before(time: Timestamp) -> Place {
    match time.unix_milliseconds().checked_sub(1) {
        Some(before @ 0..) => Place::BehindTime(Timestamp::new(before)),
        Some(_) | None => Place::Beginning,
    }
}
