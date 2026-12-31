//! The whole check: what the numbers show, and the list of delivered events, by which a repeat is left out (CHECK-11 to CHECK-15).
//!
//! This is the only place where an event is taken away from a program. So whenever the check isn't sure, the event is delivered.

pub(super) mod content;
pub(super) mod delivered_events;
pub(super) mod fields;
pub(super) mod form;
pub(super) mod keyed_hash;
pub(super) mod no_random_bits;
pub(super) mod places;
pub(super) mod value;

use std::fmt;

use super::Check;
use super::answer::Answer;
use super::counts::Counts;
use super::finding::Finding;
use crate::Envelope;
use content::Content;
use delivered_events::{DeliveredEvents, Delivery, EVENTS};
use keyed_hash::KeyedHash;
use no_random_bits::NoRandomBits;

/// What becomes of an event.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Checked {
    /// Whether its number came before. There is none for an event without a number that can be used.
    pub(super) answer: Option<Answer>,
    /// Whether the event reaches the program. The findings do in any case.
    pub(super) is_delivered: bool,
}

/// What the whole check has counted (CHECK-2).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct AllCounts {
    pub(super) numbers: Counts,
    /// The events that were left out.
    pub(super) repeats: u64,
    /// The events whose number wasn't new, and for which nobody knows whether they were repeats.
    pub(super) not_compared: u64,
}

/// The check for one partition and one read. Whenever a read begins again, it needs a new one: this one would leave out events that the
/// program hasn't finished.
pub(super) struct EventCheck {
    numbers: Check,
    delivered: DeliveredEvents,
    repeats: u64,
    not_compared: u64,
}

impl EventCheck {
    /// Draws a secret key from the system. Without random bits there is no check, since one that quietly worked without its list would
    /// promise what it doesn't do.
    pub(super) fn new() -> Result<Self, NoRandomBits> {
        Self::with(Check::new(), EVENTS, getrandom::fill)
    }

    /// With the limits and the source of random bits that the caller gives. The source is a parameter for the tests of the shared cases,
    /// which have a fixed key, and for those of a source that fails.
    pub(super) fn with(
        numbers: Check,
        events: u16,
        source: impl FnOnce(&mut [u8]) -> Result<(), getrandom::Error>,
    ) -> Result<Self, NoRandomBits> {
        Ok(Self {
            numbers,
            delivered: DeliveredEvents::new(KeyedHash::draw(source)?, events),
            repeats: 0,
            not_compared: 0,
        })
    }

    pub(super) fn counts(&self) -> AllCounts {
        AllCounts {
            numbers: self.numbers.counts(),
            repeats: self.repeats,
            not_compared: self.not_compared,
        }
    }

    /// Takes the next event, and says whether it is delivered. `content` is what the envelope was read from. It is looked at only if the
    /// event has a number that can be used.
    ///
    /// Afterwards, `findings` has what this event brings, as with [`Check::take`]. They reach the program also if the event doesn't.
    ///
    /// # Allocations
    ///
    /// Those of [`Check::take`], and the growth of the list: up to its full length, and up to the most names that an event had.
    pub(super) fn take(
        &mut self,
        envelope: &Envelope<'_>,
        content: &Content<'_>,
        findings: &mut Vec<Finding>,
    ) -> Checked {
        let Envelope::Numbered(event) = envelope else {
            return Checked {
                answer: self.numbers.take(envelope, findings),
                is_delivered: true,
            };
        };
        // The list doesn't depend on what the numbers show, and the finding has its place among theirs. So the list comes first.
        let delivery = self.delivered.take(event.run, event.number, content);
        let is_used_twice = delivery == Delivery::NumberUsedTwice;
        let answer = self.numbers.take_known(envelope, is_used_twice, findings);
        match delivery {
            Delivery::Repeat => self.repeats = self.repeats.saturating_add(1),
            Delivery::NotComparable | Delivery::FirstOfNumber if answer != Some(Answer::New) => {
                self.not_compared = self.not_compared.saturating_add(1);
            }
            Delivery::NotComparable | Delivery::FirstOfNumber | Delivery::NumberUsedTwice => {}
        }
        Checked {
            answer,
            is_delivered: delivery != Delivery::Repeat,
        }
    }
}

/// The counts alone. The key and the hashes never leave the check, and the types that hold them can't be printed.
impl fmt::Debug for EventCheck {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("EventCheck")
            .field("counts", &self.counts())
            .finish_non_exhaustive()
    }
}

#[cfg(test)]
impl EventCheck {
    pub(super) fn delivered(&self) -> &DeliveredEvents {
        &self.delivered
    }
}
