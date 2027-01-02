//! The switch to the hub after a stall of Capture (decision 0187): what its outcome is, by what the hub shows and the files bring meanwhile. How long the hub has for
//! that is tested in `live/tests/forced_switch_tests.rs`.
//!
//! The files end with event 5, which has come out. A check at once has found 7, so the switch begins once the files have been silent.

use std::time::Duration;

use super::at_the_end_tests::with;
use super::joined_checkpoint_tests::{AFTER, AT, checkpoint, numbers, reads};
use super::joined_number_tests::{ANSWER_TIME, SECOND, Stage, TIMES, without_a_time, written};
use super::shelf::Break;
use super::which_error_tests::{Ends, end_of};
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::LiveReadError;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of};
use crate::live::tests::stand_in::questions::{Answer, range_at};
use crate::live::tests::strategies::Call;
use crate::partition::joined_read::{JoinedRead, JoinedReadError};

const SILENCE: Duration = TIMES.waits.silence;
const MOMENT: Duration = Duration::from_millis(100);

/// Just before the switch. The hub holds 7 and 8.
async fn before_the_switch() -> Stage {
    let mut stage = reads(AT, [numbers(&[4, 5])], [7, 8]);
    assert_eq!(stage.waits(SILENCE - MOMENT).await, "5f ");
    assert_eq!((stage.hub.openings(), stage.hub.still_open()), (1, 0));
    stage
}

/// The switch has begun, and its first receiver is open. The hub has removed its events, and still names 8 as its newest one.
async fn at_a_silent_hub() -> Stage {
    let mut stage = before_the_switch().await;
    stage.hub.removes_up_to(8);
    assert_eq!(stage.waits(SECOND / 2).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.still_open()), (2, 1));
    stage
}

/// The first receiver has brought nothing in its answer time, the hub has named 8, and no listing has begun since. The next one is due in less than half a second.
async fn that_has_waited() -> Stage {
    let mut stage = at_a_silent_hub().await;
    // This listing takes a while, so none ends together with the answer time.
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(SECOND).await, "");
    stage.shelf.is_silent(false);
    let before = stage.shelf.listings();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND - MOMENT * 3).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.questions()), (3, 1));
    assert_eq!(stage.shelf.listings(), before + 8);
    stage
}

/// Both receivers have been silent, and the listing that has to come before the loss gets no answer.
async fn in_the_last_listing() -> Stage {
    let mut stage = at_a_silent_hub().await;
    assert_eq!(stage.waits(ANSWER_TIME * 2 - SECOND).await, "");
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(SECOND * 5).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.still_open()), (3, 1));
    stage
}

// The hub's part.

#[tokio::test(start_paused = true)]
async fn if_the_hub_has_the_last_event_nothing_is_missing() {
    let mut stage = before_the_switch().await;
    for number in [5, 6] {
        stage.hub.finds_again(number, message(number));
    }
    assert_eq!(stage.waits(SECOND).await, "stalled-at-5 6l 7l 8l ");
    // It comes only later.
    let mut stage = at_a_silent_hub().await;
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "stalled-at-5 ");
}

/// The files were listed just before. No other listing is due.
#[tokio::test(start_paused = true)]
async fn a_later_event_that_comes_at_once_is_a_loss() {
    let mut stage = before_the_switch().await;
    let before = stage.shelf.listings();
    let words = stage.waits(MOMENT * 2).await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..7] 7l 8l ");
    assert_eq!(stage.shelf.listings(), before + 1);
}

#[tokio::test(start_paused = true)]
async fn before_a_later_event_is_a_loss_the_files_are_listed_once_more() {
    let mut stage = that_has_waited().await;
    let before = stage.shelf.listings();
    stage.hub.gets(9, message(9));
    let words = stage.now().await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..9] 9l ");
    assert_eq!(stage.shelf.listings(), before + 1);
    // A try that failed counts as waiting too.
    let mut stage = before_the_switch().await;
    let before = stage.shelf.listings();
    let failure = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([failure]);
    let words = stage.waits(MOMENT * 2).await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..7] 7l 8l ");
    assert_eq!(stage.shelf.listings(), before + 2);
    // A file that has come at the same moment goes before the hub.
    let mut stage = that_has_waited().await;
    stage.hub.gets(9, message(9));
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.now().await, "6f ");
    assert_eq!(stage.hub.still_open(), 0);
}

/// The hub names nothing useful, so the first receiver stays. Its answer time has run out all the same.
#[tokio::test(start_paused = true)]
async fn a_silent_receiver_counts_as_waiting_whatever_the_answer_is() {
    let mut stage = at_a_silent_hub().await;
    stage.hub.is_told_to_say([Err(NoRange::RightRefused)]);
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(SECOND).await, "");
    stage.shelf.is_silent(false);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND - MOMENT * 3).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.questions()), (2, 1));
    let before = stage.shelf.listings();
    stage.hub.gets(9, message(9));
    let words = stage.now().await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..9] 9l ");
    assert_eq!(stage.shelf.listings(), before + 1);
}

#[tokio::test(start_paused = true)]
async fn two_silent_receivers_are_a_loss_without_a_next_event() {
    let mut stage = at_a_silent_hub().await;
    assert_eq!(stage.waits(ANSWER_TIME * 2 - SECOND).await, "");
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..-] ");
    // It goes on with the same receiver.
    stage.hub.gets(9, message(9));
    assert_eq!(stage.now().await, "9l ");
    assert_eq!(stage.hub.openings(), 3);
    // A file at the last moment goes before the loss.
    let mut stage = at_a_silent_hub().await;
    assert_eq!(stage.waits(ANSWER_TIME * 2 - SECOND).await, "");
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.waits(SECOND).await, "6f ");
}

/// A loss is told only once that listing has ended. The last event itself settles the switch at once.
#[tokio::test(start_paused = true)]
async fn what_comes_during_the_last_listing_still_counts() {
    let mut stage = in_the_last_listing().await;
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "stalled-at-5 ");
    let mut stage = in_the_last_listing().await;
    let before = stage.shelf.listings();
    stage.hub.gets(9, message(9));
    assert_eq!(stage.now().await, "");
    // The listing that is under way goes on, and no other one begins.
    assert_eq!(stage.shelf.listings(), before);
    stage.shelf.is_silent(false);
    let words = stage.now().await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..9] 9l ");
    assert_eq!(stage.shelf.listings(), before);
}

/// An event that has come stays in hand if its receiver breaks. Before that, all begins anew with the next receiver.
#[tokio::test(start_paused = true)]
async fn a_break_takes_nothing_back() {
    let mut stage = in_the_last_listing().await;
    stage.hub.gets(9, message(9));
    assert_eq!(stage.now().await, "");
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    assert_eq!(stage.now().await, "");
    stage.shelf.is_silent(false);
    let words = stage.now().await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..9] 9l ");

    let mut stage = in_the_last_listing().await;
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    assert_eq!(stage.now().await, "");
    stage.shelf.is_silent(false);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    let words = stage.waits(ANSWER_TIME + SECOND * 5).await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..-] ");
}

/// The first two have no time to compare, and the third goes backwards. So nothing says that events are missing.
#[tokio::test(start_paused = true)]
async fn an_event_that_settles_nothing_ends_the_read_without_a_mode_change() {
    for (number, event, expected) in [
        (5, without_a_time(5), "has no usable enqueued time"),
        (4, without_a_time(4), "has no usable enqueued time"),
        (4, message(4), "does not come after the one before it"),
    ] {
        // Also if two receivers had brought nothing before, and only the last listing was missing for a loss.
        for mut stage in [at_a_silent_hub().await, in_the_last_listing().await] {
            stage.hub.finds_again(number, event.clone());
            assert_eq!(stage.waits(SECOND).await, "hubs-event", "{number}");
            assert!(stage.error().contains(expected), "{}", stage.error());
        }
    }
}

/// The hub names no event behind the last one of the files any more, and gives none. So nothing shows that one is missing.
#[tokio::test(start_paused = true)]
async fn without_a_later_event_the_read_waits_for_either_source() {
    let mut stage = at_a_silent_hub().await;
    let refused = (0..20).map(|_| Err(NoRange::RightRefused));
    stage.hub.is_told_to_say(refused);
    assert_eq!(stage.waits(SILENCE * 4).await, "");
    stage.shelf.gets(with(&[6]));
    assert_eq!(stage.waits(SECOND).await, "6f ");
}

/// The hub never answers, and the files are listed while it is asked. The time of the question runs out behind that, so the read has waited again.
#[tokio::test(start_paused = true)]
async fn the_time_of_a_question_that_runs_out_counts_as_waiting() {
    let mut stage = at_a_silent_hub().await;
    stage.hub.answers_no_question();
    // This listing takes a while, so none ends together with the question.
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(SECOND).await, "");
    stage.shelf.is_silent(false);
    assert_eq!(stage.waits(ANSWER_TIME * 2 - SECOND - MOMENT * 3).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.questions()), (2, 1));
    let before = stage.shelf.listings();
    stage.hub.gets(9, message(9));
    let words = stage.now().await;
    assert_eq!(words, "stalled-at-5 live-position-missing[5..9] 9l ");
    assert_eq!(stage.shelf.listings(), before + 1);
}

/// Another event stands under the number of the last one. A mode change would say that the hub goes on behind it.
#[tokio::test(start_paused = true)]
async fn another_event_ends_the_read_without_a_mode_change() {
    let mut stage = before_the_switch().await;
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.finds_again(5, another);
    assert_eq!(stage.waits(SECOND).await, "position-mismatch[5..-] hub");
}

/// A check has said already that the hub disagrees. At the switch it lacks the event, or has nothing any more.
#[tokio::test(start_paused = true)]
async fn a_hub_that_disagreed_and_has_gone_on_ends_the_read_without_a_second_item() {
    for has_a_later_one in [true, false] {
        let mut stage = reads(AT, [numbers(&[4, 5])], [0, 5]);
        let another = message_with(5, time_of(5) + 1, "secret");
        stage.hub.holds_another(5, another);
        assert_eq!(stage.now().await, "5f position-mismatch[5..-] ");
        stage.hub.gets(6, message(6));
        stage.hub.gets(7, message(7));
        stage.hub.removes_up_to(if has_a_later_one { 6 } else { 7 });
        assert_eq!(stage.waits(SILENCE * 4).await, "hub", "{has_a_later_one}");
    }
}

/// A check has said that the hub disagrees. At the switch, the strategy panics over the question to a silent hub, and in that moment a later event comes.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_switch_takes_the_place_of_the_error_for_another_event() {
    for panics in [false, true] {
        let mut stage = reads(AT, [numbers(&[4, 5])], [0, 5]);
        let another = message_with(5, time_of(5) + 1, "secret");
        stage.hub.holds_another(5, another);
        assert_eq!(stage.now().await, "5f position-mismatch[5..-] ");
        stage.hub.gets(8, message(8));
        stage.hub.removes_up_to(8);
        while !stage.read.decides_a_switch() {
            assert_eq!(stage.waits(SECOND).await, "");
            assert!(stage.hub.openings() < 20, "no switch has begun");
        }
        stage.hub.answers_no_question();
        while stage.hub.questions_under_way() == 0 {
            assert_eq!(stage.waits(SECOND).await, "");
        }
        if panics {
            stage.hub.is_told_to_say([Err(a_panic().0)]);
            stage.hub.answers_questions();
        }
        stage.hub.gets(9, message(9));
        let expected = if panics { "panic" } else { "hub" };
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

/// The same if it panics at a later event at once. The hub has another history then, so nothing is known to be missing, and there is no mode change.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_switch_calls_nothing_missing_if_the_hub_disagrees() {
    let mut stage = reads(AT, [numbers(&[4, 5])], [0, 5]);
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.holds_another(5, another);
    assert_eq!(stage.now().await, "5f position-mismatch[5..-] ");
    stage.hub.gets(8, message(8));
    stage.hub.removes_up_to(8);
    while !stage.read.decides_a_switch() {
        assert_eq!(stage.waits(SECOND).await, "");
        assert!(stage.hub.openings() < 20, "no switch has begun");
    }
    stage.strategy.panics_in(Call::Ended);
    stage.hub.gets(9, message(9));
    assert_eq!(stage.waits(Duration::ZERO).await, "panic");
}

/// The question to a silent hub fails, and in that moment a later event comes. The files are being listed by then, and that ends the read too, or a new file goes
/// on. A failure of the strategy or a lack of memory goes before both.
#[tokio::test(start_paused = true)]
async fn what_the_files_bring_at_the_switch_does_not_hide_a_failed_question() {
    type Happens = fn(&Stage);
    let ways: [(Happens, &str); 4] = [
        // A new file goes on, and nothing of it comes out if the question has failed.
        (|stage| stage.shelf.gets(with(&[6])), "6f "),
        (|stage| stage.shelf.fails(), "storage"),
        // The file is another one now.
        (|stage| stage.shelf.puts(10, 1, with(&[4, 5])), "files"),
        // A new one can't be fetched.
        (
            |stage| {
                stage.shelf.gets(with(&[6]));
                stage.shelf.breaks(20, 0, Break::Fails);
            },
            "storage",
        ),
    ];
    for (happens, of_the_files) in ways {
        for (answer, expected) in [
            (Err(NoRange::TooBusy), of_the_files),
            (Err(NoRange::OutOfMemory), "hub"),
            (Err(a_panic().0), "panic"),
        ] {
            let mut stage = at_a_failed_question(happens, answer.clone()).await;
            assert_eq!(stage.waits(SECOND * 2).await, expected, "{answer:?}");
        }
    }
}

/// The hub's question at the switch ends with this answer, and a later event comes in that moment. The files are being listed by then, and this has happened to them.
async fn at_a_failed_question(happens: fn(&Stage), answer: Answer) -> Stage {
    // The program has had 5 before. Only then does it matter that the file is another one.
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [7, 8]);
    assert_eq!(stage.waits(SILENCE - MOMENT).await, "");
    stage.hub.removes_up_to(8);
    assert_eq!(stage.waits(SECOND / 2).await, "");
    assert!(stage.read.decides_a_switch());
    stage.hub.answers_no_question();
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert_eq!(stage.hub.questions_under_way(), 1);
    happens(&stage);
    stage.shelf.is_silent(false);
    stage.hub.is_told_to_say([answer]);
    stage.hub.answers_questions();
    stage.hub.gets(9, message(9));
    stage
}

/// What a new file shows by then isn't lost: an item that is due comes out, and a number that doesn't rise goes before the failure. Its events stay away.
#[tokio::test(start_paused = true)]
async fn what_a_new_file_shows_beside_a_failed_question_still_comes() {
    type Happens = fn(&Stage);
    let ways: [(Happens, i64, [&str; 3]); 3] = [
        (
            |stage| stage.shelf.gets(with(&[6, 3])),
            6,
            ["6f files", "files", "files"],
        ),
        // Nobody can say what was between the files.
        (
            |stage| stage.shelf.gets(with(&[7])),
            7,
            [
                "files-continuity-unproven[5..7] 7f ",
                "files-continuity-unproven[5..7] hub",
                "files-continuity-unproven[5..7] panic",
            ],
        ),
        (
            |stage| stage.shelf.gets(with(&[7, 3])),
            7,
            [
                "files-continuity-unproven[5..7] 7f files",
                "files-continuity-unproven[5..7] files",
                "files-continuity-unproven[5..7] files",
            ],
        ),
    ];
    for (happens, first, expected) in ways {
        let answers = [
            Err(NoRange::TooBusy),
            Err(NoRange::OutOfMemory),
            Err(a_panic().0),
        ];
        for (answer, expected) in answers.into_iter().zip(expected) {
            let mut stage = at_a_failed_question(happens, answer).await;
            assert_eq!(stage.waits(SECOND * 2).await, expected);
            if expected.ends_with("files") {
                // The program has 5 from an earlier read.
                let last = expected.contains("f ").then_some(first);
                assert_eq!(end_of(&stage), Ends::NotRising(last));
            }
        }
    }
}

/// The hub had another event under 5. It has one under 6 too, and yet another 6 at the switch. The error has the first two events (decision 0062, point 10).
#[tokio::test(start_paused = true)]
async fn the_error_names_the_events_by_which_the_hub_was_found_to_disagree() {
    let another = |number, later| message_with(number, time_of(number) + later, "secret");
    let mut stage = reads(AT, [numbers(&[4, 5])], [0, 5]);
    stage.hub.holds_another(5, another(5, 1));
    assert_eq!(stage.now().await, "5f position-mismatch[5..-] ");
    stage.shelf.gets(with(&[6]));
    stage.hub.gets(6, another(6, 1));
    assert_eq!(stage.waits(TIMES.waits.check_interval * 2).await, "6f ");
    stage.hub.holds_another(6, another(6, 2));
    stage.hub.gets(7, message(7));
    assert_eq!(stage.waits(SILENCE * 4).await, "hub");
    let Some(JoinedReadError::Hub(LiveReadError::PositionMismatch(both))) = &stage.error else {
        panic!("{:?}", stage.error);
    };
    let numbers = [&both.expected, &both.found].map(|event| event.position.sequence_number);
    assert_eq!(numbers, [5, 5]);
}

/// The read says that events are missing before it ends with the error of the next one.
#[tokio::test(start_paused = true)]
async fn a_next_event_that_cannot_be_used_ends_the_read_behind_the_loss() {
    let mut stage = before_the_switch().await;
    stage.hub.holds_another(7, without_a_time(7));
    let words = stage.waits(SECOND).await;
    let expected = "stalled-at-5 live-position-missing[5..-] hubs-event";
    assert_eq!(words, expected);
    // The files are listed once more before that, if the read has waited.
    let mut stage = before_the_switch().await;
    stage.hub.holds_another(7, without_a_time(7));
    let failure = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([failure]);
    let before = stage.shelf.listings();
    assert_eq!(stage.waits(MOMENT * 2).await, expected);
    assert_eq!(stage.shelf.listings(), before + 2);
}

#[tokio::test(start_paused = true)]
async fn a_refused_place_at_the_switch_goes_before_a_panic_of_the_strategy() {
    let mut stage = before_the_switch().await;
    let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refusal]);
    stage.strategy.panics_in(Call::Ended);
    assert_eq!(stage.waits(SECOND).await, "hub");
}

/// The hub gives a lower number in the place of 5, or another 5, and the strategy panics at that. Both show another history, so neither comes with a mode change.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_switch_does_not_hide_another_history() {
    let another = message_with(5, time_of(5) + 1, "secret");
    for (event, expected) in [
        (message(3), "hubs-event"),
        (another, "position-mismatch[5..-] panic"),
    ] {
        let mut stage = before_the_switch().await;
        stage.hub.finds_again(5, event);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

/// The hub lacks the last event of the files and gives a later one, and the strategy panics at that. If the read has waited by then, the files would have to be listed once more.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_switch_comes_behind_the_loss_if_it_is_settled() {
    let mut stage = before_the_switch().await;
    stage.strategy.panics_in(Call::Ended);
    let expected = "stalled-at-5 live-position-missing[5..7] panic";
    assert_eq!(stage.waits(SECOND).await, expected);

    let mut stage = that_has_waited().await;
    stage.strategy.panics_in(Call::Ended);
    stage.hub.gets(9, message(9));
    assert_eq!(stage.waits(Duration::ZERO).await, "panic");
}

#[tokio::test(start_paused = true)]
async fn what_ends_the_hubs_read_ends_the_switch_without_a_mode_change() {
    let mut stage = before_the_switch().await;
    let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refusal]);
    assert_eq!(stage.waits(SECOND).await, "hub");
    // No other try can help.
    let mut stage = before_the_switch().await;
    let refusal = (EndingKind::RightRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refusal]);
    assert_eq!(stage.waits(SECOND).await, "hub");
    let mut stage = before_the_switch().await;
    stage.strategy.panics_in(Call::Wait);
    assert_eq!(stage.waits(SECOND).await, "panic");
}

/// The hub has the time that it has for all tries. The files are listed on.
#[tokio::test(start_paused = true)]
async fn a_hub_that_stays_out_of_reach_ends_the_read_unless_a_file_comes() {
    let limit = Duration::from_secs(50);
    for a_file_comes in [false, true] {
        let mut stage = Stage::reads([numbers(&[4, 5])], [7, 8], move |later, hub, access| {
            let access = HubAccess {
                limit: Some(limit),
                ..access
            };
            JoinedRead::from_a_checkpoint(later, checkpoint(AT), hub, 10, TIMES, access)
        });
        assert_eq!(stage.waits(SILENCE - MOMENT).await, "5f ");
        stage.hub.answers_no_opening();
        assert_eq!(stage.waits(limit - SECOND).await, "");
        if a_file_comes {
            stage.shelf.gets(with(&[6]));
            assert_eq!(stage.waits(SECOND * 2).await, "6f ");
        } else {
            assert_eq!(stage.waits(SECOND * 2).await, "hub");
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_listing_that_fails_during_the_switch_ends_the_read() {
    let mut stage = at_a_silent_hub().await;
    stage.shelf.fails();
    assert_eq!(stage.waits(SECOND).await, "storage");
}

// The switch is given up, since a file has brought an event.

/// A receiver of the switch had brought 9, which no check had found. The files may not go past it. The hub had named 8 too.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_switch_had_brought_is_remembered() {
    for (rest, expected) in [
        (&[7, 8, 9, 10][..], "7f 8f 9f 10f "),
        (&[7, 8, 10], "7f 8f known-event-missing[8..10] 10f "),
    ] {
        let mut stage = that_has_waited().await;
        stage.hub.gets(9, message(9));
        stage.shelf.gets(with(&[6]));
        assert_eq!(stage.now().await, "6f ");
        stage.hub.removes_up_to(9);
        stage.hub.has_given(10);
        stage.shelf.gets(with(rest));
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

/// It can't be used, and it comes during the last listing, which brings a file. If the files go past it, the same item comes, and not its own error.
#[tokio::test(start_paused = true)]
async fn an_unusable_event_that_the_switch_had_brought_is_remembered_too() {
    let mut stage = in_the_last_listing().await;
    stage.hub.gets(9, without_a_time(9));
    assert_eq!(stage.now().await, "");
    stage.hub.has_given(10);
    stage.shelf.gets(with(&[6, 7, 8, 10]));
    stage.shelf.is_silent(false);
    let expected = "6f 7f 8f known-event-missing[8..10] 10f ";
    assert_eq!(stage.waits(SECOND).await, expected);
}

/// A file is fetched while the switch waits. Until it is there, what the hub brings still counts.
#[tokio::test(start_paused = true)]
async fn what_comes_while_a_file_is_fetched_still_counts() {
    // A later event is remembered.
    let mut stage = while_a_file_is_fetched(&[6, 7, 8, 10]).await;
    stage.hub.gets(9, message(9));
    stage.hub.has_given(10);
    stage.shelf.answers_for_so_many_later_files(100);
    let expected = "6f 7f 8f known-event-missing[8..10] 10f ";
    assert_eq!(stage.waits(SECOND).await, expected);
    // Nothing is missing if the hub has the last event.
    let mut stage = while_a_file_is_fetched(&[6]).await;
    stage.hub.finds_again(5, message(5));
    assert_eq!(stage.now().await, "stalled-at-5 ");
    // Another event there ends the read.
    let mut stage = while_a_file_is_fetched(&[6]).await;
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.finds_again(5, another);
    assert_eq!(stage.now().await, "position-mismatch[5..-] hub");
    // What it only names counts too.
    let mut stage = while_a_file_is_fetched(&[6, 7, 9]).await;
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.questions()), (3, 1));
    stage.hub.has_given(9);
    stage.shelf.answers_for_so_many_later_files(100);
    let expected = "6f 7f known-event-missing[7..9] 9f ";
    assert_eq!(stage.waits(SECOND).await, expected);
}

/// An item for a break between two files goes before the event behind it. The switch is over with that item, so the hub's event can't come between the two.
#[tokio::test(start_paused = true)]
async fn an_item_of_the_files_ends_the_switch_too() {
    let mut stage = while_a_file_is_fetched(&[7]).await;
    stage.shelf.answers_for_so_many_later_files(100);
    let Some(Ok(item)) = stage.read.next().await else {
        panic!("no item");
    };
    let mut words = String::new();
    written(&item, &mut words);
    assert_eq!(words, "files-continuity-unproven[5..7] ");
    assert_eq!(stage.hub.still_open(), 0);
    assert_eq!(stage.now().await, "7f ");
}

/// The first receiver of the switch is open and silent.
async fn while_a_file_is_fetched(file: &[i64]) -> Stage {
    let mut stage = at_a_silent_hub().await;
    stage.shelf.answers_for_so_many_later_files(0);
    stage.shelf.gets(with(file));
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!((stage.hub.openings(), stage.hub.still_open()), (2, 1));
    stage
}

/// The hub has only named 8 as its newest event, and the check at the start had found 7.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_hub_had_only_named_is_remembered() {
    for (rest, expected) in [
        (&[7, 8, 9][..], "7f 8f 9f "),
        (&[7, 9], "7f known-event-missing[7..9] 9f "),
        (&[8, 9], "known-event-missing[6..8] 8f 9f "),
    ] {
        let mut stage = at_a_silent_hub().await;
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
        assert_eq!(stage.hub.questions(), 1);
        stage.shelf.gets(with(&[6]));
        assert_eq!(stage.waits(SECOND).await, "6f ");
        stage.hub.has_given(9);
        stage.shelf.gets(with(rest));
        assert_eq!(stage.waits(SECOND).await, expected, "{rest:?}");
    }
}

/// It names 8 first, and 9 after a break. Both exist.
#[tokio::test(start_paused = true)]
async fn two_events_that_the_hub_has_named_are_remembered() {
    for (rest, expected) in [
        (&[6, 7, 9][..], "6f 7f known-event-missing[7..9] 9f "),
        (&[6, 7, 8, 10], "6f 7f 8f known-event-missing[8..10] 10f "),
        (&[6, 7, 8, 9, 10], "6f 7f 8f 9f 10f "),
    ] {
        let mut stage = names_two_events().await;
        stage.hub.has_given(10);
        stage.shelf.gets(with(rest));
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

async fn names_two_events() -> Stage {
    let mut stage = that_has_waited().await;
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    stage.hub.gets(9, message(9));
    stage.hub.removes_up_to(9);
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    assert_eq!(stage.hub.questions(), 2);
    stage
}

/// Its receiver is open and silent, and the hub had another event under 5 at a check.
async fn at_the_switch_of_a_hub_that_disagrees() -> Stage {
    let mut stage = reads(AT, [numbers(&[4, 5])], [0, 5]);
    let another = message_with(5, time_of(5) + 1, "secret");
    stage.hub.holds_another(5, another);
    assert_eq!(stage.now().await, "5f position-mismatch[5..-] ");
    stage.hub.gets(6, message(6));
    stage.hub.gets(7, message(7));
    stage.hub.removes_up_to(7);
    // Only the receivers of a switch are open for longer than an answer time.
    let (mut waited, mut open) = (0, 0);
    while open < 13 {
        assert_eq!(stage.waits(SECOND).await, "");
        open = if stage.hub.still_open() == 0 {
            0
        } else {
            open + 1
        };
        waited += 1;
        assert!(waited < 120, "no switch has begun");
    }
    stage
}

/// While the hub disagrees, none of its events means anything to the files.
#[tokio::test(start_paused = true)]
async fn what_a_hub_that_disagrees_brings_to_a_switch_is_not_remembered() {
    // It has only named 7.
    let mut stage = at_the_switch_of_a_hub_that_disagrees().await;
    stage.hub.has_given(8);
    stage.shelf.gets(with(&[6, 8]));
    assert_eq!(stage.waits(SECOND * 2).await, "6f 8f ");
    // It brings 8 while the file is fetched that ends the switch.
    let mut stage = at_the_switch_of_a_hub_that_disagrees().await;
    stage.shelf.answers_for_so_many_later_files(0);
    stage.shelf.gets(with(&[6, 9]));
    assert_eq!(stage.waits(SECOND * 2).await, "");
    stage.hub.gets(8, message(8));
    assert_eq!(stage.now().await, "");
    stage.hub.has_given(9);
    stage.shelf.answers_for_so_many_later_files(100);
    assert_eq!(stage.waits(SECOND).await, "6f 9f ");
}

/// The one check before had brought nothing, and the hub had only named 8. The switch brings 9, so the hub no longer has what is before that. Until the files have come to it,
/// no look at the hub could pass.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_switch_had_brought_holds_back_the_checks() {
    let mut stage = reads(AT, [numbers(&[4, 5])], [6, 5]);
    stage.hub.has_had(8, &message(8));
    let mut words = String::new();
    while !stage.read.decides_a_switch() {
        words += &stage.waits(MOMENT).await;
        assert!(stage.hub.openings() < 10, "no switch has begun");
    }
    assert_eq!(words, "5f ");
    stage.shelf.is_silent(true);
    assert_eq!(stage.waits(SECOND * 2).await, "");
    stage.hub.gets(9, message(9));
    assert_eq!(stage.now().await, "");
    stage.shelf.gets(with(&[6]));
    stage.shelf.is_silent(false);
    assert_eq!(stage.now().await, "6f ");
    let before = stage.hub.openings();
    assert_eq!(stage.waits(TIMES.waits.check_interval * 2).await, "");
    assert_eq!(stage.hub.openings(), before);
    // Now they have, and a look comes at once.
    stage.shelf.gets(with(&[7, 8, 9]));
    assert_eq!(stage.waits(SECOND).await, "7f 8f 9f live-at-9 ");
}

/// Capture stalls twice, and each time a file ends the switch before it goes live. The hub has brought 9 and then 10, and the files may pass neither.
#[tokio::test(start_paused = true)]
async fn events_that_two_switches_had_brought_are_remembered() {
    for (rest, expected) in [
        (
            &[7, 8, 9, 11][..],
            "7f 8f 9f known-event-missing[9..11] 11f ",
        ),
        (&[7, 8, 10], "7f 8f known-event-missing[8..10] 10f "),
        (&[7, 8, 9, 10, 11], "7f 8f 9f 10f 11f "),
    ] {
        let mut stage = at_a_silent_hub().await;
        for (brought, file, words) in [(9, with(&[6]), "6f "), (10, with(rest), expected)] {
            while !stage.read.decides_a_switch() {
                assert_eq!(stage.waits(MOMENT).await, "");
                assert!(stage.hub.openings() < 10, "no switch has begun");
            }
            stage.shelf.is_silent(true);
            assert_eq!(stage.waits(SECOND * 2).await, "");
            stage.hub.gets(brought, message(brought));
            assert_eq!(stage.now().await, "");
            stage.hub.removes_up_to(brought);
            if brought == 10 {
                stage.hub.has_given(11);
            }
            stage.shelf.gets(file);
            stage.shelf.is_silent(false);
            assert_eq!(stage.waits(SECOND).await, words, "{rest:?}");
        }
    }
}

/// The files come to the end of what is known, the hub is looked at again, and the stream goes live there.
#[tokio::test(start_paused = true)]
async fn after_a_switch_that_was_given_up_a_check_can_go_live() {
    let mut stage = that_has_waited().await;
    stage.hub.gets(9, message(9));
    stage.shelf.gets(with(&[6, 7, 8, 9]));
    stage.hub.gets(10, message(10));
    assert_eq!(stage.now().await, "6f 7f 8f 9f live-at-9 10l ");
}

/// The hub had only named 8. That holds back no check. Since the read has been in the files after that, the item for a known event comes, and nobody asks about the jump.
#[tokio::test(start_paused = true)]
async fn an_event_that_was_only_named_can_be_missing_in_the_hub_too() {
    let mut stage = before_the_switch().await;
    stage.hub.removes_up_to(8);
    stage
        .hub
        .is_told_to_say([range_at(1, 8, time_of(8)), range_at(1, 9, time_of(9))]);
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    stage.shelf.gets(with(&[6, 7]));
    assert_eq!(stage.waits(SECOND).await, "6f 7f ");
    // A check looks for 7 by now. The oldest number alone shows no loss behind that.
    stage.hub.finds_again(7, message(7));
    assert_eq!(stage.now().await, "live-at-7 ");
    stage.hub.gets(9, message(9));
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "known-event-missing[7..9] 9l ");
}

/// A program can drop its call at any time, and what is under way goes on with the next one.
#[tokio::test(start_paused = true)]
async fn dropped_calls_change_nothing() {
    let mut stage = before_the_switch().await;
    stage.hub.removes_up_to(8);
    let mut words = String::new();
    for _ in 0..300 {
        words += &stage.waits(MOMENT).await;
    }
    assert_eq!(words, "stalled-at-5 live-position-missing[5..-] ");
    assert_eq!((stage.hub.openings(), stage.hub.questions()), (3, 1));
}
