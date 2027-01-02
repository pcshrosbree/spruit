//! What the read does from a checkpoint that names an event, until it is known where it goes on (decision 0177).
//!
//! The files are searched first. If they hold the event, the read begins there and needs nothing from the hub. Otherwise the hub is opened at it, and nothing of
//! the files comes out before that has settled where the event is, and which source goes on with the next one.

use std::time::Duration;

use super::in_a_search::Aim;
use super::{JoinedItem, JoinedRead, JoinedReadError, Last, Phase, copy_of};
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::jump_check::{Heard, NotUseful, RepeatedQuestion, Useful};
use crate::live::live_read::{
    FailedAt, HubAtTheCheckpoint, HubMismatch, LiveRead, LiveReadError, NextOfTheHub,
};
use crate::live::number_start::reference_of;
use crate::live::steps::LiveStart;
use crate::partition::files_error::{FilesError, Mismatch};
use crate::partition::join::{Beginning, beginning};
use crate::partition::known_events::KnownEvent;
use crate::partition::resume::{AtTheCheckpoint, EventBehind, Hiding, Reference, Resume, Side};
use crate::partition::stored_files::{Looked, StoredFiles};
use crate::partition::{Gap, GapReason};

/// The checkpoint, and what the files have around its event.
pub(super) struct Checkpoint {
    files: Box<StoredFiles>,
    resume: Resume,
    behind: Option<Box<EventBehind<'static>>>,
    hidden_by: Option<Hiding>,
}

/// Which event is the hub's newest? If the future of [`Self::is_told`] is dropped, the question goes on.
///
/// The read of the hub isn't driven meanwhile, and has no second look. So no question of its own can fail there and be forgotten.
pub(super) struct AskedForTheNewest {
    question: RepeatedQuestion,
    heard: Heard,
    outcome: Result<Result<Useful, NotUseful>, NoRange>,
}

impl AskedForTheNewest {
    /// An answer has to reach this event, or it is older than the event.
    pub(super) fn begins(hub: &impl HubQuestion, event: EventPosition, heard: &Heard) -> Self {
        Self {
            question: RepeatedQuestion::begins(hub, Some(event.sequence_number)),
            heard: *heard,
            outcome: Ok(Err(NotUseful::NoneCame)),
        }
    }

    /// The hub's newest event, and all that it has said by now. `None` if it gives no useful answer.
    ///
    /// # Errors
    ///
    /// The read has to end with this.
    pub(super) fn says(self) -> Result<(Option<Reference>, Heard), LiveReadError> {
        match self.outcome {
            Ok(Ok(useful)) => Ok((reference_of(useful.range), self.heard)),
            Ok(Err(_)) => Ok((None, self.heard)),
            Err(NoRange::StrategyPanicked(panic)) => Err(LiveReadError::StrategyPanicked(panic)),
            Err(why) => Err(LiveReadError::NotAsked {
                why,
                last_sequence_number: None,
            }),
        }
    }

    /// Comes back once there is an answer that reaches the checkpoint's event, or won't be one.
    pub(super) async fn is_told(&mut self, hub: &impl HubQuestion, answer_time: Duration) {
        let Self {
            question,
            heard,
            outcome,
        } = self;
        *outcome = question.ends(hub, answer_time, heard, |_| ()).await;
    }
}

/// By the files' next event, or by that one and the hub's. Only an event of the files that has all its fields is compared.
fn shows_another_history(behind: &EventBehind<'_>, hub: &FailedAt) -> bool {
    if behind.is_old {
        return true;
    }
    (behind.event.as_ref()).is_some_and(|files| are_of_two_histories(files.position, hub))
}

/// An event of the files that has all its fields, and the one at which the hub's read has failed.
pub(super) fn are_of_two_histories(files: EventPosition, hub: &FailedAt) -> bool {
    match hub.position.map(|hub| beginning(files, hub)) {
        Some(Beginning::TwoEvents) => true,
        // For this one, the hub's event needs all of them too (decision 0162, point 4).
        Some(Beginning::TwoHistories) => hub.is_whole,
        Some(Beginning::InTheFiles | Beginning::InTheHub) | None => false,
    }
}

impl Resume {
    /// The files go on with this event and don't hold the checkpoint's.
    fn gone_past(&self, behind: &EventBehind<'_>) -> Gap {
        Gap {
            reason: GapReason::FilesPositionMissing,
            last_known: self.last_known(),
            next_found: behind.position,
        }
    }

    /// It comes before the error for another event. Nothing tells which one is next.
    fn mismatch(&self) -> JoinedItem {
        JoinedItem::Gap(Gap {
            reason: GapReason::PositionMismatch,
            last_known: self.last_known(),
            next_found: None,
        })
    }
}

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    pub(super) fn begins_at_a_checkpoint(&mut self, mut files: Box<StoredFiles>, resume: Resume) {
        if resume.past_unreadable {
            return self.fails(JoinedReadError::PastUnreadable);
        }
        let number = resume.event.position.sequence_number;
        self.heard.goes_on_behind(number);
        self.last_known = resume.last_known();
        let (source, list) = self.later.listed();
        let found = match files.looks_for_the_checkpoint(&resume, source, list) {
            Looked::Found(found) => found,
            Looked::AfterAPart => return self.searches(files, Aim::Checkpoint(resume)),
            Looked::Ends => return self.ends_in(files),
        };
        match found {
            AtTheCheckpoint::Settled => {
                if let Side::After { merge_time } = resume.side {
                    // If nothing comes behind it, the hub is asked for the checkpoint's own event.
                    self.last_of_the_files = Some(Last {
                        event: resume.event,
                        merge_time,
                    });
                }
                self.phase = Phase::InTheFiles(files);
            }
            AtTheCheckpoint::WithoutIt { behind, hidden_by } => {
                let event = match copy_of(&resume.event) {
                    Ok(event) => event,
                    Err(error) => return self.fails(error),
                };
                let side = resume.side;
                self.phase = Phase::LooksForTheCheckpoint {
                    found: Box::new(Checkpoint {
                        files,
                        resume,
                        behind,
                        hidden_by,
                    }),
                    hub: self.asks_for_the_first_event(LiveStart::Event { event, side }),
                };
            }
        }
    }

    /// The hub was opened at the event. It has given its first one, its read has ended, or the time is over.
    pub(super) fn has_looked_for_the_checkpoint(
        &mut self,
        has_answered: bool,
        mut found: Checkpoint,
        hub: LiveRead<P>,
    ) {
        let next = if has_answered {
            match hub.has_the_checkpoints_event() {
                HubAtTheCheckpoint::HasIt => return self.is_live_at_it(found, hub),
                HubAtTheCheckpoint::Ends => return self.ends_at_the_checkpoint(&found, hub),
                HubAtTheCheckpoint::HasGonePast(next) => Some(next),
            }
        } else {
            None
        };
        let comes_first = |next: &NextOfTheHub| {
            (found.behind.as_ref()).is_none_or(|behind| next.number < behind.number)
        };
        let is_first = next.as_ref().is_some_and(comes_first);
        if is_first && next.as_ref().is_some_and(|next| !next.is_usable) {
            // It is due, and its error ends the read, whatever the files lack.
            self.phase = Phase::InTheHub(Box::new(hub));
            return;
        }
        if found.behind.as_ref().is_some_and(|behind| behind.is_old) {
            return self.is_from_another_history(next.is_some(), found, &hub);
        }
        if let Some(hiding) = found.hidden_by.take() {
            return self.is_hidden(hiding, next, found, hub);
        }
        match &found.behind {
            Some(behind) if !is_first => {
                let gap = found.resume.gone_past(behind);
                self.goes_on_in_the_files(Some(gap), next, found, hub);
            }
            // The item for what is missing is the first thing that the hub's read gives. If nothing has come, it goes on waiting there.
            Some(_) | None => self.is_live_behind_it(next, found, hub),
        }
    }

    /// The read of the hub has ended. If it has failed at the hub's first event, what both sources show still comes out, as far as it is settled (decision 0200, point 5).
    fn ends_at_the_checkpoint(&mut self, found: &Checkpoint, mut hub: LiveRead<P>) {
        if let Some(failed_at) = hub.failed_behind_a_loss() {
            match &found.behind {
                // A file that can't be used can hold the event, or one before these.
                _ if found.hidden_by.is_some() => hub.leaves_its_item_out(),
                Some(behind) if shows_another_history(behind, &failed_at) => {
                    hub.leaves_its_item_out();
                    self.ready.push_back(Ok(found.resume.mismatch()));
                }
                // The files would go on, and their item is the one that is due.
                Some(behind) if failed_at.number.is_none_or(|next| next >= behind.number) => {
                    hub.leaves_its_item_out();
                    self.ready
                        .push_back(Ok(JoinedItem::Gap(found.resume.gone_past(behind))));
                }
                Some(_) | None => {}
            }
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// The hub has the event. The files' next one is still due.
    fn is_live_at_it(&mut self, found: Checkpoint, mut hub: LiveRead<P>) {
        if let Some(behind) = found.behind.filter(|behind| !behind.is_old) {
            still_expects(&behind, &mut hub);
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// The hub goes on before the files, or they have nothing behind the event.
    fn is_live_behind_it(
        &mut self,
        next: Option<NextOfTheHub>,
        found: Checkpoint,
        mut hub: LiveRead<P>,
    ) {
        if let Some(behind) = found.behind {
            still_expects(&behind, &mut hub);
            // Only whole events are compared (decision 0162, point 4).
            if let Some((files, place)) = behind.event.zip(next.and_then(|next| next.position))
                && beginning(files.position, place) == Beginning::TwoHistories
            {
                match hub.first_event_whole() {
                    Ok(Some(hub)) => {
                        self.ready.push_back(Ok(found.resume.mismatch()));
                        return self.fails(JoinedReadError::TwoHistories { files, hub });
                    }
                    Ok(None) => {}
                    Err(error) => return self.fails(error),
                }
            }
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// The files' next event is much older than the checkpoint's, and the hub hasn't given that one.
    fn is_from_another_history(&mut self, has_next: bool, found: Checkpoint, hub: &LiveRead<P>) {
        if let Some(trouble) = hub.trouble().filter(|_| !has_next) {
            // Nobody could ask, so the hub can still have it.
            return self.fails(self.no_answer(Some(trouble)));
        }
        let Some(event) = found.behind.and_then(|behind| behind.event) else {
            return self.fails(self.no_answer(None));
        };
        self.ready.push_back(Ok(found.resume.mismatch()));
        self.fails(FilesError::PositionMismatch(Box::new(Mismatch {
            expected: found.resume.event,
            found: event,
        })));
    }

    /// The hub hasn't the event, and a damaged file can hold it.
    fn is_hidden(
        &mut self,
        hiding: Hiding,
        next: Option<NextOfTheHub>,
        mut found: Checkpoint,
        hub: LiveRead<P>,
    ) {
        if found.behind.as_ref().is_some_and(|behind| behind.follows) {
            return self.goes_on_in_the_files(None, next, found, hub);
        }
        let can_be_the_newest = matches!(found.resume.side, Side::After { .. })
            && next.is_none()
            && found.behind.is_none();
        if can_be_the_newest {
            let event = found.resume.event.position;
            found.hidden_by = Some(hiding);
            self.phase = Phase::AsksForTheNewest {
                question: Box::new(AskedForTheNewest::begins(
                    &self.partition,
                    event,
                    &self.heard,
                )),
                found: Box::new(found),
                hub: Box::new(hub),
            };
            return;
        }
        drop(hub);
        self.ends_at(found.files, hiding);
    }

    /// The hub has named its newest event, or gives no useful answer.
    pub(super) fn is_told_the_newest(
        &mut self,
        question: AskedForTheNewest,
        mut found: Checkpoint,
        mut hub: LiveRead<P>,
    ) {
        let newest = match question.says() {
            Ok((newest, heard)) => {
                self.hears(&heard);
                newest
            }
            Err(error) => return self.fails(error),
        };
        let own = &found.resume.event;
        let has_its_number =
            |newest: &Reference| newest.position.sequence_number == own.position.sequence_number;
        match newest.filter(has_its_number) {
            Some(newest) if newest.position == own.position => {
                if newest.offset != own.offset {
                    let gap = found.resume.unproven();
                    self.ready.push_back(Ok(JoinedItem::Gap(gap)));
                }
                // Nothing is missing, so the read waits for the next event.
                hub.is_confirmed();
                hub.has_heard(&self.heard);
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Some(newest) => {
                self.ready.push_back(Ok(found.resume.mismatch()));
                self.fails(LiveReadError::from(Box::new(HubMismatch {
                    expected: found.resume.event,
                    found: newest,
                })));
            }
            None => {
                drop(hub);
                match found.hidden_by.take() {
                    Some(hiding) => self.ends_at(found.files, hiding),
                    None => self.fails(self.no_answer(None)),
                }
            }
        }
    }

    /// The files go on, and the hub has no event before theirs. `gap` says what is missing.
    fn goes_on_in_the_files(
        &mut self,
        gap: Option<Gap>,
        next: Option<NextOfTheHub>,
        found: Checkpoint,
        hub: LiveRead<P>,
    ) {
        let Checkpoint {
            mut files,
            resume,
            behind,
            ..
        } = found;
        let Some(behind) = behind else {
            self.phase = Phase::InTheHub(Box::new(hub));
            return;
        };
        if let Some(next) = next {
            let is_another = |position: &EventPosition| {
                next.number == behind.number && Some(*position) != behind.position
            };
            // A mismatch needs all three fields of the files' event. Without one, its own error comes.
            if let (Some(position), Some(files)) = (next.position.filter(is_another), &behind.event)
            {
                // It isn't there if its offset can't be used.
                let hubs = match hub.first_event_whole() {
                    Ok(event) => event,
                    Err(error) => return self.fails(error),
                };
                let files = match copy_of(files) {
                    Ok(files) => files,
                    Err(error) => return self.fails(error),
                };
                self.ready.push_back(Ok(resume.mismatch()));
                return self.fails(match hubs {
                    Some(hub) => JoinedReadError::TwoEvents { files, hub },
                    None => JoinedReadError::TwoEventsOneWithoutOffset {
                        files,
                        hub: position,
                    },
                });
            }
            if next.number > behind.number {
                let known =
                    (next.position).map_or(KnownEvent::Number(next.number), KnownEvent::Event);
                self.known.is_from_the_start(known);
            }
        }
        // The receiver closes before anything comes out.
        drop(hub);
        if let Some(gap) = gap {
            // It covers what is in front of the files' event, but no other event under that one's number.
            self.known.goes_on_behind(behind.number.saturating_sub(1));
            self.ready.push_back(Ok(JoinedItem::Gap(gap)));
        }
        files.goes_on_with(*behind);
        self.phase = Phase::InTheFiles(files);
    }
}

/// The stream doesn't go past this event of the files without a word, also if the hub has skipped its number.
fn still_expects<P: HubPartition + HubQuestion>(behind: &EventBehind<'_>, hub: &mut LiveRead<P>)
where
    P::Receiver: 'static,
{
    hub.remembers(behind.known());
}
