//! The rules of a live read, one event at a time. Each row says what follows from the first event that the hub gives.

use super::super::hub::Place;
use super::super::steps::{Arrival, Jump, Known, LiveStart, LiveSteps, Outcome, Then};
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

/// Behind the event 5 of the checkpoint and two that couldn't be read, after a break.
fn after_a_break() -> LiveSteps {
    let mut steps = from_checkpoint(AFTER);
    steps.comes(event(position(5, 50), "o"));
    for (number, offset) in [(7, "t"), (8, "u")] {
        steps.comes(Arrival {
            is_readable: false,
            ..event(position(number, 10 * number), offset)
        });
    }
    let newest = Reference {
        position: position(8, 80),
        offset: "u".to_owned(),
    };
    steps.is_opened_again(Some(checkpoint()), Some(newest));
    steps
}

/// The reader looks on until the newest reported event. If a later one comes in its place, nobody can say what that means.
#[test]
fn a_reported_event_without_the_newest_one_behind_it_ends_the_read() {
    let mut steps = after_a_break();
    let before = Arrival {
        is_readable: false,
        ..event(position(7, 70), "t")
    };
    assert_eq!(steps.comes(before).then, Then::PassOver);
    assert!(steps.looks_for_its_place());
    let outcome = steps.comes(event(position(9, 90), "v"));
    assert_eq!(
        (outcome.gap, outcome.then),
        (None, Then::NotTheSame(position(8, 80)))
    );
}

/// No event had come out before the break, so the hub was asked for the unreadable one itself. No sound hub begins before that.
#[test]
fn a_number_below_an_unreadable_event_alone_ends_the_read() {
    let mut steps = LiveSteps::new(LiveStart::Earliest);
    let newest = Reference {
        position: position(8, 80),
        offset: "u".to_owned(),
    };
    steps.is_opened_again(None, Some(newest));
    let lower = Arrival {
        is_readable: false,
        ..event(position(7, 70), "t")
    };
    let outcome = steps.comes(lower);
    assert_eq!((outcome.gap, outcome.then), (None, Then::NotRising));
}

/// The read ends with the error for the field. If the hub has gone past the last event by then, its item comes first (ITEM-22).
#[test]
fn an_event_that_cannot_be_placed_behind_a_lost_place_brings_the_item_first() {
    let lost = |next_found| {
        let last_known = Some(checkpoint().position);
        Some(gap(GapReason::LivePositionMissing, last_known, next_found))
    };
    let time = Some(Timestamp::new(90));
    for (number, time, expected) in [
        (Some(9), None, lost(None)),
        (Some(9), time, lost(Some(position(9, 90)))),
        (None, time, None),
        (Some(5), None, None),
        // It is among those that were reported.
        (Some(8), None, None),
    ] {
        let found = after_a_break().cannot_be_placed(number, time);
        assert_eq!(found, expected, "{number:?}");
    }
    // The hub hasn't gone past the last event, and nothing was reported behind it.
    for number in [4, 5] {
        let mut steps = LiveSteps::new(LiveStart::Earliest);
        steps.is_opened_again(Some(checkpoint()), None);
        assert_eq!(steps.cannot_be_placed(Some(number), None), None);
    }
    // Only an unreadable event has come before the break.
    for (number, last_known) in [(7, None), (8, None), (9, Some(None))] {
        let mut steps = LiveSteps::new(LiveStart::Earliest);
        let newest = Reference {
            position: position(8, 80),
            offset: "u".to_owned(),
        };
        steps.is_opened_again(None, Some(newest));
        let expected =
            last_known.map(|last_known| gap(GapReason::LivePositionMissing, last_known, None));
        assert_eq!(steps.cannot_be_placed(Some(number), None), expected);
    }
    let mut steps = after_a_break();
    steps.comes(event(position(5, 50), "o"));
    assert_eq!(steps.cannot_be_placed(Some(9), None), None);
    // The remembered event has come, and couldn't be read. So the stream doesn't go past it any more.
    let mut steps = after_a_break();
    steps.remembers(position(8, 80));
    assert_eq!(steps.cannot_be_placed(Some(9), None), lost(None));
    let mut steps = after_a_break();
    steps.remembers(position(9, 91));
    assert_eq!(steps.cannot_be_placed(Some(9), None), None);
}

/// No sound hub gives an event before the place that it was asked for, or numbers that go back.
#[test]
fn numbers_that_go_back_after_a_break_end_the_read() {
    let not_rising = |outcome: Outcome| {
        assert_eq!((outcome.gap, outcome.jump), (None, None));
        assert_eq!(outcome.then, Then::NotRising);
    };
    not_rising(after_a_break().comes(event(position(4, 40), "n")));
    for number in [5, 4] {
        let mut steps = after_a_break();
        let back = steps.comes(event(position(5, 50), "o"));
        assert_eq!(back.then, Then::PassOver);
        assert!(steps.looks_for_its_place());
        let again = Arrival {
            is_readable: false,
            ..event(position(number, 50), "o")
        };
        not_rising(steps.comes(again));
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
            assert_eq!(
                steps.comes(arrival),
                Outcome {
                    gap,
                    jump: None,
                    then
                }
            );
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
            jump: None,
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
            jump: None,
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

/// The hub's first answer has this oldest number.
fn held_from(oldest: i64) -> Known {
    Known::Answered {
        oldest,
        named_before: None,
    }
}

/// The jump that ends with this event, by what the machine says of it.
fn jump_at(steps: &mut LiveSteps, number: i64) -> Option<Jump> {
    let outcome = steps.comes(event(position(number, 10 * number), "o"));
    assert_eq!((outcome.gap, outcome.then), (None, Then::Give));
    outcome.jump
}

#[test]
fn only_a_step_of_more_than_one_is_a_jump() {
    let mut steps = LiveSteps::new(LiveStart::Earliest);
    // Before the first event there is nothing that could be missing.
    assert_eq!(jump_at(&mut steps, 5), None);
    assert_eq!(jump_at(&mut steps, 6), None);
    assert!(jump_at(&mut steps, 8).is_some());
    assert_eq!(jump_at(&mut steps, 9), None);
    assert!(jump_at(&mut steps, i64::MAX / 10).is_some());
}

#[test]
fn a_jump_is_a_hole_only_if_the_hub_still_holds_the_event_before_it() {
    let mut steps = LiveSteps::new(LiveStart::Earliest);
    jump_at(&mut steps, 5);
    let jump = jump_at(&mut steps, 9).unwrap();
    let due = |reason| Some(gap(reason, Some(position(5, 50)), Some(position(9, 90))));
    let missing = due(GapReason::LivePositionMissing);
    let unproven = due(GapReason::LiveContinuityUnproven);
    for (known, expected) in [
        (held_from(0), None),
        (held_from(5), None),
        (held_from(6), missing),
        (held_from(9), missing),
        (Known::NotProven, unproven),
    ] {
        assert_eq!(jump.gap(known), expected, "{known:?}");
    }
}

/// The number before a jump is that of the event that couldn't be read. But the last known event is one that the program has had, or behind
/// which the read begins.
#[test]
fn a_jump_behind_an_unreadable_event_counts_from_that_one() {
    let own = Some(checkpoint().position);
    let had = Side::After {
        merge_time: Some(50),
    };
    for (side, last_known) in [(had, own), (AFTER, own), (Side::At, None)] {
        let mut steps = from_checkpoint(side);
        let unreadable = |number| Arrival {
            is_readable: false,
            ..event(position(number, 10 * number), "o")
        };
        steps.comes(unreadable(5));
        assert_eq!(steps.comes(unreadable(6)).jump, None);
        let jump = steps.comes(unreadable(8)).jump.unwrap();
        assert_eq!(jump.gap(held_from(6)), None);
        let reason = GapReason::LivePositionMissing;
        let expected = gap(reason, last_known, Some(position(8, 80)));
        assert_eq!(jump.gap(held_from(7)), Some(expected));
    }
}

/// The event of the checkpoint is the one before the jump, although it doesn't come out.
#[test]
fn there_can_be_a_jump_right_behind_the_event_of_the_checkpoint() {
    let mut steps = from_checkpoint(AFTER);
    let first = steps.comes(event(checkpoint().position, "o"));
    assert_eq!((first.jump, first.then), (None, Then::PassOver));
    let jump = jump_at(&mut steps, 7).unwrap();
    assert_eq!(jump.gap(held_from(5)), None);
    let bounds = (Some(checkpoint().position), Some(position(7, 70)));
    let unproven = gap(GapReason::LiveContinuityUnproven, bounds.0, bounds.1);
    assert_eq!(jump.gap(Known::NotProven), Some(unproven));
    let reason = GapReason::LivePositionMissing;
    let expected = gap(reason, bounds.0, bounds.1);
    assert_eq!(jump.gap(held_from(6)), Some(expected));

    // From the first event on that comes out, it is that one.
    let jump = jump_at(&mut steps, 9).unwrap();
    let expected = gap(reason, Some(position(7, 70)), Some(position(9, 90)));
    assert_eq!(jump.gap(held_from(8)), Some(expected));
}

#[test]
fn a_jump_over_the_remembered_event_is_none_since_the_stream_ends_there() {
    for (remembered, is_a_jump) in [
        // The stream has gone past it, or gets it now.
        (position(5, 50), true),
        (position(9, 90), true),
        (position(6, 60), false),
        (position(8, 80), false),
        // Another event has its number.
        (position(9, 91), false),
        (position(10, 100), true),
    ] {
        let mut steps = LiveSteps::new(LiveStart::Earliest);
        steps.remembers(remembered);
        assert_eq!(jump_at(&mut steps, 5), None);
        let jump = jump_at(&mut steps, 9);
        assert_eq!(jump.is_some(), is_a_jump, "{remembered:?}");
    }
}

/// The hub had the event that an earlier answer names, and it hasn't come. So it is gone, although the oldest number says otherwise.
#[test]
fn an_event_inside_the_jump_that_an_earlier_answer_has_named_is_lost() {
    let mut steps = LiveSteps::new(LiveStart::Earliest);
    jump_at(&mut steps, 5);
    let jump = jump_at(&mut steps, 9).unwrap();
    for (named, is_lost) in [(4, false), (5, false), (6, true), (8, true), (9, false)] {
        let known = Known::Answered {
            oldest: 0,
            named_before: Some(named),
        };
        assert_eq!(jump.gap(known).is_some(), is_lost, "{named}");
    }
}

/// The event 5 may be missing: the hub has confirmed it, or a gap item covers what is behind it. Whether nothing had come yet or a break is behind the read,
/// what comes is compared all the same.
#[test]
fn an_event_that_may_be_missing_is_still_compared() {
    for (is_gone, is_broken) in [(false, false), (false, true), (true, false), (true, true)] {
        let made = || {
            let mut steps = from_checkpoint(AFTER);
            if is_broken {
                steps.comes(event(position(5, 50), "o"));
                steps.is_opened_again(Some(checkpoint()), None);
            } else {
                steps.starts_again();
            }
            assert_eq!(steps.has_been_opened_again(), is_broken);
            assert!(steps.looks_for_its_place());
            if is_gone {
                let item = gap(GapReason::LivePositionMissing, Some(position(5, 50)), None);
                assert_eq!(steps.everything_has_gone(), item);
            } else {
                steps.is_confirmed();
            }
            assert!(!steps.looks_for_its_place());
            steps
        };
        let name = format!("gone: {is_gone}, broken: {is_broken}");
        let late = made().comes(event(position(5, 50), "o"));
        assert_eq!(
            (late.gap, late.jump, late.then),
            (None, None, Then::PassOver),
            "{name}"
        );
        let other = made().comes(event(position(5, 51), "o"));
        let mismatch = gap(GapReason::PositionMismatch, Some(position(5, 50)), None);
        assert_eq!(other.gap, Some(mismatch), "{name}");
        assert!(matches!(other.then, Then::Mismatch(_)), "{name}");
        let lower = made().comes(event(position(4, 40), "n"));
        assert_eq!((lower.gap, lower.then), (None, Then::NotRising), "{name}");
        let next = made().comes(event(position(6, 60), "p"));
        assert_eq!(
            (next.gap, next.jump, next.then),
            (None, None, Then::Give),
            "{name}"
        );
        let mut steps = made();
        let later = steps.comes(event(position(9, 90), "r"));
        assert_eq!((later.gap, later.then), (None, Then::Give), "{name}");
        // The item covers the jump to the next event, and none behind that.
        assert_eq!(later.jump.is_some(), !is_gone, "{name}");
        assert!(jump_at(&mut steps, 12).is_some(), "{name}");
        assert_eq!(made().cannot_be_placed(Some(9), None), None, "{name}");
    }
}

/// A confirmed place holds for the receiver that is open. An item holds until the next event.
#[test]
fn only_an_item_outlasts_the_next_opening() {
    let lost = gap(
        GapReason::LivePositionMissing,
        Some(position(5, 50)),
        Some(position(9, 90)),
    );
    for (is_gone, expected) in [(false, Some(lost)), (true, None)] {
        let mut steps = from_checkpoint(AFTER);
        if is_gone {
            steps.everything_has_gone();
        }
        // It changes nothing under an open item.
        steps.is_confirmed();
        steps.starts_again();
        assert_eq!(steps.looks_for_its_place(), !is_gone);
        let next = steps.comes(event(position(9, 90), "r"));
        assert_eq!(
            (next.gap, next.jump, next.then),
            (expected, None, Then::Give)
        );
    }
}

#[test]
fn an_event_is_due_only_at_a_resume_at_it_and_until_it_comes() {
    assert!(!LiveSteps::new(LiveStart::Earliest).is_due());
    assert!(!from_checkpoint(AFTER).is_due());
    let mut steps = from_checkpoint(Side::At);
    assert!(steps.is_due());
    // The program hasn't had it, so the item doesn't name it as known.
    assert_eq!(
        steps.everything_has_gone(),
        gap(GapReason::LivePositionMissing, None, None)
    );
    // It can still come behind the item.
    assert!(steps.is_due());
    assert_eq!(steps.comes(event(position(5, 50), "o")).then, Then::Give);
    assert!(!steps.is_due());
}
