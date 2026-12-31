//! A jump in the numbers of a live read (decision 0163): when the hub is asked, how often, and what comes out.

use std::time::Duration;

use tokio::time;

use super::hub_question_tests::{FAILURES, a_panic};
use super::live_read_tests::{
    AFTER, BOTH_WAYS, all, call, first_gap, from, gets, position, read_of,
};
use super::messages::{message, message_with, time_of, unreadable};
use super::stand_in::questions::{range, range_at};
use super::stand_in::{HandsOver, StandIn};
use crate::Timestamp;
use crate::live::hub::{EndingKind, Place};
use crate::live::hub_question::{AfterNoRange, NoRange};
use crate::live::jump_check::Heard;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::steps::LiveStart;
use crate::partition::resume::Side;
use crate::partition::{Gap, GapReason, Item};
use crate::question::PartitionRange;

/// The one that [`read_of`] gives to its reads.
const ANSWER_TIME: Duration = Duration::from_secs(10);
const SECOND: Duration = Duration::from_secs(1);
const MOMENT: Duration = Duration::from_millis(1);

fn hub_with(hands_over: HandsOver, numbers: impl IntoIterator<Item = i64>) -> StandIn {
    let hub = StandIn::new(hands_over, 10);
    gets(&hub, numbers);
    hub
}

/// The hub gets these events, and has removed all up to `gone` before a receiver gives any.
fn passes_by(hub: &StandIn, numbers: impl IntoIterator<Item = i64>, gone: i64) {
    hub.falls_silent();
    gets(hub, numbers);
    hub.removes_up_to(gone);
    hub.goes_on();
}

/// A read from the earliest event. What it gives until it waits, without an error.
fn words_of(read: &mut LiveRead<StandIn>) -> String {
    let (words, error) = all(read);
    assert!(error.is_none(), "the read ended");
    words
}

fn gap(reason: GapReason, last_known: Option<i64>, next_found: i64) -> Gap {
    Gap {
        reason,
        last_known: last_known.map(position),
        next_found: Some(position(next_found)),
    }
}

/// Row 1 and row 6 of the table: the first event has none before it, and the others follow directly.
#[tokio::test(start_paused = true)]
async fn without_a_jump_nothing_is_asked() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, 5..9);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "5 6 7 8 ");
        assert_eq!(hub.questions(), 0);
    }
}

#[tokio::test(start_paused = true)]
async fn a_hole_gives_no_item() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [0, 2]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "0 2 ");
        assert_eq!(hub.questions(), 1);

        // The event before the jump is the oldest one that is left.
        passes_by(&hub, [5], 1);
        assert_eq!(words_of(&mut read), "5 ");
        assert_eq!(hub.questions(), 2);
    }
}

#[tokio::test(start_paused = true)]
async fn events_that_the_hub_has_removed_give_a_gap_item_before_the_next_one() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, 0..2);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "0 1 ");
        passes_by(&hub, 2..8, 5);
        let expected = gap(GapReason::LivePositionMissing, Some(1), 6);
        assert_eq!(first_gap(&mut read), expected);
        // No wait can lie between the two.
        assert!(matches!(read.ready(), Some(Ok(Item::Events(_)))));
        assert_eq!(words_of(&mut read), "6 7 ");
        assert_eq!(hub.questions(), 1);
    }
}

/// What comes out before the jump doesn't wait for the hub, and nothing is asked before its turn has come.
#[tokio::test(start_paused = true)]
async fn the_events_before_a_jump_come_first() {
    let hub = hub_with(HandsOver::All, [0, 1, 3]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    for _ in 0..2 {
        assert!(matches!(call(&mut read), Some(Some(Ok(Item::Events(_))))));
        assert_eq!(hub.questions(), 0);
    }
    assert!(call(&mut read).is_none());
    assert_eq!(hub.questions(), 1);
}

/// The hub has gone past the event of the checkpoint. That has its item already.
#[tokio::test(start_paused = true)]
async fn no_question_goes_out_if_another_item_covers_the_jump() {
    let hub = hub_with(HandsOver::All, [9, 10]);
    let mut read = read_of(&hub, from(5, "5", AFTER));
    assert_eq!(words_of(&mut read), "live-position-missing 9 10 ");
    assert_eq!(hub.questions(), 0);
}

/// The item for another offset speaks of one event alone, and so does the one for an event that can't be read.
#[tokio::test(start_paused = true)]
async fn an_item_for_one_event_covers_no_jump() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [5]);
        let mut read = read_of(&hub, from(5, "other", AFTER));
        assert_eq!(words_of(&mut read), "position-unproven ");
        hub.falls_silent();
        gets(&hub, 6..9);
        hub.gets(9, unreadable(9));
        gets(&hub, [10]);
        hub.removes_up_to(8);
        hub.goes_on();
        let expected = gap(GapReason::LivePositionMissing, Some(5), 9);
        assert_eq!(first_gap(&mut read), expected);
        assert_eq!(words_of(&mut read), "event-unreadable 10 ");
        assert_eq!(hub.questions(), 1);
    }
}

#[tokio::test(start_paused = true)]
async fn an_event_that_ends_the_read_brings_no_question() {
    let without_a_time = message_with(5, i64::MAX, "5");
    let without_an_offset = message_with(5, time_of(5), "");
    for bytes in [without_a_time, without_an_offset, vec![0xff]] {
        let hub = hub_with(HandsOver::All, [0]);
        hub.gets(5, bytes);
        let (words, error) = all(&mut read_of(&hub, LiveStart::Earliest));
        assert_eq!(words, "0 ");
        assert!(matches!(error, Some(LiveReadError::Message(_))));
        assert_eq!(hub.questions(), 0);
    }
}

/// The program had the event of the checkpoint or not. The read begins behind it in either case.
#[tokio::test(start_paused = true)]
async fn a_jump_right_behind_the_event_of_a_checkpoint_counts_from_that() {
    let had = Side::After {
        merge_time: Some(time_of(5)),
    };
    for hands_over in BOTH_WAYS {
        for side in [AFTER, had] {
            let hub = hub_with(hands_over, [5, 7]);
            let mut read = read_of(&hub, from(5, "5", side));
            assert_eq!(words_of(&mut read), "7 ");
            assert_eq!(hub.questions(), 1);

            let hub = hub_with(hands_over, [5]);
            let mut read = read_of(&hub, from(5, "5", side));
            assert_eq!(words_of(&mut read), "");
            passes_by(&hub, 6..9, 6);
            let expected = gap(GapReason::LivePositionMissing, Some(5), 7);
            assert_eq!(first_gap(&mut read), expected);
            assert_eq!(words_of(&mut read), "7 8 ");
        }
    }
}

/// The event at which the read was to begin can't be read, so the program has had none yet.
#[tokio::test(start_paused = true)]
async fn without_an_event_before_the_jump_the_item_names_none() {
    let hub = hub_with(HandsOver::All, []);
    hub.gets(5, unreadable(5));
    let mut read = read_of(&hub, from(5, "5", Side::At));
    assert_eq!(words_of(&mut read), "event-unreadable ");
    passes_by(&hub, 6..9, 7);
    let expected = gap(GapReason::LivePositionMissing, None, 8);
    assert_eq!(first_gap(&mut read), expected);
}

/// The hub's oldest number is 3 when it is asked. So something is missing at the first jump, and the others are holes.
#[tokio::test(start_paused = true)]
async fn one_answer_serves_all_messages_in_hand() {
    for (hands_over, questions) in [(HandsOver::All, 1), (HandsOver::One, 3)] {
        let hub = hub_with(hands_over, [0]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "0 ");
        passes_by(&hub, [1, 3, 5, 7], 2);
        assert_eq!(words_of(&mut read), "live-position-missing 3 5 7 ");
        assert_eq!(hub.questions(), questions, "{hands_over:?}");
    }
}

/// An answer from before a delivery says nothing of what the hub has removed until it came.
#[tokio::test(start_paused = true)]
async fn an_answer_does_not_serve_later_messages() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 2 ");
    passes_by(&hub, 3..7, 5);
    assert_eq!(words_of(&mut read), "live-position-missing 6 ");
    assert_eq!(hub.questions(), 2);
}

/// Both answers reach the event behind the jump. The first one is older than the last event in hand.
#[tokio::test(start_paused = true)]
async fn an_answer_has_to_reach_the_last_event_in_hand() {
    let hub = hub_with(HandsOver::All, [0]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    hub.is_told_to_say([range(0, 5), range(4, 6)]);
    passes_by(&hub, [4, 5, 6], 3);
    assert!(call(&mut read).is_none());
    assert_eq!(hub.questions(), 1);
    time::advance(SECOND).await;
    assert_eq!(words_of(&mut read), "live-position-missing 4 5 6 ");
    assert_eq!(hub.questions(), 2);
}

/// If the numbers in hand don't rise, the read ends there. But the greatest one comes out before that.
#[tokio::test(start_paused = true)]
async fn an_answer_has_to_reach_the_greatest_number_in_hand() {
    let hub = hub_with(HandsOver::All, [0]);
    for (place, number) in [(1, 49), (2, 60), (3, 52)] {
        hub.gets(place, message(number));
    }
    hub.is_told_to_say([range(0, 59), range(0, 60)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(SECOND).await;
    let (words, error) = all(&mut read);
    // The first answer has named an event inside the second jump.
    assert_eq!(words, "49 live-position-missing 60 ");
    assert!(matches!(error, Some(LiveReadError::Message(_))));
    assert_eq!(hub.questions(), 2);
}

/// The last message says nothing that an answer could reach.
#[tokio::test(start_paused = true)]
async fn a_message_without_a_number_does_not_count_for_the_answer() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.gets(3, vec![0xff]);
    hub.is_told_to_say([range(0, 2)]);
    let (words, error) = all(&mut read_of(&hub, LiveStart::Earliest));
    assert_eq!(words, "0 2 ");
    assert!(matches!(error, Some(LiveReadError::Message(_))));
    assert_eq!(hub.questions(), 1);
}

/// One that can't be read has its number, and an answer has to reach that.
#[tokio::test(start_paused = true)]
async fn an_unreadable_message_in_hand_counts_for_the_answer() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.gets(3, unreadable(3));
    hub.is_told_to_say([range(0, 2)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(SECOND).await;
    assert_eq!(words_of(&mut read), "2 event-unreadable ");
}

/// Until the answer time is over, there is a question each second.
#[tokio::test(start_paused = true)]
async fn a_useless_answer_brings_another_question_a_second_later() {
    for useless in [range(0, 1), Ok(PartitionRange::NeverHadAnEvent)] {
        let hub = hub_with(HandsOver::All, [0, 2]);
        hub.is_told_to_say(vec![useless; 10]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "0 ");
        for asked in 1..10 {
            assert_eq!(hub.questions(), asked);
            time::advance(SECOND - MOMENT).await;
            assert!(call(&mut read).is_none());
            assert_eq!(hub.questions(), asked);
            time::advance(MOMENT).await;
            assert!(call(&mut read).is_none());
        }
        time::advance(SECOND - MOMENT).await;
        assert!(call(&mut read).is_none());
        time::advance(MOMENT).await;
        let expected = gap(GapReason::LiveContinuityUnproven, Some(0), 2);
        assert_eq!(first_gap(&mut read), expected);
        assert!(matches!(read.ready(), Some(Ok(Item::Events(_)))));
        assert_eq!(words_of(&mut read), "2 ");
        assert_eq!(hub.questions(), 10);
    }
}

/// The second is counted from the beginning of a question, and not from its end.
#[tokio::test(start_paused = true)]
async fn after_a_slow_question_the_next_one_goes_out_at_once() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.answers_no_question();
    hub.is_told_to_say([Err(NoRange::BrokenOff)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(3 * SECOND).await;
    assert!(call(&mut read).is_none());
    assert_eq!(hub.questions(), 1);
    hub.answers_questions();
    assert_eq!(words_of(&mut read), "2 ");
    assert_eq!(hub.questions(), 2);
}

#[tokio::test(start_paused = true)]
async fn a_silent_hub_has_the_answer_time() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(ANSWER_TIME - MOMENT).await;
    assert!(call(&mut read).is_none());
    time::advance(MOMENT).await;
    assert_eq!(words_of(&mut read), "live-continuity-unproven 2 ");
    // The question is over with the wait for it.
    assert_eq!((hub.questions(), hub.questions_under_way()), (1, 0));
}

#[tokio::test(start_paused = true)]
async fn a_failed_question_is_asked_again_only_if_that_can_help() {
    for (why, then) in FAILURES {
        let hub = hub_with(HandsOver::All, [0, 2]);
        hub.is_told_to_say([Err(why.clone())]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        let (words, error) = all(&mut read);
        match then {
            AfterNoRange::AskAgain => {
                assert_eq!((&*words, error.is_none()), ("0 ", true), "{why:?}");
                time::advance(SECOND).await;
                assert_eq!(words_of(&mut read), "2 ");
                assert_eq!(hub.questions(), 2);
            }
            AfterNoRange::GiveUp => {
                assert_eq!(words, "0 live-continuity-unproven 2 ", "{why:?}");
                assert!(error.is_none());
                assert_eq!(hub.questions(), 1);
            }
            AfterNoRange::EndTheRead => {
                assert_eq!(words, "0 ", "{why:?}");
                assert!(
                    matches!(error, Some(LiveReadError::NotAsked { why: found, .. }) if found == why)
                );
                assert_eq!((hub.questions(), hub.still_open()), (1, 0));
            }
        }
    }
}

/// The panic takes the place of the gap item and of the event behind it.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_at_a_question_comes_before_the_jump() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    let (panicked, panic) = a_panic();
    hub.is_told_to_say([Err(panicked)]);
    let (words, error) = all(&mut read_of(&hub, LiveStart::Earliest));
    assert_eq!(words, "0 ");
    assert!(matches!(error, Some(LiveReadError::StrategyPanicked(found)) if found == panic));
    assert_eq!((hub.questions(), hub.still_open()), (1, 0));
}

/// The event behind the jump has been read, but the program never gets it. A program that notes the wrong number would pass that event over.
#[tokio::test(start_paused = true)]
async fn the_error_of_a_question_names_the_last_event_that_came_out() {
    for (start, first, expected) in [
        (LiveStart::Earliest, "0 ", Some(0)),
        (from(0, "0", AFTER), "", None),
    ] {
        let hub = hub_with(HandsOver::All, [0, 2]);
        hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
        let (words, error) = all(&mut read_of(&hub, start));
        assert_eq!(words, first);
        let error = error.unwrap();
        assert!(
            matches!(error, LiveReadError::NotAsked { last_sequence_number, .. } if last_sequence_number == expected)
        );
        let behind = if expected.is_some() {
            " behind the event with the sequence number 0"
        } else {
            ""
        };
        assert_eq!(
            error.to_string(),
            format!(
                "the read ended{behind}, since the hub could not be asked whether events are missing there: memory ran out"
            )
        );
    }
}

/// The program is slow, so more than half a minute goes by between the two jumps. They were in hand together.
#[tokio::test(start_paused = true)]
async fn without_a_useful_answer_each_jump_in_hand_gets_its_item() {
    let hub = hub_with(HandsOver::All, [0, 2, 3, 5]);
    hub.is_told_to_say([Err(NoRange::RightRefused)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert!(call(&mut read).is_some());
    let first = gap(GapReason::LiveContinuityUnproven, Some(0), 2);
    assert_eq!(first_gap(&mut read), first);
    time::advance(60 * SECOND).await;
    for _ in 2..=3 {
        assert!(matches!(call(&mut read), Some(Some(Ok(Item::Events(_))))));
    }
    let second = gap(GapReason::LiveContinuityUnproven, Some(3), 5);
    assert_eq!(first_gap(&mut read), second);
    assert_eq!(words_of(&mut read), "5 ");
    assert_eq!(hub.questions(), 1);
}

#[tokio::test(start_paused = true)]
async fn for_half_a_minute_later_jumps_get_their_item_without_a_question() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.is_told_to_say([Err(NoRange::NotFound)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 live-continuity-unproven 2 ");
    time::advance(29 * SECOND).await;
    gets(&hub, [4]);
    assert_eq!(words_of(&mut read), "live-continuity-unproven 4 ");
    assert_eq!(hub.questions(), 1);
    // That one hasn't prolonged the half minute.
    time::advance(SECOND - MOMENT).await;
    gets(&hub, [6]);
    assert_eq!(words_of(&mut read), "live-continuity-unproven 6 ");
    assert_eq!(hub.questions(), 1);
    time::advance(MOMENT).await;
    gets(&hub, [8]);
    assert_eq!(words_of(&mut read), "8 ");
    assert_eq!(hub.questions(), 2);
}

/// The half minute begins when it is clear that no answer helps, and not with the question.
#[tokio::test(start_paused = true)]
async fn the_half_minute_begins_behind_the_answer_time() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(ANSWER_TIME).await;
    assert_eq!(words_of(&mut read), "live-continuity-unproven 2 ");
    time::advance(30 * SECOND - MOMENT).await;
    gets(&hub, [4]);
    assert_eq!(words_of(&mut read), "live-continuity-unproven 4 ");
    assert_eq!(hub.questions(), 1);
}

/// The answer came while the program was away for longer than the answer time.
#[tokio::test(start_paused = true)]
async fn a_good_answer_counts_however_late_the_program_looks() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    hub.answers_questions();
    time::advance(6 * ANSWER_TIME).await;
    assert_eq!(words_of(&mut read), "2 ");
    assert_eq!(hub.questions(), 1);
}

/// While nobody calls, no second question goes out, and the time runs on.
#[tokio::test(start_paused = true)]
async fn a_useless_answer_is_the_last_one_if_the_program_stays_away() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.is_told_to_say([Err(NoRange::TooBusy)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(ANSWER_TIME).await;
    assert_eq!(hub.questions(), 1);
    assert_eq!(words_of(&mut read), "live-continuity-unproven 2 ");
    assert_eq!(hub.questions(), 1);
}

/// The program lets go of its wait just before the answer, and between two questions. The item and the event come together, once each.
#[tokio::test(start_paused = true)]
async fn a_dropped_wait_loses_neither_the_event_nor_the_question() {
    let hub = hub_with(HandsOver::All, [0]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    hub.answers_no_question();
    hub.is_told_to_say([Err(NoRange::NoConnection)]);
    passes_by(&hub, 1..5, 3);
    for _ in 0..3 {
        let wait = time::timeout(MOMENT, read.next()).await;
        assert!(wait.is_err());
    }
    assert_eq!(hub.questions(), 1);
    hub.answers_questions();
    // The first answer has come, and the second question isn't due yet.
    for _ in 0..3 {
        let wait = time::timeout(MOMENT, read.next()).await;
        assert!(wait.is_err());
    }
    assert_eq!((hub.questions(), hub.questions_under_way()), (1, 0));
    time::advance(SECOND).await;
    let expected = gap(GapReason::LivePositionMissing, Some(0), 4);
    assert_eq!(first_gap(&mut read), expected);
    assert!(matches!(read.ready(), Some(Ok(Item::Events(_)))));
    assert_eq!(words_of(&mut read), "4 ");
    assert_eq!(hub.questions(), 2);
}

/// A program that waits for the item, and doesn't ask by hand, is woken by the answer and by the clock.
#[tokio::test(start_paused = true)]
async fn a_waiting_program_is_woken() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.is_told_to_say([Err(NoRange::TooBusy), Err(NoRange::TooBusy)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    let began = time::Instant::now();
    for _ in 0..2 {
        assert!(matches!(read.next().await, Some(Ok(Item::Events(_)))));
    }
    assert!(began.elapsed() >= 2 * SECOND && began.elapsed() < 2 * SECOND + 5 * MOMENT);

    hub.answers_no_question();
    gets(&hub, [4]);
    let began = time::Instant::now();
    // In a task of its own, so that its clock doesn't wake the program.
    let answers = tokio::spawn({
        let hub = hub.clone();
        async move {
            time::sleep(SECOND).await;
            hub.answers_questions();
        }
    });
    assert!(matches!(read.next().await, Some(Ok(Item::Events(_)))));
    assert!(began.elapsed() >= SECOND && began.elapsed() < SECOND + 5 * MOMENT);
    answers.await.unwrap();
}

/// The receiver ends while the hub is asked. What is in hand comes out by the answer, and only then the hub is opened again, at the last event. Each event
/// comes out once.
#[tokio::test(start_paused = true)]
async fn a_break_waits_until_the_jump_is_settled() {
    let hub = hub_with(HandsOver::All, [0]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    hub.answers_no_question();
    passes_by(&hub, 1..5, 2);
    assert!(call(&mut read).is_none());
    hub.ends(EndingKind::ConnectionFailed, None);
    gets(&hub, [5]);
    assert!(call(&mut read).is_none());
    assert_eq!(hub.openings(), 1);
    hub.answers_questions();
    assert_eq!(words_of(&mut read), "live-position-missing 3 4 5 ");
    let places = [Place::Beginning, Place::AtNumber(4)];
    assert_eq!((hub.places(), hub.questions()), (places.to_vec(), 1));
}

/// The hub also removes what was in hand. All of that comes out once, and the item of the lost place behind it.
#[tokio::test(start_paused = true)]
async fn a_lost_place_comes_behind_what_was_in_hand() {
    let hub = hub_with(HandsOver::All, [0]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    hub.answers_no_question();
    gets(&hub, [2, 3]);
    assert!(call(&mut read).is_none());
    hub.ends(EndingKind::ConnectionFailed, None);
    hub.is_told_to_say([range(0, 3)]);
    gets(&hub, [4, 5]);
    hub.removes_up_to(4);
    hub.answers_questions();
    assert_eq!(words_of(&mut read), "2 3 live-position-missing 5 ");
}

#[tokio::test(start_paused = true)]
async fn nothing_more_is_fetched_while_the_hub_is_asked() {
    let hub = StandIn::new(HandsOver::All, 2);
    gets(&hub, [0, 2, 3, 4, 5]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    for _ in 0..5 {
        time::advance(SECOND).await;
        assert!(call(&mut read).is_none());
    }
    assert_eq!((hub.sent(), hub.questions()), (2, 1));
}

#[tokio::test(start_paused = true)]
async fn a_read_that_is_dropped_ends_its_question() {
    let hub = hub_with(HandsOver::All, [0, 2]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    assert_eq!(hub.questions_under_way(), 1);
    drop(read);
    assert_eq!((hub.questions_under_way(), hub.still_open()), (0, 0));
}

/// The event behind the jump is the latest so far. It counts for the merge time once, also if its gap item comes first.
#[tokio::test(start_paused = true)]
async fn the_event_behind_a_jump_has_its_own_merge_time() {
    let hub = hub_with(HandsOver::All, [0]);
    hub.gets(2, message_with(2, 9_000_000, "2"));
    gets(&hub, [3]);
    hub.is_told_to_say([range(1, 3)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    let mut found = Vec::new();
    while let Some(Some(Ok(item))) = call(&mut read) {
        if let Item::Events(events) = item {
            let times = events
                .events()
                .map(|event| event.merge_time().unix_milliseconds());
            found.extend(times);
        }
    }
    assert_eq!(found, [time_of(0), 9_000_000, 9_000_000]);
}

/// Each jump is judged by its own last event. The hub removes both of them while it is asked.
#[tokio::test(start_paused = true)]
async fn one_answer_can_show_a_loss_at_each_jump_in_hand() {
    let hub = hub_with(HandsOver::All, [0, 2, 4]);
    hub.answers_no_question();
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    hub.removes_up_to(2);
    hub.answers_questions();
    for (last, next) in [(0, 2), (2, 4)] {
        let expected = gap(GapReason::LivePositionMissing, Some(last), next);
        assert_eq!(first_gap(&mut read), expected);
        assert!(matches!(call(&mut read), Some(Some(Ok(Item::Events(_))))));
    }
    assert_eq!(hub.questions(), 1);
}

/// The event right behind the jump has the greatest number in hand. The read ends at the one behind it.
#[tokio::test(start_paused = true)]
async fn an_answer_has_to_reach_the_event_behind_the_jump_itself() {
    let hub = hub_with(HandsOver::All, [0]);
    hub.gets(1, message(49));
    hub.gets(2, message(12));
    hub.is_told_to_say([range(0, 48), range(49, 49)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "0 ");
    time::advance(SECOND).await;
    let (words, error) = all(&mut read);
    assert_eq!(words, "live-position-missing 49 ");
    assert!(error.is_some());
    assert_eq!(hub.questions(), 2);
}

/// The hub had event 10 at the first jump, and has removed it before it came. The oldest number of the second answer lags behind.
#[tokio::test(start_paused = true)]
async fn an_event_that_an_answer_at_an_earlier_jump_has_named_is_not_forgotten() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [4, 9]);
        hub.is_told_to_say([range(4, 10), range(4, 12)]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "4 9 ");
        passes_by(&hub, 10..13, 11);
        let expected = gap(GapReason::LivePositionMissing, Some(9), 12);
        assert_eq!(first_gap(&mut read), expected);
        assert_eq!(hub.questions(), 2);
    }
}

/// The first answer doesn't reach the event in hand, so it can't show that nothing is missing. But it shows that event 10 was there.
#[tokio::test(start_paused = true)]
async fn an_answer_that_is_too_old_can_still_show_a_loss() {
    let hub = hub_with(HandsOver::All, [9, 12]);
    hub.is_told_to_say([range(4, 10), range(4, 12)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "9 ");
    time::advance(SECOND).await;
    let expected = gap(GapReason::LivePositionMissing, Some(9), 12);
    assert_eq!(first_gap(&mut read), expected);
}

/// At the first jump, the hub had removed all up to 11 already. The second answer's oldest number lags behind that.
#[tokio::test(start_paused = true)]
async fn the_greatest_oldest_number_counts() {
    let hub = hub_with(HandsOver::All, [7, 9]);
    hub.is_told_to_say([range(12, 15), range(4, 15)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "7 live-position-missing 9 ");
    gets(&hub, 12..16);
    assert_eq!(words_of(&mut read), "live-position-missing 12 13 14 15 ");
    assert_eq!(hub.questions(), 2);
}

/// Of three answers, the second names less than the first one. The greatest numbers count, and not the last ones.
#[tokio::test(start_paused = true)]
async fn a_lower_answer_makes_none_before_it_forgotten() {
    let hub = hub_with(HandsOver::All, [9, 12]);
    hub.is_told_to_say([range(4, 10), range(4, 8), range(4, 12)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "9 ");
    time::advance(SECOND).await;
    assert!(call(&mut read).is_none());
    time::advance(SECOND).await;
    assert_eq!(words_of(&mut read), "live-position-missing 12 ");
}

/// The same if the hub says nothing more.
#[tokio::test(start_paused = true)]
async fn what_an_older_answer_has_named_counts_only_beside_a_useful_one() {
    let hub = hub_with(HandsOver::All, [9, 12]);
    hub.is_told_to_say([range(4, 10)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "9 ");
    hub.answers_no_question();
    time::advance(SECOND).await;
    assert!(call(&mut read).is_none());
    assert_eq!(hub.questions(), 2);
    time::advance(ANSWER_TIME - SECOND).await;
    let expected = gap(GapReason::LiveContinuityUnproven, Some(9), 12);
    assert_eq!(first_gap(&mut read), expected);
    assert_eq!(words_of(&mut read), "12 ");
}

/// If no answer reaches the event in hand, the item says that nothing is proven, also if one has named an event inside the jump.
#[tokio::test(start_paused = true)]
async fn without_a_useful_answer_an_older_one_does_not_change_the_reason() {
    let hub = hub_with(HandsOver::All, [9, 12]);
    hub.is_told_to_say([range(4, 10), Err(NoRange::RightRefused)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "9 ");
    time::advance(SECOND).await;
    assert_eq!(words_of(&mut read), "live-continuity-unproven 12 ");
}

/// Both answers reach the events in hand. But the second one names less than the first, so it is older, and shows no hole.
#[tokio::test(start_paused = true)]
async fn an_answer_that_is_older_than_the_one_before_it_counts_as_none() {
    for (third, words) in [
        (Err(NoRange::RightRefused), "live-continuity-unproven 20 "),
        (range(0, 100), "20 "),
        (range(15, 100), "live-position-missing 20 "),
    ] {
        let hub = hub_with(HandsOver::All, [4, 9]);
        hub.is_told_to_say([range(0, 100), range(0, 20), third]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "4 9 ");
        gets(&hub, [20]);
        assert!(call(&mut read).is_none());
        time::advance(SECOND).await;
        assert_eq!(words_of(&mut read), words);
        assert_eq!(hub.questions(), 3);
    }
}

/// Nothing has come to the hub between the two answers. The second one is no older for that.
#[tokio::test(start_paused = true)]
async fn an_answer_with_the_same_newest_number_counts() {
    let hub = hub_with(HandsOver::All, [4, 9]);
    hub.is_told_to_say([range(0, 100), range(0, 100)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "4 9 ");
    gets(&hub, [20]);
    assert_eq!(words_of(&mut read), "20 ");
    assert_eq!(hub.questions(), 2);
}

/// Several answers can come before the read of the files hears of them. Of the events that they name, the lowest and the highest are kept, each with its time.
#[test]
fn the_lowest_and_the_highest_named_event_are_kept() {
    for order in [[6, 8, 9], [9, 8, 6], [8, 9, 6]] {
        let mut heard = Heard::default();
        for number in order {
            heard.takes(&range_at(0, number, number * 10).unwrap());
        }
        let kept = |heard: Heard| {
            let events = heard.still_to_come();
            let kept = events.map(|event| (event.sequence_number, event.enqueued_time));
            kept.collect::<Vec<_>>()
        };
        let named = |numbers: [i64; 2]| {
            let events = numbers.map(|number| (number, Timestamp::new(number * 10)));
            events.to_vec()
        };
        assert_eq!(kept(heard), named([6, 9]), "{order:?}");
        // Once the lowest is over, the highest takes its place, and a new one can come behind it.
        heard.goes_on_behind(6);
        heard.takes(&range_at(0, 12, 120).unwrap());
        assert_eq!(kept(heard), named([9, 12]), "{order:?}");
    }
}
