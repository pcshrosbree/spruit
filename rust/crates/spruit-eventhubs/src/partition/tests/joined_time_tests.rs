//! A read of the files and the hub that starts at a time, up to its first event (decision 0165), and what it remembers from there (decision 0191, point 2). The
//! shared cases show the rest, and what a start at a number has in common with it stands in `joined_number_tests.rs`.
//!
//! An event has the time that belongs to its number, unless a test gives it another one. So a read "at 5" begins with event 5, if anybody has it.

use std::time::Duration;

use serde_json::{Value, json};
use tokio::time::timeout;

use super::joined_number_tests::{
    ANSWER_TIME, SECOND, Stage, TIMES, event, without_a_time, written,
};
use super::made_files::FileMaker;
use crate::Timestamp;
use crate::live::hub::{EndingKind, Place};
use crate::live::hub_question::NoRange;
use crate::live::live_read::LiveReadError;
use crate::live::number_start::{SoughtStart, Wanted};
use crate::live::reader::has_memory_for_copies;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of, without_an_offset};
use crate::live::tests::stand_in::questions::{Answer, range_at};
use crate::live::tests::strategies::Call;
use crate::live::time_start::first_millisecond;
use crate::partition::joined_read::{JoinedItem, JoinedRead, JoinedReadError};
use crate::partition::{Gap, GapReason};
use crate::question::PartitionRange;

const TEN_SECONDS: i64 = 10_000;
const NEVER: Answer = Ok(PartitionRange::NeverHadAnEvent);

/// A read at the time of this event, of files with one block each. The hub has had the events up to `newest`, and still holds those from `oldest` on.
fn at(number: i64, files: &[&[i64]], hub: [i64; 2]) -> Stage {
    let sound = |number: &i64| (*number, time_of(*number));
    let files: Vec<Vec<_>> = files
        .iter()
        .map(|numbers| numbers.iter().map(sound).collect())
        .collect();
    with(number, &files, hub)
}

/// The same with the number and the time of each event in the files.
fn with(number: i64, files: &[Vec<(i64, i64)>], hub: [i64; 2]) -> Stage {
    let files = files.iter().map(|events| {
        let events = events
            .iter()
            .map(|(number, time)| event(*number, Some(*time)));
        json!([events.collect::<Vec<_>>()])
    });
    of_blocks(number, files, hub)
}

fn of_blocks(number: i64, files: impl IntoIterator<Item = Value>, hub: [i64; 2]) -> Stage {
    let files = (files.into_iter()).map(|blocks| json!({ "blocks": blocks, "fault": null }));
    let milliseconds = u64::try_from(time_of(number)).unwrap();
    let start = std::time::UNIX_EPOCH + Duration::from_millis(milliseconds);
    Stage::reads(files, hub, |later, hub, access| {
        let time = first_millisecond(start).unwrap();
        assert_eq!(time, Timestamp::new(time_of(number)));
        JoinedRead::at_a_time(later, time, hub, 10, TIMES, access)
    })
}

fn asked(stage: &Stage) -> (u64, usize) {
    (stage.hub.openings(), stage.hub.questions())
}

/// The hub's newest event is one of the tests' own.
fn names(oldest: i64, newest: i64) -> Answer {
    range_at(oldest, newest, time_of(newest))
}

/// Where the hub is opened for the time of this event. It can leave out one of exactly the time that it is asked for.
fn just_before(number: i64) -> Place {
    Place::BehindTime(Timestamp::new(time_of(number) - 1))
}

// Which of the two has the first event.

/// So it is at each start that looks in both (decision 0182, point 1). The hub holds the event whole, and earlier ones.
#[tokio::test(start_paused = true)]
async fn a_damaged_first_event_of_the_files_ends_the_read_without_the_hub() {
    for (damaged, fault) in [
        (json!([5, null, "5"]), "enqueued-time-unusable"),
        (json!([5, time_of(5), null]), "offset-unusable"),
    ] {
        let blocks = json!([[damaged, event(6, Some(time_of(6)))]]);
        let file = || [json!({ "blocks": blocks, "fault": null })];
        let hub = [0, 6];
        let earliest = Stage::reads(file(), hub, |later, hub, access| {
            JoinedRead::new(later, hub, 10, TIMES, access)
        });
        let at_a_number = Stage::reads(file(), hub, |later, hub, access| {
            let start = SoughtStart::at(Some(3)).unwrap();
            JoinedRead::at_a_number(later, start, hub, 10, TIMES, access)
        });
        let at_a_time = of_blocks(3, [blocks.clone()], hub);
        for mut stage in [earliest, at_a_number, at_a_time] {
            assert_eq!(stage.now().await, "files", "{damaged}");
            let Some(JoinedReadError::Files(error)) = &stage.error else {
                panic!("it is an error of the files");
            };
            assert_eq!(super::written_error(error), fault);
            assert_eq!(asked(&stage), (0, 0), "{damaged}");
        }
    }
}

/// The strategy panics as it hears of the hub's first event. Both first events are known by then. The hub had 4 as it was asked, and can have removed it since.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_hubs_first_event_does_not_hide_another_history() {
    for (number, time, expected) in [
        (4, time_of(4), "panic"),
        (4, time_of(5) + TEN_SECONDS, "panic"),
        (
            4,
            time_of(5) + TEN_SECONDS + 1,
            "position-mismatch[-..-] panic",
        ),
        (5, time_of(5), "panic"),
        (5, time_of(5) + 1, "position-mismatch[-..-] panic"),
    ] {
        let mut stage = at(3, &[&[1], &[5, 6]], [number, 6]);
        stage
            .hub
            .holds_another(number, message_with(number, time, "secret"));
        stage.hub.is_told_to_say([names(0, 6)]);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, expected, "{number}, {time}");
        assert_eq!(asked(&stage), (1, 1));
    }
}

/// The hub had 3, which is of the time, and then a 4 from before it, since its clock went back. So the read begins behind 4, and 3 is missing. Nobody has to be asked for that. If the
/// hub's 5 is of another history than the files' 6, no other item comes. Nor does one if the hub gives another 4 than it has named. The files can have that 5 too.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_hubs_first_event_comes_behind_the_hubs_own_item_if_that_is_settled() {
    let much_later = time_of(6) + TEN_SECONDS + 1;
    let begins_with_six: &[i64] = &[6, 7];
    let lost = "start-unavailable[-..5] ";
    let mismatch = "position-mismatch[-..-] panic";
    for (panics, files, number, time, expected) in [
        (
            false,
            begins_with_six,
            5,
            time_of(5),
            format!("{lost}5l 6l 7l "),
        ),
        (true, begins_with_six, 5, time_of(5), format!("{lost}panic")),
        (true, begins_with_six, 5, much_later, mismatch.to_owned()),
        (true, begins_with_six, 4, time_of(4), mismatch.to_owned()),
        (true, &[5, 6, 7], 5, time_of(5), format!("{lost}panic")),
    ] {
        let mut stage = at(3, &[&[1], files], [number, 7]);
        stage
            .hub
            .holds_another(number, message_with(number, time, "secret"));
        let from_before = range_at(0, 4, time_of(2));
        stage
            .hub
            .is_told_to_say([names(0, 3), from_before, names(0, 7)]);
        if panics {
            stage.strategy.panics_in(Call::Ended);
        }
        assert_eq!(
            stage.waits(SECOND * 9).await,
            expected,
            "{panics}, {number}, {time}"
        );
    }
}

/// The files begin with 7, and an earlier answer of the hub had named 6. The hub's first event is 8, so 6 has gone, and no other question is needed for that (decision 0200, point 5).
/// A new read may not learn of it. Nobody can say that 8 is of the time if its own time can't be used. Without that answer, the hub would have to be asked once more, so the panic comes alone.
#[tokio::test(start_paused = true)]
async fn a_loss_that_an_earlier_answer_shows_comes_before_a_panic() {
    let begins = |first, event, answers: Vec<Answer>| {
        let stage = at(5, &[&[7, 8, 9]], [first, 9]);
        stage.hub.holds_another(first, event);
        stage.hub.is_told_to_say(answers);
        stage
    };
    let lost = "start-unavailable[-..7] panic";
    for (event, expected) in [
        (message(8), lost),
        (without_an_offset(8), lost),
        (without_a_time(8), "panic"),
    ] {
        for (is_shown, expected) in [(true, expected), (false, "panic")] {
            let answers = is_shown.then(|| names(4, 6)).into_iter();
            let answers = answers.chain([names(4, 9)]).collect();
            let mut stage = begins(8, event.clone(), answers);
            stage.strategy.panics_in(Call::Ended);
            assert_eq!(stage.waits(SECOND * 9).await, expected, "{is_shown}");
        }
    }

    // The last question fails. The hub's first event can be another 7 than that of the files. Behind the item for that comes the error of that name, but for a panic.
    let another = || message_with(7, time_of(7) + 1, "secret");
    for (first, event, is_shown, expected) in [
        (8, message(8), true, lost),
        (8, message(8), false, "panic"),
        (7, another(), false, "position-mismatch[-..-] panic"),
        (
            7,
            another(),
            true,
            "start-unavailable[-..-] position-mismatch[-..-] panic",
        ),
    ] {
        let refused = expected.replace(
            "panic",
            if first == 7 {
                "two-events"
            } else {
                "not-started"
            },
        );
        for (failure, expected) in [
            (Err(a_panic().0), expected),
            (Err(NoRange::RightRefused), &*refused),
            // It is too old, each time.
            (names(4, 6), &refused),
        ] {
            let is_too_old = failure.is_ok();
            if is_too_old && !is_shown {
                continue;
            }
            let answers = is_shown.then(|| names(4, 6)).into_iter();
            let answers = answers.chain([names(4, 9)]);
            let answers = answers.chain(std::iter::repeat_n(failure, 30)).collect();
            let mut stage = begins(first, event.clone(), answers);
            assert_eq!(
                stage.waits(ANSWER_TIME * 2).await,
                expected,
                "{first}, {is_shown}, {is_too_old}"
            );
        }
    }
}

/// The hub's 6 is from before the time and is passed over, so the place of the start is 7 by then. The item names that, and not the place from before the hub was opened.
#[tokio::test(start_paused = true)]
async fn the_item_before_a_panic_names_the_place_that_the_hub_has_shown() {
    for panics in [false, true] {
        let mut stage = at(5, &[&[7, 8, 9]], [6, 9]);
        stage
            .hub
            .holds_another(6, message_with(6, time_of(4), "secret"));
        stage.hub.begins_early(1);
        stage.hub.is_told_to_say([names(0, 5), names(0, 9)]);
        if panics {
            stage.strategy.panics_in(Call::Ended);
        }
        let item = timeout(SECOND * 9, stage.read.next()).await.unwrap();
        let Some(Ok(JoinedItem::Gap(gap))) = item else {
            panic!("5 has gone: {item:?}");
        };
        assert_eq!(
            gap.reason,
            GapReason::StartUnavailable { requested: 7 },
            "{panics}"
        );
        assert_eq!(gap.next_found.unwrap().sequence_number, 7);
        assert_eq!(
            stage.now().await,
            if panics {
                "panic"
            } else {
                "7f 8f 9f live-at-9 "
            }
        );
    }
}

/// The hub gives another 7 than the files have, from before the time. So it is no event of this read, and shows no other history. First there is no memory for it. Then it is passed
/// over, and the strategy panics as the link ends.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_time_shows_nothing_as_the_read_ends() {
    for is_passed_over in [false, true] {
        let mut stage = at(5, &[&[7, 8, 9]], [10, 9]);
        stage.hub.is_told_to_say([names(0, 9)]);
        assert_eq!(stage.now().await, "");
        if !is_passed_over {
            has_memory_for_copies(0);
        }
        stage
            .hub
            .finds_again(7, message_with(7, time_of(4), "secret"));
        let words = stage.now().await;
        has_memory_for_copies(usize::MAX);
        if is_passed_over {
            assert_eq!(words, "");
            stage.strategy.panics_in(Call::Ended);
            stage.hub.ends(EndingKind::TakenOver, None);
            assert_eq!(stage.now().await, "panic");
        } else {
            assert_eq!(words, "hubs-event");
        }
    }
}

/// The hub's own item would be settled as above, but the time of its 5 can't be used. So nobody can say on which side of the start it lies, and no item comes, with the panic or without it.
#[tokio::test(start_paused = true)]
async fn beside_an_event_without_a_time_nothing_is_called_missing() {
    for files in [&[5, 6, 7][..], &[6, 7]] {
        for (panics, expected) in [(false, "hubs-event"), (true, "panic")] {
            let mut stage = at(3, &[&[1], files], [5, 7]);
            stage.hub.holds_another(5, without_a_time(5));
            let from_before = range_at(0, 4, time_of(2));
            stage
                .hub
                .is_told_to_say([names(0, 3), from_before, names(0, 7)]);
            if panics {
                stage.strategy.panics_in(Call::Ended);
            }
            assert_eq!(stage.waits(SECOND * 9).await, expected, "{files:?}");
        }
    }
}

/// The files hold the event right before their first one. Then the hub can't have anything in front of that.
#[tokio::test(start_paused = true)]
async fn files_that_go_over_the_time_without_a_hole_need_nothing_from_the_hub() {
    for files in [&[&[4, 5, 6][..]][..], &[&[4], &[], &[5, 6]]] {
        let mut stage = at(5, files, [0, 6]);
        stage.hub.answers_no_question();
        stage.hub.answers_no_opening();
        assert_eq!(stage.now().await, "5f 6f ");
        // That one is the switch.
        assert_eq!(asked(&stage), (1, 0));
    }
    let mut stage = at(5, &[&[3], &[5, 6]], [0, 6]);
    stage.hub.answers_no_question();
    assert_eq!(stage.now().await, "");
    assert_eq!(asked(&stage), (0, 1));
}

/// Only the event right in front of the first one counts for that. If the numbers go back before it, the 6 is from another history, and the hub can hold another one.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_a_step_back_is_not_the_one_right_before_the_time() {
    for (before, opened_and_asked) in [([4, 6], (1, 0)), ([6, 4], (2, 2))] {
        let mut stage = at(7, &[&before[..1], &before[1..], &[7, 8]], [0, 8]);
        assert_eq!(stage.now().await, "7f 8f live-at-8 ", "{before:?}");
        assert_eq!(asked(&stage), opened_and_asked, "{before:?}");
    }
}

/// The first event is itself a step back, behind a file and a block without an event. The hub had held 5 and 6 in front of it, and has removed them since.
#[tokio::test(start_paused = true)]
async fn what_the_hub_loses_in_front_of_a_step_back_is_told() {
    let sound = |number| event(number, Some(time_of(number)));
    let files = [
        json!([[sound(3)], [], [event(10, Some(time_of(7) - 1))]]),
        json!([]),
        json!([[], [sound(7), sound(8)]]),
        json!([[sound(9)]]),
    ];
    let mut stage = of_blocks(7, files, [0, 9]);
    stage.hub.removes_up_to(6);
    stage.hub.is_told_to_say([names(5, 9)]);
    let words = comes(&mut stage).await;
    assert_eq!(words, "from 0 on: 7f 8f 9f live-at-9 ");
}

/// The last event in front of the time has an offset that can't be used. Its number and its time still say where the read begins. The hub has removed 5.
#[tokio::test(start_paused = true)]
async fn an_event_in_front_of_the_time_counts_without_its_offset() {
    let mut stage = of_blocks(5, [json!([[[4, time_of(4), ""]]])], [0, 6]);
    stage.hub.removes_up_to(5);
    assert_eq!(comes(&mut stage).await, "from 5 on: 6l ");
}

/// Every set of the numbers 1 to 5 in the files, with every start, beside every hub that has come as far as they have. What comes first is worked out here from what
/// the two hold, by the sentences of the specification alone. All answers are of one moment, and no clock goes back.
#[tokio::test(start_paused = true)]
async fn the_first_event_is_the_least_from_the_time_on_that_either_source_holds() {
    let mut count = 0;
    for set in 0_u8..32 {
        let files: Vec<i64> = (1..=5)
            .filter(|number| set & (1 << (number - 1)) != 0)
            .collect();
        let last = files.last().copied().unwrap_or(0);
        for (newest, number) in (last..=6).flat_map(|newest| (0..=7).map(move |it| (newest, it))) {
            for oldest in 0..=newest + 1 {
                let mut stage = at(number, &[&files], [oldest, newest]);
                // Each read has a turn of the runtime to itself.
                tokio::task::yield_now().await;
                let words = stage.now().await;
                let in_files = files.iter().copied().find(|it| *it >= number);
                let in_hub = Some(number.max(oldest)).filter(|it| *it <= newest);
                let (first, origin) = match (in_files, in_hub) {
                    (Some(file), Some(hub)) if hub < file => (hub, 'l'),
                    (Some(file), _) => (file, 'f'),
                    (None, Some(hub)) => (hub, 'l'),
                    (None, None) => {
                        assert_eq!(words, "", "{files:?}, {oldest} to {newest}, at {number}");
                        continue;
                    }
                };
                // The hub has removed what it had in front of its first event. The reader knows that only if it has met an event from before the time, and something
                // fits between the two.
                let before = files.iter().rfind(|file| **file < number);
                let has_gone = origin == 'l'
                    && oldest >= first
                    && before.is_some_and(|before| before + 1 < first);
                let item = if has_gone {
                    format!("start-unavailable[-..{first}] ")
                } else {
                    String::new()
                };
                let expected = format!("{item}{first}{origin} ");
                assert!(
                    words.starts_with(&expected),
                    "{files:?}, {oldest} to {newest}, at {number}: {words}, and not {expected}"
                );
                count += 1;
            }
        }
    }
    // So that they cannot get lost.
    assert!(count > 3_000, "{count}");
}

/// The hub's newest event is from before the time. That is where a read of the hub alone would begin. But here the hub can have one in front of the files' first event.
#[tokio::test(start_paused = true)]
async fn beside_files_with_a_first_event_the_hub_is_opened_at_the_time() {
    let mut stage = at(4, &[&[6]], [0, 6]);
    (stage.hub).gets(7, message_with(7, time_of(4) - 1, "7"));
    assert_eq!(stage.now().await, "4l 5l 6l 7l ");
    assert_eq!(stage.hub.places(), [just_before(4)]);
}

#[tokio::test(start_paused = true)]
async fn files_without_an_event_leave_the_start_to_the_hub() {
    for files in [&[][..], &[&[][..]]] {
        let mut stage = at(3, files, [4, 6]);
        assert_eq!(stage.now().await, "4l 5l 6l ");
        assert_eq!(asked(&stage), (1, 1));
    }
}

#[tokio::test(start_paused = true)]
async fn an_event_of_the_files_without_a_usable_time_ends_the_read_and_asks_nothing() {
    for number in [4, 5] {
        let blocks = json!([[event(number, None), event(6, Some(time_of(6)))]]);
        let mut stage = of_blocks(5, [blocks], [0, 6]);
        assert_eq!(stage.now().await, "files");
        assert_eq!(asked(&stage), (0, 0));
    }
}

// How far the hub has come.

/// An answer that doesn't reach the files is none. The last event in hand is 6, and without one at the time it is the last one of the files.
#[tokio::test(start_paused = true)]
async fn the_hub_has_to_have_come_as_far_as_the_files() {
    for (number, expected) in [(3, "3l 4l 5l 6l "), (7, "")] {
        for too_old in [names(0, 5), NEVER] {
            let mut stage = at(number, &[&[1], &[5, 6]], [0, 6]);
            stage.hub.is_told_to_say([too_old]);
            assert_eq!(stage.waits(SECOND / 2).await, "");
            assert_eq!(asked(&stage), (0, 1));
            assert_eq!(stage.waits(SECOND).await, expected);
            assert_eq!(stage.hub.openings(), 1);
        }
        let mut stage = at(number, &[&[1], &[5, 6]], [0, 6]);
        let too_old = std::iter::repeat_n(names(0, 5), 20);
        stage.hub.is_told_to_say(too_old);
        let words = stage.waits(ANSWER_TIME + SECOND).await;
        assert_eq!(words, "position-mismatch[-..-] hub-behind");
        assert_eq!(stage.hub.openings(), 0);

        let mut stage = at(number, &[&[1], &[5, 6]], [0, 6]);
        stage.hub.is_told_to_say([range_at(0, 6, 77)]);
        let words = stage.now().await;
        assert_eq!(words, "position-mismatch[-..-] two-events");
    }
}

/// Without a first event in the files, the hub is opened at its newest event, and that is the one of the answer that has reached the files.
#[tokio::test(start_paused = true)]
async fn a_start_behind_the_files_goes_on_from_the_answer_that_has_reached_them() {
    for (too_old, questions) in [(vec![], 1), (vec![names(0, 5)], 2)] {
        // The place is 8, behind the event 7 of the hub, and 9 lies behind that. So the hub is asked once more. As long as it still holds something in front of 9, nothing shows a loss.
        for (has_removed, expected) in [(false, "9l "), (true, "from 8 on: 9l ")] {
            let mut stage = at(9, &[&[5, 6]], [0, 7]);
            stage.hub.is_told_to_say(too_old.clone());
            assert_eq!(stage.waits(SECOND).await, "");
            assert_eq!(asked(&stage), (1, questions));
            assert_eq!(stage.hub.places(), [Place::AtNumber(7)]);
            stage.hub.gets(9, message(9));
            if has_removed {
                stage.hub.removes_up_to(8);
            }
            assert_eq!(comes(&mut stage).await, expected);
            assert_eq!(asked(&stage), (1, questions + 1));
        }
    }
}

/// The error names the time as what was asked for.
#[tokio::test(start_paused = true)]
async fn a_hub_that_cannot_be_asked_ends_the_read_without_an_event() {
    let mut stage = at(3, &[&[5, 6]], [0, 6]);
    let refused = Err(NoRange::RightRefused);
    stage.hub.is_told_to_say([refused]);
    assert_eq!(stage.now().await, "not-started");
    let Some(JoinedReadError::Hub(LiveReadError::NotStarted { requested, .. })) = &stage.error
    else {
        panic!("it is that error");
    };
    assert_eq!(*requested, Wanted::Time(Timestamp::new(time_of(3))));
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_gives_nothing_ends_the_read() {
    for opens in [false, true] {
        let mut stage = at(3, &[&[5, 6]], [0, 6]);
        if opens {
            stage.hub.brings(Some(2));
        } else {
            stage.hub.answers_no_opening();
        }
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        assert_eq!(stage.waits(SECOND).await, "no-answer");
        assert_eq!(asked(&stage), (1, 1));
    }
}

// What is missing in front of the files' first event.

/// The hub's oldest number is that of the files' first event, 5, or a greater one, so nobody opens it. An item comes only if an older answer shows that the hub still
/// had something in front of 5 that belongs to the read.
#[tokio::test(start_paused = true)]
async fn an_old_answer_can_show_that_something_has_gone_since() {
    for (old, is_due, without_an_earlier_one) in [
        // Of these, 2 is the newest one from before the time.
        (names(0, 2), true, true),
        (names(0, 3), true, true),
        (names(5, 5), false, false),
        (names(0, 5), true, true),
        (names(4, 5), true, true),
    ] {
        for (files, is_due) in [
            (&[&[1][..], &[5, 6]][..], is_due),
            (&[&[5, 6]], without_an_earlier_one),
        ] {
            for oldest in [5, 6] {
                let mut stage = at(3, files, [oldest, 6]);
                stage.hub.is_told_to_say([old.clone()]);
                let item = if is_due {
                    "start-unavailable[-..5] "
                } else {
                    ""
                };
                let words = stage.waits(SECOND).await;
                let expected = format!("{item}5f 6f live-at-6 ");
                assert_eq!(words, expected, "{old:?}, {files:?}, {oldest}");
                // Only the switch has opened it.
                assert_eq!(stage.hub.places(), [Place::AtNumber(6)]);
            }
        }
    }
    // The newest event from before the time is 4, so nothing fits in front of 5.
    let mut stage = at(5, &[&[5, 6]], [5, 6]);
    stage.hub.is_told_to_say([names(0, 4)]);
    assert_eq!(stage.waits(SECOND).await, "5f 6f live-at-6 ");
}

/// The hub was opened in front of the files' first event, 5, and has begun with that or a later one. So it says what it has removed since.
#[tokio::test(start_paused = true)]
async fn a_hub_that_has_begun_no_earlier_than_the_files_is_asked_again() {
    for files in [&[&[1][..], &[5, 6]][..], &[&[5, 6]]] {
        for first_of_the_hub in [5, 6] {
            for (then, item) in [(4, ""), (5, "start-unavailable[-..5] ")] {
                let mut stage = at(3, files, [0, 6]);
                for lost in 3..first_of_the_hub {
                    stage.hub.loses(lost);
                }
                // Between the two, one that doesn't reach the newest event that was named.
                let answers = [names(0, 6), names(0, 5), names(then, 6)];
                stage.hub.is_told_to_say(answers);
                let words = stage.waits(SECOND).await;
                assert_eq!(words, format!("{item}5f 6f live-at-6 "));
                assert_eq!(stage.hub.places()[0], just_before(3));
                assert_eq!(asked(&stage), (2, 3));
            }
        }
    }
}

/// Its first event, 7, is much later than the files' one. That shows no other history, so the loss is still said.
#[tokio::test(start_paused = true)]
async fn the_hub_is_asked_again_also_if_its_first_event_is_much_later() {
    for (oldest, item) in [(4, ""), (5, "start-unavailable[-..5] ")] {
        let mut stage = at(3, &[&[5, 6]], [0, 8]);
        for lost in 3..7 {
            stage.hub.loses(lost);
        }
        let much_later = message_with(7, time_of(5) + TEN_SECONDS + 1, "7");
        stage.hub.holds_another(7, much_later);
        stage.hub.is_told_to_say([names(0, 8), names(oldest, 8)]);
        let words = stage.waits(SECOND).await;
        assert!(words.starts_with(&format!("{item}5f 6f ")), "{words}");
    }
}

/// An event from before the time can have the number right before the files' first one. The hub has named it. So nothing can be missing, and nobody asks.
#[tokio::test(start_paused = true)]
async fn a_question_that_is_not_needed_is_not_asked() {
    for first_of_the_hub in [5, 6] {
        let mut stage = at(5, &[&[5, 7]], [0, 7]);
        for lost in 5..first_of_the_hub {
            stage.hub.loses(lost);
        }
        // The first answer doesn't reach the files.
        stage.hub.is_told_to_say([names(0, 4), names(0, 7)]);
        let words = stage.waits(SECOND).await;
        let item = if first_of_the_hub == 5 {
            ""
        } else {
            "known-event-missing[5..7] "
        };
        assert_eq!(words, format!("5f {item}7f live-at-7 "));
        assert_eq!(asked(&stage), (2, 2));
    }
}

/// The hub has named 6, from just before the time, so nothing fits between that and the files' first event, 7. Nobody asks what has gone. But an answer had named 5, which is
/// of the read, and the hub no longer gives it.
#[tokio::test(start_paused = true)]
async fn a_named_event_is_missing_also_if_nobody_asks() {
    let old = time_of(5) - 1;
    for (first, item) in [(Some(names(0, 5)), "start-unavailable[-..7] "), (None, "")] {
        let mut stage = at(5, &[&[7, 8]], [0, 8]);
        stage.hub.loses(5);
        stage.hub.holds_another(6, message_with(6, old, "6"));
        let answers = first.into_iter().chain([range_at(0, 6, old)]);
        let questions = answers.clone().count() + 1;
        stage.hub.is_told_to_say(answers);
        let words = stage.waits(SECOND * 2).await;
        assert_eq!(words, format!("{item}7f 8f live-at-8 "));
        assert_eq!(asked(&stage), (2, questions));
    }
}

/// The hub's clock went back: its newest event, 9, is from before the time, and lies behind the files' first one. It says nothing of 5 and 6, which the hub
/// removes meanwhile.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_the_time_behind_the_files_first_one_hides_no_loss() {
    let old = time_of(5) - 1;
    for (then, item) in [(7, "start-unavailable[-..7] "), (5, "")] {
        let mut stage = at(5, &[&[7, 8]], [7, 8]);
        stage.hub.gets(9, message_with(9, old, "9"));
        let answers = [range_at(5, 9, old), range_at(then, 9, old)];
        stage.hub.is_told_to_say(answers);
        let words = stage.now().await;
        assert_eq!(words, format!("{item}7f 8f live-at-8 9l "));
    }
}

/// The hub has named an event at the time or later in front of the files' first one. That one was there, whatever the oldest number is.
#[tokio::test(start_paused = true)]
async fn an_event_that_was_named_in_front_of_the_files_is_missing() {
    for (newest, item) in [(4, "start-unavailable[-..5] "), (2, "")] {
        let mut stage = at(3, &[&[5, 6]], [0, 6]);
        for lost in [3, 4] {
            stage.hub.loses(lost);
        }
        stage.hub.is_told_to_say([names(0, newest)]);
        let words = stage.waits(SECOND).await;
        assert_eq!(words, format!("{item}5f 6f live-at-6 "));
    }
}

// An event of the hub that isn't sound, and one that doesn't fit.

/// The hub's first event has the number of the files' first one and another time. The item for what has gone comes first.
#[tokio::test(start_paused = true)]
async fn another_event_under_the_number_of_the_files_first_one_ends_the_read() {
    for files in [&[&[1][..], &[5, 6]][..], &[&[5, 6]]] {
        for (oldest, item) in [(4, ""), (5, "start-unavailable[-..-] ")] {
            let mut stage = at(3, files, [0, 6]);
            stage.hub.loses(3);
            stage.hub.loses(4);
            let other = message_with(5, time_of(5) + 1, "secret");
            stage.hub.holds_another(5, other);
            stage.hub.is_told_to_say([names(0, 6), names(oldest, 6)]);
            let words = stage.now().await;
            assert_eq!(words, format!("{item}position-mismatch[-..-] two-events"));
            let Some(JoinedReadError::TwoEvents { files, hub }) = &stage.error else {
                panic!("it is that error");
            };
            let times = [files, hub].map(|event| event.position.enqueued_time.unix_milliseconds());
            assert_eq!(times, [time_of(5), time_of(5) + 1]);
        }
    }
}

/// The offset of the hub's first event can't be used. That alone ends the read only if this event is the first one of the two.
#[tokio::test(start_paused = true)]
async fn an_offset_that_cannot_be_used_matters_only_in_front_of_the_files() {
    for (number, expected) in [
        (4, "hubs-event"),
        (5, "5f 7f live-at-7 "),
        (6, "5f known-event-missing[5..7] 7f live-at-7 "),
    ] {
        // Only the answer that names 4 shows that nothing fits between it and the files' event. Without it, the hub is asked again.
        for (start, old) in [(4, None), (4, Some(names(0, 3))), (5, Some(names(0, 4)))] {
            if number < start {
                continue;
            }
            let mut stage = at(start, &[&[5, 7]], [0, 7]);
            for lost in start..number {
                stage.hub.loses(lost);
            }
            stage.hub.holds_another(number, without_an_offset(number));
            stage.hub.is_told_to_say(old.clone());
            let words = stage.waits(SECOND).await;
            assert_eq!(words, expected, "{number}, at {start}, {old:?}");
        }
    }
}

/// Nobody can say on which side of the time it lies.
#[tokio::test(start_paused = true)]
async fn a_time_that_cannot_be_used_ends_the_read() {
    let mut stage = at(3, &[&[5, 6]], [0, 6]);
    stage.hub.holds_another(3, without_a_time(3));
    assert_eq!(stage.waits(SECOND).await, "hubs-event");
}

/// The hub's first event is in front of an event that the files hold from before the time, and so much later that it is from another history. Or the hub had removed
/// it, by what it had said to the read's own question.
#[tokio::test(start_paused = true)]
async fn a_hub_with_another_history_ends_the_read() {
    let before = |step: i64| vec![(6, time_of(5) - step), (8, time_of(8))];
    for (step, expected) in [
        (TEN_SECONDS, "5l known-event-missing[5..7] 7l 8l "),
        (TEN_SECONDS + 1, "position-mismatch[-..-] hub"),
    ] {
        for files in [vec![before(step)], vec![before(step)[..1].to_vec()]] {
            let mut stage = with(5, &files, [0, 8]);
            stage.hub.loses(6);
            assert_eq!(stage.now().await, expected, "{files:?}");
        }
    }
    // Its first event has the number of that one. Without a usable offset, it isn't compared with an event of the files that is no first one (decision 0182).
    for (six, expected) in [
        (message(6), "position-mismatch[-..-] hub"),
        (without_an_offset(6), "hubs-event"),
    ] {
        let mut stage = with(5, &[before(1)], [0, 8]);
        stage.hub.loses(5);
        stage.hub.holds_another(6, six);
        assert_eq!(stage.now().await, expected);
    }

    for answers in [vec![names(5, 8)], vec![names(5, 7), names(0, 8)]] {
        let mut stage = at(3, &[&[8]], [0, 8]);
        stage.hub.is_told_to_say(answers);
        let words = stage.waits(SECOND).await;
        assert_eq!(words, "position-mismatch[-..-] hub");
    }
    // Event 9 is from long before the time. But it lies behind the files' first event, so it says nothing of what is in front of that.
    let mut stage = at(3, &[&[5]], [0, 8]);
    stage
        .hub
        .gets(9, message_with(9, time_of(3) - TEN_SECONDS - 1, "9"));
    assert_eq!(stage.now().await, "3l 4l 5l 6l 7l 8l 9l ");
}

/// Both first events are from the time on. The hub's one is later than the files' one by more than ten seconds, or by just so much (decision 0162).
#[tokio::test(start_paused = true)]
async fn a_first_event_of_the_hub_that_is_clearly_later_shows_another_history() {
    for (later, expected, still_open) in [
        (TEN_SECONDS, "3l 4l 5l 6l ", 1),
        (TEN_SECONDS + 1, "position-mismatch[-..-] two-histories", 0),
    ] {
        let mut stage = at(3, &[&[5, 6]], [3, 6]);
        let other = message_with(3, time_of(5) + later, "secret");
        stage.hub.holds_another(3, other);
        assert_eq!(stage.now().await, expected);
        assert_eq!(
            (stage.hub.questions(), stage.hub.still_open()),
            (1, still_open)
        );
    }
}

/// The error names the last event of the files with its own offset, and not with those of the events that the search has passed over before.
#[tokio::test(start_paused = true)]
async fn the_error_for_another_history_has_the_offset_of_the_files_event() {
    let old = time_of(5) - TEN_SECONDS - 1;
    let mut stage = with(5, &[vec![(3, old - 1)], vec![(6, old)]], [0, 8]);
    assert_eq!(stage.now().await, "position-mismatch[-..-] hub");
    let Some(JoinedReadError::Hub(LiveReadError::PositionMismatch(mismatch))) = &stage.error else {
        panic!("it is that error");
    };
    assert_eq!(mismatch.expected.position.sequence_number, 6);
    assert_eq!(mismatch.expected.offset, "6");
}

/// An old answer has named 4 three times, each time with another time, and only the second of these is from the start on. No look has refuted any of them. So 4 has gone.
#[tokio::test(start_paused = true)]
async fn each_old_answer_counts_also_if_the_next_one_contradicts_it() {
    for (second, item) in [(0, "start-unavailable[-..5] "), (-3, "")] {
        let mut stage = at(4, &[&[5, 6]], [5, 6]);
        let answers = [-1, second, -2].map(|step| range_at(0, 4, time_of(4) + step));
        stage.hub.is_told_to_say(answers);
        let words = stage.waits(SECOND * 3).await;
        assert_eq!(words, format!("{item}5f 6f live-at-6 "));
    }
}

/// The hub begins with 5, and the files' first event is 8. What was named in front of 5 has gone, and what was named between the two is still to come.
#[tokio::test(start_paused = true)]
async fn only_what_was_named_in_front_of_the_hubs_first_event_is_missing() {
    for (newest, lost, expected) in [
        (4, vec![3, 4], "start-unavailable[-..5] 5l 6l 7l 8l "),
        (6, vec![3, 4], "5l 6l 7l 8l "),
        // It doesn't come, and is missed there.
        (6, vec![3, 4, 6], "5l live-position-missing[5..7] 7l 8l "),
    ] {
        let mut stage = at(3, &[&[8]], [0, 8]);
        for lost in lost {
            stage.hub.loses(lost);
        }
        stage.hub.is_told_to_say([names(0, newest)]);
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

/// What was named in front of them alone brings the item before the two events that don't fit.
#[tokio::test(start_paused = true)]
async fn a_named_event_is_missing_before_two_events_too() {
    let mut stage = at(3, &[&[5, 6]], [0, 6]);
    stage.hub.loses(3);
    stage.hub.loses(4);
    let other = message_with(5, time_of(5) + 1, "secret");
    stage.hub.holds_another(5, other);
    stage.hub.is_told_to_say([names(0, 4)]);
    let words = stage.waits(SECOND).await;
    assert_eq!(
        words,
        "start-unavailable[-..-] position-mismatch[-..-] two-events"
    );
}

// Where the files' numbers go back.

/// What comes, with the number at which a `start-unavailable` in front of it begins. That item names the next event, and no other.
async fn comes(stage: &mut Stage) -> String {
    let Some(Ok(first)) = stage.read.next().await else {
        panic!("nothing has come");
    };
    let mut words = String::new();
    if let JoinedItem::Gap(Gap {
        reason: GapReason::StartUnavailable { requested },
        last_known: None,
        next_found: Some(next),
    }) = &first
    {
        let rest = stage.waits(SECOND).await;
        assert!(
            rest.starts_with(&next.sequence_number.to_string()),
            "{next:?}, {rest}"
        );
        return format!("from {requested} on: {rest}");
    }
    written(&first, &mut words);
    words + &stage.waits(SECOND).await
}

/// So many tenths of a second after event 0. The reads of the next test start after five seconds.
fn tenths(count: i64) -> i64 {
    time_of(0) + count * 100
}

type Events = Vec<(i64, i64)>;

/// Events with these numbers, one each half a second. The time of the start is that of 4.
fn from_the_start_on(numbers: &[i64]) -> Events {
    let time = |number| tenths(50 + (number - 4) * 5);
    numbers
        .iter()
        .map(|&number| (number, time(number)))
        .collect()
}

fn three() -> (i64, i64) {
    (3, tenths(45))
}

/// Each row has the files, what the hub still holds, and the stream.
async fn give(rows: &[(Vec<Events>, Events, &str)]) {
    for (files, hub, expected) in rows {
        let mut stage = with(5_000, files, [0, 3]);
        let message =
            |&(number, time): &(i64, i64)| message_with(number, time, &number.to_string());
        stage.hub.holds_another(3, message(&three()));
        // It had had those in front of its first one.
        for event in from_the_start_on(&[4, 5, 6]) {
            if event.0 < hub[0].0 {
                stage.hub.gets(event.0, message(&event));
            }
        }
        for event in hub {
            if event.0 > 3 {
                stage.hub.gets(event.0, message(event));
            } else {
                stage.hub.holds_another(event.0, message(event));
            }
        }
        stage.hub.removes_up_to(hub[0].0 - 1);
        assert_eq!(comes(&mut stage).await, *expected, "{files:?}");
    }
}

/// The numbers of the files go back before the time. So the greatest of them can be that of an old event, which says nothing of what is missing in front of the read. The rows are those of decision 0193.
#[tokio::test(start_paused = true)]
async fn an_event_from_before_a_step_back_hides_no_loss_and_ends_no_read() {
    let (three, sound) = (three(), from_the_start_on);
    let old_9 = (9, tenths(40));
    let rows = [
        // All events of the files are from before the time. The hub has removed 4 and 5.
        (
            vec![vec![old_9], vec![three]],
            sound(&[6]),
            "from 4 on: 6l ",
        ),
        // Its 4 comes more than ten seconds after 9.
        (
            vec![vec![old_9], vec![three]],
            vec![(4, tenths(200))],
            "4l ",
        ),
        // The old 9 is still remembered, and the hub has none.
        (
            vec![vec![old_9], vec![three]],
            sound(&[4, 5, 6, 7, 8, 10]),
            "4l 5l 6l 7l 8l known-event-missing[8..10] 10l ",
        ),
        // The first event of the files is 6, and the hub holds 4 and 5. The old 5 is too old to be due.
        (
            vec![vec![(5, tenths(-60))], vec![three, sound(&[6])[0]]],
            sound(&[4, 5, 6, 7]),
            "4l 5l 6l 7l ",
        ),
        // This one isn't, and it is another 5 than the hub's (decision 0191, point 2).
        (
            vec![vec![(5, tenths(40))], vec![three, sound(&[6])[0]]],
            sound(&[4, 5, 6, 7]),
            "4l known-event-missing[4..5] 5l 6l 7l ",
        ),
        (
            vec![vec![old_9], vec![three, (20, tenths(300))]],
            vec![(4, tenths(200)), (20, tenths(300))],
            "4l 20l ",
        ),
    ];
    give(&rows).await;
}

/// The first event of the files is 7, and is itself the step back. So their numbers say nothing of where the new ones begin (decision 0193).
#[tokio::test(start_paused = true)]
async fn behind_a_step_back_only_the_hub_can_show_that_nothing_has_gone() {
    let (three, sound) = (three(), from_the_start_on);
    let old_10 = (10, tenths(45));
    let rows = [
        (
            vec![vec![three, old_10], sound(&[7])],
            sound(&[5, 6, 7, 8]),
            "from 0 on: 5l 6l 7l 8l ",
        ),
        // The hub had another 4, and its first event is another 5 than that of the files.
        (
            vec![vec![(5, tenths(40)), old_10], sound(&[7])],
            sound(&[5, 6, 7, 8]),
            "from 0 on: 5l 6l 7l 8l ",
        ),
        // It still has that 4.
        (
            vec![vec![(5, tenths(40)), old_10], sound(&[7])],
            sound(&[4, 5, 6, 7, 8]),
            "from 0 on: 4l 5l 6l 7l 8l ",
        ),
        // It still has one from before the time, so nothing behind that has gone.
        (
            vec![vec![(5, tenths(40)), old_10], sound(&[7])],
            [vec![three], sound(&[4, 5, 6, 7, 8])].concat(),
            "4l 5l 6l 7l 8l ",
        ),
        // It was made again, and has all from its 0 on.
        (
            vec![vec![(5, tenths(40)), old_10], sound(&[7])],
            [
                vec![(0, tenths(42)), (1, tenths(43)), (2, tenths(44)), three],
                sound(&[4, 5, 6, 7, 8]),
            ]
            .concat(),
            "4l 5l 6l 7l 8l ",
        ),
        // Its event 0 is the first one of the read, so nothing can be in front of it.
        (
            vec![vec![(5, tenths(40)), old_10], sound(&[7])],
            [
                [0, 1, 2, 3].map(|number| (number, tenths(50))).to_vec(),
                sound(&[4, 5, 6, 7, 8]),
            ]
            .concat(),
            "0l 1l 2l 3l 4l 5l 6l 7l 8l ",
        ),
        // The old event has the number of the first one. It is remembered too.
        (
            vec![vec![(5, tenths(40)), (7, tenths(45))], sound(&[7])],
            sound(&[5, 6, 7, 8]),
            "from 0 on: 5l 6l known-event-missing[6..7] 7l 8l ",
        ),
        // The numbers have gone back twice.
        (
            vec![
                vec![three],
                vec![(9, tenths(40))],
                vec![(8, tenths(42))],
                sound(&[7]),
            ],
            sound(&[5, 6, 7]),
            "from 0 on: 5l 6l 7l ",
        ),
    ];
    give(&rows).await;
}

/// The first event of the files is 7, and the event before it has that number, or a greater one. So the hub is asked. What lies behind 7 is due there.
#[tokio::test(start_paused = true)]
async fn a_first_event_that_is_a_step_back_needs_the_hub() {
    let start = time_of(7);
    for greater in [7, 8, 9] {
        let old = vec![(6, time_of(6)), (greater, start - 1)];
        let files = [old, vec![(7, start), (10, time_of(10))]];
        let mut stage = with(7, &files, [0, 10]);
        let item = if greater > 7 {
            "known-event-missing[7..10] "
        } else {
            ""
        };
        let words = stage.now().await;
        assert_eq!(words, format!("7f {item}10f live-at-10 "));
        // At the start, and at the switch.
        assert_eq!(asked(&stage), (2, 2));
    }
}

/// The files end with 6, from before the time. The first answer names 4, which is from before it too, but doesn't reach the files. The next one names 8. So the hub is
/// opened at the time, and not at 4: event 3 is the first one of the read.
#[tokio::test(start_paused = true)]
async fn an_answer_that_was_too_old_does_not_say_where_the_hub_is_opened() {
    let old = time_of(3) - 1;
    let mut stage = with(3, &[vec![(6, old)]], [0, 8]);
    for number in 4..=6 {
        let message = message_with(number, old, &number.to_string());
        stage.hub.holds_another(number, message);
    }
    stage.hub.is_told_to_say([range_at(0, 4, old)]);
    assert_eq!(stage.waits(SECOND).await, "3l 4l 5l 6l 7l 8l ");
    assert_eq!(stage.hub.places(), [just_before(3)]);
}

// What the read remembers.

/// Before the first event of the read is known, the hub names 0 and 6, and then 8. The files hold 5 and 8, so the stream goes past 6.
#[tokio::test(start_paused = true)]
async fn every_name_from_before_the_first_event_counts() {
    for (oldest, item) in [
        // The hub is opened too.
        (0, ""),
        // It isn't, and has removed what lay in front of 5.
        (5, "start-unavailable[-..5] "),
    ] {
        let mut stage = at(5, &[&[5, 8]], [oldest, 8]);
        stage.hub.loses(6);
        stage.hub.is_told_to_say([names(0, 6), names(oldest, 8)]);
        let words = stage.waits(SECOND * 2).await;
        assert_eq!(
            words,
            format!("{item}5f known-event-missing[5..8] 8f live-at-8 ")
        );
    }
}

/// The files have no event at the time, so the read is live from the start. The hub falls silent, and names another event 7 than before, and 5 as its oldest one. But a look
/// at 7 brings the one from before. So that answer was of another hub, and its 5 isn't missing between 3 and 6.
#[tokio::test(start_paused = true)]
async fn what_a_look_has_refuted_is_not_remembered() {
    for (time, expected) in [
        (time_of(7) + 1, "3l 6l 7l "),
        // The same answer with the event that is known. Then nothing refutes it, and the hub can't have 3 any more.
        (time_of(7), "position-mismatch[-..-] hub"),
    ] {
        let mut stage = at(3, &[&[1, 2]], [0, 2]);
        stage.hub.has_had(7, &message(7));
        stage.hub.is_told_to_say([names(0, 7)]);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        for number in [3, 6, 7] {
            stage.hub.finds_again(number, message(number));
        }
        stage.hub.is_told_to_say([range_at(5, 7, time)]);
        let words = stage.waits(SECOND * 61).await;
        assert_eq!(words, expected, "{:?}", stage.hub.places());
    }
}

/// The files hold 6, from just before the time, and the hub begins with 5. So 6 belongs to the read, and 8 does too if the files hold it.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_files_from_just_before_the_time_is_due_behind_the_hubs_first_one() {
    let old = time_of(5) - 1;
    for (lost, expected) in [
        (vec![], "5l 6l 7l 8l 9l "),
        (vec![6], "5l known-event-missing[5..7] 7l 8l 9l "),
        (vec![8], "5l 6l 7l known-event-missing[7..9] 9l "),
        (
            vec![6, 8],
            "5l known-event-missing[5..7] 7l known-event-missing[7..9] 9l ",
        ),
    ] {
        let mut stage = with(5, &[vec![(6, old), (8, time_of(8))]], [0, 9]);
        stage.hub.holds_another(6, message_with(6, old, "6"));
        for lost in lost {
            stage.hub.loses(lost);
        }
        assert_eq!(stage.now().await, expected);
    }
    // The files have no event at the time or later.
    let mut stage = with(5, &[vec![(6, old)]], [0, 7]);
    stage.hub.loses(6);
    assert_eq!(stage.now().await, "5l known-event-missing[5..7] 7l ");
    // The hub names 9, which is from just before the time too. That has a place of its own, and doesn't push 6 out.
    let mut stage = with(5, &[vec![(6, old), (8, time_of(8))]], [0, 8]);
    stage.hub.loses(6);
    stage.hub.gets(9, message_with(9, old, "9"));
    let words = stage.now().await;
    assert_eq!(words, "5l known-event-missing[5..7] 7l 8l 9l ");
}

/// A hub can begin too early for a time. Then it gives 6, from just before that time, before its first event of the read. The files begin with 5, and hold no 6.
#[tokio::test(start_paused = true)]
async fn what_the_hub_has_passed_over_is_due_in_the_files_too() {
    for (step, item) in [(1, "known-event-missing[5..8] "), (TEN_SECONDS + 1, "")] {
        let mut stage = at(5, &[&[5, 8, 9]], [0, 9]);
        stage.hub.loses(5);
        stage.hub.loses(7);
        let old = message_with(6, time_of(5) - step, "6");
        stage.hub.holds_another(6, old);
        stage.hub.begins_early(2);
        assert_eq!(stage.now().await, format!("5f {item}8f 9f live-at-9 "));
    }
}

/// The files alone show where the read begins, since they hold 6. The 9 from before the time is due in them all the same.
#[tokio::test(start_paused = true)]
async fn an_event_behind_the_files_first_one_is_due_also_if_the_hub_is_not_asked() {
    for (step, item) in [(1, "known-event-missing[8..10] "), (TEN_SECONDS + 1, "")] {
        let old = vec![(9, time_of(7) - step)];
        let later = [6, 7, 8, 10].map(|number| (number, time_of(number)));
        let mut stage = with(7, &[old, later.to_vec()], [0, 10]);
        stage.hub.answers_no_question();
        assert_eq!(stage.now().await, format!("7f 8f {item}10f live-at-10 "));
    }
}

/// Two files hold another 9 each, both from just before the time, and that is the greatest number. The first one is remembered, in both languages.
#[tokio::test(start_paused = true)]
async fn of_two_events_under_the_greatest_number_the_first_is_remembered() {
    let times = [time_of(5) - 2, time_of(5) - 1];
    for (time, item) in times.into_iter().zip(["", "known-event-missing[8..9] "]) {
        let old = times.map(|time| vec![(9, time)]);
        let later = vec![
            (5, time_of(5)),
            (8, time_of(8)),
            (9, time),
            (10, time_of(10)),
        ];
        let mut stage = with(5, &[&old[..], &[later]].concat(), [0, 10]);
        let words = stage.now().await;
        assert!(
            words.starts_with(&format!("5f 8f {item}9f 10f ")),
            "{words}"
        );
    }
}

/// The old 9 is too old to be of this read. The old 8 isn't, but it has a lower number, so it was not kept beside 9.
#[tokio::test(start_paused = true)]
async fn no_other_event_takes_the_place_of_one_that_is_too_old() {
    let old = [(9, time_of(5) - TEN_SECONDS - 1), (8, time_of(5) - 1)];
    let later = [5, 6, 10].map(|number| (number, time_of(number)));
    let files = [vec![old[0]], vec![old[1]], later.to_vec()];
    let mut stage = with(5, &files, [0, 10]);
    assert_eq!(stage.now().await, "5f 6f 10f live-at-10 ");
}

/// That holds for each source by itself (decision 0193). One of them has shown 9, which is too old, and the other one 8, which isn't. So the item tells of 8.
#[tokio::test(start_paused = true)]
async fn an_event_that_is_too_old_in_one_source_hides_none_of_the_other() {
    let (nine, eight) = ((9, time_of(5) - TEN_SECONDS - 1), (8, time_of(5) - 1));
    for (of_the_files, of_the_hub) in [(nine, eight), (eight, nine)] {
        let later = [5, 10].map(|number| (number, time_of(number)));
        let mut stage = with(5, &[vec![of_the_files], later.to_vec()], [0, 10]);
        let (number, time) = of_the_hub;
        stage
            .hub
            .holds_another(number, message_with(number, time, &number.to_string()));
        for lost in (5..10).filter(|lost| *lost != number) {
            stage.hub.loses(lost);
        }
        stage.hub.begins_early(10 - number);
        assert_eq!(
            stage.now().await,
            "5f known-event-missing[5..10] 10f live-at-10 ",
            "{number}"
        );
    }
}

/// The files hold 9 from just before the time, and the hub has passed over 10, which is from before it too. One item tells of both, or of each of them if the stream passes them one
/// by one. But if the hub disagrees, its 10 counts for nothing.
#[tokio::test(start_paused = true)]
async fn one_event_of_each_source_is_told() {
    let old = time_of(5) - 1;
    // `another`: the later file has another event under this number, and not the old one.
    for (disagrees, files, another, expected) in [
        (
            false,
            vec![7, 8, 11],
            None,
            "7f 8f known-event-missing[8..11] 11f ",
        ),
        (
            false,
            vec![7, 8, 10, 11],
            None,
            "7f 8f known-event-missing[8..10] 10f 11f ",
        ),
        // The files give their own 9 again, and then go past the hub's 10.
        (
            false,
            vec![7, 8, 9, 11],
            None,
            "7f 8f 9f known-event-missing[9..11] 11f ",
        ),
        // The stream passes the two one by one, and an item tells of each.
        (
            false,
            vec![7, 8, 9, 11],
            Some(9),
            "7f 8f known-event-missing[8..9] 9f known-event-missing[9..11] 11f ",
        ),
        (
            true,
            vec![7, 8, 11],
            None,
            "7f 8f known-event-missing[8..11] 11f live-at-11 ",
        ),
        (
            true,
            vec![7, 8, 10, 11],
            None,
            "7f 8f known-event-missing[8..10] 10f 11f live-at-11 ",
        ),
        // Only the hub's 10 would be due here, and it is forgotten.
        (true, vec![7, 8, 9, 11], None, "7f 8f 9f 11f live-at-11 "),
    ] {
        let first = vec![(5, time_of(5)), (6, time_of(6))];
        let mut stage = with(5, &[vec![(9, old)], first], [0, 11]);
        for lost in 5..=9 {
            stage.hub.loses(lost);
        }
        stage.hub.holds_another(10, message_with(10, old, "10"));
        stage.hub.begins_early(1);
        let first = stage.read.next().await;
        assert!(first.is_some_and(|first| first.is_ok()));
        if disagrees {
            let other = message_with(6, time_of(6) + 1, "secret");
            stage.hub.finds_again(6, other);
            assert_eq!(stage.now().await, "position-mismatch[6..-] ");
        } else {
            stage.hub.answers_no_opening();
            assert_eq!(stage.now().await, "");
        }
        let time = |number| {
            if matches!(number, 9 | 10) && another != Some(number) {
                old
            } else {
                time_of(number)
            }
        };
        let events = files
            .iter()
            .map(|number| event(*number, Some(time(*number))));
        let file = json!({ "blocks": [events.collect::<Vec<_>>()], "fault": null });
        stage.shelf.gets(Ok(FileMaker::new().make(&file).unwrap()));
        let words = stage.waits(ANSWER_TIME + SECOND * 2).await;
        assert_eq!(words, expected, "{disagrees}, {files:?}, {another:?}");
    }
}

/// The hub has another event 6 than the files. From then on, nothing that it has shown counts. But 9 is from the files, and a new one goes past it.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_files_stays_due_if_the_hub_disagrees() {
    let old = vec![(9, time_of(5) - 1)];
    let later = vec![(5, time_of(5)), (6, time_of(6))];
    let mut stage = with(5, &[old, later], [0, 6]);
    let other = message_with(6, time_of(6) + 1, "secret");
    // At the start, the two agree.
    stage.hub.is_told_to_say([names(0, 6)]);
    let first = stage.read.next().await;
    assert!(first.is_some_and(|first| first.is_ok()));
    stage.hub.holds_another(6, other);
    let words = stage.now().await;
    assert_eq!(words, "position-mismatch[6..-] ");
    let events = [7, 8, 10].map(|number| event(number, Some(time_of(number))));
    let file = json!({ "blocks": [events], "fault": null });
    stage.shelf.gets(Ok(FileMaker::new().make(&file).unwrap()));
    let words = stage.waits(SECOND * 2).await;
    assert_eq!(words, "7f 8f known-event-missing[8..10] 10f ");
}

/// The files hold 9 from just before the time, and end with 6. The hub has another event 6, and nothing behind it. That the files have shown 9 doesn't say that the hub is ahead, so
/// the read waits for the next file, however long the files are silent.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_files_does_not_show_that_the_hub_is_ahead() {
    let old = vec![(9, time_of(5) - 1)];
    let later = vec![(5, time_of(5)), (6, time_of(6))];
    let mut stage = with(5, &[old, later], [0, 6]);
    stage.hub.is_told_to_say([names(0, 6)]);
    let first = stage.read.next().await;
    assert!(first.is_some_and(|first| first.is_ok()));
    let other = message_with(6, time_of(6) + 1, "secret");
    stage.hub.holds_another(6, other);
    assert_eq!(stage.now().await, "position-mismatch[6..-] ");
    assert_eq!(stage.waits(TIMES.waits.silence * 4).await, "");
}

/// The numbers of a later file went back: 9 is from before the time, and the files' first event is 5. So 9 isn't in front of it, and it is still to come.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_files_from_before_the_time_can_lie_behind_their_first_one() {
    for (oldest, old_answer, (opened, asked_before)) in [
        // The hub is opened, and asked again.
        (0, None, (2, 2)),
        // It is opened, and nobody asks again: the newest event from before the time is 4. But that answer didn't reach the files, so there was another question before.
        (0, Some(names(0, 4)), (2, 2)),
        // It isn't opened.
        (5, None, (1, 1)),
    ] {
        for (step, holds_it, expected) in [
            (1, true, "9l 10l "),
            (1, false, "known-event-missing[8..10] 10l "),
            (TEN_SECONDS, false, "known-event-missing[8..10] 10l "),
            // That is too old to be of this read.
            (TEN_SECONDS + 1, false, "10l "),
        ] {
            let old = time_of(5) - step;
            let later = vec![(5, time_of(5)), (6, time_of(6))];
            let mut stage = with(5, &[vec![(9, old)], later], [oldest, 10]);
            stage.hub.holds_another(9, message_with(9, old, "9"));
            if !holds_it {
                stage.hub.loses(9);
            }
            stage.hub.is_told_to_say(old_answer.clone());
            let words = stage.waits(SECOND).await;
            assert_eq!(words, format!("5f 6f live-at-6 7l 8l {expected}"));
            // The jump from 8 to 10 brings a question of its own, unless the item for 9 covers it.
            let questions = asked_before + usize::from(expected == "10l ");
            assert_eq!(
                asked(&stage),
                (opened, questions),
                "{oldest}, {old_answer:?}"
            );
        }
    }
}
