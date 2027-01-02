//! A read that starts at the newest event, up to its first event. Until the hub has said which event that is, there is no number at which it starts. The rest
//! is as at a number (`at_a_number_tests.rs`).
//!
//! The hub has had the events 0 to 4 as the reader looks, unless a test says otherwise. So 5 is the number behind the newest one.

use std::time::Duration;

use tokio::time::Instant;

use super::at_a_number_tests::{
    ANSWER_TIME, NEVER, REFUSED, SECOND, SILENCE, Stage, earlier_than, names, position, without,
};
use super::hub_question_tests::a_panic;
use super::live_read_tests::gets;
use super::messages::{message, message_with, time_of, unreadable, without_an_offset};
use super::stand_in::questions::range;
use super::strategies::Call;
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::live_read::LiveReadError;
use crate::live::reader::{LiveError, LiveFault};
use crate::partition::{GapReason, Item};

const OTHER_EVENT: &str = "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before: it was enqueued at ";

const NO_OFFSET: &str = "a message has no usable offset";
const PANIC: &str = "the program's own retry strategy panicked";

fn no_start(why: &str) -> String {
    format!(
        "the read could not start at the newest event, since the hub did not say how far the partition goes: {why}"
    )
}

// The look for the start.

/// The answer that comes in the end counts, and not what the hub had as the read began. The events 5 and 6 came before that answer.
#[tokio::test(start_paused = true)]
async fn the_first_answer_that_comes_is_the_start() {
    let mut stage = Stage::newest(0, 4);
    stage.says([Err(NoRange::TooBusy), Err(NoRange::BrokenOff)]);
    assert_eq!(stage.waits(SECOND).await, "");
    gets(&stage.hub, [5, 6]);
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!((stage.hub.questions(), stage.places()), (3, vec![6]));
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");
}

/// The program gives its wait up and calls again. The question goes on.
#[tokio::test(start_paused = true)]
async fn the_look_for_the_start_goes_on_over_several_calls() {
    let mut stage = Stage::newest(0, 4);
    stage.hub.answers_no_question();
    for _ in 0..9 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));
    stage.hub.answers_questions();
    assert_eq!(stage.now().await, "");
    assert_eq!((stage.hub.questions(), stage.places()), (1, vec![4]));
}

#[tokio::test(start_paused = true)]
async fn without_a_useful_first_answer_the_read_ends() {
    let mut stage = Stage::newest(0, 4);
    stage.says([REFUSED]);
    let why = "the hub refused the right to ask, or the token";
    assert_eq!(stage.now().await, no_start(why));

    let mut stage = Stage::newest(0, 4);
    stage.says(vec![Err(NoRange::TooBusy); 10]);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND / 2).await, "");
    assert_eq!(stage.waits(SECOND).await, no_start("the hub is too busy"));
    assert_eq!(stage.hub.openings(), 0);
}

/// No event can come behind that one.
#[tokio::test(start_paused = true)]
async fn behind_the_highest_number_there_is_no_start() {
    let mut stage = Stage::newest(0, 4);
    stage.says([range(0, i64::MAX)]);
    assert_eq!(
        stage.now().await,
        no_start("the hub's answer was not valid")
    );
    assert_eq!((stage.hub.questions(), stage.hub.openings()), (1, 0));

    let mut stage = Stage::newest(0, 4);
    stage.says([range(0, i64::MAX - 1)]);
    // The stand-in hasn't come so far, so it refuses the place. But it was asked for that one.
    let words = stage.now().await;
    assert!(words.starts_with("no receiver opened: "), "{words}");
    assert_eq!(stage.places(), [i64::MAX - 1]);
}

/// Behind a break, two failed openings or a silence, the hub has a newer newest event. If the read began behind that one, the events between the two
/// would be missing without a sign.
#[tokio::test(start_paused = true)]
async fn the_start_stays_where_the_first_answer_has_put_it() {
    for (is_silent, an_opening_fails) in [(false, false), (false, true), (true, false)] {
        let mut stage = Stage::newest(0, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        gets(&stage.hub, [5, 6, 7]);
        if an_opening_fails {
            let busy = (EndingKind::ConnectionFailed, Step::OpeningTheReceiver, None);
            stage.hub.fails_openings([busy, busy]);
        }
        let came = if is_silent {
            stage.waits(SILENCE).await
        } else {
            stage.breaks();
            stage.now().await
        };
        assert_eq!(came, "5 6 7 ", "{is_silent} {an_opening_fails}");
        let places = if an_opening_fails { 4 } else { 2 };
        assert_eq!(stage.places(), vec![4; places]);
    }
}

// Up to the first event.

/// Also if it can't be read, or has another offset, or none that can be used.
#[tokio::test(start_paused = true)]
async fn the_newest_event_itself_does_not_come_out() {
    for own in [
        message(4),
        unreadable(4),
        message_with(4, time_of(4), "other"),
        without_an_offset(4),
    ] {
        let mut stage = Stage::newest(0, 4);
        stage.hub.holds_another(4, own);
        assert_eq!(stage.now().await, "");
        gets(&stage.hub, [5, 6]);
        assert_eq!(stage.now().await, "5 6 ");
        assert_eq!((stage.places(), stage.hub.questions()), (vec![4], 1));
    }
}

#[tokio::test(start_paused = true)]
async fn another_event_under_its_number_ends_the_read() {
    let mut stage = Stage::newest(0, 4);
    stage.hub.holds_another(4, message_with(4, 77, "secret"));
    stage.says([names(0, 4)]);
    let words = stage.now().await;
    assert!(words.starts_with(OTHER_EVENT), "{words}");
}

/// Its time shows that it is another one. If that can't be used, its own fault is all that is said.
#[tokio::test(start_paused = true)]
async fn an_event_under_its_number_that_cannot_be_used_ends_the_read() {
    // By the hub's answer, the event 4 had another time than the one without an offset.
    for (own, answer, error) in [
        (
            without_an_offset(4),
            range(0, 4),
            "position-mismatch[-..-] the hub holds another event under the sequence number 4 than before, and its offset can't be used: ",
        ),
        (
            without(b"x-opt-enqueued-time", 4),
            names(0, 4),
            "a message has no usable enqueued time",
        ),
    ] {
        let mut stage = Stage::newest(0, 4);
        stage.hub.holds_another(4, own);
        stage.says([answer]);
        let words = stage.now().await;
        assert!(words.starts_with(error), "{words}");
        assert_eq!(stage.hub.still_open(), 0);
    }
}

/// The hub's newest event was there as the reader looked. It lies before the start, so it isn't one that has gone from there.
#[tokio::test(start_paused = true)]
async fn a_hole_behind_the_newest_event_gives_no_item() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    gets(&stage.hub, [6]);
    assert_eq!(stage.now().await, "6 ");
    assert_eq!(stage.hub.questions(), 2);
}

/// The answer is too old for the question, but it names an event that didn't come.
#[tokio::test(start_paused = true)]
async fn an_event_that_an_answer_has_named_was_there() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 5), names(0, 9)]);
    gets(&stage.hub, [7]);
    assert_eq!(stage.waits(2 * SECOND).await, "start-unavailable[-..7] 7 ");
}

#[tokio::test(start_paused = true)]
async fn without_a_useful_second_answer_the_event_does_not_come() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.says([REFUSED]);
    gets(&stage.hub, [7]);
    assert_eq!(
        stage.now().await,
        "the read could not start at the newest event, since the hub did not say whether events are missing before the first one, which has the number 7: \
         the hub refused the right to ask, or the token"
    );
    assert!(!stage.read.holds_messages());
}

fn does_not_rise(error: &LiveReadError) -> bool {
    matches!(
        error,
        LiveReadError::Message(LiveError::Event {
            fault: LiveFault::SequenceNumberNotRising,
            ..
        })
    )
}

/// What the read ends with, at once. It gives nothing before that, and nothing after it.
async fn ends(stage: &mut Stage) -> LiveReadError {
    let before = Instant::now();
    let Some(Err(error)) = stage.read.next().await else {
        panic!("something else has come");
    };
    assert_eq!(before.elapsed(), Duration::ZERO);
    assert!(stage.read.next().await.is_none());
    assert_eq!(stage.hub.still_open(), 0);
    error
}

/// The question of a silence is out.
async fn asks_after_a_silence(oldest: i64) -> Stage {
    let mut stage = Stage::newest(oldest, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage
}

/// The question of a silence had failed before the event 7 came, and the question about that one fails too. A panic of the strategy goes before a lack of memory,
/// whichever came first.
#[tokio::test(start_paused = true)]
async fn a_failed_second_question_does_not_hide_the_failure_before_it() {
    let (first, panic) = a_panic();
    for second in [NoRange::OutOfMemory, NoRange::RightRefused, a_panic().0] {
        let mut stage = asks_after_a_silence(0).await;
        stage.says([Err(first.clone()), Err(second)]);
        stage.hub.answers_questions();
        gets(&stage.hub, [7]);
        let error = ends(&mut stage).await;
        assert!(
            matches!(&error, LiveReadError::StrategyPanicked(this) if *this == panic),
            "{error}"
        );
        assert_eq!(stage.hub.questions(), 3);
    }

    let mut stage = asks_after_a_silence(0).await;
    stage.says([Err(NoRange::OutOfMemory), Err(first)]);
    stage.hub.answers_questions();
    gets(&stage.hub, [7]);
    let error = ends(&mut stage).await;
    assert!(
        matches!(&error, LiveReadError::StrategyPanicked(this) if *this == panic),
        "{error}"
    );

    let mut stage = asks_after_a_silence(0).await;
    stage.says([Err(NoRange::OutOfMemory), Err(NoRange::RightRefused)]);
    stage.hub.answers_questions();
    gets(&stage.hub, [7]);
    let error = ends(&mut stage).await;
    assert!(
        matches!(
            error,
            LiveReadError::NotAsked {
                why: NoRange::OutOfMemory,
                // The program never gets the event 7.
                last_sequence_number: None,
            }
        ),
        "{error}"
    );
    assert_eq!(stage.hub.questions(), 3);
}

/// The event 7 is a good one, and it came before the program can hear of the failure. It waits for its own question, and comes out first. Then the failure
/// comes, once.
#[tokio::test(start_paused = true)]
async fn a_good_first_event_comes_before_the_failure() {
    let mut stage = asks_after_a_silence(0).await;
    let (first, panic) = a_panic();
    stage.says([Err(first)]);
    stage.hub.answers_questions();
    stage.hub.answers_no_question();
    gets(&stage.hub, [7]);
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!((stage.hub.questions(), stage.hub.still_open()), (3, 1));
    stage.hub.answers_questions();
    let Some(Ok(Item::Events(events))) = stage.read.next().await else {
        panic!("something else has come");
    };
    let numbers: Vec<_> = events.events().map(|it| it.sequence_number()).collect();
    assert_eq!(numbers, [7]);
    let error = ends(&mut stage).await;
    assert!(
        matches!(&error, LiveReadError::StrategyPanicked(this) if *this == panic),
        "{error}"
    );
}

/// A first event that ends the read by itself comes beside the failed question. The hub isn't asked what is missing before it, so that isn't settled, and no
/// item says it. Another event under the newest one's number is settled at once, and its item comes before the failure.
#[tokio::test(start_paused = true)]
async fn a_first_event_that_ends_the_read_does_not_hide_the_failure_before_it() {
    for (number, bad, is_a_mismatch) in [
        (4, message_with(4, 77, "secret"), true),
        (4, without(b"x-opt-enqueued-time", 4), false),
        (5, without_an_offset(5), false),
        (7, without_an_offset(7), false),
    ] {
        let (first, panic) = a_panic();
        // The hub had removed the event 4, so the receiver hasn't given it yet.
        let mut stage = asks_after_a_silence(5).await;
        stage.says([Err(first)]);
        stage.hub.answers_questions();
        stage.hub.finds_again(number, bad);
        if is_a_mismatch {
            let item = stage.read.next().await;
            assert!(
                matches!(&item, Some(Ok(Item::Gap(gap))) if gap.reason == GapReason::PositionMismatch),
                "{item:?}"
            );
        }
        let error = ends(&mut stage).await;
        assert!(
            matches!(&error, LiveReadError::StrategyPanicked(this) if *this == panic),
            "{number}: {error}"
        );
        assert_eq!(stage.hub.questions(), 2);
    }
}

/// The hub has given an event whose number doesn't rise. That goes before the lack of memory, and the strategy hears that the hub has answered, and not that the try was
/// abandoned.
#[tokio::test(start_paused = true)]
async fn the_strategy_hears_of_an_answer_if_a_number_does_not_rise() {
    for own in [message(3), without_an_offset(3)] {
        let mut stage = Stage::newest_after(20 * SECOND, 0, 4);
        assert_eq!(stage.now().await, "");
        stage.hub.answers_no_question();
        assert_eq!(stage.waits(21 * SECOND).await, "");
        stage.strategy.heard();
        stage.says([Err(NoRange::OutOfMemory)]);
        stage.hub.answers_questions();
        stage.hub.finds_again(3, own);
        let error = ends(&mut stage).await;
        assert!(does_not_rise(&error), "{error}");
        assert_eq!(stage.strategy.heard(), "Answered");
    }
}

/// The hub shows another history by its answer, or by refusing the place of its newest event from before. The strategy hears that it has answered, and panics.
/// The item comes out, and the panic in place of the error behind it.
#[tokio::test(start_paused = true)]
async fn a_panic_at_an_answer_that_ends_the_read_comes_behind_the_item() {
    let panic = format!("position-mismatch[-..-] {PANIC}");
    let mut stage = Stage::newest_after(20 * SECOND, 0, 4);
    assert_eq!(stage.waits(19 * SECOND).await, "");
    stage.strategy.panics_in(Call::Ended);
    stage.says([range(0, 4)]);
    stage.strategy.heard();
    assert_eq!(stage.waits(SECOND).await, panic);
    assert!(stage.read.next().await.is_none());

    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.waits(SILENCE - SECOND).await, "");
    stage.strategy.panics_in(Call::Ended);
    stage.says([names(0, 2)]);
    let refused = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refused]);
    assert_eq!(stage.waits(SECOND).await, panic);
    assert!(stage.read.next().await.is_none());
    assert_eq!(stage.places(), [4, 4]);
}

/// The strategy hears that the hub has answered, and panics at that. This is the first that it hears of the receiver, since what was passed over is no repair. The
/// panic goes before the error of the event, unless the number doesn't rise. The item for another history comes out before it.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_first_event_goes_before_the_error_of_that_event() {
    let mut another = message_with(4, 77, "secret");
    let offset = another
        .array_windows()
        .position(|name| name == b"x-opt-offset");
    another[offset.unwrap()] = b'y';
    for (number, bad, is_a_mismatch) in [
        (4, message_with(4, 77, "secret"), true),
        (3, message(3), false),
        (3, without_an_offset(3), false),
        (7, without_an_offset(7), false),
        (4, another, true),
    ] {
        let mut stage = Stage::newest(if number == 3 { 0 } else { 5 }, 4);
        assert_eq!(stage.now().await, "");
        stage.strategy.panics_in(Call::Ended);
        stage.hub.finds_again(number, bad);
        if is_a_mismatch {
            let item = stage.read.next().await;
            assert!(
                matches!(&item, Some(Ok(Item::Gap(gap))) if gap.reason == GapReason::PositionMismatch),
                "{item:?}"
            );
        }
        let error = ends(&mut stage).await;
        let is_expected = if number == 3 {
            does_not_rise(&error)
        } else {
            matches!(error, LiveReadError::StrategyPanicked(_))
        };
        assert!(is_expected, "{number}: {error}");
        assert_eq!(stage.hub.questions(), 1);
    }
}

/// A hub that gives it and breaks each time would be tried for ever, if that counted.
#[tokio::test(start_paused = true)]
async fn the_newest_event_does_not_repair_the_connection() {
    let mut stage = Stage::newest(0, 4);
    for _ in 0..3 {
        assert_eq!(stage.now().await, "");
        stage.breaks();
    }
    assert_eq!(stage.now().await, "");
    assert_eq!(stage.places(), [4; 4]);
    let heard = stage.strategy.heard();
    assert!(
        heard.contains("?3") && !heard.contains("Answered"),
        "{heard}"
    );
}

/// The unreadable one was the first event, and has its item. So the hub is opened there, and no longer at the start.
#[tokio::test(start_paused = true)]
async fn behind_unreadable_first_events_the_hub_is_opened_at_the_last_of_them() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.gets(5, unreadable(5));
    stage.hub.gets(6, unreadable(6));
    assert_eq!(
        stage.now().await,
        "event-unreadable[-..-] event-unreadable[-..-] "
    );
    stage.breaks();
    gets(&stage.hub, [7]);
    assert_eq!(stage.now().await, "7 ");
    assert_eq!(stage.places(), [4, 6]);
}

#[tokio::test(start_paused = true)]
async fn on_a_partition_without_events_the_start_is_its_beginning() {
    let mut stage = Stage::newest(0, -1);
    assert_eq!(stage.waits(2 * SILENCE + SECOND).await, "");
    assert_eq!((stage.places(), stage.hub.questions()), (vec![-1], 3));
    stage.breaks();
    gets(&stage.hub, [0, 1]);
    assert_eq!(stage.now().await, "0 1 ");
    assert_eq!(stage.places(), [-1, -1]);
}

// A silence.

/// The hub has named 5, and the new receiver brings the event 4 again and nothing behind it. A hub that still holds 4 has removed nothing behind it by age. So
/// the look is over, and the next silence begins anew. If the next event is a later one, 5 has gone all the same.
#[tokio::test(start_paused = true)]
async fn a_new_receiver_that_brings_only_the_newest_event_gives_no_item() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 5)]);
    assert_eq!(stage.waits(2 * SILENCE - SECOND).await, "");
    assert_eq!((stage.places(), stage.hub.questions()), (vec![4, 4], 2));
    // The next silence. The hub names 4 again.
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!((stage.places(), stage.hub.questions()), (vec![4, 4], 3));
    gets(&stage.hub, [6]);
    assert_eq!(stage.now().await, "start-unavailable[-..6] 6 ");
}

#[tokio::test(start_paused = true)]
async fn another_time_under_the_newest_number_ends_the_read_after_a_silence() {
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.says([range(0, 4)]);
    let words = stage.waits(SILENCE).await;
    assert!(words.starts_with(OTHER_EVENT), "{words}");
    assert_eq!(stage.hub.openings(), 1);
}

// The hub names less than when the reader looked. So it is opened at that event, which is the place of the start anyway.

/// The receiver that shows it stays open, and what it has brought behind the newest event counts.
#[tokio::test(start_paused = true)]
async fn a_look_that_ends_well_goes_on_with_the_same_receiver() {
    for less in [names(0, 2), NEVER] {
        for (still_there, comes, came) in [
            (true, 5, "5 "),
            (true, 7, "7 "),
            (false, 5, "5 "),
            // The oldest number that the hub names is 7 by then.
            (false, 7, "start-unavailable[-..7] 7 "),
        ] {
            let mut stage = Stage::newest(0, 4);
            assert_eq!(stage.now().await, "");
            stage.hub.falls_silent();
            if !still_there {
                stage.hub.removes_up_to(4);
            }
            gets(&stage.hub, [comes]);
            stage.says([less.clone()]);
            assert_eq!(
                stage.waits(SILENCE).await,
                came,
                "{still_there} {comes} {less:?}"
            );
            assert_eq!(stage.places(), [4, 4]);
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_has_begun_again_is_noticed() {
    // It hasn't come to the event 4.
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.begins_anew();
    gets(&stage.hub, [0, 1]);
    let expected = format!(
        "position-mismatch[-..-] the hub has another history than before: its newest event was the one with the sequence number 4, enqueued at {}, and now \
         it is the one with the number 1, enqueued at {}",
        position(4).enqueued_time,
        position(1).enqueued_time
    );
    assert_eq!(stage.waits(SILENCE).await, expected);

    // It has come to that number by the time of the look.
    let mut stage = Stage::newest(0, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.begins_anew();
    stage.hub.gets(4, message_with(4, 77, "secret"));
    stage.says([names(0, 2)]);
    let words = stage.waits(SILENCE).await;
    assert!(words.starts_with(OTHER_EVENT), "{words}");

    // It gives an event from before that one. No sound hub does so.
    let mut stage = Stage::newest(5, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 1)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    stage.hub.finds_again(3, message(3));
    assert_eq!(stage.now().await, earlier_than(4, position(3)));
}

/// Outside a look, the newest event is passed over without a usable offset. Here it has to show that the hub is the same, and can't.
#[tokio::test(start_paused = true)]
async fn in_a_look_the_newest_event_has_to_be_usable() {
    let mut stage = Stage::newest(5, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.finds_again(4, without_an_offset(4));
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE).await, NO_OFFSET);
    assert_eq!((stage.places(), stage.hub.questions()), (vec![4, 4], 2));

    // A higher number is a later event, whatever can't be used in it. So the start is settled as for any first event.
    let mut stage = Stage::newest(5, 4);
    assert_eq!(stage.now().await, "");
    stage.hub.falls_silent();
    stage.hub.gets(6, without_an_offset(6));
    stage.says([names(0, 2)]);
    let expected = format!("start-unavailable[-..6] {NO_OFFSET}");
    assert_eq!(stage.waits(SILENCE).await, expected);
    assert_eq!((stage.places(), stage.hub.questions()), (vec![4, 4], 3));
}

/// Nothing comes in the look. That is a failed try, and the next receiver looks there too: it has no longer than the answer time either.
#[tokio::test(start_paused = true)]
async fn a_look_in_which_nothing_comes_is_a_failed_try() {
    let mut stage = Stage::newest(5, 4);
    assert_eq!(stage.now().await, "");
    stage.says([names(0, 2)]);
    assert_eq!(stage.waits(SILENCE + SECOND).await, "");
    assert_eq!(stage.places(), [4, 4]);
    stage.strategy.heard();
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert_eq!(stage.places(), [4, 4, 4]);
    let heard = stage.strategy.heard();
    assert!(heard.contains("NoAnswer"), "{heard}");
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert_eq!(stage.places(), [4, 4, 4, 4]);
    assert_eq!(stage.hub.questions(), 2);
}
