//! What a read of the hub puts aside once the hub has gone past its last event, for whoever can look for that event in the files too (ITEM-18, "A lost place").
//!
//! The gap item and the next event wait in [`LiveRead::ready`] meanwhile. By the time they are there, the read itself goes by the next event.

use super::at_the_return::WithEpoch;
use super::{LiveRead, LiveReadError};
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::jump_check::Heard;
use crate::live::reader::{LiveError, event_of};
use crate::partition::known_events::{KnownEvent, KnownEvents};
use crate::partition::resume::Reference;
use crate::partition::which_error::{Rank, Ranked, first_of};
use crate::partition::{Gap, GapReason, Item};

/// Where the read was before the hub went past its last event.
pub(crate) struct LostPlace {
    pub(crate) last: Reference,
    /// The merge time behind that event. `None` if the program hasn't had it.
    pub(crate) merge_time: Option<i64>,
    /// The events that the read knew of then. In the files, the stream can still come to them.
    pub(crate) known: KnownEvents,
    /// What the hub had said by then.
    pub(crate) heard: Heard,
    pub(crate) epochs: Epochs,
}

/// The last event, and the one with which the hub has gone past it.
#[derive(Debug, Clone, Copy)]
pub(crate) struct Epochs {
    last: WithEpoch,
    next: WithEpoch,
}

impl Epochs {
    /// What the read compares with at its return. `None` if the hub may have another history already, so that the read may not leave it without a word.
    pub(crate) fn to_leave_with(self) -> Option<WithEpoch> {
        self.next.has_the_epoch_of(self.last).then_some(self.next)
    }
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// Takes what was put aside. `None` if the next item isn't one for a place that was lost after a break.
    ///
    /// The error says that there was no memory for a copy of the last event. Only who looks for that event needs the copy, so this read goes on.
    pub(crate) fn take_lost_place(&mut self) -> Option<Result<LostPlace, LiveError>> {
        self.lost.take()
    }

    /// The same as [`Self::puts_its_place_aside`], if the place was lost with the event that has just come.
    pub(super) fn may_put_its_place_aside(&mut self, gap: Option<&Gap>, message: &[u8]) {
        if let Some(known) = self.steps.take_known_before_the_loss() {
            self.puts_its_place_aside(gap, known, message);
        }
    }

    /// Takes a failure of the strategy or a lack of memory that stands behind what is in hand: the read has ended with it, or a question of a silence has (decision 0183).
    pub(crate) fn take_what_waits(&mut self) -> Option<LiveReadError> {
        let has_ended =
            |error: &LiveReadError| matches!(error.rank(), Rank::Strategy | Rank::Memory);
        let ended = match self.ready.back() {
            Some(Err(error)) if has_ended(error) => self.take_fault(),
            Some(_) | None => None,
        };
        let question = self.take_failed_question();
        match ended {
            Some(error) => Some(first_of(error, question)),
            None => question,
        }
    }

    /// The files have this event behind the last one. If the stream goes past it without it, a gap item says so. That in hand covers all that is in front of the hub's next event, but not another
    /// event under the number of that one. Then a second item follows, with the same bounds (decision 0191, point 6).
    pub(crate) fn has_seen_in_the_files(&mut self, event: KnownEvent) {
        let Some(Ok(Item::Gap(gap))) = self.ready.front() else {
            return self.steps.has_seen_in_the_files(event);
        };
        let gap = *gap;
        match gap.next_found {
            Some(next) if event.number() < next.sequence_number || event.is(next) => {}
            Some(next) if event.number() == next.sequence_number => {
                self.ready.pop_front();
                let another = Gap {
                    reason: GapReason::KnownEventMissing,
                    ..gap
                };
                let is_told = matches!(self.ready.front(), Some(Ok(Item::Gap(told))) if told.reason == another.reason);
                // If the hub's event can't be used, the read ends with its error.
                if !is_told && matches!(self.ready.front(), Some(Ok(_))) {
                    self.ready.push_front(Ok(Item::Gap(another)));
                }
                self.ready.push_front(Ok(Item::Gap(gap)));
            }
            Some(_) | None => self.steps.has_seen_in_the_files(event),
        }
    }

    /// To be called before the next event counts for anything. `known` is from before that event too, and `next` is its message.
    pub(super) fn puts_its_place_aside(
        &mut self,
        gap: Option<&Gap>,
        known: KnownEvents,
        next: &[u8],
    ) {
        // Whoever only looks whether the hub has a place knows already what the files have.
        let Some(gap) = gap.filter(|_| self.silence_counts) else {
            return;
        };
        if gap.reason != GapReason::LivePositionMissing {
            return;
        }
        // One that the hub hasn't given to this read is that of a checkpoint or of the files, and they have been searched for it, or have given it.
        let Some(message) = &self.kept.last else {
            return;
        };
        let last = match event_of(message.bytes()) {
            Ok(last) => last,
            Err(error) => {
                self.lost = Some(Err(error));
                return;
            }
        };
        // An event that is still to come is no last one, and the item doesn't name it.
        if Some(last.position) != gap.last_known {
            return;
        }
        let epochs = Epochs {
            last: WithEpoch::of(message.bytes()),
            next: WithEpoch::of(next),
        };
        self.lost = Some(Ok(LostPlace {
            last,
            merge_time: self.state.merge_time(),
            known,
            heard: *self.jumps.heard(),
            epochs,
        }));
    }
}
