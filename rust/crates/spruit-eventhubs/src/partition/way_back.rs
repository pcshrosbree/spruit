//! Where a live read goes on once the hub no longer has the read's last event (ITEM-18, "A lost place", decisions 0057, 0186, 0191 and 0194).
//!
//! These rules compare what the files and the hub have behind that event. They ask nobody and know no clock.

use super::known_events::KnownEvent;
use super::resume::is_much_later;
use crate::event::position::EventPosition;

/// The first event behind the last one that a source has.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct Next {
    pub(super) number: i64,
    /// `None` if its time can't be used.
    pub(super) position: Option<EventPosition>,
    /// Whether all three fields can be used. Otherwise no read can go on with it.
    pub(super) is_usable: bool,
}

/// What the hub has in place of the last event.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct InTheHub {
    /// `None` if it has given nothing.
    pub(super) next: Option<Next>,
    /// Whether the read has had an event from the hub since it came from the files, or since it began.
    pub(super) has_given: bool,
}

/// What the files have for the last event.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum InTheFiles {
    /// The event itself, or probably.
    HaveIt { next: Option<Next> },
    /// Another event under its number.
    HaveAnotherOne {
        /// So much that the numbers may have begun again.
        is_much_later: bool,
    },
    /// An event with a lower number that is much later. So the numbers have begun again.
    HaveBegunAgain,
    LackIt {
        next: Option<Next>,
        /// Whether nothing can be missing in front of the next one. Otherwise a file that can't be read may hide what comes before it.
        is_certain: bool,
    },
}

impl InTheFiles {
    pub(super) fn next(self) -> Option<Next> {
        match self {
            Self::HaveIt { next } | Self::LackIt { next, .. } => next,
            Self::HaveAnotherOne { .. } | Self::HaveBegunAgain => None,
        }
    }
}

/// Where the read goes on.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum WayBack {
    /// In the hub, behind its gap item. The read has seen this event in the files, and the stream may not go past it without a word.
    StaysLive {
        remembers: Option<KnownEvent>,
    },
    ToTheFiles,
    /// Nowhere: the files have another event under the number of the last one.
    AnotherEvent {
        is_much_later: bool,
    },
    /// Nowhere: the numbers of the files have begun again.
    HasBegunAgain,
    /// Nowhere: both go on with one number, and with two events.
    TwoEvents,
    /// The same, and the files' event has no offset that can be used. So no mismatch can name it, and its own error ends the read.
    ErrorOfTheFiles,
    /// Nowhere: the hub's event has the lower number and is much later. So the two are of two histories.
    TwoHistories,
}

impl WayBack {
    /// What the read remembers if it stays live. `next` is the next event of the files. Of the other ways, the one to the files is built only for the case that they have the last event, and
    /// another epoch can keep the read from it. Each of the rest will end the read, and until that is built, it stays live behind its gap item. So that event counts there too.
    pub(super) fn remembered(self, next: Option<Next>) -> Option<KnownEvent> {
        match self {
            Self::StaysLive { remembers } => remembers,
            Self::ToTheFiles | Self::TwoEvents | Self::ErrorOfTheFiles | Self::TwoHistories => {
                next.map(Next::event)
            }
            // They show no next one.
            Self::AnotherEvent { .. } | Self::HasBegunAgain => None,
        }
    }
}

/// Where the read goes on behind its last event.
pub(super) fn way_back(last: EventPosition, hub: InTheHub, files: InTheFiles) -> WayBack {
    match files {
        InTheFiles::HaveIt { next } => behind_it(hub, next),
        InTheFiles::HaveAnotherOne { is_much_later } => WayBack::AnotherEvent { is_much_later },
        InTheFiles::HaveBegunAgain => WayBack::HasBegunAgain,
        InTheFiles::LackIt { next: None, .. } => WayBack::StaysLive { remembers: None },
        InTheFiles::LackIt {
            next: Some(next),
            is_certain,
        } => without_it(last, hub.next, next, is_certain),
    }
}

/// The files have the last event.
fn behind_it(hub: InTheHub, next: Option<Next>) -> WayBack {
    let Some(in_files) = next else {
        // If the read has just come from there, it would go round between the two (decision 0191, point 7).
        return if hub.has_given {
            WayBack::ToTheFiles
        } else {
            WayBack::StaysLive { remembers: None }
        };
    };
    let passes_one_of_the_hub = || {
        // One that can't be used ends the read, and one of another history may not hold the files back (decision 0194, points 2 and 3).
        let in_hub = hub.next.filter(|next| next.is_usable)?;
        let is_later = is_later_by_much(in_hub, in_files);
        Some(in_hub.number < in_files.number && !is_later)
    };
    if !in_files.is_usable || passes_one_of_the_hub() == Some(true) {
        return in_files.is_remembered();
    }
    WayBack::ToTheFiles
}

/// The files lack the last event, and have a later one.
fn without_it(
    last: EventPosition,
    in_hub: Option<Next>,
    in_files: Next,
    is_certain: bool,
) -> WayBack {
    // This comes first: such an event is of another history, and is held against nothing of the hub.
    if (in_files.position).is_some_and(|position| is_much_later(last, position)) {
        return WayBack::StaysLive { remembers: None };
    }
    let Some(in_hub) = in_hub.filter(|in_hub| in_hub.number <= in_files.number) else {
        return if in_files.is_usable && is_certain {
            WayBack::ToTheFiles
        } else {
            in_files.is_remembered()
        };
    };
    if in_hub.number == in_files.number {
        return under_one_number(in_hub, in_files);
    }
    // A mismatch needs all three fields of both (ITEM-18).
    if in_hub.is_usable && in_files.is_usable && is_later_by_much(in_hub, in_files) {
        return WayBack::TwoHistories;
    }
    in_files.is_remembered()
}

/// Both go on with this number.
fn under_one_number(in_hub: Next, in_files: Next) -> WayBack {
    let stays = WayBack::StaysLive { remembers: None };
    let (Some(one), Some(other)) = (in_hub.position, in_files.position) else {
        return stays;
    };
    if one == other || !in_hub.is_usable {
        stays
    } else if in_files.is_usable {
        WayBack::TwoEvents
    } else {
        WayBack::ErrorOfTheFiles
    }
}

fn is_later_by_much(one: Next, other: Next) -> bool {
    (one.position.zip(other.position)).is_some_and(|(one, other)| is_much_later(one, other))
}

impl Next {
    pub(super) fn event(self) -> KnownEvent {
        (self.position).map_or(KnownEvent::Number(self.number), KnownEvent::Event)
    }

    fn is_remembered(self) -> WayBack {
        WayBack::StaysLive {
            remembers: Some(self.event()),
        }
    }
}
