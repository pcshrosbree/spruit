//! The rules for a live link that brings nothing (decision 0166): when the hub is due to be asked for its newest event, and what its answer means.
//!
//! They are told how long the read has waited and what has come. They ask nobody and have no clock.

use std::time::Duration;

use crate::event::position::EventPosition;
use crate::question::PartitionRange;
use crate::retry::backoff::{draw, part_of};

/// How long a live link may bring nothing before the read asks the hub.
#[derive(Debug, Clone, Copy)]
pub(crate) struct SilenceTime {
    /// The silence time of the live link (decision 0067).
    pub(crate) time: Duration,
    /// Says for each silence how much of another half of that time comes on top: nothing with 0, and nearly all of it with the greatest number. If all
    /// senders of a hub stop at once, its partitions would otherwise all ask in the same second.
    pub(crate) share: fn() -> u32,
}

impl Default for SilenceTime {
    fn default() -> Self {
        Self {
            time: Duration::from_secs(60),
            share: draw,
        }
    }
}

impl SilenceTime {
    /// How long the next silence may last.
    pub(super) fn drawn(self) -> Duration {
        let half = self.time.checked_div(2).unwrap_or_default();
        self.time.saturating_add(part_of(half, (self.share)()))
    }
}

/// The event against which the hub's newest one is held.
#[derive(Debug, Clone, Copy)]
pub(super) struct LastEvent {
    /// Of the last event that has come, readable or not, or else of the one that the checkpoint names.
    pub(super) position: EventPosition,
    /// It still has to come out.
    pub(super) is_due: bool,
}

/// What the hub's newest event says.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Newest {
    /// The read lacks nothing that the hub has named.
    Known,
    /// The read hasn't got this event. A new receiver shows whether the link has stalled or the event has gone.
    Later,
    /// The hub names less than the read has got, or another event under the same number. The answer is old, or the hub has another history.
    Unclear,
}

/// What follows if a receiver has brought nothing for the answer time.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum EmptyLook {
    /// The read goes on waiting for this receiver.
    Waits,
    /// So it does, and all that the hub has named has gone. The program hears so once.
    Gone,
    /// It is a failed try.
    Failed,
}

/// See the module.
#[derive(Debug)]
pub(super) struct Silence {
    time: SilenceTime,
    /// So long the read has waited in this silence, all waits together.
    waited: Duration,
    /// So long this silence may last.
    length: Duration,
    /// What the hub had named when a look brought nothing, if no event has come since. Named again, it says nothing new.
    accounted: Option<EventPosition>,
    /// A gap item has said that all has gone up to the next event, and that one hasn't come yet.
    covers: bool,
}

impl Silence {
    pub(super) fn new(time: SilenceTime) -> Self {
        Self {
            time,
            waited: Duration::ZERO,
            length: time.drawn(),
            accounted: None,
            covers: false,
        }
    }

    /// The hub is due to be asked once the read has waited so much longer.
    pub(super) fn left(&self) -> Duration {
        self.length.saturating_sub(self.waited)
    }

    /// The read has waited so long, and nothing has come.
    pub(super) fn has_waited(&mut self, time: Duration) {
        self.waited = self.waited.saturating_add(time);
    }

    /// The next silence begins.
    pub(super) fn begins_anew(&mut self) {
        self.waited = Duration::ZERO;
        self.length = self.time.drawn();
    }

    /// Whether a gap item covers everything up to the next event.
    pub(super) fn covers(&self) -> bool {
        self.covers
    }

    /// An event has come that is new to the read.
    pub(super) fn an_event_came(&mut self) {
        self.accounted = None;
        self.covers = false;
    }

    /// Whether a look for this event has brought nothing, and no event has come since.
    pub(super) fn has_looked_for(&self, named: Option<EventPosition>) -> bool {
        named.is_some() && named == self.accounted
    }

    /// What an answer means. It counts as it is, also if it names less than an earlier one: that is what shows another history. `last` is `None` in a read
    /// from the earliest event to which none has come.
    pub(super) fn judges(&self, last: Option<LastEvent>, answer: &PartitionRange) -> Newest {
        let named = newest_of(answer);
        if self.has_looked_for(named) {
            return Newest::Known;
        }
        let Some(last) = last else {
            return if named.is_some() {
                Newest::Later
            } else {
                Newest::Known
            };
        };
        match named {
            Some(named) if named == last.position && last.is_due => Newest::Later,
            Some(named) if named == last.position => Newest::Known,
            Some(named) if named.sequence_number > last.position.sequence_number => Newest::Later,
            Some(_) | None => Newest::Unclear,
        }
    }

    /// A receiver has brought nothing for the answer time. `said` is what the hub has named, and what that means. `None` if it gave no useful answer.
    /// `has_named_a_place`: the program has, or the read has got to one. Not so in a read from the earliest event to which none has come.
    pub(super) fn looked_in_vain(
        &mut self,
        has_named_a_place: bool,
        said: Option<(Newest, Option<EventPosition>)>,
    ) -> EmptyLook {
        match said {
            Some((Newest::Known, _)) => EmptyLook::Waits,
            Some((Newest::Later, named)) => {
                self.accounted = named;
                if self.covers || !has_named_a_place {
                    // An item says it already, or the read has no place from which an event could be missing.
                    return EmptyLook::Waits;
                }
                self.covers = true;
                EmptyLook::Gone
            }
            Some((Newest::Unclear, named)) if self.covers => {
                self.accounted = named;
                EmptyLook::Waits
            }
            None if self.covers => EmptyLook::Waits,
            // This answer isn't kept: the same one again must not pass for a quiet partition.
            Some((Newest::Unclear, _)) | None => EmptyLook::Failed,
        }
    }
}

/// The hub's newest event. `None` if the partition never had one.
pub(super) fn newest_of(answer: &PartitionRange) -> Option<EventPosition> {
    match answer {
        PartitionRange::NeverHadAnEvent => None,
        PartitionRange::HadEvents {
            newest,
            enqueued_time,
            ..
        } => Some(EventPosition {
            sequence_number: *newest,
            enqueued_time: *enqueued_time,
        }),
    }
}
