//! What a read does until the first event of a start at a sequence number, at the newest event or at a time has come out (decisions 0161, 0165, 0166 and 0176).
//!
//! It asks the hub how far the partition goes before it opens it. If the first event has a higher number than the start, the read asks for the hub's oldest
//! number before that event comes out, unless a gap item covers the start already. `number_start.rs` and `time_start.rs` have the rules. At a time, the
//! number of the start is the place that the read works out.

use std::time::Duration;

use super::{
    HubHasGoneBack, HubMismatch, HubMismatchWithoutOffset, HubStart, Link, LiveRead, LiveReadError,
    NoRange, NotUseful, RepeatedQuestion, Said, SoughtHubStart, why_it_ends,
};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::hub_tries::HubAccess;
use crate::live::number_start::{Comes, SoughtStart, Unusable, Wanted};
use crate::live::reader::{LiveError, LiveFault, copied};
use crate::live::silence::{LastEvent, Newest, newest_of};
use crate::live::steps::{Arrival, LiveStart, Then};
use crate::partition::first_checkpoint::FirstCheckpoint;
use crate::partition::resume::Reference;
use crate::partition::which_error::first_of;
use crate::partition::{Gap, GapReason, Item};
use crate::question::PartitionRange;

/// The first event of the read. It waits until the hub has said what is missing before it.
pub(super) struct FirstEvent {
    pub(super) number: i64,
    /// What a gap item before it names. `None` if its time can't be used.
    pub(super) next_found: Option<EventPosition>,
    /// What comes for it: the event itself, a gap item in its place, or the error that ends the read.
    pub(super) item: Result<Item, LiveReadError>,
}

/// Every answer shows what the hub had, whatever the question was for.
pub(super) fn hears(number: &mut Option<HubStart>) -> impl FnMut(&PartitionRange) {
    |range| {
        if let Some(number) = number {
            number.hears(range);
        }
    }
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// The read starts at a number, or at the newest event (ITEM-19). From its first event on, it is as one from the earliest event. The rest is as at
    /// [`Self::new`].
    pub(crate) fn at_a_number(
        partition: P,
        start: SoughtStart,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let from = LiveStart::Earliest;
        Self {
            sought_start: Some(SoughtHubStart::Number(start)),
            first_checkpoint: FirstCheckpoint::of(start.wanted().start()),
            ..Self::new(partition, from, max_map_entries, answer_time, access)
        }
    }

    /// The read starts with the first event of this time or later (ITEM-19). The rest is as at [`Self::at_a_number`].
    pub(crate) fn at_a_time(
        partition: P,
        time: Timestamp,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let from = LiveStart::Earliest;
        Self {
            sought_start: Some(SoughtHubStart::Time(time)),
            first_checkpoint: FirstCheckpoint::of(Wanted::Time(time).start()),
            ..Self::new(partition, from, max_map_entries, answer_time, access)
        }
    }

    /// Either of the two, for whoever has this read opened, gives its items out, and keeps the first checkpoint.
    pub(crate) fn at_a_sought_start(
        partition: P,
        start: SoughtHubStart,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let limit = max_map_entries;
        let read = match start {
            SoughtHubStart::Number(start) => {
                Self::at_a_number(partition, start, limit, answer_time, access)
            }
            SoughtHubStart::Time(time) => {
                Self::at_a_time(partition, time, limit, answer_time, access)
            }
        };
        Self {
            first_checkpoint: FirstCheckpoint::kept_elsewhere(),
            ..read
        }
    }

    /// The same, if whoever has this read opened knows already how far the partition goes. The hub is opened at once.
    pub(crate) fn at_a_found_start(
        partition: P,
        start: HubStart,
        max_map_entries: u64,
        answer_time: Duration,
        access: HubAccess,
    ) -> Self {
        let from = LiveStart::Earliest;
        Self {
            number: Some(start),
            ..Self::inside_another(partition, from, max_map_entries, answer_time, access)
        }
    }

    /// At a start at a time, takes what this read knows of it while its first event waits. Whoever has this read opened goes on with that, and this read is over.
    pub(crate) fn gives_back_the_time(&mut self) -> Option<HubStart> {
        (self.number.take()).filter(|start| matches!(start, HubStart::Time(_)))
    }

    /// Asks how far the partition goes. The hub is opened only after that.
    pub(super) async fn looks_for_the_start(&mut self, start: SoughtHubStart) {
        let question =
            (self.question).get_or_insert_with(|| RepeatedQuestion::begins(&self.partition, None));
        let heard = self.jumps.heard();
        let outcome = question
            .ends(&self.partition, self.answer_time, heard, |_| ())
            .await;
        self.question = None;
        let why = match outcome {
            Ok(Ok(useful)) => {
                if start.wanted() == Wanted::Newest {
                    // The start keeps the event for its own comparisons, so this is a copy.
                    match newest_event_of(&useful.range) {
                        Ok(Some(newest)) => self.first_checkpoint.is_behind(newest),
                        Ok(None) => self.first_checkpoint.is_at_the_earliest(),
                        Err(error) => return self.fails(error.into()),
                    }
                }
                if let Some(number) = start.found(useful.range) {
                    // What is before the start isn't to come, and takes no place of what is.
                    if let Some(first) = number.first_number() {
                        heard.starts_behind(first.saturating_sub(1));
                    }
                    self.sought_start = None;
                    self.number = Some(number);
                    return;
                }
                // The hub names an event behind which there can be none.
                NotUseful::Failed(NoRange::NotValid)
            }
            Ok(Err(why)) => why,
            Err(why) => NotUseful::Failed(why),
        };
        self.does_not_start(start.wanted(), None, why);
    }

    /// Finds out whether something is missing before the first event. Its gap item, if one is due, and the event become ready together.
    pub(super) async fn settles_the_first_event(&mut self) {
        let Some(first) = &self.first_event else {
            return;
        };
        let first_found = first.number;
        let question = (self.question)
            .get_or_insert_with(|| RepeatedQuestion::begins(&self.partition, Some(first_found)));
        // Only the answers that count at the start count. If this future is dropped, the start still has them.
        let all = self.jumps.heard();
        let mut counted = (self.number.as_ref()).map_or(*all, |number| number.heard(all));
        let each = |range: &PartitionRange| {
            all.takes(range);
            hears(&mut self.number)(range);
        };
        let outcome = question
            .ends(&self.partition, self.answer_time, &mut counted, each)
            .await;
        self.question = None;
        let (Some(first), Some(number)) = (self.first_event.take(), self.number.take()) else {
            return;
        };
        let why = match outcome {
            Ok(Ok(_)) => None,
            Ok(Err(why)) => Some(why),
            Err(why) => Some(NotUseful::Failed(why)),
        };
        if let Some(why) = why {
            let gap = number.known_gap(first_found, first.next_found);
            self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
            return self.does_not_start(number.wanted(), Some(first_found), why);
        }
        let gap = number.gap(first_found, first.next_found);
        // Without a place, its error ends the read.
        if let Some(first) = first.next_found {
            self.start_is_over(&number, first);
        }
        self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
        match first.item {
            Ok(item) => self.ready.push_back(Ok(item)),
            Err(error) => self.fails(error),
        }
    }

    /// The read ends at its first event. What earlier answers show to be missing in front of that one is settled, and a new read may not learn of it (decision 0200, point 5).
    pub(super) fn known_to_be_missing(&self) -> Option<Gap> {
        let start = self.number.as_ref()?;
        let (number, place) = match (&self.first_event, self.ends_at) {
            (Some(first), _) => (first.number, first.next_found),
            (None, at) => (at?.number?, at?.position),
        };
        start.known_gap(number, place)
    }

    /// From here on, the usual rules hold. An answer that a look has refuted counts for nothing there either (decision 0191, point 4).
    fn start_is_over(&mut self, number: &HubStart, first: EventPosition) {
        let heard = self.jumps.heard();
        *heard = number.heard(heard);
        self.steps.are_passed_over(number.passed_over_behind(first));
    }

    /// The hub hasn't said what the start needs. No event comes out.
    fn does_not_start(&mut self, requested: Wanted, first_found: Option<i64>, why: NotUseful) {
        let error = match why {
            NotUseful::Failed(NoRange::StrategyPanicked(panic)) => {
                LiveReadError::StrategyPanicked(panic)
            }
            why @ (NotUseful::Failed(_) | NotUseful::TooOld | NotUseful::NoneCame) => {
                LiveReadError::NotStarted {
                    requested,
                    first_found,
                    why,
                }
            }
        };
        self.fails_behind(error, None);
    }

    /// The time or the offset of an event can't be used, before the first one has come out.
    pub(super) fn cannot_use_at_the_start(
        &mut self,
        error: LiveError,
    ) -> Result<(), LiveReadError> {
        let LiveError::Event {
            sequence_number: Some(number),
            enqueued_time,
            ..
        } = error
        else {
            self.has_answered()?;
            return Err(error.into());
        };
        match (self.number.as_mut()).map(|start| start.comes_unusable(number, enqueued_time)) {
            Some(Unusable::PassOver) => self.passes_over(),
            Some(Unusable::BackToTheStart) => self.goes_back_to_the_start()?,
            Some(Unusable::EndsOnceTheHubIsAsked) => {
                self.has_answered()?;
                self.first_event = Some(FirstEvent {
                    number,
                    next_found: enqueued_time.map(|enqueued_time| EventPosition {
                        sequence_number: number,
                        enqueued_time,
                    }),
                    item: Err(error.into()),
                });
            }
            Some(Unusable::NotRising) => {
                let error = LiveReadError::Message(LiveError::Event {
                    fault: LiveFault::SequenceNumberNotRising,
                    sequence_number: Some(number),
                    enqueued_time,
                });
                return Err(first_of(error, self.has_answered().err()));
            }
            Some(Unusable::AnotherHistory {
                known: expected,
                found,
            }) => {
                let error = Box::new(HubMismatchWithoutOffset { expected, found }).into();
                self.ready.push_back(Ok(Item::Gap(ANOTHER_HISTORY)));
                return Err(first_of(error, self.has_answered().err()));
            }
            Some(Unusable::Ends(gap)) => {
                self.ready.extend(gap.map(|gap| Ok(Item::Gap(gap))));
                return Err(first_of(error.into(), self.has_answered().err()));
            }
            None => {
                self.has_answered()?;
                return Err(error.into());
            }
        }
        Ok(())
    }

    /// An event from before the start has come. The receiver works, but that repairs nothing yet.
    fn passes_over(&mut self) {
        if !self.is_looking() {
            self.tries.stands_still();
        }
    }

    /// The doubt is settled, and the hub is opened at the place of the start again. The try goes on: it has found out what it was for.
    ///
    /// # Errors
    ///
    /// There is no memory for a copy of an offset.
    fn goes_back_to_the_start(&mut self) -> Result<(), LiveError> {
        // The receiver began behind the start, so what it has given would come too early. But the hub has returned it.
        for message in &self.messages {
            if let Some(number) = &mut self.number {
                number.lets_go(message.bytes())?;
            }
        }
        self.messages.clear();
        self.link = Link::Closed;
        Ok(())
    }

    /// What the hub had named, as long as it is opened to find out whether it is still the same.
    pub(super) fn doubted(&self) -> Option<Said> {
        let named = self.number.as_ref()?.is_looking()?;
        Some((Newest::Unclear, named))
    }

    /// An event has come before the first one has come out. Whether it is the first one, and the usual rules go on with it.
    pub(super) fn comes_to_the_start(
        &mut self,
        arrival: Arrival<'_>,
    ) -> Result<bool, LiveReadError> {
        let Some(number) = &mut self.number else {
            return Ok(true);
        };
        match number.comes(arrival.position, arrival.offset)? {
            Comes::PassOver => {
                self.passes_over();
                Ok(false)
            }
            Comes::First(gap) => {
                if let Some(number) = self.number.take() {
                    self.start_is_over(&number, arrival.position);
                }
                if let Some(gap) = gap {
                    self.ready.push_back(Ok(Item::Gap(gap)));
                    // The strategy hears of the event before the program does.
                    self.has_answered()?;
                }
                Ok(true)
            }
            // It waits, since the start isn't over yet.
            Comes::FirstOnceTheHubIsAsked => Ok(true),
            Comes::BackToTheStart => {
                self.goes_back_to_the_start()?;
                Ok(false)
            }
            Comes::AnotherHistory(before) => {
                let error = why_it_ends(Then::Mismatch(before), arrival);
                self.ready.push_back(Ok(Item::Gap(ANOTHER_HISTORY)));
                Err(first_of(error, self.has_answered().err()))
            }
            Comes::NotRising => {
                let error = why_it_ends(Then::NotRising, arrival);
                Err(first_of(error, self.has_answered().err()))
            }
        }
    }

    /// What the hub's answer means after a silence.
    pub(super) fn judges(&self, last: Option<LastEvent>, range: &PartitionRange) -> Newest {
        match &self.number {
            None => self.silence.judges(last, range),
            Some(number) => {
                let judged = number.judges(range);
                // An event that is less than the known one stays unclear, also if a look has been made for it.
                if judged == Newest::Later && self.silence.has_looked_for(newest_of(range)) {
                    Newest::Known
                } else {
                    judged
                }
            }
        }
    }

    pub(super) fn finds_another_history(
        &self,
        range: &PartitionRange,
    ) -> Option<(Reference, Reference)> {
        self.number.as_ref()?.is_another_history(range)
    }

    /// The hub names another event under the number of its newest one from before.
    pub(super) fn is_another_history(&mut self, (expected, found): (Reference, Reference)) {
        self.shows_another_history(Box::new(HubMismatch { expected, found }).into());
    }

    /// The hub's answer ends the read, behind its item. If the strategy panics as it hears of that, its panic takes the place of the error.
    fn shows_another_history(&mut self, error: LiveReadError) {
        self.ready.push_back(Ok(Item::Gap(ANOTHER_HISTORY)));
        self.fails(error);
    }

    /// If the hub names less than before, the next receiver begins at its newest event from then.
    pub(super) fn doubts(&mut self, said: Option<Said>, range: Option<PartitionRange>) {
        if let (Some(number), Some((Newest::Unclear, _)), Some(range)) =
            (&mut self.number, said, range)
        {
            number.doubts(range);
        }
    }

    /// The hub has refused the place. Whether that ends the read, since it had named less than before.
    pub(super) fn has_gone_back(&mut self) -> bool {
        let Some((before, now)) = (self.number.as_mut()).and_then(HubStart::is_refused) else {
            return false;
        };
        self.shows_another_history(Box::new(HubHasGoneBack { before, now }).into());
        true
    }
}

fn newest_event_of(range: &PartitionRange) -> Result<Option<Reference>, LiveError> {
    let PartitionRange::HadEvents {
        newest,
        offset,
        enqueued_time,
        ..
    } = range
    else {
        return Ok(None);
    };
    Ok(Some(Reference {
        position: EventPosition {
            sequence_number: *newest,
            enqueued_time: *enqueued_time,
        },
        offset: copied(offset)?,
    }))
}

/// It names no event. The error for another history names the newest one from before and the one that doesn't fit, or says that the hub now
/// names none (decisions 0161, point 2, and 0180, point 2).
const ANOTHER_HISTORY: Gap = Gap {
    reason: GapReason::PositionMismatch,
    last_known: None,
    next_found: None,
};
