//! The epoch that the hub puts on each event that is read live, and how it is compared as a read that had gone to the files comes back.
//!
//! If the hub has failed over while the read was in the files, it can have lost events and given others their numbers. Neither a number nor a time shows that, and the files don't
//! have the epoch. So the read keeps the one with which it left the hub, and the first event that the hub gives it at its return decides.

use std::fmt;

use super::{LiveRead, LiveReadError};
use crate::event::position::EventPosition;
use crate::live::hub::HubPartition;
use crate::live::hub_question::HubQuestion;
use crate::live::reader::{epoch_of, position_of};

/// An event of the hub's, and its epoch.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct WithEpoch {
    /// `None` if its number, its time or its offset can't be used.
    pub(crate) event: Option<EventPosition>,
    /// `None` if the message has none that can be used.
    pub(crate) epoch: Option<i64>,
}

impl WithEpoch {
    pub(super) fn of(message: &[u8]) -> Self {
        Self {
            event: position_of(message).ok(),
            epoch: epoch_of(message),
        }
    }

    /// Whether both have the same epoch. A missing one is never the same.
    pub(crate) fn has_the_epoch_of(self, other: Self) -> bool {
        self.epoch.is_some() && self.epoch == other.epoch
    }
}

impl fmt::Display for WithEpoch {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.event {
            Some(event) => write!(
                f,
                "the event with the sequence number {}, enqueued at {}",
                event.sequence_number, event.enqueued_time
            ),
            None => f.write_str("an event whose place can't be used"),
        }?;
        match self.epoch {
            Some(epoch) => write!(f, " (epoch {epoch})"),
            None => f.write_str(" (no epoch)"),
        }
    }
}

impl<P: HubPartition + HubQuestion> LiveRead<P>
where
    P::Receiver: 'static,
{
    /// The program's read had left the hub with this event in hand, and may come back with this read.
    pub(crate) fn may_come_back_from(&mut self, left: WithEpoch) {
        self.left_with = Some(left);
    }

    /// The error for another epoch, if the hub's first event has one and this read wasn't the program's own yet.
    pub(crate) fn take_another_epoch(&mut self) -> Option<LiveReadError> {
        self.another_epoch.take()
    }

    /// The hub has given an event, which may still be passed over. Only the first one is compared. If the program has this read already, the error ends it. Otherwise it waits for whoever
    /// decides whether the program comes back.
    ///
    /// This is the first thing that is done with a message, and it needs no memory. So nothing that fails behind it can hide another epoch.
    pub(super) fn compares_the_epoch(&mut self, message: &[u8]) -> Result<(), LiveReadError> {
        let Some(left) = self.left_with else {
            return Ok(());
        };
        self.left_with = None;
        // An event whose place can't be used ends the read by its own error, and a new read can meet that again. The other epoch it can't.
        let found = WithEpoch::of(message);
        if left.has_the_epoch_of(found) {
            return Ok(());
        }
        let error = LiveReadError::AnotherEpoch {
            left,
            found,
            last_sequence_number: None,
        };
        // Nobody counts a silence of the hub before the program has the read.
        if self.silence_counts {
            return Err(error);
        }
        self.another_epoch = Some(error);
        Ok(())
    }

    /// The read is over, and nobody has looked at the messages that have come. If the first of them has another epoch, this is the error for it, or whoever decides gets it.
    pub(super) fn another_epoch_in_hand(&mut self) -> Option<LiveReadError> {
        let messages = std::mem::take(&mut self.messages);
        let first = messages.front()?;
        self.compares_the_epoch(first.bytes()).err()
    }
}
