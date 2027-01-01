//! A jump in the numbers of a live read (decision 0163): when the hub is asked, how often, and what comes out.

use std::time::Duration;

use tokio::time;

use super::hub_question_tests::{FAILURES, a_panic};
use super::live_read_tests::{
    AFTER, BOTH_WAYS, all, call, first_gap, from, gets, position, read_of,
};
use super::messages::{message, message_with, time_of, unreadable};
use super::stand_in::questions::{Answer, range_at};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{at_once, silence, usual};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Place};
use crate::live::hub_question::{AfterNoRange, NoRange};
use crate::live::hub_start::SoughtHubStart;
use crate::live::hub_tries::HubAccess;
use crate::live::jump_check::Heard;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::number_start::SoughtStart;
use crate::live::steps::LiveStart;
use crate::partition::known_events::KnownEvent;
use crate::partition::resume::Side;
use crate::partition::{Gap, GapReason, Item};
use crate::question::PartitionRange;

/// The one that [`read_of`] gives to its reads.
const ANSWER_TIME: Duration = Duration::from_secs(10);
const SECOND: Duration = Duration::from_secs(1);
const MOMENT: Duration = Duration::from_millis(1);

/// An answer of the hub with these numbers. The newest event has its own time.
fn range(oldest: i64, newest: i64) -> Answer {
    range_at(oldest, newest, time_of(newest))
}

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
        // The hub's oldest event has come.
        heard.goes_on_behind(0);
        for number in order {
            heard.takes(&range_at(0, number, number * 10).unwrap());
        }
        let kept = |heard: Heard| heard.still_to_come().events().collect::<Vec<_>>();
        let named = |numbers: [i64; 2]| {
            let events = numbers.map(|number| {
                KnownEvent::Event(EventPosition {
                    sequence_number: number,
                    enqueued_time: Timestamp::new(number * 10),
                })
            });
            events.to_vec()
        };
        assert_eq!(kept(heard), named([6, 9]), "{order:?}");
        // Once the lowest is over, the highest takes its place, and a new one can come behind it.
        heard.goes_on_behind(6);
        heard.takes(&range_at(0, 12, 120).unwrap());
        assert_eq!(kept(heard), named([9, 12]), "{order:?}");
    }
}

/// The hub has named an event 6, and gives another one under that number. So the first one is missing, and nobody has to ask what a jump to it means. The item covers that
/// too, also if the hub no longer holds the event before the jump.
#[tokio::test(start_paused = true)]
async fn another_event_under_a_named_number_brings_an_item_of_its_own() {
    for hands_over in BOTH_WAYS {
        let names_another_six = || {
            let hub = hub_with(hands_over, [2, 4]);
            hub.is_told_to_say([range_at(2, 6, time_of(6) + 1)]);
            let mut read = read_of(&hub, LiveStart::Earliest);
            assert_eq!(words_of(&mut read), "2 4 ");
            (hub, read)
        };
        let (hub, mut read) = names_another_six();
        gets(&hub, [5, 6]);
        let words = words_of(&mut read);
        assert_eq!(words, "5 known-event-missing 6 ");
        assert_eq!(hub.questions(), 1);

        let (hub, mut read) = names_another_six();
        gets(&hub, [6]);
        assert_eq!(words_of(&mut read), "known-event-missing 6 ");
        // The item is due already, so nobody asks what the jump means.
        assert_eq!(hub.questions(), 1);

        let (hub, mut read) = names_another_six();
        passes_by(&hub, [5, 6, 7], 5);
        assert_eq!(words_of(&mut read), "known-event-missing 6 7 ");
        assert_eq!(hub.questions(), 1);
    }
}

/// The hub names another 7 only as it is asked what the jump to 7 means. That answer is too old for 8, so it settles nothing. But the first 7 was there.
#[tokio::test(start_paused = true)]
async fn another_event_that_an_old_answer_names_brings_an_item_too() {
    for (oldest, last_answer, expected) in [
        (5, range(5, 8), "known-event-missing 7 8 "),
        (
            6,
            range(6, 8),
            "live-position-missing known-event-missing 7 8 ",
        ),
        (
            5,
            Err(NoRange::RightRefused),
            "live-continuity-unproven known-event-missing 7 8 ",
        ),
    ] {
        let hub = hub_with(HandsOver::All, [5, 7, 8]);
        hub.is_told_to_say([range_at(oldest, 7, time_of(7) + 1), last_answer]);
        let mut read = read_of(&hub, LiveStart::Earliest);
        assert_eq!(words_of(&mut read), "5 ");
        assert!(call(&mut read).is_none());
        time::advance(SECOND).await;
        assert_eq!(words_of(&mut read), expected);
        assert_eq!(hub.questions(), 2);
    }
}

/// The hub had named 4. With 7 in hand, 4 has come, so it makes room for 6 and 8, which two answers name that are too old for 10.
#[tokio::test(start_paused = true)]
async fn what_comes_in_the_same_delivery_makes_room() {
    let hub = hub_with(HandsOver::All, [1, 3]);
    hub.is_told_to_say([range(1, 4), range(1, 6), range(1, 8), range(1, 12)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "1 3 ");
    gets(&hub, [4, 5, 7, 10]);
    let mut words = words_of(&mut read);
    for _ in 0..2 {
        time::advance(SECOND).await;
        words += &words_of(&mut read);
    }
    assert_eq!(
        words,
        "4 5 live-position-missing 7 live-position-missing 10 "
    );
}

/// The same with a delivery for each event. The answer at 11 names 14. That takes the place of 10, which is over, and not that of 12.
#[tokio::test(start_paused = true)]
async fn the_answer_at_a_jump_is_taken_in_only_behind_it() {
    let hub = hub_with(HandsOver::All, [5, 7]);
    hub.is_told_to_say([range(5, 10), range(5, 12), range(5, 14), range(5, 14)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "5 7 ");
    for (number, expected) in [
        (9, "9 "),
        (11, "live-position-missing 11 "),
        (13, "live-position-missing 13 "),
    ] {
        gets(&hub, [number]);
        assert_eq!(words_of(&mut read), expected);
    }
}

/// The hub's oldest event is from before the start, so it isn't to come. If it took a place, 9 would push out 6.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_start_takes_no_place() {
    let hub = hub_with(HandsOver::All, [1, 4, 5, 7]);
    hub.is_told_to_say([range(1, 6), range(1, 9), range(1, 9)]);
    let start = SoughtStart::at(Some(3)).unwrap();
    let mut read = LiveRead::at_a_number(hub.clone(), start, 10, ANSWER_TIME, usual());
    assert_eq!(words_of(&mut read), "4 5 live-position-missing 7 ");
    assert_eq!(hub.questions(), 3);
}

/// The hub had named 3 and 6, and has removed both as the read begins with 5. Until that event comes out, all names stay, so 9 doesn't push out 6.
#[tokio::test(start_paused = true)]
async fn an_event_in_front_of_the_first_one_hides_no_later_one() {
    let number = SoughtHubStart::Number(SoughtStart::at(Some(3)).unwrap());
    let time = SoughtHubStart::Time(Timestamp::new(time_of(3)));
    for start in [number, time] {
        let hub = hub_with(HandsOver::All, [5, 7]);
        hub.is_told_to_say([range(3, 6), range(5, 9), range(5, 9)]);
        let own = hub;
        let mut read = match start {
            SoughtHubStart::Number(start) => {
                LiveRead::at_a_number(own, start, 10, ANSWER_TIME, usual())
            }
            SoughtHubStart::Time(time) => LiveRead::at_a_time(own, time, 10, ANSWER_TIME, usual()),
        };
        let words = words_of(&mut read);
        assert_eq!(
            words, "start-unavailable 5 live-position-missing 7 ",
            "{start:?}"
        );
    }
}

/// The read starts at the time of 5. The hub names 1 and 7, and after a silence 1 and 9. Nobody can tell that 1 is from before the start. Then the read begins with 5, and the
/// hub has lost 7 alone.
#[tokio::test(start_paused = true)]
async fn what_the_hub_names_in_a_silence_before_the_first_event_hides_nothing() {
    let hub = hub_with(HandsOver::All, [1, 5, 6, 8]);
    hub.brings(Some(1));
    let access = HubAccess {
        silence: silence(ANSWER_TIME),
        ..at_once()
    };
    hub.is_told_to_say([range(1, 7)]);
    hub.is_told_to_say((0..3).map(|_| range(1, 9)));
    let time = Timestamp::new(time_of(5));
    let mut read = LiveRead::at_a_time(hub.clone(), time, 10, ANSWER_TIME, access);
    while hub.questions() < 2 {
        let waits = time::timeout(SECOND, read.next());
        assert!(waits.await.is_err(), "nothing has come yet");
    }
    hub.brings(None);
    hub.goes_on();
    assert_eq!(words_of(&mut read), "5 6 live-position-missing 8 ");
}

/// The first event, 20, is in hand, and its question brings many old answers. Until it comes out, the 6 in front of it keeps its place. So of eighteen names, 21 and 22 go, and
/// nothing tells of 21. Of 23 to 36 and 50, the lowest is kept from then on, and that shows the loss in front of 50.
#[tokio::test(start_paused = true)]
async fn the_names_go_down_to_two_only_as_the_first_event_comes_out() {
    let number = SoughtHubStart::Number(SoughtStart::at(Some(5)).unwrap());
    let time = SoughtHubStart::Time(Timestamp::new(time_of(5)));
    // At a time, the hub still holds something from before it, by its own word.
    for (start, before) in [(number, "start-unavailable "), (time, "")] {
        let hub = hub_with(HandsOver::All, [20, 22, 50]);
        hub.is_told_to_say([range(6, 50)]);
        hub.is_told_to_say((21..=36).map(|newest| range(6, newest)));
        hub.is_told_to_say([range(6, 50), range(6, 50)]);
        let (own, minute) = (hub.clone(), SECOND * 60);
        let mut read = match start {
            SoughtHubStart::Number(start) => LiveRead::at_a_number(own, start, 10, minute, usual()),
            SoughtHubStart::Time(time) => LiveRead::at_a_time(own, time, 10, minute, usual()),
        };
        let mut words = words_of(&mut read);
        for _ in 0..20 {
            time::advance(SECOND).await;
            words += &words_of(&mut read);
        }
        assert_eq!(words, format!("{before}20 22 live-position-missing 50 "));
        assert_eq!(hub.has_left_to_say(), 0, "{start:?}");
    }
}

/// The hub's oldest event is up to the checkpoint's one, so it isn't to come. If it took a place, 9 would push out 6.
#[tokio::test(start_paused = true)]
async fn an_event_up_to_the_checkpoints_one_takes_no_place() {
    for (side, given) in [(AFTER, ""), (Side::At, "3 ")] {
        let hub = hub_with(HandsOver::All, [3, 4, 5, 7]);
        let mut read = read_of(&hub, from(3, "3", side));
        let mut heard = read.what_the_hub_said();
        heard.takes(&range(1, 6).unwrap());
        heard.takes(&range(1, 9).unwrap());
        read.has_heard(&heard);
        hub.is_told_to_say([range(1, 9)]);
        let expected = format!("{given}4 5 live-position-missing 7 ");
        assert_eq!(words_of(&mut read), expected);
    }
}

/// The hub had named 10 and 12. One answer settles the jumps over both, and names 14. That pushes 12 out of its place only once the events in hand are through.
#[tokio::test(start_paused = true)]
async fn what_was_named_before_an_answer_counts_at_each_jump_that_it_settles() {
    let hub = hub_with(HandsOver::All, [5, 7]);
    hub.is_told_to_say([range(5, 10), range(5, 12), range(5, 14)]);
    let mut read = read_of(&hub, LiveStart::Earliest);
    assert_eq!(words_of(&mut read), "5 7 ");
    gets(&hub, [9]);
    assert_eq!(words_of(&mut read), "9 ");
    gets(&hub, [11, 13]);
    let words = words_of(&mut read);
    assert_eq!(words, "live-position-missing 11 live-position-missing 13 ");
    assert_eq!(hub.questions(), 3);
}

fn numbers_of(heard: &Heard) -> Vec<i64> {
    let events = heard.still_to_come().events();
    events.map(KnownEvent::number).collect()
}

/// Nobody knows before the first event which names are behind it. So each one is kept until then, and two of the later ones from then on.
#[test]
fn before_the_first_event_no_name_pushes_another_one_out() {
    for (first, expected) in [
        (5, vec![6, 12]),
        (6, vec![8, 12]),
        (7, vec![8, 12]),
        (8, vec![12]),
        (12, vec![]),
    ] {
        let mut heard = Heard::default();
        for newest in [8, 6, 12] {
            heard.takes(&range(4, newest).unwrap());
        }
        heard.goes_on_behind(first);
        assert_eq!(numbers_of(&heard), expected, "{first}");
        // From here on, there are two places.
        heard.takes(&range(20, 30).unwrap());
        let lowest = expected.first().copied().unwrap_or(20);
        assert_eq!(numbers_of(&heard), [lowest, 30], "{first}");
    }
}

/// Of two names with one number, the first stays as it is, also if only the other one has a time.
#[test]
fn a_name_that_is_there_keeps_what_is_known_of_its_time() {
    let number = KnownEvent::Number(8);
    let event = KnownEvent::Event(position(8));
    for (answers, expected) in [
        ([range(8, 9), range(4, 8)], number),
        ([range(4, 8), range(8, 9)], event),
        // Another history.
        ([range(4, 8), range_at(4, 8, 77)], event),
    ] {
        let mut heard = Heard::default();
        for answer in answers {
            heard.takes(&answer.unwrap());
        }
        heard.goes_on_behind(7);
        assert_eq!(heard.still_to_come().events().next(), Some(expected));
    }
}

/// What is before the start takes no place, and doesn't begin the stream.
#[test]
fn a_start_lets_go_of_the_names_before_it_and_keeps_the_others() {
    let mut heard = Heard::default();
    for newest in [3, 8, 5, 6, 12] {
        heard.takes(&range(2, newest).unwrap());
    }
    heard.starts_behind(4);
    heard.takes(&range(4, 9).unwrap());
    let mut from_the_start = heard;
    from_the_start.goes_on_behind(4);
    assert_eq!(numbers_of(&from_the_start), [5, 12]);
    heard.goes_on_behind(8);
    assert_eq!(numbers_of(&heard), [9, 12]);
}

/// Names from before the start take no place, also if the list is full: neither those that were there, nor those that come later.
#[test]
fn names_from_before_the_start_push_nothing_out() {
    for (before, after) in [
        ([(1, 2), (21, 34)], (21, 41)),
        ([(21, 34), (22, 41)], (1, 2)),
    ] {
        let mut heard = Heard::default();
        for (oldest, newest) in before {
            heard.takes(&range(oldest, newest).unwrap());
        }
        for number in 22..34 {
            heard.takes(&range(number, number).unwrap());
        }
        heard.starts_behind(10);
        heard.takes(&range(after.0, after.1).unwrap());
        heard.takes(&range(3, 40).unwrap());
        heard.goes_on_behind(10);
        assert_eq!(numbers_of(&heard), [21, 41], "{before:?}");
    }
}

/// A stream that has an event already has two places, also if all that the hub had said counts for nothing any more.
#[test]
fn a_stream_that_has_begun_keeps_two_names_also_if_it_has_forgotten_the_others() {
    let mut heard = Heard::nothing_since_the_stream_began();
    for newest in [6, 8, 12] {
        heard.takes(&range(6, newest).unwrap());
    }
    heard.goes_on_behind(6);
    assert_eq!(numbers_of(&heard), [12]);
}

/// Of more than sixteen, the lowest but one goes. So the old numbers of a start that waits for long make room for new ones.
#[test]
fn of_seventeen_names_the_lowest_but_one_goes() {
    let named = |numbers: &[i64]| {
        let mut heard = Heard::default();
        for &number in numbers {
            heard.takes(&range(number, number).unwrap());
        }
        heard
    };
    let sixteen: Vec<i64> = (1..=16).map(|number| number * 10).collect();
    for (seventeenth, behind, expected) in [
        // Sixteen stay, each of them.
        (None, 10, vec![20, 160]),
        (None, 20, vec![30, 160]),
        // A new highest one.
        (Some(170), 0, vec![10, 170]),
        (Some(170), 10, vec![30, 170]),
        // One between two others.
        (Some(55), 10, vec![30, 160]),
        (Some(55), 50, vec![55, 160]),
        // The new one is the lowest but one itself.
        (Some(15), 10, vec![20, 160]),
        // A new lowest one.
        (Some(5), 0, vec![5, 160]),
        (Some(5), 5, vec![20, 160]),
        // One that is there already takes no place.
        (Some(80), 10, vec![20, 160]),
    ] {
        let mut heard = named(&sixteen);
        if let Some(number) = seventeenth {
            heard.takes(&range(number, number).unwrap());
        }
        heard.goes_on_behind(behind);
        assert_eq!(numbers_of(&heard), expected, "{seventeenth:?}, {behind}");
    }
}

/// The hub has named 6 and 9. Once 6 has come, a silence brings an answer that names the last event again, and that takes no place of one that is still to come.
#[test]
fn what_has_come_takes_no_place_of_what_is_to_come() {
    let mut heard = Heard::default();
    heard.goes_on_behind(5);
    for newest in [6, 9] {
        heard.takes(&range(5, newest).unwrap());
    }
    heard.goes_on_behind(6);
    for newest in [6, 12] {
        heard.takes(&range(6, newest).unwrap());
    }
    let numbers = heard.still_to_come().events().map(KnownEvent::number);
    assert_eq!(numbers.collect::<Vec<_>>(), [9, 12]);
}

/// The oldest event of an answer counts too, by its number alone. If the answer names one number as both, that is one event with its time.
#[test]
fn the_oldest_event_of_an_answer_is_named_too() {
    for (oldest, newest, expected) in [
        (
            6,
            9,
            vec![KnownEvent::Number(6), KnownEvent::Event(position(9))],
        ),
        (6, 6, vec![KnownEvent::Event(position(6))]),
        // What the stream has had isn't to come.
        (5, 6, vec![KnownEvent::Event(position(6))]),
        (4, 5, vec![]),
    ] {
        let mut heard = Heard::default();
        heard.goes_on_behind(5);
        heard.takes(&range(oldest, newest).unwrap());
        let events: Vec<_> = heard.still_to_come().events().collect();
        assert_eq!(events, expected, "{oldest}, {newest}");
    }
}
