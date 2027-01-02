//! A read that goes from the hub back to the files, and comes back to the hub.
//!
//! Event 3 is the last one as the link breaks. 4 to 7 come, and the hub keeps 6 and 7. The files have 3, and go on behind it. `lost_place_look_tests.rs` has the look itself, and
//! `way_back_tests.rs` the rules for what follows from it.

use serde_json::{Value, json};

use super::joined_number_tests::{ANSWER_TIME, SECOND, Stage, TIMES, written};
use super::made_files::FileMaker;
use super::shelf::Break;
use crate::Timestamp;
use crate::live::hub::EndingKind;
use crate::live::hub_question::NoRange;
use crate::live::live_read::LiveReadError;
use crate::live::reader::has_memory_for_copies;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{
    epoch, message, message_of, message_with, time_of, with_epochs,
};
use crate::live::tests::stand_in::questions::Answer;
use crate::live::tests::strategies::Call;
use crate::partition::joined_read::{JoinedItem, JoinedRead, JoinedReadError};
use crate::partition::listed_file::Unavailable;
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::tests::join_tests::at;

const OLD: [u8; 2] = epoch(-1);
const NEW: [u8; 2] = epoch(0);
/// What the hub's read gives if it stays live.
const STAYS: &str = "live-position-missing[3..6] 6l 7l ";

fn event(number: i64) -> Value {
    json!([number, time_of(number), number.to_string()])
}

fn file(events: &[Value]) -> Result<Vec<u8>, Unavailable> {
    FileMaker::new().make(&json!({ "blocks": [events], "fault": null }))
}

fn with(numbers: &[i64]) -> Result<Vec<u8>, Unavailable> {
    let events: Vec<_> = numbers.iter().map(|number| event(*number)).collect();
    file(&events)
}

/// A read that began in the hub, since there were no files. It has had 0 to 3, and 3 has these epochs.
async fn live(epochs: &[&[u8]]) -> Stage {
    let mut stage = Stage::reads([], [0, 2], |later, hub, access| {
        JoinedRead::new(later, hub, 10, TIMES, access)
    });
    stage.hub.gets(3, with_epochs(3, epochs));
    assert_eq!(stage.now().await, "0l 1l 2l 3l ");
    stage
}

/// The link breaks, and the hub goes on with 6, which has these epochs.
fn loses_its_place(stage: &Stage, epochs: &[&[u8]]) {
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    for number in 4..=7 {
        stage.hub.gets(number, with_epochs(number, epochs));
    }
    stage.hub.removes_up_to(5);
}

/// The read has lost its place, and both events have one epoch. What has come then, with these files.
async fn goes_back(
    files: impl IntoIterator<Item = Result<Vec<u8>, Unavailable>>,
) -> (Stage, String) {
    let mut stage = live(&[&OLD]).await;
    for file in files {
        stage.shelf.gets(file);
    }
    loses_its_place(&stage, &[&OLD]);
    let words = stage.waits(SECOND).await;
    (stage, words)
}

/// From now on, the hub's events have these epochs.
fn fails_over(stage: &Stage, numbers: impl IntoIterator<Item = i64>, epochs: &[&[u8]]) {
    for number in numbers {
        stage.hub.holds_another(number, with_epochs(number, epochs));
    }
}

/// The read has ended with the error for another epoch, and nothing comes behind it.
async fn has_met_another_epoch(stage: &mut Stage, last_number: i64) {
    assert!(
        matches!(
            stage.error,
            Some(JoinedReadError::Hub(LiveReadError::AnotherEpoch { last_sequence_number: Some(number), .. })) if number == last_number
        ),
        "{:?}",
        stage.error
    );
    assert!(stage.read.next().await.is_none());
    assert_eq!(stage.hub.still_open(), 0);
}

#[tokio::test(start_paused = true)]
async fn the_stream_goes_on_in_the_files_without_a_gap_item() {
    for (files, expected) in [
        // The hub has their last event, or it is ahead of them.
        (
            vec![with(&[2, 3]), with(&[4, 5, 6])],
            "files-at-3 4f 5f 6f live-at-6 7l ",
        ),
        (
            vec![with(&[2, 3, 4, 5, 6])],
            "files-at-3 4f 5f 6f live-at-6 7l ",
        ),
        (vec![with(&[3, 4])], "files-at-3 4f "),
        (vec![with(&[3])], "files-at-3 "),
    ] {
        let (mut stage, words) = goes_back(files).await;
        assert_eq!(words, expected);
        if words.ends_with("7l ") {
            stage.hub.gets(8, with_epochs(8, &[&OLD]));
            assert_eq!(stage.waits(SECOND).await, "8l ");
        }
        assert_eq!(stage.hub.still_open(), usize::from(words.ends_with("7l ")));
    }
}

/// Nothing comes after the break, so the hub is asked. The question fails, and in that moment the next events arrive. The files would take the read back, but the strategy's panic or the lack of
/// memory ends it, and nothing comes before that (decision 0200, point 6). Any other failure of the question counts for nothing once events are there.
#[tokio::test(start_paused = true)]
async fn a_failure_from_before_the_look_does_not_stay_behind_in_the_hub() {
    for (answer, expected) in [
        (Err(NoRange::TooBusy), "files-at-3 4f "),
        (Err(NoRange::OutOfMemory), "hub"),
        (Err(a_panic().0), "panic"),
    ] {
        let mut stage = live(&[&OLD]).await;
        stage.shelf.gets(with(&[3, 4]));
        stage.hub.answers_no_question();
        stage.hub.brings(Some(3));
        loses_its_place(&stage, &[&OLD]);
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
        stage.hub.is_told_to_say([answer.clone()]);
        stage.hub.answers_questions();
        stage.hub.brings(None);
        stage.hub.gets(8, with_epochs(8, &[&OLD]));
        assert_eq!(stage.waits(SECOND).await, expected, "{answer:?}");
        if stage.error.is_some() {
            assert!(stage.read.next().await.is_none());
            assert_eq!(stage.hub.still_open(), 0);
        }
    }
}

/// A missing epoch is never the same, and neither is one that stands twice or has another type.
#[tokio::test(start_paused = true)]
async fn without_one_epoch_on_both_sides_the_read_stays_live() {
    let none: &[&[u8]] = &[];
    let twice: &[&[u8]] = &[&OLD, &OLD];
    let of_another_type: &[&[u8]] = &[&[0x50, 0xff]];
    // Its lower half is that of -1.
    let of_more_bits = long(0xffff_ffff);
    for (last, next) in [
        (&[&OLD[..]][..], &[&NEW[..]][..]),
        (&[&OLD], none),
        (none, &[&OLD]),
        (none, none),
        (&[&OLD], twice),
        (twice, twice),
        (&[&OLD], of_another_type),
        (&[&OLD], &[&OLD, &[0x50, 0xff]]),
        (&[&OLD], &[&of_more_bits]),
        (of_another_type, of_another_type),
    ] {
        let mut stage = live(last).await;
        stage.shelf.gets(with(&[3, 4, 5, 6]));
        loses_its_place(&stage, next);
        assert_eq!(stage.waits(SECOND).await, STAYS, "{last:?}, {next:?}");
    }
}

/// The second epoch breaks off behind its first byte, and the annotations with it. Or only its key is there. So nobody knows what would have come, as the read leaves and as it comes back.
#[tokio::test(start_paused = true)]
async fn behind_annotations_that_break_off_the_epoch_is_missing() {
    for second in [&[0x81][..], &[]] {
        let broken: &[&[u8]] = &[&OLD, second];
        let mut stage = live(&[&OLD]).await;
        stage.shelf.gets(with(&[3, 4]));
        loses_its_place(&stage, broken);
        let words = stage.waits(SECOND).await;
        assert!(
            words.starts_with("live-position-missing[3..6] event-unreadable"),
            "{second:?}: {words}"
        );
        let mut stage = comes_to_a_check(true, broken).await;
        assert_eq!(stage.waits(SECOND * 3).await, "5f 6f hub", "{second:?}");
        has_met_another_epoch(&mut stage, 6).await;
    }
}

/// A `long` of eight bytes.
fn long(number: i64) -> Vec<u8> {
    [&[0x81][..], &number.to_be_bytes()].concat()
}

/// The hub's next event is unusable, and its epoch isn't. The files go on with their own copy of it (decision 0194, point 3).
#[tokio::test(start_paused = true)]
async fn a_next_event_that_cannot_be_used_does_not_keep_the_read_from_the_files() {
    for hidden in ["x-opt-offset", "x-opt-enqueued-time"] {
        for (next, expected) in [
            (OLD, "files-at-3 4f 5f 6f "),
            (NEW, "live-position-missing[3..6] hubs-event"),
        ] {
            let mut stage = live(&[&OLD]).await;
            stage.shelf.gets(with(&[3, 4, 5, 6]));
            stage.hub.ends(EndingKind::ConnectionFailed, None);
            for number in 4..=5 {
                stage.hub.gets(number, with_epochs(number, &[&next]));
            }
            let unusable = without(hidden, with_epochs(6, &[&next]));
            stage.hub.gets(6, unusable);
            stage.hub.removes_up_to(5);
            let words = stage.waits(SECOND / 2).await;
            let words = words.replace("[3..-]", "[3..6]");
            assert_eq!(words, expected, "{hidden}");
        }
    }
}

/// Both go on with a 6, and the two are different events. The gap item doesn't cover the files' one (decision 0191, point 6).
#[tokio::test(start_paused = true)]
async fn if_the_epoch_keeps_the_read_in_the_hub_another_event_of_the_files_is_told() {
    for (milliseconds, expected) in [
        (0, STAYS),
        (
            1,
            "live-position-missing[3..6] known-event-missing[3..6] 6l 7l ",
        ),
    ] {
        let mut stage = live(&[&OLD]).await;
        let of_the_files = json!([6, time_of(6) + milliseconds, "6"]);
        stage.shelf.gets(file(&[event(3), of_the_files]));
        loses_its_place(&stage, &[&NEW]);
        assert_eq!(stage.waits(SECOND).await, expected);
    }
    // If the hub's 6 can't be used, the read ends with its error.
    let mut stage = live(&[&OLD]).await;
    let of_the_files = json!([6, time_of(6) + 1, "6"]);
    stage.shelf.gets(file(&[event(3), of_the_files]));
    loses_its_place(&stage, &[&NEW]);
    let unusable = without("x-opt-offset", with_epochs(6, &[&NEW]));
    stage.hub.holds_another(6, unusable);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "live-position-missing[3..6] hubs-event");
}

/// The program has had 3 from an earlier read. The hub still has it, and loses it before anything else has come.
#[tokio::test(start_paused = true)]
async fn before_the_first_event_the_way_back_is_no_mode_change() {
    let resume = Resume {
        event: Reference {
            position: at(3, time_of(3)),
            offset: "3".to_owned(),
        },
        side: Side::After { merge_time: None },
        past_unreadable: false,
    };
    let mut stage = Stage::reads([], [0, 2], |later, hub, access| {
        hub.gets(3, with_epochs(3, &[&OLD]));
        JoinedRead::from_a_checkpoint(later, resume, hub, 10, TIMES, access)
    });
    assert_eq!(stage.waits(SECOND).await, "");
    stage.shelf.gets(with(&[3, 4]));
    loses_its_place(&stage, &[&OLD]);
    assert_eq!(stage.waits(SECOND).await, "4f ");
}

/// The same number in the wider forms.
#[tokio::test(start_paused = true)]
async fn the_form_of_the_epoch_does_not_count() {
    for form in [
        &[0x71, 0xff, 0xff, 0xff, 0xff][..],
        &[0x55, 0xff],
        &long(-1),
    ] {
        let mut stage = live(&[&OLD]).await;
        stage.shelf.gets(with(&[3, 4]));
        loses_its_place(&stage, &[form]);
        assert_eq!(stage.waits(SECOND).await, "files-at-3 4f ", "{form:?}");
    }
}

/// They can't show that they have all that the hub has lost (the rules would let the read go).
#[tokio::test(start_paused = true)]
async fn files_without_the_last_event_do_not_take_the_read_back() {
    let (_, words) = goes_back([with(&[1, 2]), with(&[5, 6])]).await;
    assert_eq!(words, STAYS);
}

/// The files have another offset for 3. The look has taken their gap item for that, and the event behind it, already.
#[tokio::test(start_paused = true)]
async fn what_the_look_has_taken_comes_out_once() {
    let of_another_offset = json!([3, time_of(3), "another"]);
    for last in [vec![], vec![event(4), event(5)]] {
        let events = [vec![event(2), of_another_offset.clone()], last.clone()].concat();
        let (_, words) = goes_back([file(&events), with(&[6])]).await;
        let expected = if last.is_empty() {
            "files-at-3 position-unproven[3..6] files-continuity-unproven[3..6] 6f live-at-6 7l "
        } else {
            "files-at-3 position-unproven[3..4] 4f 5f 6f live-at-6 7l "
        };
        assert_eq!(words, expected);
    }
}

/// 2 was enqueued much later than the others. That still counts for the files' events, in the file with 3 and in one that comes later.
#[tokio::test(start_paused = true)]
async fn the_merge_time_goes_on_in_the_files() {
    for is_later in [false, true] {
        let mut stage = Stage::reads([], [0, 1], |later, hub, access| {
            JoinedRead::new(later, hub, 10, TIMES, access)
        });
        let late = time_of(2) + 5_000;
        stage.hub.gets(2, message_with(2, late, "2"));
        stage.hub.gets(3, with_epochs(3, &[&OLD]));
        assert_eq!(stage.now().await, "0l 1l 2l 3l ");
        stage
            .shelf
            .gets(if is_later { with(&[3]) } else { with(&[3, 4]) });
        loses_its_place(&stage, &[&OLD]);
        let mut words = String::new();
        while words != "files-at-3 4f " {
            let item = stage.read.next().await.unwrap().unwrap();
            written(&item, &mut words);
            assert!("files-at-3 4f ".starts_with(&words), "{words}");
            if let JoinedItem::Events { events, .. } = item {
                let times = events.events().map(|event| event.merge_time());
                assert!(times.eq([Timestamp::new(late)]));
            } else if is_later {
                stage.shelf.gets(with(&[4]));
            }
        }
    }
}

/// Back in the hub, the read has had nothing new from there as it loses its place again. Files without news would send it round.
#[tokio::test(start_paused = true)]
async fn a_read_without_news_does_not_go_back_a_second_time() {
    let mut stage = live(&[&OLD]).await;
    stage.shelf.gets(with(&[3, 4, 5, 6]));
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    for number in 4..=6 {
        stage.hub.gets(number, with_epochs(number, &[&OLD]));
    }
    stage.hub.removes_up_to(5);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "files-at-3 4f 5f 6f live-at-6 ");
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    for number in 7..=8 {
        stage.hub.gets(number, with_epochs(number, &[&OLD]));
    }
    stage.hub.removes_up_to(7);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "live-position-missing[6..8] 8l ");
}

/// The same if the files had nothing new the first time, and the hub has found 3 again by the switch.
#[tokio::test(start_paused = true)]
async fn files_that_gave_nothing_do_not_take_the_read_back_twice() {
    let (mut stage, words) = goes_back([with(&[3])]).await;
    assert_eq!(words, "files-at-3 ");
    stage.hub.finds_again(3, with_epochs(3, &[&OLD]));
    stage.hub.brings(Some(3));
    assert_eq!(stage.waits(SECOND * 60).await, "stalled-at-3 ");
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    stage.hub.brings(None);
    stage.hub.gets(8, with_epochs(8, &[&OLD]));
    stage.hub.removes_up_to(7);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "live-position-missing[3..8] 8l ");
}

/// With news, it goes a second time, and the epoch is compared anew.
#[tokio::test(start_paused = true)]
async fn a_read_with_news_goes_back_a_second_time() {
    for next in [OLD, NEW] {
        let (mut stage, words) = goes_back([with(&[3, 4, 5, 6])]).await;
        assert_eq!(words, "files-at-3 4f 5f 6f live-at-6 7l ");
        stage.shelf.gets(with(&[7, 8]));
        stage.hub.ends(EndingKind::ConnectionFailed, None);
        for number in 8..=9 {
            stage.hub.gets(number, with_epochs(number, &[&next]));
        }
        stage.hub.removes_up_to(8);
        let words = stage.waits(SECOND).await;
        let expected = if next == OLD {
            "files-at-7 8f "
        } else {
            "live-position-missing[7..9] 9l "
        };
        assert_eq!(words, expected);
    }
}

/// The files pass over 6, with which the hub had gone on, or over 4, which it had named before.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_hub_has_shown_stays_known_in_the_files() {
    let (mut stage, words) = goes_back([with(&[3])]).await;
    assert_eq!(words, "files-at-3 ");
    stage.shelf.gets(with(&[7]));
    let words = stage.waits(SECOND * 3).await;
    assert_eq!(words, "known-event-missing[3..7] 7f live-at-7 ");

    let mut stage = live(&[&OLD]).await;
    stage.shelf.gets(with(&[3, 5]));
    stage.hub.brings(Some(3));
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    stage.hub.gets(4, with_epochs(4, &[&OLD]));
    // It asks for the newest event meanwhile.
    assert_eq!(stage.waits(ANSWER_TIME * 7).await, "");
    assert!(stage.hub.questions() > 0);
    for number in 5..=7 {
        stage.hub.gets(number, with_epochs(number, &[&OLD]));
    }
    stage.hub.removes_up_to(5);
    stage.hub.brings(None);
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "files-at-3 known-event-missing[3..5] 5f ");
}

/// At the first loss, the files have shown 9, and the read has stayed live. At the second one, the file of 9 is another one and lacks it.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_read_remembered_stays_known_in_the_files() {
    let (mut stage, words) = goes_back([with(&[3]), with(&[9])]).await;
    assert_eq!(words, STAYS);
    stage.shelf.puts(15, 0, with(&[7, 8]));
    stage.shelf.puts(20, 1, with(&[10]));
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    for number in 8..=11 {
        stage.hub.gets(number, with_epochs(number, &[&OLD]));
    }
    stage.hub.removes_up_to(10);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "files-at-7 8f known-event-missing[8..10] 10f ");
}

/// The hub has lost 3 and gone on with 6, so it has nothing that the files lack before they have come to 6 (decision 0053, point 6). If the read looked for 3 or 4 there, it would find 8 by then, and
/// 6 would be forgotten.
#[tokio::test(start_paused = true)]
async fn the_hub_is_not_looked_at_before_the_files_have_come_to_its_next_event() {
    for (files, words_before) in [
        (with(&[3]), "files-at-3 "),
        (with(&[3, 4]), "files-at-3 4f "),
    ] {
        let (mut stage, words) = goes_back([files]).await;
        assert_eq!(words, words_before);
        // At the start, and behind the break.
        assert_eq!(stage.hub.openings(), 2);
        stage.hub.gets(8, with_epochs(8, &[&OLD]));
        stage.hub.removes_up_to(7);
        let openings = stage.hub.openings();
        assert_eq!(stage.waits(SECOND * 20).await, "");
        assert_eq!(stage.hub.openings(), openings);
        stage.shelf.gets(with(&[5, 7]));
        let words = stage.waits(SECOND * 3).await;
        assert!(
            words.ends_with("5f known-event-missing[5..7] 7f "),
            "{words}"
        );
    }
}

/// The file with 3 is replaced by a longer one. The read doesn't look into that, so 4 doesn't come, and the next file shows it.
#[tokio::test(start_paused = true)]
async fn what_a_longer_version_of_the_last_file_has_is_told_as_missing() {
    let (mut stage, words) = goes_back([with(&[3])]).await;
    assert_eq!(words, "files-at-3 ");
    stage.shelf.puts(10, 1, with(&[3, 4]));
    assert_eq!(stage.waits(SECOND * 3).await, "");
    stage.shelf.gets(with(&[5]));
    let words = stage.waits(SECOND * 3).await;
    assert_eq!(words, "files-continuity-unproven[3..5] 5f ");
}

/// The hub's first event at the return is the last one of the files, which the read passes over, or a later one.
#[tokio::test(start_paused = true)]
async fn the_return_ends_at_another_epoch() {
    let none: &[&[u8]] = &[];
    for epochs in [&[&OLD[..]][..], &[&NEW], none] {
        for (files, silence, same) in [
            (with(&[5, 6]), SECOND * 3, "5f 6f live-at-6 7l "),
            (
                with(&[5]),
                SECOND * 60,
                "5f stalled-at-5 live-position-missing[5..7] 7l ",
            ),
        ] {
            let (mut stage, words) = goes_back([with(&[3, 4])]).await;
            assert_eq!(words, "files-at-3 4f ");
            let is_later = silence > SECOND * 3;
            stage.hub.removes_up_to(if is_later { 6 } else { 5 });
            fails_over(&stage, if is_later { 7..=7 } else { 6..=7 }, epochs);
            stage.shelf.gets(files);
            let words = stage.waits(silence).await;
            if epochs == [&OLD[..]] {
                assert_eq!(words, same);
                continue;
            }
            // Neither a mode change nor a gap item.
            let (events, last) = if is_later { ("5f ", 5) } else { ("5f 6f ", 6) };
            assert_eq!(words, format!("{events}hub"), "{epochs:?}");
            has_met_another_epoch(&mut stage, last).await;
        }
    }
}

/// The hub has nothing as the read goes live. Its first event comes later.
#[tokio::test(start_paused = true)]
async fn the_first_event_behind_the_switch_is_compared_too() {
    for epochs in [OLD, NEW] {
        let (mut stage, words) = goes_back([with(&[3, 4])]).await;
        assert_eq!(words, "files-at-3 4f ");
        stage.hub.removes_up_to(7);
        let words = stage.waits(SECOND * 60).await;
        assert_eq!(words, "stalled-at-4 live-position-missing[4..-] ");
        // The comparison goes over to the next receiver.
        stage.hub.ends(EndingKind::ConnectionFailed, None);
        assert_eq!(stage.waits(SECOND).await, "");
        stage.hub.gets(8, with_epochs(8, &[&epochs]));
        let words = stage.waits(SECOND).await;
        if epochs == OLD {
            assert_eq!(words, "8l ");
            // Only the first one is compared.
            stage.hub.gets(9, with_epochs(9, &[&NEW]));
            assert_eq!(stage.waits(SECOND).await, "9l ");
        } else {
            assert_eq!(words, "hub");
            has_met_another_epoch(&mut stage, 4).await;
        }
    }
}

/// The files go on up to 6, and the hub, which has lost that one, begins with 7 or with 6. In the first case the check leaves the read in the files. The hub's events have these epochs.
async fn comes_to_a_check(is_the_return: bool, epochs: &[&[u8]]) -> Stage {
    let (stage, words) = goes_back([with(&[3, 4])]).await;
    assert_eq!(words, "files-at-3 4f ");
    let first = if is_the_return { 6 } else { 7 };
    stage.hub.removes_up_to(first - 1);
    fails_over(&stage, first..=7, epochs);
    stage.shelf.gets(with(&[5, 6]));
    stage
}

/// What a check by choice has seen of the epoch takes the place of nothing.
#[tokio::test(start_paused = true)]
async fn a_check_that_leaves_the_read_in_the_files_keeps_the_epoch() {
    let none: &[&[u8]] = &[];
    for (at_the_check, at_the_return) in [
        (&[&OLD[..]][..], &[&OLD[..]][..]),
        (&[&NEW], &[&NEW]),
        (&[&NEW], &[&OLD]),
        (&[&OLD], &[&NEW]),
        (none, none),
    ] {
        let mut stage = comes_to_a_check(false, at_the_check).await;
        let openings = stage.hub.openings();
        assert_eq!(stage.waits(SECOND * 3).await, "5f 6f ", "{at_the_check:?}");
        assert!(stage.hub.openings() > openings, "there was no check");
        fails_over(&stage, [7], at_the_return);
        stage.shelf.gets(with(&[7]));
        let words = stage.waits(SECOND * 3).await;
        if at_the_return == [&OLD[..]] {
            assert_eq!(words, "7f live-at-7 ");
        } else {
            assert_eq!(words, "7f hub");
            has_met_another_epoch(&mut stage, 7).await;
        }
    }
}

/// The first check gets no answer, and the next one brings the read back.
#[tokio::test(start_paused = true)]
async fn a_check_without_an_answer_keeps_the_epoch() {
    for (epochs, expected) in [(OLD, "live-at-6 7l "), (NEW, "hub")] {
        let mut stage = comes_to_a_check(true, &[&epochs]).await;
        stage.hub.answers_no_opening();
        let openings = stage.hub.openings();
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "5f 6f ");
        assert!(stage.hub.openings() > openings, "there was no check");
        stage.hub.answers_openings();
        assert_eq!(stage.waits(ANSWER_TIME * 2).await, expected);
    }
}

/// The strategy panics as it hears that the hub has given an event, in a check by choice and at the return. Another epoch comes before that, since a new read has none to compare with.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_panic() {
    let none: &[&[u8]] = &[];
    for is_the_return in [false, true] {
        for epochs in [&[&OLD[..]][..], &[&NEW], none] {
            let mut stage = comes_to_a_check(is_the_return, epochs).await;
            stage.strategy.panics_in(Call::Ended);
            let words = stage.waits(SECOND * 3).await;
            let case = format!("return: {is_the_return}, {epochs:?}");
            if epochs == [&OLD[..]] {
                let switch = if is_the_return { "live-at-6 " } else { "" };
                assert_eq!(words, format!("5f 6f {switch}panic"), "{case}");
            } else {
                assert_eq!(words, "5f 6f hub", "{case}");
                has_met_another_epoch(&mut stage, 6).await;
            }
        }
    }
}

/// The same with no memory for a copy of the hub's event, which is needed since its message can't be read. The hub's read needs the first copy to begin.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_lack_of_memory() {
    let none: &[&[u8]] = &[];
    for is_the_return in [false, true] {
        for epochs in [&[&OLD[..]][..], &[&NEW], none] {
            let mut stage = comes_to_a_check(is_the_return, epochs).await;
            let first = if is_the_return { 6 } else { 7 };
            let unreadable = [with_epochs(first, epochs), vec![0xff]].concat();
            stage.hub.holds_another(first, unreadable);
            has_memory_for_copies(1);
            let words = stage.waits(SECOND * 3).await;
            has_memory_for_copies(usize::MAX);
            let case = format!("return: {is_the_return}, {epochs:?}");
            if epochs == [&OLD[..]] {
                assert_eq!(words, "5f 6f hubs-event", "{case}");
            } else {
                assert_eq!(words, "5f 6f hub", "{case}");
                has_met_another_epoch(&mut stage, 6).await;
            }
        }
    }
}

/// The read waits for the hub at the switch after a stall, and the files are being listed. This happens to them. In the same moment the hub's question ends with this answer, and the hub's first
/// event comes, with these epochs.
async fn at_the_last_listing(happens: fn(&Stage), answer: Answer, epochs: &[&[u8]]) -> Stage {
    let (mut stage, words) = goes_back([with(&[3, 4])]).await;
    assert_eq!(words, "files-at-3 4f ");
    stage.hub.removes_up_to(7);
    while !stage.read.decides_a_switch() {
        assert_eq!(stage.waits(SECOND).await, "");
        assert!(stage.hub.openings() < 20, "no switch has begun");
    }
    stage.hub.answers_no_question();
    stage.shelf.is_silent(true);
    while stage.hub.questions_under_way() == 0 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    happens(&stage);
    stage.shelf.is_silent(false);
    stage.hub.is_told_to_say([answer]);
    stage.hub.answers_questions();
    stage.hub.gets(8, with_epochs(8, epochs));
    stage
}

/// The files end the read at the switch, or a new one goes on and the hub's failed question ends it. The event with another epoch is in hand by then. If nothing ends the read, a new file still
/// takes the place of the switch, and nothing is said.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_what_the_files_bring() {
    type Happens = fn(&Stage);
    let ways: [(Happens, &str); 3] = [
        (|stage| stage.shelf.gets(with(&[5])), "5f "),
        (|stage| stage.shelf.fails(), "storage"),
        // A new one can't be fetched.
        (
            |stage| {
                stage.shelf.gets(with(&[5]));
                stage.shelf.breaks(20, 0, Break::Fails);
            },
            "storage",
        ),
    ];
    let none: &[&[u8]] = &[];
    for (happens, of_the_files) in ways {
        for (answer, same) in [
            (Err(NoRange::TooBusy), of_the_files),
            (Err(NoRange::OutOfMemory), "hub"),
            (Err(a_panic().0), "panic"),
        ] {
            for epochs in [&[&OLD[..]][..], &[&NEW], none] {
                let goes_on = of_the_files == "5f " && matches!(answer, Err(NoRange::TooBusy));
                let is_another = epochs != [&OLD[..]] && !goes_on;
                let mut stage = at_the_last_listing(happens, answer.clone(), epochs).await;
                let words = stage.waits(SECOND / 2).await;
                let expected = if is_another { "hub" } else { same };
                assert_eq!(words, expected, "{answer:?}, {of_the_files}, {epochs:?}");
                if is_another {
                    has_met_another_epoch(&mut stage, 4).await;
                } else if goes_on && epochs != [&OLD[..]] {
                    // It is compared at the next return.
                    assert_eq!(stage.waits(SECOND * 60).await, "hub");
                    has_met_another_epoch(&mut stage, 5).await;
                }
            }
        }
    }
}

/// The new file begins behind a gap, and with an event that can't be used. So it doesn't go on, although its gap item has ended the switch.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_the_error_of_a_file_that_begins_with_a_gap() {
    for (epochs, expected) in [
        (OLD, "known-event-missing[4..7] files"),
        (NEW, "known-event-missing[4..7] hub"),
    ] {
        let begins_badly: fn(&Stage) = |stage| {
            stage.shelf.gets(file(&[json!([7, time_of(7), null])]));
        };
        let busy = Err(NoRange::TooBusy);
        let mut stage = at_the_last_listing(begins_badly, busy, &[&epochs]).await;
        assert_eq!(stage.waits(SECOND / 2).await, expected);
        if epochs == NEW {
            has_met_another_epoch(&mut stage, 4).await;
        }
    }
}

/// The new file begins behind a gap, and brings an event before it ends the read. By then the read had gone on in the files, so the other epoch counts for nothing.
#[tokio::test(start_paused = true)]
async fn behind_an_event_of_a_new_file_its_own_error_comes() {
    for epochs in [OLD, NEW] {
        let ends_badly: fn(&Stage) = |stage| stage.shelf.gets(with(&[7, 3]));
        let busy = Err(NoRange::TooBusy);
        let mut stage = at_the_last_listing(ends_badly, busy, &[&epochs]).await;
        let words = stage.waits(SECOND / 2).await;
        assert_eq!(words, "known-event-missing[4..7] 7f files");
    }
}

/// The hub has another event under the number of the files' last one, and a check says so. If the strategy panics in that check, or the switch comes, the read ends.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_mismatch() {
    for epochs in [OLD, NEW] {
        for panics in [false, true] {
            let mut stage = comes_to_a_check(true, &[&epochs]).await;
            let another = message_of(6, time_of(6) + 1, "6", &[&epochs]);
            stage.hub.holds_another(6, another);
            if panics {
                stage.strategy.panics_in(Call::Ended);
            }
            let words = stage.waits(SECOND * 3).await;
            let expected = match (epochs, panics) {
                (_, false) => "5f 6f position-mismatch[6..-] ",
                (OLD, true) => "5f 6f position-mismatch[6..-] panic",
                (_, true) => "5f 6f hub",
            };
            assert_eq!(words, expected);
            if !panics {
                stage.hub.removes_up_to(6);
                assert_eq!(stage.waits(SECOND * 60).await, "hub");
            }
            if epochs == NEW {
                has_met_another_epoch(&mut stage, 6).await;
            } else if !panics {
                assert!(matches!(
                    stage.error,
                    Some(JoinedReadError::Hub(LiveReadError::PositionMismatch(_)))
                ));
            }
        }
    }
}

/// It names both events and both epochs, and no offset.
#[tokio::test(start_paused = true)]
async fn the_error_names_both_events() {
    for (epochs, found) in [(&[&NEW[..]][..], "(epoch 0)"), (&[], "(no epoch)")] {
        let (mut stage, _) = goes_back([with(&[3, 4])]).await;
        stage.hub.removes_up_to(6);
        fails_over(&stage, [7], epochs);
        assert_eq!(stage.waits(SECOND * 60).await, "hub");
        let error = stage.error();
        let (left, back) = error.split_once(", and has found ").unwrap();
        assert!(left.contains("the sequence number 6,"), "{error}");
        assert!(left.ends_with("(epoch -1)"), "{error}");
        assert!(back.contains("the sequence number 7,"), "{error}");
        assert!(back.ends_with(found), "{error}");
    }
}

/// The offset, the number or the time of the hub's first event can't be used, in a check by choice and at the return. Such a check ends nothing. With the same epoch, the event's own error
/// ends the read at last, and a new read can meet that again. The other epoch it can't, so that comes in its place.
#[tokio::test(start_paused = true)]
async fn the_epoch_counts_also_if_the_event_cannot_be_used() {
    let none: &[&[u8]] = &[];
    for (is_the_return, hidden, same) in [
        (
            false,
            "x-opt-offset",
            "stalled-at-6 live-position-missing[6..7] hubs-event",
        ),
        (false, "x-opt-sequence-number", "hubs-event"),
        (
            false,
            "x-opt-enqueued-time",
            "stalled-at-6 live-position-missing[6..-] hubs-event",
        ),
        (true, "x-opt-offset", "hubs-event"),
        (true, "x-opt-sequence-number", "hubs-event"),
        (true, "x-opt-enqueued-time", "hubs-event"),
    ] {
        for epochs in [&[&OLD[..]][..], &[&NEW], none] {
            let mut stage = comes_to_a_check(is_the_return, epochs).await;
            let first = if is_the_return { 6 } else { 7 };
            let unusable = without(hidden, with_epochs(first, epochs));
            stage.hub.holds_another(first, unusable);
            let openings = stage.hub.openings();
            let case = format!("return: {is_the_return}, {hidden}, {epochs:?}");
            assert_eq!(stage.waits(SECOND * 3).await, "5f 6f ", "{case}");
            assert!(stage.hub.openings() > openings, "there was no check");
            let words = stage.waits(SECOND * 60).await;
            if epochs == [&OLD[..]] {
                assert_eq!(words, same, "{case}");
            } else {
                assert_eq!(words, "hub", "{case}");
                assert!(stage.error().ends_with(if epochs.is_empty() {
                    "an event whose place can't be used (no epoch)"
                } else {
                    "an event whose place can't be used (epoch 0)"
                }));
                has_met_another_epoch(&mut stage, 6).await;
            }
        }
    }
}

/// The hub's first event can't be used, and the strategy panics at it. Of the event's own error and the panic, the panic comes. Another epoch comes before both.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_panic_at_an_unusable_event() {
    for (epochs, expected) in [(OLD, "5f 6f panic"), (NEW, "5f 6f hub")] {
        let mut stage = comes_to_a_check(true, &[&epochs]).await;
        let unusable = without("x-opt-offset", with_epochs(6, &[&epochs]));
        stage.hub.holds_another(6, unusable);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.waits(SECOND * 3).await, expected);
    }
}

/// The program is away for long behind the switch. By then the connection counts as repaired, and the strategy panics as it hears of that. The hub's first event has come meanwhile.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_panic_at_a_late_repair() {
    for (epochs, expected) in [(OLD, "panic"), (NEW, "hub")] {
        let (mut stage, _) = goes_back([with(&[3, 4])]).await;
        stage.hub.removes_up_to(7);
        let words = stage.waits(SECOND * 60).await;
        assert_eq!(words, "stalled-at-4 live-position-missing[4..-] ");
        stage.hub.ends(EndingKind::ConnectionFailed, None);
        assert_eq!(stage.waits(SECOND).await, "");
        tokio::time::advance(SECOND * 31).await;
        stage.hub.gets(8, with_epochs(8, &[&epochs]));
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.waits(SECOND).await, expected);
        if epochs == NEW {
            has_met_another_epoch(&mut stage, 4).await;
        }
    }
}

/// The hub begins with a lower number than it was asked for, and the strategy panics at that. The number alone would leave the read in the files, and the panic ends it.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_panic_that_gave_way_to_a_lower_number() {
    for (epochs, expected) in [(OLD, "5f 6f panic"), (NEW, "5f 6f hub")] {
        let mut stage = comes_to_a_check(true, &[&epochs]).await;
        stage.hub.holds_another(6, with_epochs(5, &[&epochs]));
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.waits(SECOND * 3).await, expected);
        if epochs == NEW {
            has_met_another_epoch(&mut stage, 6).await;
        }
    }
}

/// The read is live again, and the hub is silent, so it is asked. The strategy panics over the question, and in that moment the hub's first event comes.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_a_failed_question_behind_the_switch() {
    for (epochs, expected) in [(OLD, "8l panic"), (NEW, "hub")] {
        let (mut stage, _) = goes_back([with(&[3, 4])]).await;
        stage.hub.removes_up_to(7);
        let words = stage.waits(SECOND * 60).await;
        assert_eq!(words, "stalled-at-4 live-position-missing[4..-] ");
        stage.hub.answers_no_question();
        for _ in 0..90 {
            if stage.hub.questions_under_way() == 0 {
                assert_eq!(stage.waits(SECOND).await, "");
            }
        }
        assert_eq!(stage.hub.questions_under_way(), 1);
        stage.hub.is_told_to_say([Err(a_panic().0)]);
        stage.hub.answers_questions();
        stage.hub.gets(8, with_epochs(8, &[&epochs]));
        assert_eq!(stage.waits(SECOND).await, expected);
        if epochs == NEW {
            has_met_another_epoch(&mut stage, 4).await;
        }
    }
}

/// The hub's first event comes at the switch after a stall, and has no number that can be used. So the switch ends with the hub's read.
#[tokio::test(start_paused = true)]
async fn another_epoch_comes_before_the_end_of_a_switch() {
    for (epochs, expected) in [(OLD, "hubs-event"), (NEW, "hub")] {
        let (mut stage, _) = goes_back([with(&[3, 4])]).await;
        stage.hub.removes_up_to(7);
        while !stage.read.decides_a_switch() {
            assert_eq!(stage.waits(SECOND).await, "");
            assert!(stage.hub.openings() < 20, "no switch has begun");
        }
        let unusable = without("x-opt-sequence-number", with_epochs(8, &[&epochs]));
        stage.hub.gets(8, unusable);
        assert_eq!(stage.waits(SECOND / 2).await, expected);
        if epochs == NEW {
            has_met_another_epoch(&mut stage, 4).await;
        }
    }
}

/// The hub gives it only once the read is live again.
#[tokio::test(start_paused = true)]
async fn the_epoch_of_an_unusable_event_counts_behind_the_switch_too() {
    for (epochs, expected) in [(OLD, "hubs-event"), (NEW, "hub")] {
        let (mut stage, _) = goes_back([with(&[3, 4])]).await;
        stage.hub.removes_up_to(7);
        let words = stage.waits(SECOND * 60).await;
        assert_eq!(words, "stalled-at-4 live-position-missing[4..-] ");
        let unusable = without("x-opt-offset", with_epochs(8, &[&epochs]));
        stage.hub.gets(8, unusable);
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

/// The message has no such annotation.
fn without(name: &str, mut message: Vec<u8>) -> Vec<u8> {
    // The name of the epoch begins with that of the number, so the length in front of it counts.
    let encoded = [&[u8::try_from(name.len()).unwrap()], name.as_bytes()].concat();
    let mut places = 0..message.len();
    let at = (places.find(|&at| message[at..].starts_with(&encoded))).unwrap();
    message[at + 1] = b'y';
    message
}

/// An offset of the hub's own tells nothing here: the event at the return has another one than in the files, and the same epoch.
#[tokio::test(start_paused = true)]
async fn another_offset_at_the_return_is_no_other_epoch() {
    let (mut stage, words) = goes_back([with(&[3, 4])]).await;
    assert_eq!(words, "files-at-3 4f ");
    let another = message_of(6, time_of(6), "another", &[&OLD]);
    stage.hub.holds_another(6, another);
    stage.shelf.gets(with(&[5, 6]));
    let words = stage.waits(SECOND * 3).await;
    assert_eq!(words, "5f 6f live-at-6 position-unproven[6..-] 7l ");
}

/// A read that never was in the hub has nothing to compare with, and messages without an epoch are no fault.
#[tokio::test(start_paused = true)]
async fn a_read_from_the_files_compares_no_epoch() {
    let files = [json!({ "blocks": [[event(2), event(3)]], "fault": null })];
    let mut stage = Stage::reads(files, [0, 3], |later, hub, access| {
        JoinedRead::new(later, hub, 10, TIMES, access)
    });
    stage.hub.removes_up_to(1);
    stage.hub.gets(4, with_epochs(4, &[&NEW]));
    stage.hub.gets(5, message(5));
    assert_eq!(stage.now().await, "2f 3f live-at-3 4l 5l ");
}
