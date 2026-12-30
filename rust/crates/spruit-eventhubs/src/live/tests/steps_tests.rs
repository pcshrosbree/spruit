//! The rules of a live read, one event at a time. Each row says what follows from the first event that the hub gives.

use super::super::hub::Place;
use super::super::steps::{Arrival, LiveStart, LiveSteps, Outcome, Then};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::partition::resume::{Reference, Side};
use crate::partition::{Gap, GapReason};

const AFTER: Side = Side::After { merge_time: None };

fn position(sequence_number: i64, milliseconds: i64) -> EventPosition {
    EventPosition {
        sequence_number,
        enqueued_time: Timestamp::new(milliseconds),
    }
}

/// The event 5 of the checkpoint, at the time 50 and with the offset "o".
fn checkpoint() -> Reference {
    Reference {
        position: position(5, 50),
        offset: "o".to_owned(),
    }
}

fn from_checkpoint(side: Side) -> LiveSteps {
    LiveSteps::new(LiveStart::Event {
        event: checkpoint(),
        side,
    })
}

fn event(position: EventPosition, offset: &str) -> Arrival<'_> {
    Arrival {
        position,
        offset,
        is_readable: true,
    }
}

fn gap(
    reason: GapReason,
    last_known: Option<EventPosition>,
    next_found: Option<EventPosition>,
) -> Gap {
    Gap {
        reason,
        last_known,
        next_found,
    }
}

#[test]
fn the_first_event_is_compared_with_that_of_the_checkpoint() {
    let own = checkpoint().position;
    for (side, last_known) in [(AFTER, Some(own)), (Side::At, None)] {
        let is_at = last_known.is_none();
        let same = || if is_at { Then::Give } else { Then::PassOver };
        let unproven = gap(
            GapReason::PositionUnproven,
            last_known,
            is_at.then_some(own),
        );
        let mismatch = gap(GapReason::PositionMismatch, last_known, None);
        let later = position(6, 60);
        let missing = gap(GapReason::LivePositionMissing, last_known, Some(later));
        for (arrival, gap, then) in [
            (event(own, "o"), None, same()),
            (event(own, "p"), Some(unproven), same()),
            (
                event(position(5, 51), "o"),
                Some(mismatch),
                Then::Mismatch(checkpoint()),
            ),
            (event(later, "o"), Some(missing), Then::Give),
            (event(position(4, 50), "o"), None, Then::NotRising),
        ] {
            let mut steps = from_checkpoint(side);
            assert!(steps.compares() && !steps.has_met_an_event());
            assert_eq!(steps.comes(arrival), Outcome { gap, then });
            assert!(!steps.compares() && steps.has_met_an_event());
        }
    }
}

/// An event that cannot be read counts as any other where events are compared, and never becomes the last known one.
#[test]
fn an_unreadable_event_changes_no_reference() {
    let unreadable = |number| Arrival {
        is_readable: false,
        ..event(position(number, 10 * number), "o")
    };
    let instead = |number, last_known| {
        let reason = GapReason::EventUnreadable {
            event: position(number, 10 * number),
        };
        Outcome {
            gap: None,
            then: Then::GiveInstead(gap(reason, last_known, None)),
        }
    };
    let had = Side::After {
        merge_time: Some(50),
    };
    // The program has had the event of a checkpoint only if that has a merge time.
    for (side, last_had) in [(had, Some(checkpoint().position)), (AFTER, None)] {
        let mut steps = from_checkpoint(side);
        let passed_over = Outcome {
            gap: None,
            then: Then::PassOver,
        };
        assert_eq!(steps.comes(unreadable(5)), passed_over);
        assert_eq!(steps.comes(unreadable(6)), instead(6, last_had));
        assert_eq!(steps.comes(unreadable(7)), instead(7, last_had));
        let again = steps.comes(event(position(7, 99), "o"));
        assert_eq!(again.then, Then::NotRising);
    }

    let mut steps = LiveSteps::new(LiveStart::Earliest);
    assert_eq!(steps.comes(unreadable(1)), instead(1, None));
    assert_eq!(steps.comes(event(position(2, 20), "o")).then, Then::Give);
    assert_eq!(
        steps.comes(unreadable(3)),
        instead(3, Some(position(2, 20)))
    );
}

#[test]
fn an_event_without_a_place_shows_a_lost_place_only_behind_that_of_the_checkpoint() {
    let own = checkpoint().position;
    let time = Some(Timestamp::new(60));
    let missing = |next_found| Some(gap(GapReason::LivePositionMissing, Some(own), next_found));
    for (number, time, expected) in [
        (None, time, None),
        (Some(4), time, None),
        (Some(5), time, None),
        (Some(6), time, missing(Some(position(6, 60)))),
        (Some(6), None, missing(None)),
    ] {
        let mut steps = from_checkpoint(AFTER);
        assert_eq!(steps.cannot_be_placed(number, time), expected);
    }
    let mut steps = LiveSteps::new(LiveStart::Earliest);
    assert_eq!(steps.cannot_be_placed(Some(6), time), None);
}

#[test]
fn the_hub_is_asked_for_the_event_itself() {
    for side in [AFTER, Side::At] {
        let event = checkpoint();
        let start = LiveStart::Event { event, side };
        assert_eq!(start.place(), Place::AtNumber(5));
    }
    assert_eq!(LiveStart::Earliest.place(), Place::Beginning);
}
