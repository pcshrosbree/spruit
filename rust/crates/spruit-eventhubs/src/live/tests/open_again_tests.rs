//! What comes out after the hub was opened again (decision 0110, ITEM-18, ITEM-25). `try_tests.rs` has the tries themselves.

use std::pin::pin;
use std::sync::Arc;
use std::time::Duration;

use tokio::time;

use super::live_read_tests::{AFTER, BOTH_WAYS, all, call, first_gap, from, gets, position};
use super::messages::{message, message_with, time_of, unreadable};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{Noting, asking, at_once};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{Condition, EndingKind, Place, Step};
use crate::live::hub_question::NoRange;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::steps::LiveStart;
use crate::partition::resume::Side;
use crate::partition::{Gap, GapReason, Item};

const ANSWER_TIME: Duration = Duration::from_secs(10);
const MOMENT: Duration = Duration::from_millis(1);

/// Its tries follow each other at once, so the clock can stand still.
fn read_of(hub: &StandIn, start: LiveStart) -> LiveRead<StandIn> {
    LiveRead::new(hub.clone(), start, 10, ANSWER_TIME, at_once())
}

fn breaks(hub: &StandIn) {
    hub.ends(EndingKind::ConnectionFailed, None);
}

/// What the read gives until it waits. It has not ended.
#[track_caller]
fn words_of(read: &mut LiveRead<StandIn>) -> String {
    let (words, error) = all(read);
    assert!(error.is_none(), "{error:?}");
    words
}

/// A read from the earliest event of a hub with these events, once all of them have come out.
fn read_behind(
    hands_over: HandsOver,
    numbers: impl IntoIterator<Item = i64>,
) -> (StandIn, LiveRead<StandIn>) {
    let hub = StandIn::new(hands_over, 10);
    gets(&hub, numbers);
    let mut read = read_of(&hub, LiveStart::Earliest);
    words_of(&mut read);
    (hub, read)
}

#[tokio::test(start_paused = true)]
async fn a_break_leaves_no_sign() {
    for hands_over in BOTH_WAYS {
        let (hub, mut read) = read_behind(hands_over, 0..3);
        for next in 3..6 {
            breaks(&hub);
            gets(&hub, [next]);
            assert_eq!(words_of(&mut read), format!("{next} "));
        }
        let places = [
            Place::Beginning,
            Place::AtNumber(2),
            Place::AtNumber(3),
            Place::AtNumber(4),
        ];
        assert_eq!(hub.places(), places);
        assert_eq!((hub.questions(), hub.still_open()), (0, 1));
    }
}

/// The last event is no new one, so a number that is left out behind it is a jump like any other.
#[tokio::test(start_paused = true)]
async fn the_hub_is_asked_about_a_jump_right_behind_the_place() {
    for (gone, expected) in [(0, "3 "), (2, "live-position-missing 3 ")] {
        let (hub, mut read) = read_behind(HandsOver::All, 0..2);
        breaks(&hub);
        assert_eq!(words_of(&mut read), "");
        hub.falls_silent();
        gets(&hub, [3]);
        hub.removes_up_to(gone);
        hub.goes_on();
        assert_eq!(words_of(&mut read), expected);
        assert_eq!(hub.questions(), 1);
    }
}

/// The hub no longer holds the last event. The item covers the step to the next one, and nothing behind that.
#[tokio::test(start_paused = true)]
async fn a_lost_place_gives_an_item_and_the_read_goes_on() {
    for hands_over in BOTH_WAYS {
        let (hub, mut read) = read_behind(hands_over, 0..3);
        breaks(&hub);
        gets(&hub, [3, 4, 6]);
        hub.removes_up_to(3);
        let expected = Gap {
            reason: GapReason::LivePositionMissing,
            last_known: Some(position(2)),
            next_found: Some(position(4)),
        };
        assert_eq!(first_gap(&mut read), expected);
        assert_eq!(words_of(&mut read), "4 6 ");
        assert_eq!(hub.questions(), 1);
        breaks(&hub);
        gets(&hub, [7]);
        assert_eq!(words_of(&mut read), "7 ");
    }
}

/// It begins at the event behind the loss then, and there is no second item for that.
#[tokio::test(start_paused = true)]
async fn a_break_right_behind_a_lost_place() {
    for hands_over in BOTH_WAYS {
        let (hub, mut read) = read_behind(hands_over, 0..3);
        breaks(&hub);
        gets(&hub, [3, 4]);
        hub.removes_up_to(3);
        assert_eq!(words_of(&mut read), "live-position-missing 4 ");
        breaks(&hub);
        gets(&hub, [5]);
        assert_eq!(words_of(&mut read), "5 ");
        assert_eq!(hub.places()[2], Place::AtNumber(4));
        assert_eq!(hub.questions(), 0);
    }
}

/// The event behind a lost place can be unreadable. Then its own item comes second.
#[tokio::test(start_paused = true)]
async fn a_lost_place_before_an_event_that_cannot_be_read() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..3);
    breaks(&hub);
    hub.gets(3, message(3));
    hub.gets(4, unreadable(4));
    hub.removes_up_to(3);
    gets(&hub, [5]);
    assert_eq!(
        words_of(&mut read),
        "live-position-missing event-unreadable 5 "
    );
}

/// They were reported before the break, so none is reported twice.
#[tokio::test(start_paused = true)]
async fn events_that_cannot_be_read_are_reported_once() {
    for hands_over in BOTH_WAYS {
        let (hub, mut read) = read_behind(hands_over, 0..2);
        hub.gets(2, unreadable(2));
        hub.gets(3, unreadable(3));
        assert_eq!(words_of(&mut read), "event-unreadable event-unreadable ");
        for next in [4, 5] {
            breaks(&hub);
            assert_eq!(words_of(&mut read), "");
            breaks(&hub);
            hub.gets(next, unreadable(next));
            assert_eq!(words_of(&mut read), "event-unreadable ");
        }
        gets(&hub, [6]);
        assert_eq!(words_of(&mut read), "6 ");
        breaks(&hub);
        gets(&hub, [7]);
        assert_eq!(words_of(&mut read), "7 ");
        // It goes on at the last event that came out, not at one that couldn't be read.
        assert_eq!(hub.places()[4], Place::AtNumber(1));
        assert_eq!(hub.places()[5], Place::AtNumber(6));
        assert_eq!(hub.questions(), 0);
    }
}

/// No event has come out yet, but the read goes on at the newest one that was reported, and not at its start (ITEM-25). What was reported isn't new.
#[tokio::test(start_paused = true)]
async fn a_break_behind_first_events_that_cannot_be_read() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        hub.gets(5, unreadable(5));
        hub.gets(6, unreadable(6));
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "event-unreadable event-unreadable ");
        breaks(&hub);
        gets(&hub, [7]);
        assert_eq!(words_of(&mut read), "7 ");
        assert_eq!(hub.places(), [Place::Beginning, Place::AtNumber(6)]);

        // The same at the event of a checkpoint that the program has not had.
        let hub = StandIn::new(hands_over, 10);
        hub.gets(5, unreadable(5));
        hub.gets(6, unreadable(6));
        let mut read = read_of(&hub, from(5, "5", Side::At));
        assert_eq!(words_of(&mut read), "event-unreadable event-unreadable ");
        breaks(&hub);
        gets(&hub, [7]);
        assert_eq!(words_of(&mut read), "7 ");
        // The checkpoint names an event, so the read goes by that one, and looks for the other from there on.
        assert_eq!(hub.places(), vec![Place::AtNumber(5); 2]);
    }
}

/// No event has come out, and the one that was reported has gone. What was behind it may have gone too.
#[tokio::test(start_paused = true)]
async fn a_place_at_an_unreadable_event_alone_can_be_lost() {
    for hands_over in BOTH_WAYS {
        for start in [|| LiveStart::Earliest, || from(5, "5", Side::At)] {
            for next in [6, 7] {
                let hub = StandIn::new(hands_over, 10);
                hub.gets(5, unreadable(5));
                let mut read = read_of(&hub, start());
                assert_eq!(words_of(&mut read), "event-unreadable ");
                breaks(&hub);
                gets(&hub, 6..8);
                hub.removes_up_to(next - 1);
                let expected = Gap {
                    reason: GapReason::LivePositionMissing,
                    last_known: None,
                    next_found: Some(position(next)),
                };
                assert_eq!(first_gap(&mut read), expected);
                let rest = if next == 6 { "6 7 " } else { "7 " };
                assert_eq!(words_of(&mut read), rest);
                assert_eq!(hub.questions(), 0);
            }
        }
    }
}

/// The event of the checkpoint is what the read goes by, although nothing has come out for it. The unreadable one behind it is looked for from there on.
#[tokio::test(start_paused = true)]
async fn an_unreadable_event_behind_the_checkpoint_does_not_move_the_place() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        gets(&hub, [5]);
        hub.gets(6, unreadable(6));
        let mut read = read_of(&hub, from(5, "5", AFTER));
        assert_eq!(words_of(&mut read), "event-unreadable ");
        breaks(&hub);
        gets(&hub, [7]);
        assert_eq!(words_of(&mut read), "7 ");
        assert_eq!(hub.places(), vec![Place::AtNumber(5); 2]);
    }
}

/// The item of a lost place names the event of the checkpoint, also if that had gone before the read began and an item said so (ITEM-16).
#[tokio::test(start_paused = true)]
async fn a_lost_place_behind_the_checkpoint_names_its_event() {
    for was_gone in [false, true] {
        let hub = StandIn::new(HandsOver::All, 10);
        gets(&hub, [5]);
        hub.gets(6, unreadable(6));
        let expected = if was_gone {
            hub.removes_up_to(5);
            "live-position-missing event-unreadable "
        } else {
            "event-unreadable "
        };
        let mut read = read_of(&hub, from(5, "5", AFTER));
        assert_eq!(words_of(&mut read), expected);
        breaks(&hub);
        gets(&hub, [7, 8]);
        hub.removes_up_to(7);
        let expected = Gap {
            reason: GapReason::LivePositionMissing,
            last_known: Some(position(5)),
            next_found: Some(position(8)),
        };
        assert_eq!(first_gap(&mut read), expected);
        assert_eq!(words_of(&mut read), "8 ");
        assert_eq!(hub.places(), vec![Place::AtNumber(5); 2]);
    }
}

/// The checkpoint's event had gone before the read began. It is still the one that the read goes by, and the unreadable one behind it is still there. So
/// nothing is missing now.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_checkpoint_that_has_gone_stays_the_place() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        hub.gets(6, unreadable(6));
        hub.gets(7, unreadable(7));
        let mut read = read_of(&hub, from(5, "5", AFTER));
        let expected = "live-position-missing event-unreadable event-unreadable ";
        assert_eq!(words_of(&mut read), expected);
        breaks(&hub);
        gets(&hub, [8]);
        assert_eq!(words_of(&mut read), "8 ");
        assert_eq!(
            (hub.places(), hub.questions()),
            (vec![Place::AtNumber(5); 2], 0)
        );
        // From then on, it is the last event.
        breaks(&hub);
        assert_eq!(words_of(&mut read), "");
        assert_eq!(hub.places()[2], Place::AtNumber(8));
    }
}

/// The hub was made again, and has another event under the checkpoint's number. At the unreadable one, that would not have been seen.
#[tokio::test(start_paused = true)]
async fn another_event_under_the_number_of_the_checkpoint_ends_the_read_after_a_break_too() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.gets(6, unreadable(6));
    let mut read = read_of(&hub, from(5, "5", AFTER));
    let expected = "live-position-missing event-unreadable ";
    assert_eq!(words_of(&mut read), expected);
    breaks(&hub);
    hub.begins_anew();
    hub.gets(5, message_with(5, 7, "5"));
    let (words, error) = all(&mut read);
    assert_eq!(words, "position-mismatch ");
    assert!(matches!(error, Some(LiveReadError::PositionMismatch(_))));
}

/// A start at an event whose offset is another one in the hub, and that can't be read. After a break, it is compared with what the hub had given.
#[tokio::test(start_paused = true)]
async fn an_unreadable_event_of_the_checkpoint_is_kept_as_the_hub_gave_it() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.gets(5, unreadable(5));
    let mut read = read_of(&hub, from(5, "other", Side::At));
    assert_eq!(words_of(&mut read), "position-unproven event-unreadable ");
    breaks(&hub);
    gets(&hub, [6]);
    assert_eq!(words_of(&mut read), "6 ");
}

/// The hub has begun anew, and has none under the checkpoint's number yet. The error names that event.
#[tokio::test(start_paused = true)]
async fn a_refused_place_of_the_checkpoint_is_named() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.gets(6, unreadable(6));
    let mut read = read_of(&hub, from(5, "5", AFTER));
    let expected = "live-position-missing event-unreadable ";
    assert_eq!(words_of(&mut read), expected);
    breaks(&hub);
    hub.begins_anew();
    let error = all(&mut read).1;
    assert!(
        matches!(error, Some(LiveReadError::PlaceRefused { place, .. }) if place == position(5))
    );
}

/// The start is made again as it was, and its event is compared again.
#[tokio::test(start_paused = true)]
async fn a_break_before_the_first_event_makes_the_start_again() {
    for hands_over in BOTH_WAYS {
        for (side, expected) in [(AFTER, "6 "), (Side::At, "5 6 ")] {
            let hub = StandIn::new(hands_over, 10);
            hub.has_given(5);
            let mut read = read_of(&hub, from(5, "5", side));
            assert_eq!(words_of(&mut read), "");
            breaks(&hub);
            hub.begins_anew();
            gets(&hub, [5, 6]);
            assert_eq!(words_of(&mut read), expected);
            assert_eq!(hub.places(), vec![Place::AtNumber(5); 2]);
        }
    }
}

/// The program has not had any event in this read. The one behind which it began counts all the same.
#[tokio::test(start_paused = true)]
async fn a_break_right_behind_the_event_of_the_checkpoint() {
    let hub = StandIn::new(HandsOver::All, 10);
    gets(&hub, [5]);
    // The hub's own offset is what has to come back, and not that of the checkpoint.
    let mut read = read_of(&hub, from(5, "other", AFTER));
    assert_eq!(words_of(&mut read), "position-unproven ");
    breaks(&hub);
    gets(&hub, [6]);
    assert_eq!(words_of(&mut read), "6 ");
    assert_eq!(hub.places(), vec![Place::AtNumber(5); 2]);

    let mut read = read_of(&hub, from(6, "6", AFTER));
    assert_eq!(words_of(&mut read), "");
    breaks(&hub);
    gets(&hub, [7, 8]);
    hub.removes_up_to(7);
    let expected = Gap {
        reason: GapReason::LivePositionMissing,
        last_known: Some(position(6)),
        next_found: Some(position(8)),
    };
    assert_eq!(first_gap(&mut read), expected);
}

#[tokio::test(start_paused = true)]
async fn another_event_under_the_last_number_ends_the_read_with_both() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..3);
    breaks(&hub);
    hub.holds_another(2, message_with(2, 7, "secret"));
    gets(&hub, [3]);
    let expected = Gap {
        reason: GapReason::PositionMismatch,
        last_known: Some(position(2)),
        next_found: None,
    };
    assert_eq!(first_gap(&mut read), expected);
    let error = all(&mut read).1.unwrap();
    let words = format!("{error} {error:?}");
    assert!(!words.contains("secret"), "an offset is shown");
    let LiveReadError::PositionMismatch(events) = error else {
        panic!("{words}");
    };
    assert_eq!(events.expected.position, position(2));
    let found = EventPosition {
        sequence_number: 2,
        enqueued_time: Timestamp::new(7),
    };
    assert_eq!(events.found.position, found);
    assert_eq!(
        (&*events.expected.offset, &*events.found.offset),
        ("2", "secret")
    );
    assert_eq!(hub.still_open(), 0);
}

fn is_not_the_same(error: Option<&LiveReadError>, awaited: i64, found: i64) -> bool {
    matches!(error, Some(LiveReadError::NotTheSame { awaited: one, found: other })
        if *one == position(awaited) && *other == position(found))
}

/// What that means is open (ITEM-18). Nothing comes out that could be wrong.
#[tokio::test(start_paused = true)]
async fn the_last_event_with_another_offset_ends_the_read() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..3);
    breaks(&hub);
    hub.holds_another(2, message_with(2, time_of(2), "secret"));
    gets(&hub, [3]);
    let (words, error) = all(&mut read);
    assert_eq!(words, "");
    assert!(is_not_the_same(error.as_ref(), 2, 2));
    assert!(!format!("{} {error:?}", error.as_ref().unwrap()).contains("secret"));
}

/// A read behind the events 0 and 1, and behind 2 and 3, which were reported as unreadable. Then the connection breaks.
fn read_behind_reported_ones(hands_over: HandsOver) -> (StandIn, LiveRead<StandIn>) {
    let (hub, mut read) = read_behind(hands_over, 0..2);
    hub.gets(2, unreadable(2));
    hub.gets(3, unreadable(3));
    assert_eq!(words_of(&mut read), "event-unreadable event-unreadable ");
    breaks(&hub);
    (hub, read)
}

/// An event that was reported comes back in another form.
#[tokio::test(start_paused = true)]
async fn a_reported_event_that_is_not_the_same_ends_the_read() {
    let other_offset = [message_with(3, time_of(3), "other"), vec![0xff]].concat();
    for (number, another) in [(3, message(3)), (3, other_offset), (2, message(2))] {
        for gone in [-1, 1] {
            let (hub, mut read) = read_behind_reported_ones(HandsOver::All);
            hub.holds_another(number, another.clone());
            gets(&hub, [4]);
            hub.removes_up_to(gone);
            let (words, error) = all(&mut read);
            assert_eq!(words, "");
            assert!(is_not_the_same(error.as_ref(), 3, number));
        }
    }
}

/// Another event under the number of the newest reported one is as much a sign of another history as one under the last number.
#[tokio::test(start_paused = true)]
async fn another_event_under_the_number_of_a_reported_one_ends_the_read_with_both() {
    let readable = message_with(3, 7, "secret");
    let cannot_be_read = [readable.clone(), vec![0xff]].concat();
    for another in [readable, cannot_be_read] {
        for gone in [-1, 1, 2] {
            let (hub, mut read) = read_behind_reported_ones(HandsOver::All);
            hub.holds_another(3, another.clone());
            hub.removes_up_to(gone);
            let expected = Gap {
                reason: GapReason::PositionMismatch,
                last_known: Some(position(1)),
                next_found: None,
            };
            assert_eq!(first_gap(&mut read), expected);
            let Some(LiveReadError::PositionMismatch(events)) = all(&mut read).1 else {
                panic!("no mismatch");
            };
            assert_eq!(events.expected.position, position(3));
            assert_eq!(events.found.position.enqueued_time, Timestamp::new(7));
        }
    }
}

/// The last event has gone, and the newest reported one is there as it was. All up to that has come out or was reported, so nothing is missing. The
/// reported ones before it say nothing.
#[tokio::test(start_paused = true)]
async fn the_newest_reported_event_is_a_place_too() {
    for hands_over in BOTH_WAYS {
        for gone in [1, 2] {
            let (hub, mut read) = read_behind_reported_ones(hands_over);
            hub.removes_up_to(gone);
            assert_eq!(words_of(&mut read), "");
            gets(&hub, [4]);
            assert_eq!(words_of(&mut read), "4 ");
            assert_eq!((hub.openings(), hub.questions()), (2, 0));

            // A jump behind it is one like any other.
            let (hub, mut read) = read_behind_reported_ones(hands_over);
            hub.removes_up_to(gone);
            assert_eq!(words_of(&mut read), "");
            gets(&hub, [6]);
            assert_eq!(words_of(&mut read), "6 ");
            assert_eq!(hub.questions(), 1);
        }
    }
}

/// The last event and all that was reported behind it have gone. That is a lost place like any other.
#[tokio::test(start_paused = true)]
async fn a_lost_place_behind_reported_events_names_the_last_one_that_came_out() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..2);
    hub.gets(2, unreadable(2));
    words_of(&mut read);
    breaks(&hub);
    gets(&hub, [3, 4]);
    hub.removes_up_to(3);
    let expected = Gap {
        reason: GapReason::LivePositionMissing,
        last_known: Some(position(1)),
        next_found: Some(position(4)),
    };
    assert_eq!(first_gap(&mut read), expected);
    assert_eq!(words_of(&mut read), "4 ");
}

/// Nothing asks for that place again.
#[tokio::test(start_paused = true)]
async fn a_hub_that_refuses_the_place_after_a_break_ends_the_read() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..3);
    breaks(&hub);
    hub.begins_anew();
    gets(&hub, [0, 1]);
    let (words, error) = all(&mut read);
    assert_eq!(words, "");
    let Some(LiveReadError::PlaceRefused { place, ending }) = error else {
        panic!("another error");
    };
    assert_eq!(place, position(2));
    // Why, for a report.
    assert_eq!(ending.step, Step::OpeningTheReceiver);
    assert_eq!(ending.condition, Some(Condition::ArgumentError));
    assert_eq!((hub.openings(), hub.still_open()), (2, 0));
    // The program can keep a read that is over.
    assert!(!read.holds_messages());
}

/// Its offset can be as long as a message, and only the read of both sources compares it.
#[tokio::test(start_paused = true)]
async fn the_first_event_is_kept_only_until_the_next_one() {
    let hub = StandIn::new(HandsOver::All, 10);
    let mut read = read_of(&hub, LiveStart::Earliest);
    gets(&hub, [0]);
    assert_eq!(words_of(&mut read), "0 ");
    gets(&hub, [1]);
    assert_eq!(words_of(&mut read), "1 ");
    assert!(read.take_first().is_none());
}

/// The events in hand come out, and only then the hub is opened again.
#[tokio::test(start_paused = true)]
async fn what_came_before_the_break_comes_out_first() {
    let hub = StandIn::new(HandsOver::All, 10);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_none());
    gets(&hub, 0..3);
    breaks(&hub);
    for number in 0..3 {
        let Some(Some(Ok(Item::Events(events)))) = call(&mut read) else {
            panic!("no event {number}");
        };
        assert_eq!(events.events().next().unwrap().sequence_number(), number);
        assert_eq!(hub.openings(), 1);
    }
    gets(&hub, [3]);
    assert_eq!(words_of(&mut read), "3 ");
    assert_eq!(hub.openings(), 2);
}

/// The merge time never goes back, also if the last event came again.
#[tokio::test(start_paused = true)]
async fn the_merge_time_goes_on_over_a_break() {
    let hub = StandIn::new(HandsOver::All, 10);
    let late = 9_000_000;
    hub.gets(0, message_with(0, late, "0"));
    let mut read = read_of(&hub, LiveStart::Earliest);
    words_of(&mut read);
    breaks(&hub);
    gets(&hub, [1]);
    let Some(Some(Ok(Item::Events(events)))) = call(&mut read) else {
        panic!("no event");
    };
    let event = events.events().next().unwrap();
    assert_eq!(
        (event.sequence_number(), event.merge_time()),
        (1, Timestamp::new(late))
    );
}

/// An open receiver without the last event is a failed try once its answer time is over, if the hub doesn't say why. That runs anew for each receiver.
#[tokio::test(start_paused = true)]
async fn a_receiver_that_does_not_give_the_last_event_is_a_failed_try() {
    let (hub, _) = read_behind(HandsOver::All, 0..3);
    let strategy = Noting::waiting([]);
    let access = asking(Arc::clone(&strategy), None);
    let mut read = LiveRead::new(hub.clone(), LiveStart::Earliest, 10, ANSWER_TIME, access);
    words_of(&mut read);
    assert_eq!(strategy.heard(), "?0 Answered");
    hub.removes_up_to(2);
    hub.is_told_to_say(std::iter::repeat_n(Err(NoRange::NotFound), 3));
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    for tries in 1..4 {
        time::advance(ANSWER_TIME - MOMENT).await;
        assert_eq!(words_of(&mut read), "");
        assert_eq!(hub.openings(), 2 + tries);
        time::advance(MOMENT).await;
        assert_eq!(words_of(&mut read), "");
        assert_eq!(hub.openings(), 3 + tries);
    }
    assert_eq!(
        strategy.heard(),
        "?0 Failed ?1NoAnswer Failed ?2NoAnswer Failed ?3NoAnswer"
    );
    gets(&hub, [3]);
    assert_eq!(words_of(&mut read), "live-position-missing 3 ");
    assert_eq!(strategy.heard(), "Answered");
}

/// An event that has come counts, however late the program looks.
#[tokio::test(start_paused = true)]
async fn what_comes_first_counts_also_if_the_program_looks_later() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..3);
    hub.removes_up_to(2);
    breaks(&hub);
    assert_eq!(words_of(&mut read), "");
    time::advance(ANSWER_TIME * 3).await;
    gets(&hub, [3]);
    assert_eq!(words_of(&mut read), "live-position-missing 3 ");
    assert_eq!(hub.openings(), 2);
}

/// The program gives each of its waits up. Nothing is lost by that, and nothing is begun twice.
#[tokio::test(start_paused = true)]
async fn a_break_outlives_the_waits_of_the_program() {
    let (hub, mut read) = read_behind(HandsOver::All, 0..3);
    hub.answers_no_opening();
    breaks(&hub);
    for _ in 0..4 {
        assert!(
            time::timeout(Duration::from_secs(5), pin!(read.next()))
                .await
                .is_err()
        );
    }
    assert_eq!(hub.openings(), 2);
    hub.answers_openings();
    gets(&hub, [3]);
    assert_eq!(words_of(&mut read), "3 ");
    assert_eq!(hub.openings(), 2);
}
