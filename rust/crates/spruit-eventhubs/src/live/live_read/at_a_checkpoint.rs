//! What a read of the hub from a checkpoint tells whoever has files too: whether the hub has the checkpoint's event (decision 0177).

use super::{LiveRead, LiveReadError};
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::hub_start::HubStart;
use crate::live::reader::{LiveError, event_of};
use crate::partition::resume::Reference;
use crate::partition::which_error::{Rank, Ranked};
use crate::partition::{Gap, GapReason, Item};

/// What the hub's first event says.
pub(crate) enum HubAtTheCheckpoint {
    /// It is the checkpoint's event, or probably.
    HasIt,
    /// The hub goes on behind it.
    HasGonePast(NextOfTheHub),
    /// The read has ended with it.
    Ends,
}

/// The hub's first event behind that of the checkpoint.
#[derive(Clone, Copy)]
pub(crate) struct NextOfTheHub {
    pub(crate) number: i64,
    /// `None` if its time can't be used.
    pub(crate) position: Option<EventPosition>,
    /// If not, its own error ends the read once it is due.
    pub(crate) is_usable: bool,
}

/// The hub's first event, if something else has ended the read at it.
#[derive(Debug, Clone, Copy)]
pub(crate) struct FailedAt {
    pub(crate) number: Option<i64>,
    /// `None` if its time can't be used.
    pub(crate) position: Option<EventPosition>,
    /// Whether all three of its fields can be used.
    pub(crate) is_whole: bool,
}

impl FailedAt {
    pub(super) fn whole(position: EventPosition) -> Self {
        Self {
            number: Some(position.sequence_number),
            position: Some(position),
            is_whole: true,
        }
    }
}

/// At a start, the strategy has panicked at the hub's first event, or memory has run out there.
pub(crate) struct FailedStart {
    pub(crate) at: FailedAt,
    /// What the hub's read would say in front of that event, if nothing else came before it.
    pub(crate) gap: Option<Gap>,
    /// At a start at a number or at a time: where that was, by all that the hub had shown.
    pub(crate) start: Option<HubStart>,
    pub(crate) error: LiveReadError,
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// To be asked once the first event has been met. Nothing is taken by that.
    pub(crate) fn has_the_checkpoints_event(&self) -> HubAtTheCheckpoint {
        let mut ready = self.ready.iter();
        let (first, second) = (ready.next(), ready.next());
        let gap = match first {
            None if self.is_over() => return HubAtTheCheckpoint::Ends,
            None | Some(Ok(Item::Events(_))) => return HubAtTheCheckpoint::HasIt,
            Some(Err(_)) => return HubAtTheCheckpoint::Ends,
            Some(Ok(Item::Gap(gap))) => gap,
        };
        let next = match (gap.reason, second) {
            (GapReason::PositionUnproven | GapReason::EventUnreadable { .. }, second) => {
                return if matches!(second, Some(Err(_))) {
                    HubAtTheCheckpoint::Ends
                } else {
                    HubAtTheCheckpoint::HasIt
                };
            }
            (GapReason::LivePositionMissing, Some(Ok(_))) => {
                gap.next_found.map(|position| NextOfTheHub {
                    number: position.sequence_number,
                    position: Some(position),
                    is_usable: true,
                })
            }
            (
                GapReason::LivePositionMissing,
                Some(Err(LiveReadError::Message(LiveError::Event {
                    sequence_number: Some(number),
                    ..
                }))),
            ) => Some(NextOfTheHub {
                number: *number,
                position: gap.next_found,
                is_usable: false,
            }),
            _ => None,
        };
        next.map_or(HubAtTheCheckpoint::Ends, HubAtTheCheckpoint::HasGonePast)
    }

    /// The hub's first event, if the read has ended at it with a failure of its own, behind an item for what the hub has removed. That event doesn't come out.
    pub(crate) fn failed_behind_a_loss(&self) -> Option<FailedAt> {
        match self.ready.front() {
            Some(Ok(Item::Gap(gap))) if gap.reason == GapReason::LivePositionMissing => {
                self.ends_at
            }
            _ => None,
        }
    }

    /// Takes all that the read would give. `None` if it has not ended so, or if the hub alone shows another history: then its item is settled.
    pub(crate) fn take_failed_start(&mut self) -> Option<FailedStart> {
        let is_failure =
            |error: &LiveReadError| matches!(error.rank(), Rank::Strategy | Rank::Memory);
        let (at, Some(Err(error))) = (self.ends_at?, self.ready.back()) else {
            return None;
        };
        let gap = match self.ready.front() {
            Some(Ok(Item::Gap(gap))) => Some(*gap),
            _ => None,
        };
        if !is_failure(error) || gap.is_some_and(|gap| gap.reason == GapReason::PositionMismatch) {
            return None;
        }
        let error = self.take_fault()?;
        self.ready.clear();
        Some(FailedStart {
            at,
            gap,
            start: self.ended_start.take(),
            error,
        })
    }

    /// It isn't settled.
    pub(crate) fn leaves_its_item_out(&mut self) {
        self.ready.pop_front();
    }

    /// The event that came first, whole. `None` if a field of it can't be used.
    pub(crate) fn first_event_whole(&self) -> Result<Option<Reference>, LiveReadError> {
        if let Some(message) = &self.kept.last {
            return Ok(Some(event_of(message.bytes())?));
        }
        let unreadable = self.kept.unreadable.as_ref().map(super::copy_of);
        Ok(unreadable.transpose()?)
    }

    /// Why the event that came first can't be used.
    pub(crate) fn take_fault(&mut self) -> Option<LiveReadError> {
        self.ready.pop_back()?.err()
    }

    /// The hub has named the checkpoint's event as its newest one, so nothing is missing behind that. This holds for the receiver that is open (decision 0166).
    pub(crate) fn is_confirmed(&mut self) {
        if self.trouble().is_none() {
            self.steps.is_confirmed();
        }
    }
}
