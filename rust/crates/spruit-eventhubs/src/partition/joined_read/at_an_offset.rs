//! What the read does at a start at or after an offset, until it is known which source has its first event (ITEM-19, decisions 0055, 0119, 0172 and 0190).
//!
//! The hub is asked first. If its first event there is the one that is meant, the files are looked at under that event's number, and the read begins in them if they
//! hold it too. If not, the files are searched for the offset itself.

use super::in_a_search::Aim;
use super::{JoinedItem, JoinedRead, JoinedReadError, Last, Origin, Phase, copy_of, place_of};
use crate::ReadError;
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::live_read::{
    FirstAtTheOffset, HubMismatch, HubsWord, LiveRead, LiveReadError, OtherEvent,
};
use crate::partition::fetched_files::FilesNext;
use crate::partition::files_error::FilesError;
use crate::partition::join::{Beginning, beginning};
use crate::partition::resume::{InTheFiles, Reference, Resume, Side};
use crate::partition::stored_files::{Looked, StoredFiles};
use crate::partition::{Gap, GapReason, Item};

impl<P: HubPartition + HubQuestion + Clone> JoinedRead<P>
where
    P::Receiver: 'static,
{
    /// The hub has given its first event at the offset, or its read has ended without one.
    pub(super) fn has_looked_for_the_offset(
        &mut self,
        files: Box<StoredFiles>,
        mut hub: LiveRead<P>,
    ) {
        let other = match hub.take_first_at_the_offset() {
            // What ends the hub's read beside its event goes first, such as a strategy that panics.
            Some(FirstAtTheOffset::TheOne { event, side })
                if !matches!(hub.ready(), Some(Err(_))) =>
            {
                if let Err(error) = self.finds_the_event(&event, side) {
                    return self.fails(error);
                }
                let resume = Resume {
                    event,
                    side,
                    past_unreadable: false,
                };
                self.looks_for_the_hubs_event(files, hub, resume);
                return;
            }
            Some(FirstAtTheOffset::AnotherOne(other)) => Some(other),
            Some(FirstAtTheOffset::TheOne { .. }) | None => None,
        };
        match hub.take_ready() {
            Some(Err(LiveReadError::OffsetNotFound(word))) => {
                self.looks_in_the_files(files, word, other);
            }
            Some(Err(error)) => self.fails(error),
            // Without an event, nothing but an error comes.
            Some(Ok(_)) | None => self.fails(self.no_answer(hub.trouble())),
        }
    }

    /// The hub has the event. The read is files first, so it begins there if they hold it too (decision 0055, point 11).
    pub(super) fn looks_for_the_hubs_event(
        &mut self,
        mut files: Box<StoredFiles>,
        mut hub: LiveRead<P>,
        resume: Resume,
    ) {
        let (source, list) = self.later.listed();
        let found = match files.looks_for_the_hubs_event(&resume, source, list) {
            Looked::Found(found) => found,
            Looked::AfterAPart => return self.searches(files, Aim::HubsEvent { hub, resume }),
            Looked::Ends => return self.ends_in(files),
        };
        let (position, side) = (resume.event.position, resume.side);
        match found {
            InTheFiles::TheSame => {
                self.begins_behind(position, side);
                return self.begins_where_the_hub_does(files, hub, None);
            }
            InTheFiles::AnotherOne => {
                let next_found = match side {
                    // At the offset, its event is in hand. If it can't be read, its own item comes next, and names the same event.
                    Side::At => Some(position),
                    // Whether the hub has given the next one too depends on its deliveries, and the stream may not (decision 0190).
                    Side::After { .. } => None,
                };
                self.ready
                    .push_back(Ok(mismatch(side, position, next_found)));
            }
            InTheFiles::Nothing => {}
            // The stream doesn't go past it without a word, also if the hub has skipped its number.
            InTheFiles::LaterOne(known) => hub.remembers(known),
        }
        self.phase = Phase::InTheHub(Box::new(hub));
    }

    /// The files hold the event of the hub, and the read begins with their next item.
    pub(super) fn begins_where_the_hub_does(
        &mut self,
        mut files: Box<StoredFiles>,
        hub: LiveRead<P>,
        mut unproven: Option<Gap>,
    ) {
        let (source, list) = self.later.listed();
        let next = loop {
            match files.next(source, list) {
                FilesNext::AfterAPart => {
                    return self.searches(files, Aim::NextOfTheHubs { hub, unproven });
                }
                // The offsets differ, so this comes before anything else, whichever source the next event is from.
                FilesNext::Give(Item::Gap(gap)) if gap.reason == GapReason::PositionUnproven => {
                    unproven = Some(gap);
                }
                FilesNext::Give(item) => break Some(item),
                FilesNext::Fail(why) => {
                    self.ready
                        .extend(unproven.map(|gap| Ok(JoinedItem::Gap(gap))));
                    return self.fails(why);
                }
                FilesNext::End => break None,
            }
        };
        self.ready
            .extend(unproven.map(|gap| Ok(JoinedItem::Gap(gap))));
        if let Some(item) = next {
            // The receiver closes before anything comes out.
            drop(hub);
            self.phase = Phase::InTheFiles(files);
            self.gives(Origin::Files, item);
        } else {
            // It is their last one, and the read begins behind it.
            self.phase = Phase::InTheHub(Box::new(hub));
        }
    }

    /// The hub hasn't given the event. `other` is what it has given instead.
    pub(super) fn looks_in_the_files(
        &mut self,
        mut files: Box<StoredFiles>,
        word: HubsWord,
        other: Option<OtherEvent>,
    ) {
        let (source, list) = self.later.listed();
        match files.begins_at_its_offset(source, list) {
            Looked::AfterAPart => self.searches(files, Aim::Offset { word, other }),
            Looked::Ends => self.ends_in(files),
            Looked::Found(Ok((event, side))) => {
                if self.finds_the_event(&event, side).is_err() {
                    self.phase = Phase::InTheFiles(files);
                    let error = self.lacks_memory();
                    return self.fails(error);
                }
                self.begins_behind(event.position, side);
                self.begins_at_the_offset(files, event, side, other);
            }
            Looked::Found(Err(mut files)) => {
                if let FilesError::OffsetNotFound { other_number, .. } = &mut files
                    && let HubsWord::AnotherEvent {
                        with_the_offset: Some(number),
                    } = word
                {
                    *other_number = Some(number);
                }
                self.fails(JoinedReadError::OffsetNotFound { files, hub: word });
            }
        }
    }

    /// The files hold the event with the offset, and the read begins with their next item.
    pub(super) fn begins_at_the_offset(
        &mut self,
        mut files: Box<StoredFiles>,
        event: Reference,
        side: Side,
        other: Option<OtherEvent>,
    ) {
        let (source, list) = self.later.listed();
        let next = match files.next(source, list) {
            FilesNext::AfterAPart => {
                return self.searches(files, Aim::NextOfTheOffset { event, side, other });
            }
            FilesNext::Give(item) => Some(Ok(item)),
            FilesNext::Fail(why) => Some(Err(why)),
            FilesNext::End => None,
        };
        if let Some(other) = other {
            let in_hand = match &next {
                Some(Ok(Item::Events(events))) => events.events().next().map(|it| place_of(&it)),
                Some(Ok(Item::Gap(gap))) => gap.next_found,
                Some(Err(_)) | None => None,
            };
            if let Err(error) = self.has_met(other, &event, side, in_hand) {
                return self.fails(error);
            }
        }
        if matches!(side, Side::After { .. }) {
            // If the files end with it, the hub is asked for it, as behind any last event.
            self.last_of_the_files = Some(Last {
                event,
                merge_time: None,
            });
        }
        self.phase = Phase::InTheFiles(files);
        match next {
            Some(Ok(item)) => self.gives(Origin::Files, item),
            Some(Err(why)) => self.fails(why),
            // They end with the event, and say so again.
            None => {}
        }
    }

    /// The hub has given another event than the files' one, with which the read begins. `in_hand` is the next one that comes out.
    ///
    /// # Errors
    ///
    /// The two are of two histories (decision 0162), or there is no memory for a copy of an offset.
    fn has_met(
        &mut self,
        other: OtherEvent,
        begins: &Reference,
        side: Side,
        in_hand: Option<EventPosition>,
    ) -> Result<(), JoinedReadError> {
        let OtherEvent { known, event } = other;
        if known.number() > begins.position.sequence_number {
            self.known.is_from_the_start(known);
            return Ok(());
        }
        let Some(found) = event else {
            return Ok(());
        };
        match beginning(begins.position, found.position) {
            Beginning::TwoHistories => {
                let files = copy_of(begins)?;
                self.ready
                    .push_back(Ok(mismatch(side, begins.position, None)));
                return Err(JoinedReadError::TwoHistories { files, hub: found });
            }
            Beginning::TwoEvents => {
                self.disagrees = Some(Box::new(HubMismatch {
                    expected: copy_of(begins)?,
                    found,
                }));
                self.ready
                    .push_back(Ok(mismatch(side, begins.position, in_hand)));
            }
            Beginning::InTheFiles | Beginning::InTheHub => {}
        }
        Ok(())
    }

    /// One of the two sources has the event with the offset. If the read begins behind it, that is the checkpoint from here on, whatever follows.
    ///
    /// # Errors
    ///
    /// There is no memory for a copy of the offset.
    fn finds_the_event(&mut self, event: &Reference, side: Side) -> Result<(), FilesError> {
        if matches!(side, Side::After { .. }) {
            (self.first_checkpoint.is_behind_a_copy_of(event))
                .map_err(|_| ReadError::OutOfMemory)?;
        }
        Ok(())
    }

    /// The read begins in the files, with this event or right behind it. Behind it, it is the last known one (ITEM-16).
    fn begins_behind(&mut self, event: EventPosition, side: Side) {
        self.last_known = matches!(side, Side::After { .. }).then_some(event);
    }
}

/// The other source holds another event under the number of the one with which the read begins, or behind which. Or the hub's event shows another history.
fn mismatch(side: Side, begins: EventPosition, next_found: Option<EventPosition>) -> JoinedItem {
    JoinedItem::Gap(Gap {
        reason: GapReason::PositionMismatch,
        last_known: matches!(side, Side::After { .. }).then_some(begins),
        next_found,
    })
}
