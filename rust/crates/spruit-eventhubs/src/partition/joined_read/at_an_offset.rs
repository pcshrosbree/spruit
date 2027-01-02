//! What the read does at a start at or after an offset, until it is known which source has its first event (ITEM-19, decisions 0055, 0119, 0172 and 0190).
//!
//! The hub is asked first. If its first event there is the one that is meant, the files are looked at under that event's number, and the read begins in them if they
//! hold it too. If not, the files are searched for the offset itself.

use super::{
    FilesPart, JoinedItem, JoinedRead, JoinedReadError, Last, Origin, Phase, copy_of, place_of,
};
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::live_read::{
    FirstAtTheOffset, HubMismatch, HubsWord, LiveRead, LiveReadError, OtherEvent,
};
use crate::partition::files_error::FilesError;
use crate::partition::join::{Beginning, beginning};
use crate::partition::resume::{InTheFiles, Reference, Side};
use crate::partition::{FilesRead, Gap, GapReason, Item};

impl<'f, P: HubPartition + HubQuestion + Clone> JoinedRead<'f, P>
where
    P::Receiver: 'static,
{
    /// The hub has given its first event at the offset, or its read has ended without one.
    pub(super) fn has_looked_for_the_offset(
        &mut self,
        files: Box<FilesRead<'f>>,
        mut hub: LiveRead<P>,
    ) {
        let other = match hub.take_first_at_the_offset() {
            // What ends the hub's read beside its event goes first, such as a strategy that panics.
            Some(FirstAtTheOffset::TheOne { event, side })
                if !matches!(hub.ready(), Some(Err(_))) =>
            {
                self.has_the_event(files, hub, event, side);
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
    fn has_the_event(
        &mut self,
        mut files: Box<FilesRead<'f>>,
        mut hub: LiveRead<P>,
        event: Reference,
        side: Side,
    ) {
        let position = event.position;
        match files.begins_where_the_hub_does(event, side) {
            Ok(InTheFiles::TheSame) => {
                self.begins_behind(position, side);
                let mut next = files.next();
                // The offsets differ, so this comes before anything else, whichever source the next event is from.
                if let Some(Ok(Item::Gap(gap))) = &next
                    && gap.reason == GapReason::PositionUnproven
                {
                    self.ready.push_back(Ok(JoinedItem::Gap(*gap)));
                    next = files.next();
                }
                match next {
                    Some(Ok(item)) => {
                        // The receiver closes before anything comes out.
                        drop(hub);
                        self.phase = Phase::InTheFiles(Box::new(FilesPart::FromAPlace(*files)));
                        self.gives(Origin::Files, item);
                    }
                    Some(Err(error)) => self.fails(error),
                    // It is their last one, and the read begins behind it.
                    None => self.phase = Phase::InTheHub(Box::new(hub)),
                }
            }
            Ok(InTheFiles::AnotherOne) => {
                let next_found = match side {
                    // At the offset, its event is in hand. If it can't be read, its own item comes next, and names the same event.
                    Side::At => Some(position),
                    // Whether the hub has given the next one too depends on its deliveries, and the stream may not (decision 0190).
                    Side::After { .. } => None,
                };
                self.ready
                    .push_back(Ok(mismatch(side, position, next_found)));
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Ok(InTheFiles::Nothing) => self.phase = Phase::InTheHub(Box::new(hub)),
            Ok(InTheFiles::LaterOne(known)) => {
                // The stream doesn't go past it without a word, also if the hub has skipped its number.
                hub.remembers(known);
                self.phase = Phase::InTheHub(Box::new(hub));
            }
            Err(error) => self.fails(error),
        }
    }

    /// The hub hasn't given the event. `other` is what it has given instead.
    fn looks_in_the_files(
        &mut self,
        mut files: Box<FilesRead<'f>>,
        hub: HubsWord,
        other: Option<OtherEvent>,
    ) {
        let (event, side) = match files.begins_at_its_offset() {
            Ok(begun) => begun,
            Err(mut files) => {
                if let FilesError::OffsetNotFound { other_number, .. } = &mut files {
                    if let HubsWord::AnotherEvent {
                        with_the_offset: Some(number),
                    } = hub
                    {
                        *other_number = Some(number);
                    }
                    self.fails(JoinedReadError::OffsetNotFound { files, hub });
                } else {
                    self.fails(files);
                }
                return;
            }
        };
        self.begins_behind(event.position, side);
        let next = files.next();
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
        self.phase = Phase::InTheFiles(Box::new(FilesPart::FromAPlace(*files)));
        match next {
            Some(Ok(item)) => self.gives(Origin::Files, item),
            Some(Err(error)) => self.fails(error),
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
