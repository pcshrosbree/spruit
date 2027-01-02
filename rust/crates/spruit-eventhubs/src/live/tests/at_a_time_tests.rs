//! A read that starts at a time, up to its first event (decision 0165). What is as at a number stands in `at_a_number_tests.rs`, and the rules by themselves in
//! `time_start_tests.rs`.
//!
//! The read starts at the time of the event 5, and the hub has had the events 0 to 4 as the reader looks, unless a test says otherwise. So 5 is the place of
//! the start too.

use std::time::Duration;

use super::at_a_number_tests::{
    ANSWER_TIME, LOOK, NEVER, REFUSED, SECOND, SILENCE, Stage, earlier_than, names, position,
    without,
};
use super::at_an_offset_tests::without_a_number;
use super::hub_question_tests::a_panic;
use super::live_read_tests::{call, gets};
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::stand_in::questions::range_at;
use super::strategies::Call;
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_start::SoughtHubStart;
use crate::live::live_read::LiveReadError;
use crate::partition::{GapReason, Item};

const NO_OFFSET: &str = "a message has no usable offset";
const NO_TIME: &str = "a message has no usable enqueued time";
const OTHER_EVENT: &str =
    "position-mismatch[-..-] the hub holds another event under the sequence number ";

fn ahead() -> Stage {
    Stage::at_a_time(5, 0, 4)
}

/// This event was enqueued just before the time of the start.
fn just_before(number: i64) -> Vec<u8> {
    message_with(number, time_of(5) - 1, &format!("{number}"))
}

// The two questions.

#[tokio::test(start_paused = true)]
async fn the_hub_is_opened_once_it_has_said_how_far_it_goes() {
    // The event 3 is of exactly the time, and the hub gives none of the millisecond that it is asked for.
    for (number, place, came, questions) in [(5, 4, "", 1), (3, time_of(2), "3 4 ", 2)] {
        let mut stage = Stage::at_a_time(number, 0, 4);
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
        stage.hub.answers_questions();
        assert_eq!(stage.now().await, came);
        assert_eq!(
            (stage.places(), stage.hub.questions()),
            (vec![place], questions)
        );
    }
}

#[tokio::test(start_paused = true)]
async fn without_a_useful_answer_the_read_does_not_start() {
    let refused = "the hub refused the right to ask, or the token";
    let mut stage = ahead();
    stage.says([REFUSED]);
    let words = stage.now().await;
    let expected = format!(
        "the read could not start at the time {}, since the hub did not say how far the partition goes: {refused}",
        Timestamp::new(time_of(5))
    );
    assert_eq!(words, expected);
    assert_eq!(stage.hub.openings(), 0);

    // The first event has come, and its own error or item doesn't come out.
    for first in [message(7), unreadable(7), without_an_offset(7)] {
        let mut stage = ahead();
        assert_eq!(stage.now().await, "");
        stage.says(vec![Err(NoRange::TooBusy); 10]);
        stage.hub.gets(7, first);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND / 2).await, "");
        let words = stage.waits(SECOND).await;
        let expected = format!(
            "the read could not start at the time {}, since the hub did not say whether events are missing before the first one, which has the number 7: the \
             hub is too busy",
            Timestamp::new(time_of(5))
        );
        assert_eq!(words, expected);
        assert!(!stage.read.holds_messages());
    }
}

/// An answer about the first event has to reach it, and all that the hub has named before.
#[tokio::test(start_paused = true)]
async fn an_answer_that_is_too_old_is_asked_for_again() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    gets(&stage.hub, [7]);
    stage.says([names(0, 6)]);
    assert_eq!(stage.waits(SECOND / 2).await, "");
    // It had named 6, which was of the time or later, and that one didn't come.
    assert_eq!(stage.waits(SECOND).await, "start-unavailable[-..7] 7 ");
    assert_eq!(stage.hub.questions(), 3);
}

// Before the first event.

#[tokio::test(start_paused = true)]
async fn events_from_before_the_time_are_passed_over_whatever_is_wrong_with_them() {
    let mut stage = ahead();
    stage.hub.holds_another(4, without_an_offset(4));
    assert_eq!(stage.now().await, "");
    stage.hub.gets(6, just_before(6));
    let broken = [just_before(7), vec![0xff]].concat();
    stage.hub.gets(7, broken);
    assert_eq!(stage.now().await, "");
    // The place has moved on to 8, so nothing is asked.
    gets(&stage.hub, [8, 9]);
    assert_eq!(stage.now().await, "8 9 ");
    assert_eq!((stage.places(), stage.hub.questions()), (vec![4], 1));
}

/// Every event behind the first one comes out, also one from before the time.
#[tokio::test(start_paused = true)]
async fn behind_the_first_event_the_time_counts_no_more() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    gets(&stage.hub, [5]);
    stage.hub.gets(6, just_before(6));
    assert_eq!(stage.now().await, "5 6 ");
}

/// A hub that gives them and breaks each time would be tried for ever, if that counted.
#[tokio::test(start_paused = true)]
async fn what_is_passed_over_repairs_nothing_and_stays_known_over_a_break() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.gets(6, just_before(6));
    for _ in 0..3 {
        assert_eq!(stage.now().await, "");
        // No later receiver gives it again.
        stage.hub.removes_up_to(6);
        stage.breaks();
    }
    assert_eq!(stage.now().await, "");
    // The place of the start is a number of its own, and the hub is opened where it was.
    assert_eq!(stage.places(), [4; 4]);
    let heard = stage.strategy.heard();
    assert!(
        heard.contains("?3") && !heard.contains("Answered"),
        "{heard}"
    );
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");
    assert_eq!(stage.hub.questions(), 1);
}

/// The third example of decision 0165, and the second one.
#[tokio::test(start_paused = true)]
async fn events_that_went_before_the_first_one_leave_an_item() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.all_go_up_to(10);
    gets(&stage.hub, [11]);
    assert_eq!(stage.now().await, "start-unavailable[-..11] 11 ");

    let mut stage = Stage::at_a_time(1, 2, 9);
    stage.hub.answers_no_opening();
    assert_eq!(stage.now().await, "");
    stage.hub.removes_up_to(6);
    stage.hub.answers_openings();
    assert_eq!(stage.now().await, "start-unavailable[-..7] 7 8 9 ");
}

/// The gap item comes before the event's own item or error.
#[tokio::test(start_paused = true)]
async fn a_first_event_that_cannot_be_read_or_used_comes_behind_the_item() {
    for (first, own) in [
        (unreadable(7), "event-unreadable["),
        (without_an_offset(7), NO_OFFSET),
    ] {
        let mut stage = ahead();
        assert_eq!(stage.now().await, "");
        stage.all_go_up_to(6);
        stage.hub.gets(7, first);
        let words = stage.now().await;
        let rest = words.strip_prefix("start-unavailable[-..7] ");
        assert!(rest.is_some_and(|rest| rest.starts_with(own)), "{words}");
    }
}

/// An event of the time was named and has gone, and later ones are from before it, since the clock went back. So the first event has the number of the place, and
/// the item needs no question.
async fn at_the_place_with_a_loss(first: Vec<u8>) -> Stage {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 6)]);
    stage.hub.gets(8, just_before(8));
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.strategy.heard();
    stage.hub.gets(9, first);
    stage
}

#[tokio::test(start_paused = true)]
async fn an_item_that_needs_no_question_comes_before_the_first_event() {
    for (first, own) in [
        (message(9), "9 "),
        (unreadable(9), "event-unreadable["),
        (without_an_offset(9), NO_OFFSET),
    ] {
        let mut stage = at_the_place_with_a_loss(first).await;
        let questions = stage.hub.questions();
        let words = stage.now().await;
        let rest = words.strip_prefix("start-unavailable[-..9] ");
        assert!(rest.is_some_and(|rest| rest.starts_with(own)), "{words}");
        assert_eq!(stage.hub.questions(), questions);
    }
}

/// The strategy hears that the hub works, and panics. The item is due all the same, and the event isn't.
#[tokio::test(start_paused = true)]
async fn if_the_strategy_panics_as_it_hears_of_the_first_event_only_the_item_comes() {
    for first in [message(9), without_an_offset(9)] {
        let mut stage = at_the_place_with_a_loss(first).await;
        stage.strategy.panics_in(Call::Ended);
        let item = call(&mut stage.read);
        assert!(
            matches!(&item, Some(Some(Ok(Item::Gap(gap)))) if matches!(gap.reason, GapReason::StartUnavailable { .. })),
            "{item:?}"
        );
        assert!(matches!(
            call(&mut stage.read),
            Some(Some(Err(LiveReadError::StrategyPanicked(_))))
        ));
    }
}

/// Nobody can say on which side of the time it lies. So nothing is asked, and no item comes.
#[tokio::test(start_paused = true)]
async fn an_event_without_a_time_ends_the_read() {
    for number in [4, 5, 9] {
        let mut stage = ahead();
        let timeless = without(b"x-opt-enqueued-time", number);
        if number == 4 {
            stage.says([names(0, 4)]);
            stage.hub.holds_another(4, timeless);
        } else {
            assert_eq!(stage.now().await, "");
            stage.hub.removes_up_to(4);
            stage.hub.gets(number, timeless);
        }
        assert_eq!(stage.now().await, NO_TIME, "{number}");
        assert_eq!((stage.hub.questions(), stage.hub.still_open()), (1, 0));
    }
}

#[tokio::test(start_paused = true)]
async fn another_history_ends_the_read_behind_an_item() {
    // The event at which the hub was opened has another time.
    let mut stage = ahead();
    stage.says([names(0, 4)]);
    stage
        .hub
        .holds_another(4, message_with(4, time_of(4) + 9, "secret"));
    let words = stage.now().await;
    assert!(words.starts_with(OTHER_EVENT), "{words}");
    assert_eq!(stage.hub.still_open(), 0);

    // The first event has a number that the hub had removed before it was opened. No sound hub gives that.
    let mut stage = Stage::at_a_time(20, 0, 7);
    assert_eq!(stage.now().await, "");
    stage.all_go_up_to(9);
    stage.says([names(9, 9)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.breaks();
    assert_eq!(stage.now().await, "");
    stage
        .hub
        .finds_again(8, message_with(8, time_of(20), "secret"));
    let eight = EventPosition {
        sequence_number: 8,
        ..position(20)
    };
    assert_eq!(stage.now().await, earlier_than(9, eight));
}

// A silence.

/// All that the hub has named from the time on has gone. The item stands for everything up to the next event, whatever its number.
#[tokio::test(start_paused = true)]
async fn if_all_has_gone_an_item_says_so_and_covers_the_first_event() {
    for (number, place) in [(5, 4), (3, time_of(2))] {
        let mut stage = Stage::at_a_time(number, 5, 4);
        if number == 5 {
            assert_eq!(stage.now().await, "");
            stage.all_go_up_to(8);
        }
        assert_eq!(stage.waits(LOOK - SECOND).await, "");
        assert_eq!(stage.waits(SECOND).await, "start-unavailable[-..-] ");
        // The hub names the same event as before, so nothing is opened for that.
        assert_eq!(stage.waits(3 * SILENCE).await, "");
        stage.breaks();
        assert_eq!(stage.now().await, "");
        assert_eq!(stage.places(), [place; 3]);
        let questions = stage.hub.questions();
        gets(&stage.hub, [12]);
        assert_eq!(stage.now().await, "12 ");
        assert_eq!(stage.hub.questions(), questions);
    }
}

/// Nothing from the time on has come, so nothing can be missing. But the place moves, and an event right behind it is asked about no more.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_time_that_a_silence_names_moves_the_place() {
    for newest in [4, -1] {
        let mut stage = Stage::at_a_time(5, 0, newest);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.gets(8, just_before(8));
        stage.hub.removes_up_to(8);
        stage.hub.goes_on();
        assert_eq!(stage.waits(3 * SILENCE + SECOND).await, "");
        assert_eq!((stage.hub.openings(), stage.hub.questions()), (1, 4));
        gets(&stage.hub, [9]);
        assert_eq!(stage.now().await, "9 ");
        assert_eq!(stage.hub.questions(), 4);
    }
}

#[tokio::test(start_paused = true)]
async fn a_stalled_link_mends_at_the_place_of_the_start() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    gets(&stage.hub, [5, 6]);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, "5 6 ");
    assert_eq!(stage.places(), [4, 4]);
}

/// The new receiver brings events from before the time alone. That is no silence, and no item comes.
#[tokio::test(start_paused = true)]
async fn an_event_that_is_passed_over_ends_a_look() {
    let limit = 5 * SECOND;
    let start = SoughtHubStart::Time(Timestamp::new(time_of(5)));
    let mut stage = Stage::from(start, 0, 4, Some(limit));
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 9)]);
    assert_eq!(stage.waits(SILENCE + 2 * limit).await, "");
    stage.breaks();
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [4, 4, 4]);
}

/// The hub names less than an event that it has named or given. So it is opened at that one, and what comes there shows whether it is the same hub. Unlike at
/// a number, that is so too for another time under its number.
#[tokio::test(start_paused = true)]
async fn if_the_hub_names_less_the_known_event_is_looked_for() {
    let other_time = range_at(0, 6, time_of(5) - 2);
    for less in [names(0, 2), NEVER, other_time] {
        let mut stage = ahead();
        assert_eq!(stage.now().await, "");
        stage.hub.gets(6, just_before(6));
        assert_eq!(stage.now().await, "");
        stage.says([less]);
        // It is still there, so the start is made again.
        assert_eq!(stage.waits(SILENCE).await, "");
        assert_eq!(stage.places(), [4, 6, 4]);
        gets(&stage.hub, [7]);
        assert_eq!(stage.now().await, "7 ");
    }
}

/// The look and the read begin at the same event, so the receiver is kept.
#[tokio::test(start_paused = true)]
async fn the_receiver_of_a_look_is_kept_where_the_read_begins() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    gets(&stage.hub, [5]);
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE).await, "5 ");
    assert_eq!(stage.places(), [4, 4]);
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_has_begun_again_is_noticed() {
    // It hasn't come to the known event yet.
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.begins_anew();
    gets(&stage.hub, [0, 1]);
    let words = stage.waits(SILENCE).await;
    let expected = format!(
        "position-mismatch[-..-] the hub has another history than before: its newest event was the one with the sequence number 4, enqueued at {}, and now it is \
         the one with the number 1, enqueued at {}",
        position(4).enqueued_time,
        position(1).enqueued_time
    );
    assert_eq!(words, expected);

    // It has another event under that number. The first try to look for it fails, and the next one looks for it again.
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.begins_anew();
    stage.hub.gets(4, message_with(4, 77, "secret"));
    let busy = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([busy]);
    let words = stage.waits(SILENCE + ANSWER_TIME).await;
    assert!(words.starts_with(OTHER_EVENT), "{words}");
    assert_eq!(stage.places(), [4, 4, 4]);
}

/// The item says already that all has gone. So a silent receiver at the known event is no failed try, and the next receiver begins at the start.
#[tokio::test(start_paused = true)]
async fn under_an_open_item_a_doubt_ends_with_a_silent_receiver() {
    let mut stage = Stage::at_a_time(3, 5, 4);
    assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
    stage.says([names(0, 2)]);
    stage.strategy.heard();
    assert_eq!(stage.waits(SILENCE + ANSWER_TIME).await, "");
    assert!(!stage.strategy.heard().contains("NoAnswer"));
    stage.breaks();
    assert_eq!(stage.now().await, "");
    let behind = time_of(2);
    assert_eq!(stage.places(), [behind, behind, 4, behind]);
}

/// All up to 6 has gone, and an item says so. Then the hub names 8, from before the time since its clock went back, and after that 6 again. A look has been made for
/// 6, but it is less than 8 now. So the next look is at 8, and the hub hasn't come to that one.
#[tokio::test(start_paused = true)]
async fn an_event_that_was_looked_for_before_can_be_less_than_what_is_known() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    // Otherwise the next receiver would give it again.
    stage.hub.removes_up_to(4);
    stage.says([names(0, 6)]);
    assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
    stage.says([range_at(0, 8, time_of(5) - 1)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.says([names(0, 6)]);
    let words = stage.waits(SILENCE).await;
    let history = "position-mismatch[-..-] the hub has another history than before: ";
    assert!(words.starts_with(history), "{words}");
    assert_eq!(stage.places().last(), Some(&8));
}

/// An answer names 7 with another time, and the look brings the 7 that was known. So the answer counts for nothing: not for the start, and neither its oldest number nor its
/// event at a jump behind that (decision 0191, point 4).
#[tokio::test(start_paused = true)]
async fn a_refuted_answer_counts_for_nothing_at_a_later_jump() {
    for oldest in [5, 0] {
        let mut stage = Stage::at_a_time(3, 0, 2);
        stage.hub.has_had(7, &message(7));
        stage.says([names(0, 7)]);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        for number in [3, 6, 7] {
            stage.hub.finds_again(number, message(number));
        }
        stage.says([range_at(oldest, 7, time_of(7) + 1)]);
        assert_eq!(stage.waits(SILENCE).await, "3 6 7 ");
        assert_eq!(stage.places(), [time_of(2), 7, time_of(2)]);
    }
}

/// A look at 6 gets 7 too, which no answer has named. Then one names 7 with another time, and a look refutes it. So it doesn't count at the start, and an answer that
/// reaches 6 is new enough for the first event.
#[tokio::test(start_paused = true)]
async fn the_first_event_needs_no_answer_that_reaches_a_refuted_one() {
    let mut stage = ahead();
    stage.hub.has_given(6);
    stage.says([names(0, 6)]);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 5)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.answers_no_opening();
    for number in [6, 7] {
        stage.hub.finds_again(number, message(number));
    }
    assert_eq!(stage.now().await, "");
    stage.hub.removes_up_to(7);
    stage.hub.answers_openings();
    assert_eq!(stage.now().await, "");
    stage.hub.has_given(7);
    stage.hub.falls_silent();
    for number in [5, 6, 7] {
        stage.hub.finds_again(number, message(number));
    }
    stage.says([range_at(0, 7, time_of(7) + 1), names(0, 6)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "5 6 7 ");
    let behind = time_of(5) - 1;
    assert_eq!(stage.places(), [behind, 6, behind, 7, behind]);
}

/// The link breaks as the hub answers. It names 10 with another time, and has removed all up to 7. The next receiver gives 7, so the hub isn't the same.
#[tokio::test(start_paused = true)]
async fn an_answer_beside_a_break_counts_for_the_next_receiver() {
    let mut stage = ahead();
    stage.hub.has_given(10);
    stage.says([names(0, 10)]);
    assert_eq!(stage.now().await, "");
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.says([range_at(8, 10, time_of(10) + 1), names(8, 10)]);
    stage.hub.answers_questions();
    stage.breaks();
    stage.hub.finds_again(7, message(7));
    assert_eq!(stage.now().await, earlier_than(10, position(7)));
}

/// A look at 6 brings 5. No sound hub does that, and the error names both (decision 0180, point 2).
#[tokio::test(start_paused = true)]
async fn in_a_look_an_event_before_the_known_one_ends_the_read() {
    let mut stage = ahead();
    stage.hub.has_given(6);
    stage.says([names(0, 6)]);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 5)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, earlier_than(6, position(5)));
}

/// The answer about 7 names 9. That counts for the start, and at the jump from 7 to 10 too: 9 was there, and hasn't come.
#[tokio::test(start_paused = true)]
async fn an_answer_about_the_first_event_counts_at_a_later_jump() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 9)]);
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");
    stage.says([names(0, 10)]);
    gets(&stage.hub, [10]);
    assert_eq!(stage.now().await, "live-position-missing[7..10] 10 ");
}

/// Something came from the receiver as the hub was asked. Its answer names 4 with another time, from the time on. No look follows that could refute it, so it counts.
#[tokio::test(start_paused = true)]
async fn an_answer_beside_the_first_event_counts_also_if_it_contradicts_an_earlier_one() {
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE).await, "");
    stage.says([range_at(0, 4, time_of(5)), names(0, 6)]);
    stage.hub.answers_questions();
    gets(&stage.hub, [6]);
    assert_eq!(stage.now().await, "start-unavailable[-..6] 6 ");
}

/// A look at 6 gets 6 and 7. The hub then has 5 and 6, and 9 comes. At the jump from 6 to 9, only the hub's answers count (decision 0163), and none has named 7.
#[tokio::test(start_paused = true)]
async fn an_event_that_only_a_look_has_got_does_not_count_at_a_later_jump() {
    let mut stage = ahead();
    stage.hub.has_given(6);
    // So 5 has the number of the place, and nobody asks the hub because of it.
    stage.says([names(5, 6)]);
    assert_eq!(stage.now().await, "");
    stage.says([names(5, 5)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.answers_no_opening();
    for number in [6, 7] {
        stage.hub.finds_again(number, message(number));
    }
    assert_eq!(stage.now().await, "");
    stage.hub.removes_up_to(7);
    for number in [5, 6] {
        stage.hub.finds_again(number, message(number));
    }
    gets(&stage.hub, [9]);
    stage.says([names(6, 9)]);
    stage.hub.answers_openings();
    assert_eq!(stage.now().await, "5 6 9 ");
    let behind = time_of(5) - 1;
    assert_eq!(stage.places(), [behind, 6, behind]);
}

/// A look at 4 gets 6 and 8 in one delivery, both from before the time. The receiver at the start gives neither again, but the hub had returned them. So an answer
/// that names 7 is less than what is known, and the next look is at 8.
#[tokio::test(start_paused = true)]
async fn all_events_that_a_look_gets_at_once_are_known() {
    let mut stage = Stage::at_a_time(3, 5, 4);
    assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
    stage.hub.falls_silent();
    for number in [6, 8] {
        let before = message_with(number, time_of(3) - 1, &format!("{number}"));
        stage.hub.gets(number, before);
    }
    let behind = time_of(2);
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.places(), [behind, behind, 4, behind]);
    stage.says([names(0, 7)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.places()[4..], [8, behind]);
}

/// Behind the event that settles the look, a message comes in the same delivery that has no number. Nothing of the delivery comes out, so it ends nothing, and
/// what comes behind it is known all the same.
#[tokio::test(start_paused = true)]
async fn a_message_without_a_number_that_a_look_lets_go_ends_nothing() {
    let mut stage = Stage::at_a_time(3, 5, 4);
    assert_eq!(stage.waits(LOOK).await, "start-unavailable[-..-] ");
    stage.hub.falls_silent();
    let before = |number| message_with(number, time_of(3) - 1, &format!("{number}"));
    for (number, message) in [
        (6, before(6)),
        (7, without_a_number(before(7))),
        (8, before(8)),
    ] {
        stage.hub.gets(number, message);
    }
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    let behind = time_of(2);
    assert_eq!(stage.places(), [behind, behind, 4, behind]);
    stage.says([names(0, 7)]);
    assert_eq!(stage.waits(SILENCE).await, "");
    assert_eq!(stage.places()[4..], [8, behind]);
}

/// The program's own panic comes as it is.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_at_either_question_ends_the_read() {
    for is_first in [true, false] {
        let mut stage = ahead();
        if !is_first {
            assert_eq!(stage.now().await, "");
        }
        stage.says([Err(a_panic().0)]);
        gets(&stage.hub, [7]);
        let words = stage.waits(Duration::ZERO).await;
        assert_eq!(words, "the program's own retry strategy panicked");
    }
}

/// The hub's clock had gone back: its 6 is from just before the time, and 5 is of the time. So 6 belongs to the read once 5 is its first event, and then the hub has lost it
/// (decision 0191, point 2). If the hub has only named it, it counts as every named event does.
#[tokio::test(start_paused = true)]
async fn an_event_from_just_before_the_time_can_still_be_missing_behind_the_first_one() {
    // A receiver has given it.
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.gets(6, just_before(6));
    assert_eq!(stage.now().await, "");
    stage.breaks();
    stage.hub.removes_up_to(6);
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "5 ");
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "known-event-missing[5..7] 7 ");

    // It comes after all.
    let mut stage = ahead();
    assert_eq!(stage.now().await, "");
    stage.hub.gets(6, just_before(6));
    assert_eq!(stage.now().await, "");
    stage.breaks();
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "5 6 ");
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");

    // An answer has named it.
    let mut stage = ahead();
    stage.hub.has_had(6, &just_before(6));
    assert_eq!(stage.now().await, "");
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "5 ");
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "live-position-missing[5..7] 7 ");
}

/// Of the events from just before the time that the hub has given, only the newest one counts. One that it has only named pushes that one out of no place.
#[tokio::test(start_paused = true)]
async fn the_newest_event_that_was_given_from_just_before_the_time_counts() {
    let goes_on_with = |stage: &Stage, first: i64| {
        stage.breaks();
        stage.hub.removes_up_to(8);
        if first < 5 {
            stage.hub.finds_again(first, just_before(first));
        }
        stage.hub.finds_again(5, message(5));
    };
    // Also if its offset can't be used.
    let mut no_offset = just_before(6);
    let mut names = no_offset.array_windows::<12>();
    let at = names.position(|name| name == b"x-opt-offset");
    no_offset[at.unwrap()] = b'y';
    for (six, first) in [(just_before(6), 5), (no_offset, 5), (just_before(6), 4)] {
        let mut stage = ahead();
        assert_eq!(stage.now().await, "");
        stage.hub.gets(6, six);
        assert_eq!(stage.now().await, "");
        goes_on_with(&stage, first);
        assert_eq!(stage.now().await, "5 ", "{first}");
        gets(&stage.hub, [9]);
        let words = stage.now().await;
        assert_eq!(words, "known-event-missing[5..9] 9 ", "{first}");
    }

    // The hub has given 6, and then named 7. It gives 7 behind 5, so only 6 is missing. If 6 is more than ten seconds older than 5, it is from another history.
    let old = |by: i64| message_with(6, time_of(5) - by, "6");
    for (six, expected) in [
        (just_before(6), "5 known-event-missing[5..7] 7 "),
        (old(10_000), "5 known-event-missing[5..7] 7 "),
        (old(10_001), "5 7 "),
    ] {
        let mut stage = ahead();
        assert_eq!(stage.now().await, "");
        stage.hub.gets(6, six);
        assert_eq!(stage.now().await, "");
        stage.hub.has_had(7, &just_before(7));
        assert_eq!(stage.waits(SILENCE).await, "");
        goes_on_with(&stage, 5);
        stage.hub.finds_again(7, just_before(7));
        assert_eq!(stage.now().await, expected);
    }
}
