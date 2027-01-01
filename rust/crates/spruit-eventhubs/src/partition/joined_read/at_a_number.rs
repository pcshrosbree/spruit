//! What the read does at a start at a sequence number or at a time, until its first event has come out (decisions 0164 and 0165).
//!
//! If the files hold that number, the read begins there and asks nothing. At a time, it does so if they hold the event right before their first one. Otherwise the hub first has to have come as far as the files. Then it can turn out
//! that it holds an earlier event than they do, or that it had one and has removed it. `join.rs`, `live/number_start.rs` and
//! `live/time_start.rs` have the rules.

use std::mem;
use std::time::Duration;

use super::{
    Asked, FilesPart, JoinedItem, JoinedRead, JoinedReadError, Origin, Phase, written_down,
};
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::{AfterNoRange, HubQuestion, NoRange};
use crate::live::hub_start::{HubStart, SoughtHubStart};
use crate::live::jump_check::{Heard, NotUseful, RepeatedQuestion, Useful};
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::number_start::{Wanted, reference_of};
use crate::live::time_start::MetInTheFiles;
use crate::partition::files_error::FilesError;
use crate::partition::join::{Beginning, Look, beginning, look};
use crate::partition::known_events::KnownEvent;
use crate::partition::resume::Reference;
use crate::partition::search::LastInTheFiles;
use crate::partition::{FilesRead, Gap, GapReason, Item};
use crate::question::PartitionRange;

/// The files' first event from the start on, and its block.
pub(super) struct FirstOfTheFiles<'f> {
    event: Reference,
    block: EventBatch,
    /// Behind the block.
    files: Box<FilesPart<'f>>,
}

/// What the files hold, before the hub has been asked.
pub(super) struct FoundInTheFiles<'f> {
    /// `None` if they hold no event from the start on.
    first: Option<FirstOfTheFiles<'f>>,
    /// At a number, whether they hold nothing below it either. That counts only once the hub has been looked at.
    is_before_them: bool,
    /// The last event that is in hand, or the last one of the files. The hub has to have come as far.
    last: LastInTheFiles,
}

/// Why the hub is opened, although the files hold an event behind the number.
#[derive(Clone, Copy)]
pub(super) enum Purpose {
    /// Both should begin with the same event. This is the gap item that comes before it.
    ToCompare(Option<Gap>),
    /// The hub can hold earlier ones.
    ForEarlierOnes,
}

/// The first event that the hub has given, from the start on.
pub(super) struct FirstOfTheHub {
    number: i64,
    /// `None` if its time can't be used.
    place: Option<EventPosition>,
    /// `None` if its time or its offset can't be used.
    event: Option<Reference>,
    /// What the hub's read says of that.
    fault: Option<LiveReadError>,
}

/// How far does the partition go? The answer has to reach an event. If the future of [`Self::is_told`] is dropped, the question goes on.
pub(super) struct HowFar {
    start: SoughtHubStart,
    /// What the files have, until the first answer has come.
    met: MetInTheFiles,
    /// `None` until an answer has come.
    number: Option<HubStart>,
    heard: Heard,
    question: RepeatedQuestion,
    /// The last answer, also if it was too old.
    last_answer: Option<PartitionRange>,
    outcome: Result<Result<Useful, NotUseful>, NoRange>,
}

impl HowFar {
    fn asks(
        hub: &impl HubQuestion,
        start: SoughtHubStart,
        met: MetInTheFiles,
        number: Option<HubStart>,
        heard: &Heard,
        reach: i64,
    ) -> Self {
        Self {
            start,
            met,
            number,
            heard: *heard,
            question: RepeatedQuestion::begins(hub, Some(reach)),
            last_answer: None,
            outcome: Ok(Err(NotUseful::NoneCame)),
        }
    }

    /// Comes back once there is an answer that helps, or won't be one.
    pub(super) async fn is_told(&mut self, hub: &impl HubQuestion, answer_time: Duration) {
        let Self {
            start,
            met,
            number,
            heard,
            question,
            last_answer,
            outcome,
        } = self;
        let each = |range: &PartitionRange| {
            match number {
                Some(number) => number.hears_unopened(range),
                None => *number = start.found_beside(mem::take(met), range.clone()),
            }
            *last_answer = Some(range.clone());
        };
        *outcome = question.ends(hub, answer_time, heard, each).await;
    }
}

impl<'f, P: HubPartition + HubQuestion + Clone> JoinedRead<'f, P>
where
    P::Receiver: 'static,
{
    /// The files are looked at first, and the hub isn't asked for it.
    pub(super) fn begins_at_a_number(
        &mut self,
        mut files: Box<FilesRead<'f>>,
        start: SoughtHubStart,
    ) {
        if let Wanted::Number(number) = start.wanted() {
            self.heard.starts_behind(number.saturating_sub(1));
        }
        let mut is_before_them = false;
        let found = loop {
            match files.next() {
                // The files know nothing of the hub. So this waits until the look is over.
                Some(Ok(Item::Gap(_))) => is_before_them = true,
                Some(Ok(Item::Events(block))) => match ends_of(&block) {
                    Ok(ends) => break ends.map(|(event, last)| (event, last, block)),
                    Err(error) => return self.fails(error),
                },
                Some(Err(error)) => return self.fails(error),
                None => break None,
            }
        };
        let met = files.take_what_it_has_met();
        let (first, last) = if let Some((event, last, block)) = found {
            let files = Box::new(FilesPart::FromAPlace(*files));
            let is_the_one = shows_the_start(start, &met, event.position.sequence_number);
            let first = FirstOfTheFiles {
                event,
                block,
                files,
            };
            if is_the_one {
                let place = first.event.position;
                self.known.are_passed_over(met.passed_over_behind(place));
                return self.begins_in_the_files(first, None);
            }
            (Some(first), last.into())
        } else {
            match files.last_event() {
                Ok(Some(last)) => (None, last),
                Ok(None) => {
                    // The files have no event, so there is nothing to compare with.
                    let hub = LiveRead::at_a_sought_start(
                        self.partition.clone(),
                        start,
                        self.max_map_entries,
                        self.times.answer,
                        self.access.clone(),
                    );
                    self.phase = Phase::InTheHub(Box::new(hub));
                    return;
                }
                Err(error) => return self.fails(error),
            }
        };
        let reach = last.sequence_number;
        self.phase = Phase::AsksHowFar {
            question: Box::new(HowFar::asks(
                &self.partition,
                start,
                met,
                None,
                &self.heard,
                reach,
            )),
            found: Box::new(FoundInTheFiles {
                first,
                is_before_them,
                last,
            }),
        };
    }

    /// The hub has said how far it goes, or gives no answer that reaches the files.
    pub(super) fn is_told_how_far(&mut self, question: HowFar, found: FoundInTheFiles<'f>) {
        let HowFar {
            start,
            number,
            heard,
            last_answer,
            outcome,
            ..
        } = question;
        self.hears(&heard);
        let is_over = match &outcome {
            Ok(Err(NotUseful::Failed(why))) => why.then() == AfterNoRange::AskAgain,
            Ok(Err(NotUseful::TooOld | NotUseful::NoneCame)) => true,
            Ok(Ok(_)) | Err(_) => false,
        };
        let (mut number, range) = match (outcome, number, last_answer) {
            (Ok(Ok(useful)), Some(number), _) => (number, useful.range),
            // The hub was asked for as long as it should be, and has said only what doesn't fit.
            (_, _, Some(range)) if is_over => {
                self.ready.push_back(Ok(JoinedItem::Gap(ANOTHER_HISTORY)));
                self.fails(JoinedReadError::HubBehindTheFiles {
                    files: found.last,
                    hub: reference_of(range),
                });
                return;
            }
            (Ok(Err(why)), ..) => return self.fails(not_started(start, None, why)),
            (Err(why), ..) => {
                return self.fails(not_started(start, None, NotUseful::Failed(why)));
            }
            // No number has such an answer.
            (Ok(Ok(_)), None, _) => {
                let why = NotUseful::Failed(NoRange::NotValid);
                return self.fails(not_started(start, None, why));
            }
        };
        // It has reached that event, so it names a newest one.
        if let Some(hub) = reference_of(range.clone())
            && let Some(position) = found.last.position()
            && is_another(hub.position, position)
        {
            let offset = found.last.offset;
            return self.are_two_events(Reference { position, offset }, hub);
        }
        number.goes_by(range);
        let Some(first) = found.first else {
            self.phase = Phase::InTheHub(Box::new(self.goes_on_in_the_hub(number)));
            return;
        };
        let place = first.event.position;
        let gap = number.gap_by_the_files(place, found.is_before_them);
        let look = match (&number, look(place.sequence_number, number.oldest())) {
            // At a time, nothing of the hub is compared with the files' first event if it holds nothing in front of it.
            (HubStart::Time(_), Look::ToCompare) => Look::No,
            (_, look) => look,
        };
        let purpose = match look {
            Look::No => {
                (self.known).are_passed_over(number.passed_over_behind(place));
                return self.begins_in_the_files(first, gap);
            }
            Look::ToCompare => Purpose::ToCompare(gap),
            Look::ForEarlierOnes => Purpose::ForEarlierOnes,
        };
        let hub = Box::new(Asked {
            read: self.goes_on_in_the_hub(number.clone()),
            since: None,
        });
        self.phase = Phase::LooksForTheStart {
            first: Box::new(first),
            start,
            number: Box::new(number),
            purpose,
            hub,
        };
    }

    /// The hub was opened. It has given its first event, its read has ended, or the time is over.
    pub(super) fn has_looked_for_the_start(
        &mut self,
        has_answered: bool,
        first: FirstOfTheFiles<'f>,
        (start, mut number): (SoughtHubStart, HubStart),
        purpose: Purpose,
        mut hub: LiveRead<P>,
    ) {
        if !has_answered {
            match purpose {
                Purpose::ToCompare(gap) => {
                    drop(hub);
                    self.begins_in_the_files(first, gap);
                }
                // The hub may still hold events before that of the files.
                Purpose::ForEarlierOnes => self.fails(self.no_answer(hub.trouble())),
            }
            return;
        }
        let of_the_files = first.event.position;
        let event = hub.take_first();
        let place =
            (event.as_ref()).map(|event| (event.position.sequence_number, Some(event.position)));
        let Some((sequence_number, place)) = place.or_else(|| hub.waiting_first()) else {
            // It has ended, and its error is ready.
            self.phase = Phase::InTheHub(Box::new(hub));
            return;
        };
        if sequence_number < of_the_files.sequence_number {
            if let Some(place) = place
                && beginning(of_the_files, place) == Beginning::TwoHistories
            {
                self.fails(JoinedReadError::TwoHistories {
                    files: of_the_files,
                    hub: place,
                });
                return;
            }
            // From here on, it is a start in the hub alone, but the stream may not go past the files' event without it.
            hub.remembers(KnownEvent::Event(of_the_files));
            self.phase = Phase::InTheHub(Box::new(hub));
            return;
        }
        let fault = hub.take_first_fault();
        let first_number = of_the_files.sequence_number;
        // At a time, what the hub has shown since counts for what is missing before the event.
        if let Some(time) = hub.gives_back_the_time() {
            number = time;
        }
        // The files' event is the first one. The receiver closes before anything comes out.
        drop(hub);
        let of_the_hub = FirstOfTheHub {
            number: sequence_number,
            place,
            event,
            fault,
        };
        match purpose {
            Purpose::ToCompare(gap) => self.begins_with_the_files_event(first, gap, of_the_hub),
            // At a time, the files and the hub can show that nothing lies before it. Then nobody has to be asked.
            Purpose::ForEarlierOnes if !number.needs_the_hubs_word(first_number) => {
                let gap = number.gap(first_number, Some(of_the_files));
                (self.known).are_passed_over(number.passed_over_behind(of_the_files));
                self.begins_with_the_files_event(first, gap, of_the_hub);
            }
            // The hub had held something before it. It can have removed that since it was asked.
            Purpose::ForEarlierOnes => {
                let question = HowFar::asks(
                    &self.partition,
                    start,
                    MetInTheFiles::default(),
                    Some(number),
                    &self.heard,
                    sequence_number,
                );
                self.phase = Phase::AsksWhatHasGone {
                    question: Box::new(question),
                    first: Box::new(first),
                    of_the_hub: Box::new(of_the_hub),
                };
            }
        }
    }

    /// The hub has been asked again, since it gave no event before the files' first one.
    pub(super) fn is_told_what_has_gone(
        &mut self,
        question: HowFar,
        first: FirstOfTheFiles<'f>,
        of_the_hub: FirstOfTheHub,
    ) {
        let place = first.event.position;
        let (start, found) = (question.start, place.sequence_number);
        let number = question.number;
        self.hears(&question.heard);
        match question.outcome {
            Ok(Ok(_)) => {
                let gap = (number.as_ref()).and_then(|number| number.gap(found, Some(place)));
                if let Some(number) = &number {
                    (self.known).are_passed_over(number.passed_over_behind(place));
                }
                self.begins_with_the_files_event(first, gap, of_the_hub);
            }
            Ok(Err(why)) => self.fails(not_started(start, Some(found), why)),
            Err(why) => self.fails(not_started(start, Some(found), NotUseful::Failed(why))),
        }
    }

    /// The hub has given no event before this one of the files. So the read begins with it, unless what the hub has given speaks against that.
    fn begins_with_the_files_event(
        &mut self,
        first: FirstOfTheFiles<'f>,
        gap: Option<Gap>,
        of_the_hub: FirstOfTheHub,
    ) {
        let FirstOfTheHub {
            number,
            place,
            event,
            fault,
        } = of_the_hub;
        let of_the_files = first.event.position;

        let other = place.filter(|&place| is_another(place, of_the_files));
        let is_due = gap.is_some();
        let error = match (other, event, fault) {
            (Some(_), Some(hub), _) => JoinedReadError::TwoEvents {
                files: first.event,
                hub,
            },
            // Without its offset, it is named only if an item is due, as in .NET.
            (Some(hub), None, _) if is_due => JoinedReadError::TwoEventsOneWithoutOffset {
                files: first.event,
                hub,
            },
            (Some(_), None, Some(fault)) => fault.into(),
            _ => {
                // If it has the number of the files' event, that one settles it.
                let known = place.map_or(KnownEvent::Number(number), KnownEvent::Event);
                self.known.is_from_the_start(known);
                self.begins_in_the_files(first, gap);
                return;
            }
        };
        // Nothing tells which event comes next.
        let gap = gap.map(|gap| Gap {
            next_found: None,
            ..gap
        });
        self.ready.extend(gap.map(|gap| Ok(JoinedItem::Gap(gap))));
        if !matches!(error, JoinedReadError::Hub(_)) {
            self.ready.push_back(Ok(JoinedItem::Gap(ANOTHER_HISTORY)));
        }
        self.fails(error);
    }

    /// An event that the hub has named counts only if it is a later one than the first event of the read (ITEM-18, "The remembered event"). So does one that the hub has given:
    /// under the number of the read's first event, it is that event, and goes as that comes out.
    fn begins_in_the_files(&mut self, first: FirstOfTheFiles<'f>, gap: Option<Gap>) {
        let number = first.event.position.sequence_number;
        self.heard.goes_on_behind(number);
        self.remembers_the_names();
        self.phase = Phase::InTheFiles(first.files);
        self.ready.extend(gap.map(|gap| Ok(JoinedItem::Gap(gap))));
        self.gives(Origin::Files, Item::Events(first.block));
    }

    fn goes_on_in_the_hub(&self, number: HubStart) -> LiveRead<P> {
        let mut read = LiveRead::at_a_found_start(
            self.partition.clone(),
            number,
            self.max_map_entries,
            self.times.answer,
            self.access.clone(),
        );
        read.has_heard(&self.heard);
        read
    }

    fn are_two_events(&mut self, files: Reference, hub: Reference) {
        self.ready.push_back(Ok(JoinedItem::Gap(ANOTHER_HISTORY)));
        self.fails(JoinedReadError::TwoEvents { files, hub });
    }
}

/// Whether the files alone show that the read begins with their first event, which has this number.
fn shows_the_start(start: SoughtHubStart, met: &MetInTheFiles, first: i64) -> bool {
    match start {
        SoughtHubStart::Number(start) => start.wanted() == Wanted::Number(first),
        SoughtHubStart::Time(_) => (met.last.as_ref())
            .is_some_and(|last| last.position.sequence_number.checked_add(1) == Some(first)),
    }
}

/// The first event of a block and its last one.
fn ends_of(block: &EventBatch) -> Result<Option<(Reference, Reference)>, FilesError> {
    let (first, last) = (block.events().next(), block.events().last());
    (first.zip(last))
        .map(|(first, last)| {
            Ok((
                written_down(&first, String::new())?,
                written_down(&last, String::new())?,
            ))
        })
        .transpose()
}

impl From<Reference> for LastInTheFiles {
    fn from(event: Reference) -> Self {
        Self {
            sequence_number: event.position.sequence_number,
            enqueued_time: Some(event.position.enqueued_time),
            offset: event.offset,
        }
    }
}

/// Whether these are two events under one number.
fn is_another(one: EventPosition, other: EventPosition) -> bool {
    one.sequence_number == other.sequence_number && one != other
}

/// The hub hasn't said what the start needs. `first_found` is the number of the first event, if there is one.
fn not_started(start: SoughtHubStart, first_found: Option<i64>, why: NotUseful) -> LiveReadError {
    if let NotUseful::Failed(NoRange::StrategyPanicked(panic)) = why {
        return LiveReadError::StrategyPanicked(panic);
    }
    LiveReadError::NotStarted {
        requested: start.wanted(),
        first_found,
        why,
    }
}

/// It names no event. The error names the two that don't fit together.
const ANOTHER_HISTORY: Gap = Gap {
    reason: GapReason::PositionMismatch,
    last_known: None,
    next_found: None,
};
