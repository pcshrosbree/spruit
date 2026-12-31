//! What the read does from a checkpoint that names an event, until it is known where it goes on (decision 0177).
//!
//! The files are searched first. If they hold the event, the read begins there and needs nothing from the hub. Otherwise the hub is opened at it, and nothing of
//! the files comes out before that has settled where the event is, and which source goes on with the next one.

use std::time::Duration;

use super::{FilesPart, JoinedItem, JoinedRead, JoinedReadError, Last, Phase, copy_of};
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::jump_check::{Heard, NotUseful, RepeatedQuestion, Useful};
use crate::live::live_read::{
    HubAtTheCheckpoint, HubMismatch, LiveRead, LiveReadError, NextOfTheHub,
};
use crate::live::number_start::reference_of;
use crate::live::steps::LiveStart;
use crate::partition::files_error::{FilesError, Mismatch};
use crate::partition::join::{Beginning, Known, beginning};
use crate::partition::resume::{AtTheCheckpoint, EventBehind, Hiding, Reference, Resume, Side};
use crate::partition::{FilesRead, Gap, GapReason};

/// The checkpoint, and what the files have around its event.
pub(super) struct Checkpoint<'f> {
    files: Box<FilesRead<'f>>,
    resume: Resume,
    behind: Option<Box<EventBehind<'f>>>,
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
    pub(super) fn begins(hub: &impl HubQuestion, event: EventPosition, heard: Heard) -> Self {
        Self {
            question: RepeatedQuestion::begins(hub, Some(event.sequence_number)),
            heard,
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

impl Resume {
    /// It comes before the error for another event. Nothing tells which one is next.
    fn mismatch(&self) -> JoinedItem {
        JoinedItem::Gap(Gap {
            reason: GapReason::PositionMismatch,
            last_known: self.last_known(),
            next_found: None,
        })
    }
}

impl<'f, P: HubPartition + HubQuestion + Clone> JoinedRead<'f, P>
where
    P::Receiver: 'static,
{
    pub(super) fn begins_at_a_checkpoint(&mut self, mut files: Box<FilesRead<'f>>, resume: Resume) {
        if resume.past_unreadable {
            return self.fails(JoinedReadError::PastUnreadable);
        }
        let number = resume.event.position.sequence_number;
        self.heard.goes_on_behind(number);
        let found = match files.looks_for_the_checkpoint(&resume) {
            Ok(found) => found,
            Err(error) => return self.fails(error),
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
                self.phase = Phase::InTheFiles(Box::new(FilesPart::FromAPlace(*files)));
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
        mut found: Checkpoint<'f>,
        hub: LiveRead<P>,
    ) {
        let next = if has_answered {
            match hub.has_the_checkpoints_event() {
                HubAtTheCheckpoint::HasIt => return self.is_live_at_it(found, hub),
                HubAtTheCheckpoint::Ends => {
                    self.phase = Phase::InTheHub(Box::new(hub));
                    return;
                }
                HubAtTheCheckpoint::HasGonePast(next) => Some(next),
            }
        } else {
            None
        };
        let comes_first = |next: &NextOfTheHub| {
            (found.behind.as_ref()).is_none_or(|behind| next.number < behind.number)
        };
        if next
            .as_ref()
            .is_some_and(|next| comes_first(next) && !next.is_usable)
        {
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
            Some(behind) if !next.as_ref().is_some_and(comes_first) => {
                let gap = Gap {
                    reason: GapReason::FilesPositionMissing,
                    last_known: found.resume.last_known(),
                    next_found: behind.position,
                };
                self.goes_on_in_the_files(Some(gap), next, found, hub);
            }
            // The item for what is missing is the first thing that the hub's read gives. If nothing has come, it goes on waiting there.
            Some(_) | None => self.is_live_behind_it(next, found, hub),
        }
    }

    /// The hub has the event. The files' next one is still due.
    fn is_live_at_it(&mut self, found: Checkpoint<'f>, mut hub: LiveRead<P>) {
        let Checkpoint {
            mut files, behind, ..
        } = found;
        if let Some(behind) = behind.filter(|behind| !behind.is_old) {
            self.still_expects(&behind, &mut files, &mut hub);
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// The hub goes on before the files, or they have nothing behind the event.
    fn is_live_behind_it(
        &mut self,
        next: Option<NextOfTheHub>,
        found: Checkpoint<'f>,
        mut hub: LiveRead<P>,
    ) {
        let Checkpoint {
            mut files, behind, ..
        } = found;
        if let Some(behind) = behind {
            // Record 0162 is to say what follows then. Until it does, this is an error, as at the other starts.
            if let Some((of_the_files, of_the_hub)) =
                behind.position.zip(next.and_then(|next| next.position))
                && beginning(of_the_files, of_the_hub) == Beginning::TwoHistories
            {
                return self.fails(JoinedReadError::TwoHistories {
                    files: of_the_files,
                    hub: of_the_hub,
                });
            }
            self.still_expects(&behind, &mut files, &mut hub);
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// The stream may not go past this event of the files without it, also if the hub has skipped its number.
    fn still_expects(
        &mut self,
        behind: &EventBehind<'f>,
        files: &mut FilesRead<'f>,
        hub: &mut LiveRead<P>,
    ) {
        if let Some(position) = behind.position {
            self.known.is_from_the_start(Known::Event(position), None);
            hub.remembers(position);
        } else {
            let fault = files.has_no_time(behind).map(JoinedReadError::from);
            self.known
                .is_from_the_start(Known::Number(behind.number), fault);
        }
    }

    /// The files' next event is much older than the checkpoint's, and the hub hasn't given that one.
    fn is_from_another_history(
        &mut self,
        has_next: bool,
        found: Checkpoint<'f>,
        hub: &LiveRead<P>,
    ) {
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
        mut found: Checkpoint<'f>,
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
                    self.heard,
                )),
                found: Box::new(found),
                hub: Box::new(hub),
            };
            return;
        }
        drop(hub);
        self.fails(found.files.is_hidden(hiding));
    }

    /// The hub has named its newest event, or gives no useful answer.
    pub(super) fn is_told_the_newest(
        &mut self,
        question: AskedForTheNewest,
        mut found: Checkpoint<'f>,
        mut hub: LiveRead<P>,
    ) {
        let newest = match question.says() {
            Ok((newest, heard)) => {
                self.hears(heard);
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
                hub.has_heard(self.heard);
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
                    Some(hiding) => self.fails(found.files.is_hidden(hiding)),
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
        found: Checkpoint<'f>,
        mut hub: LiveRead<P>,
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
                let (known, fault) = match next.position {
                    Some(position) => (Known::Event(position), None),
                    None => (Known::Number(next.number), hub.take_fault()),
                };
                self.known
                    .is_from_the_start(known, fault.map(JoinedReadError::from));
            }
        }
        // The receiver closes before anything comes out.
        drop(hub);
        if let Some(gap) = gap {
            self.known.named_ones_are_covered();
            self.ready.push_back(Ok(JoinedItem::Gap(gap)));
        }
        match files.goes_on_with(*behind) {
            Ok(()) => self.phase = Phase::InTheFiles(Box::new(FilesPart::FromAPlace(*files))),
            Err(error) => self.fails(error),
        }
    }
}
