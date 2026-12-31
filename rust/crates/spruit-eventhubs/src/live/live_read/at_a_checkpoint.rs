//! What a read of the hub from a checkpoint tells whoever has files too: whether the hub has the checkpoint's event (decision 0177).

use super::{LiveRead, LiveReadError};
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::reader::{LiveError, event_of};
use crate::partition::resume::Reference;
use crate::partition::{GapReason, Item};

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
