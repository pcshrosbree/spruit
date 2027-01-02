//! What a live read does as the hub loses its last event: it looks into the files. `way_back_tests.rs` has the rules for what follows from that.
//!
//! In most of these tests, event 3 is the last one as the link breaks. 4 to 7 come, and the hub keeps 6 and 7. None of these messages has an epoch, so the read
//! never goes to the files. What they have shown can only bring a gap item. `way_back_read_tests.rs` has the reads that do.

use std::time::Duration;

use serde_json::{Value, json};

use super::joined_number_tests::{ANSWER_TIME, SECOND, Stage, TIMES};
use super::made_files::FileMaker;
use super::shelf::{Answers, Break};
use crate::live::hub::EndingKind;
use crate::live::live_read::LiveReadError;
use crate::live::reader::{LiveError, has_memory_for_copies};
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of, without_an_offset};
use crate::live::tests::strategies::Call;
use crate::partition::joined_read::{JoinedRead, JoinedReadError};
use crate::partition::known_events::KnownEvent;
use crate::partition::listed_file::Unavailable;
use crate::partition::tests::join_tests::at;
use crate::partition::way_back::WayBack;
use crate::retry::run::RequestError;
use crate::storage::partition_files::NotFetched;

const STAYS: &str = "live-position-missing[3..6] 6l 7l ";
const NOTHING_TO_REMEMBER: WayBack = WayBack::StaysLive { remembers: None };
/// More than ten seconds.
const MUCH: i64 = 10_001;

fn event(number: i64) -> Value {
    json!([number, time_of(number), number.to_string()])
}

fn later_by(number: i64, milliseconds: i64) -> Value {
    json!([number, time_of(number) + milliseconds, "another"])
}

fn without_offset(number: i64) -> Value {
    json!([number, time_of(number), null])
}

fn file(events: &[Value]) -> Result<Vec<u8>, Unavailable> {
    FileMaker::new().make(&json!({ "blocks": [events], "fault": null }))
}

fn with(numbers: &[i64]) -> Result<Vec<u8>, Unavailable> {
    let events: Vec<_> = numbers.iter().map(|number| event(*number)).collect();
    file(&events)
}

fn no_memory() -> NotFetched {
    let too_much = Vec::<u8>::new().try_reserve(usize::MAX);
    NotFetched::NoMemory(too_much.unwrap_err())
}

fn remembers(number: i64) -> WayBack {
    WayBack::StaysLive {
        remembers: Some(KnownEvent::Event(at(number, time_of(number)))),
    }
}

/// A read that began in the hub, since there were no files. It has had 0 to 3.
async fn live() -> Stage {
    let mut stage = Stage::reads([], [0, 3], |later, hub, access| {
        JoinedRead::new(later, hub, 10, TIMES, access)
    });
    assert_eq!(stage.now().await, "0l 1l 2l 3l ");
    stage
}

/// The link breaks, and the hub goes on with 6.
fn loses_its_place(stage: &Stage) {
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    for number in 4..=7 {
        stage.hub.gets(number, message(number));
    }
    stage.hub.removes_up_to(5);
}

/// The same with these files. What comes, and what the look has said.
async fn looks_into(
    files: impl IntoIterator<Item = Result<Vec<u8>, Unavailable>>,
) -> (Stage, String) {
    let mut stage = live().await;
    for file in files {
        stage.shelf.gets(file);
    }
    loses_its_place(&stage);
    let words = stage.waits(SECOND).await;
    (stage, words)
}

#[tokio::test(start_paused = true)]
async fn the_look_finds_what_the_files_have() {
    let another = |is_much_later| WayBack::AnotherEvent { is_much_later };
    let of_another_offset = json!([3, time_of(3), "another"]);
    let cases = [
        (vec![], NOTHING_TO_REMEMBER),
        (vec![with(&[1, 2])], NOTHING_TO_REMEMBER),
        // They have 3.
        (vec![with(&[2, 3, 4, 5, 6])], WayBack::ToTheFiles),
        (vec![with(&[2, 3]), with(&[4])], WayBack::ToTheFiles),
        (vec![with(&[2, 3])], WayBack::ToTheFiles),
        (
            vec![file(&[of_another_offset, event(4)])],
            WayBack::ToTheFiles,
        ),
        (vec![with(&[2, 3, 7])], remembers(7)),
        (vec![with(&[2, 3]), with(&[7])], remembers(7)),
        // They lack it.
        (vec![with(&[1, 2]), with(&[5, 6])], WayBack::ToTheFiles),
        (vec![with(&[7, 8])], remembers(7)),
        (vec![with(&[6, 7])], NOTHING_TO_REMEMBER),
        (vec![file(&[later_by(6, 1)])], WayBack::TwoEvents),
        // They show another history.
        (vec![file(&[later_by(3, 1)])], another(false)),
        (vec![file(&[later_by(3, MUCH)])], another(true)),
        (vec![file(&[later_by(1, MUCH + 2)])], WayBack::HasBegunAgain),
    ];
    for (files, expected) in cases {
        let count = files.len();
        let (stage, words) = looks_into(files).await;
        // They have another 6 than the hub, and no item covers that one (decision 0191, point 6).
        let stays = if expected == WayBack::TwoEvents {
            "live-position-missing[3..6] known-event-missing[3..6] 6l 7l "
        } else {
            STAYS
        };
        assert_eq!(words, stays, "{count} files, {expected:?}");
        assert_eq!(stage.read.last_way_back, Some(expected));
        assert_eq!(stage.shelf.listings(), 1);
        // The receiver from after the break is still the one.
        assert_eq!((stage.hub.openings(), stage.hub.still_open()), (2, 1));
    }
}

/// The files have 8, which the hub never gives.
#[tokio::test(start_paused = true)]
async fn the_stream_does_not_go_past_an_event_of_the_files_without_a_word() {
    for (files, is_shown) in [
        (vec![with(&[3, 8])], true),
        (vec![with(&[8])], true),
        // Its offset can't be used. In the second case, an item between the two files names it first.
        (vec![file(&[event(3), without_offset(8)])], true),
        (vec![with(&[3]), file(&[without_offset(8)])], true),
        (vec![with(&[3])], false),
    ] {
        let (mut stage, words) = looks_into(files).await;
        assert_eq!(words, STAYS);
        stage.hub.gets(9, message(9));
        let expected = if is_shown {
            "known-event-missing[7..9] 9l "
        } else {
            "9l "
        };
        assert_eq!(stage.waits(SECOND).await, expected);
    }
}

/// The files have an 8 whose offset can't be used, in one block with 3 and in a file of its own. The hub's 8 is that event if it has the same time. If the files' time can't be used either, the number
/// alone decides.
#[tokio::test(start_paused = true)]
async fn another_event_of_the_hub_under_the_number_of_an_unusable_one_is_told() {
    let without_a_time = json!([8, null, "8"]);
    for (is_later, is_told) in [(false, false), (true, true)] {
        for files in [
            vec![file(&[event(3), without_offset(8)])],
            vec![with(&[3]), file(&[without_offset(8)])],
        ] {
            let (mut stage, words) = looks_into(files).await;
            assert_eq!(words, STAYS);
            let time = time_of(8) + i64::from(is_later);
            stage.hub.gets(8, message_with(8, time, "8"));
            let expected = if is_told {
                "known-event-missing[7..8] 8l "
            } else {
                "8l "
            };
            assert_eq!(stage.waits(SECOND).await, expected);
        }
        let (mut stage, words) = looks_into([file(&[event(3), without_a_time.clone()])]).await;
        assert_eq!(words, STAYS);
        stage.hub.gets(8, message_with(8, time_of(8) + 1, "8"));
        assert_eq!(stage.waits(SECOND).await, "8l ");
    }
}

/// The files have an 8 whose offset can't be used, and behind that, they are only searched for the place where a new read could start. The look doesn't wait for that, so it has seen the 8 also if
/// nothing more comes.
#[tokio::test(start_paused = true)]
async fn an_unusable_event_counts_also_if_the_files_bring_nothing_behind_it() {
    // The first request brings the file with 9, where 3 isn't, the second one that with 3 and 8, and the third one that with 9 again.
    for (fetches, knows_it) in [(1, false), (2, true), (3, true)] {
        let mut stage = live().await;
        stage.shelf.gets(file(&[event(3), without_offset(8)]));
        stage.shelf.gets(with(&[9]));
        stage.shelf.gives_parts_of(10_000);
        stage.shelf.answers_so_many_fetches(fetches);
        loses_its_place(&stage);
        let words = stage.waits(SECOND).await;
        assert_eq!(words, if knows_it { STAYS } else { "" }, "{fetches}");
        let words = stage.waits(ANSWER_TIME).await;
        assert_eq!(words, if knows_it { "" } else { STAYS }, "{fetches}");
        stage.hub.gets(8, message_with(8, time_of(8) + 1, "8"));
        let expected = if knows_it {
            "known-event-missing[7..8] 8l "
        } else {
            "8l "
        };
        assert_eq!(stage.waits(SECOND).await, expected, "{fetches}");
    }
}

/// A request brings all that the look needs, and then it fails. The failure of the strategy and the lack of memory end the read all the same, whatever the files have shown.
#[tokio::test(start_paused = true)]
async fn a_failure_behind_what_the_look_needs_is_not_lost() {
    for blocks in [
        // They have 3, and their next event comes before the hub's, or behind it.
        json!([[event(3), event(4)], [event(5)]]),
        json!([[event(3), event(8)], [event(9)]]),
        // They lack it.
        json!([[event(5)], [event(6)]]),
        json!([[event(7)], [event(8)]]),
    ] {
        for (with, expected) in [
            (Break::Fails, None),
            (Break::Panics, Some("storage")),
            (Break::LacksMemory, Some("storage")),
        ] {
            let mut stage = live().await;
            let whole = FileMaker::new().make(&json!({ "blocks": blocks, "fault": null }));
            stage.shelf.gets(whole);
            stage.shelf.gives_parts_of(10_000);
            let cut = stage.shelf.length(10) - 20;
            stage.shelf.breaks(10, cut, with);
            loses_its_place(&stage);
            let words = stage.waits(SECOND).await;
            assert_eq!(words, expected.unwrap_or(STAYS), "{blocks}");
        }
    }
}

/// The search comes to the last file first. That begins behind 3, so it needs no more of it, and goes on to the one before. But the request for the last file has ended with the failure. So the other
/// one isn't asked for, and it makes no difference that its request would fail or hang.
#[tokio::test(start_paused = true)]
async fn a_failure_at_a_file_that_the_search_would_leave_ends_the_look_at_once() {
    for (with_it, ends) in [
        (Break::Fails, false),
        (Break::Panics, true),
        (Break::LacksMemory, true),
    ] {
        for earlier in [&[3, 8][..], &[3, 4], &[1, 2]] {
            for other in ["comes", "fails", "hangs"] {
                let mut stage = live().await;
                stage.shelf.gets(with(earlier));
                let last = json!({ "blocks": [[event(9)], [event(10)]], "fault": null });
                stage.shelf.gets(FileMaker::new().make(&last));
                stage.shelf.gives_parts_of(10_000);
                let cut = stage.shelf.length(20) - 20;
                stage.shelf.breaks(20, cut, with_it);
                match other {
                    "fails" => stage.shelf.answers_by(
                        vec![Answers {
                            second: 10,
                            bytes: 0..1,
                            fails: None,
                            with: None,
                        }],
                        None,
                    ),
                    "hangs" => stage.shelf.answers_so_many_fetches(1),
                    _ => {}
                }
                loses_its_place(&stage);
                let words = stage.waits(SECOND).await + &stage.waits(ANSWER_TIME).await;
                let expected = if ends { "storage" } else { STAYS };
                assert_eq!(words, expected, "{earlier:?} {other}");
                let asked_for_it = stage.shelf.fetched().iter().any(|name| name == "10.avro");
                assert_eq!(asked_for_it, !ends, "{earlier:?} {other}");
            }
        }
    }
}

/// The search asks for the last file, then for the one before, which has 3. What is behind that is in the last file, so the look asks for it again. This request brings the next event, and ends with
/// the failure.
#[tokio::test(start_paused = true)]
async fn a_failure_behind_the_found_event_ends_the_look() {
    for (with_it, expected) in [
        (Break::Fails, STAYS),
        (Break::Panics, "storage"),
        (Break::LacksMemory, "storage"),
    ] {
        let mut stage = live().await;
        stage.shelf.gets(with(&[3]));
        let last = json!({ "blocks": [[event(8)], [event(9)]], "fault": null });
        stage.shelf.gets(FileMaker::new().make(&last));
        stage.shelf.gives_parts_of(10_000);
        stage.shelf.answers_so_many_fetches(2);
        loses_its_place(&stage);
        assert_eq!(stage.waits(SECOND).await, "");
        let cut = stage.shelf.length(20) - 20;
        stage.shelf.breaks(20, cut, with_it);
        stage.shelf.answers_so_many_fetches(3);
        assert_eq!(stage.waits(SECOND).await, expected, "{with_it:?}");
        let asked = stage.shelf.fetched();
        assert!(asked.ends_with(&["20.avro", "10.avro", "20.avro"].map(str::to_owned)));
    }
}

/// The files contradict the last event or themselves, and the request that brings this ends with the failure. The reader knows of that before it makes events from the bytes (decision 0200, point 3),
/// so the failure comes alone. Any other failure leaves the read live.
#[tokio::test(start_paused = true)]
async fn what_contradicts_the_files_hides_no_failure() {
    for blocks in [
        json!([[later_by(3, 1), event(4)], [event(5)]]),
        json!([[later_by(1, MUCH + 2)], [later_by(2, MUCH + 2)]]),
        // A number that doesn't rise, behind 3 and before the search has come to it.
        json!([[event(3), event(2)], [event(5)]]),
        json!([[event(2), event(1)], [event(5)]]),
        json!([[event(2), event(1), event(4)], [event(5)]]),
    ] {
        for (with, expected) in [
            (Break::Fails, STAYS),
            (Break::Panics, "storage"),
            (Break::LacksMemory, "storage"),
        ] {
            let mut stage = live().await;
            let whole = FileMaker::new().make(&json!({ "blocks": blocks, "fault": null }));
            stage.shelf.gets(whole);
            stage.shelf.gives_parts_of(10_000);
            let cut = stage.shelf.length(10) - 20;
            stage.shelf.breaks(10, cut, with);
            loses_its_place(&stage);
            let words = stage.waits(SECOND).await;
            assert_eq!(words, expected, "{blocks}");
        }
    }
}

/// It began in the files. Behind the switch, the hub has given nothing new, or event 4.
#[tokio::test(start_paused = true)]
async fn files_without_news_do_not_take_a_read_back_that_has_just_come_from_them() {
    for has_given in [false, true] {
        let files = [json!({ "blocks": [[event(2), event(3)]], "fault": null })];
        let mut stage = Stage::reads(files, [0, 3], |later, hub, access| {
            JoinedRead::new(later, hub, 10, TIMES, access)
        });
        // The hub has lost 0 and 1, so the read begins in the files.
        stage.hub.removes_up_to(1);
        assert_eq!(stage.now().await, "2f 3f live-at-3 ");
        let mut last = 3;
        if has_given {
            stage.hub.gets(4, message(4));
            assert_eq!(stage.now().await, "4l ");
            stage.shelf.gets(with(&[4]));
            last = 4;
        }
        stage.hub.ends(EndingKind::ConnectionFailed, None);
        for number in last + 1..=7 {
            stage.hub.gets(number, message(number));
        }
        stage.hub.removes_up_to(5);
        let words = stage.waits(SECOND).await;
        assert_eq!(words, format!("live-position-missing[{last}..6] 6l 7l "));
        let expected = if has_given {
            WayBack::ToTheFiles
        } else {
            NOTHING_TO_REMEMBER
        };
        assert_eq!(stage.read.last_way_back, Some(expected));
    }
}

/// Storage hangs at the list, or at a file. Meanwhile nothing more comes from the hub than what it had sent.
#[tokio::test(start_paused = true)]
async fn a_look_that_hangs_gives_up_after_the_answer_time() {
    for hangs_at_a_file in [false, true] {
        let mut stage = live().await;
        stage.shelf.gets(with(&[3, 4]));
        if hangs_at_a_file {
            stage.shelf.answers_for_so_many_later_files(0);
        } else {
            stage.shelf.is_silent(true);
        }
        loses_its_place(&stage);
        assert_eq!(stage.waits(SECOND).await, "");
        let sent = stage.hub.sent();
        for number in 8..500 {
            stage.hub.gets(number, message(number));
        }
        assert_eq!(stage.waits(ANSWER_TIME - SECOND * 2).await, "");
        assert!(stage.hub.sent() <= sent + 100, "no more than it may send");
        let words = stage.waits(SECOND * 2).await;
        assert!(words.starts_with(STAYS), "{words}");
        assert!(words.ends_with(" 499l "), "{words}");
        assert_eq!(stage.read.last_way_back, None);
    }
}

/// The list comes after six seconds, and no file does. If the list had been there for long, the request for the file still has all of its time.
#[tokio::test(start_paused = true)]
async fn each_progress_gives_the_look_the_answer_time_anew() {
    for hides_progress in [false, true] {
        let mut stage = live().await;
        stage.shelf.gets(with(&[3, 4]));
        stage.shelf.answers_for_so_many_later_files(0);
        stage.shelf.is_silent(true);
        if hides_progress {
            stage.shelf.brings_bytes();
            stage.shelf.hides_progress();
        }
        loses_its_place(&stage);
        assert_eq!(stage.waits(SECOND * 6).await, "");
        stage.shelf.is_silent(false);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        assert_eq!(stage.waits(SECOND * 2).await, STAYS);
        assert_eq!(stage.read.last_way_back, None);
    }
}

/// A part comes slowly, and never whole.
#[tokio::test(start_paused = true)]
async fn the_look_waits_while_bytes_of_a_part_come() {
    let mut stage = live().await;
    stage.shelf.gets(with(&[3, 4]));
    stage.shelf.answers_for_so_many_later_files(0);
    loses_its_place(&stage);
    for _ in 0..4 {
        assert_eq!(stage.waits(SECOND * 6).await, "");
        stage.shelf.brings_bytes();
    }
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND * 2).await, STAYS);
    assert_eq!(stage.read.last_way_back, None);
}

/// The same in one call, which nobody drops.
#[tokio::test(start_paused = true)]
async fn one_long_wait_goes_on_while_bytes_of_a_part_come() {
    let mut stage = live().await;
    stage.shelf.gets(with(&[3, 4]));
    stage.shelf.answers_for_so_many_later_files(0);
    loses_its_place(&stage);
    let shelf = stage.shelf.clone();
    let comes_slowly = async move {
        for _ in 0..4 {
            tokio::time::sleep(SECOND * 6).await;
            shelf.brings_bytes();
        }
    };
    let (words, ()) = tokio::join!(
        stage.waits(SECOND * 24 + ANSWER_TIME - SECOND),
        comes_slowly
    );
    assert_eq!(words, "");
    assert_eq!(stage.waits(SECOND * 2).await, STAYS);
}

/// Each call of the program is dropped after a moment.
#[tokio::test(start_paused = true)]
async fn a_look_goes_on_over_dropped_calls() {
    let mut stage = live().await;
    stage.shelf.gets(with(&[3, 4]));
    stage.shelf.is_silent(true);
    loses_its_place(&stage);
    for _ in 0..8 {
        assert_eq!(stage.waits(Duration::from_millis(500)).await, "");
    }
    stage.shelf.is_silent(false);
    assert_eq!(stage.now().await, STAYS);
    assert_eq!(stage.read.last_way_back, Some(WayBack::ToTheFiles));
    assert_eq!(stage.shelf.listings(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_look_that_fails_leaves_the_read_live() {
    for way in ["every request", "a part", "a change", "a damaged file"] {
        let mut stage = live().await;
        match way {
            "a damaged file" => stage.shelf.gets(Err(Unavailable::InArchiveTier)),
            _ => stage.shelf.gets(with(&[3, 4])),
        }
        match way {
            "every request" => stage.shelf.fails(),
            "a part" => stage.shelf.breaks(10, 0, Break::Fails),
            "a change" => stage.shelf.breaks(10, 0, Break::Changed),
            _ => {}
        }
        loses_its_place(&stage);
        assert_eq!(stage.waits(SECOND).await, STAYS, "{way}");
        let way_back = stage.read.last_way_back;
        assert!(
            matches!(way_back, None | Some(NOTHING_TO_REMEMBER)),
            "{way}"
        );
        // The read goes on as if there had been no look.
        stage.hub.gets(8, message(8));
        assert_eq!(stage.waits(SECOND).await, "8l ", "{way}");
    }
}

/// It can hide 3, or what comes in front of 5. So nobody can go on with 5, but it has been seen.
#[tokio::test(start_paused = true)]
async fn behind_a_damaged_file_the_files_cannot_go_on() {
    for (next, expected) in [
        (5, remembers(5)),
        // Nothing fits between 3 and 4.
        (4, WayBack::ToTheFiles),
    ] {
        let files = [Err(Unavailable::InArchiveTier), with(&[next])];
        let (stage, words) = looks_into(files).await;
        assert_eq!(words, STAYS);
        assert_eq!(stage.read.last_way_back, Some(expected), "{next}");
    }
}

#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_for_storage_ends_the_read() {
    let mut stage = live().await;
    stage.shelf.fails_with(|| {
        let panic = a_panic().1.take().unwrap();
        NotFetched::Request(RequestError::StrategyPanicked(panic))
    });
    loses_its_place(&stage);
    assert_eq!(stage.waits(SECOND).await, "storage");
    assert!(matches!(
        stage.error,
        Some(JoinedReadError::Storage(NotFetched::Request(
            RequestError::StrategyPanicked(_)
        )))
    ));
    assert!(stage.read.next().await.is_none());
    assert_eq!(stage.hub.still_open(), 0);
}

/// The gap item doesn't come then: a new read from the same place meets the loss again.
#[tokio::test(start_paused = true)]
async fn a_lack_of_memory_ends_the_read_alone() {
    for is_unusable in [false, true] {
        let mut stage = live().await;
        stage.shelf.fails_with(no_memory);
        if is_unusable {
            // The error of the hub's next event waits. It gives way.
            stage.hub.ends(EndingKind::ConnectionFailed, None);
            stage.hub.gets(4, message(4));
            stage.hub.gets(5, without_an_offset(5));
            stage.hub.removes_up_to(4);
        } else {
            loses_its_place(&stage);
        }
        assert_eq!(stage.waits(SECOND).await, "storage");
        assert!(matches!(
            stage.error,
            Some(JoinedReadError::Storage(NotFetched::NoMemory(_)))
        ));
        assert!(stage.read.next().await.is_none());
    }
}

/// The strategy panics as it hears of the event with which the hub goes past the last one. So the read ends before the look, and the item isn't due (decision 0200, point 6). A new read from
/// the same place meets the loss again.
#[tokio::test(start_paused = true)]
async fn a_panic_at_the_loss_itself_ends_the_read_before_the_look() {
    let mut stage = live().await;
    stage.shelf.gets(with(&[3, 4]));
    loses_its_place(&stage);
    stage.strategy.panics_in(Call::Ended);
    assert_eq!(stage.waits(SECOND).await, "panic");
    assert_eq!(stage.shelf.listings(), 0);
    assert_eq!(stage.read.last_way_back, None);
    assert!(stage.read.next().await.is_none());
}

/// There is no memory for the copy of the last event, and without that the look can't begin. If the strategy has panicked too, that comes.
#[tokio::test(start_paused = true)]
async fn without_memory_for_the_last_event_the_read_ends_before_the_look() {
    for panics in [false, true] {
        let mut stage = live().await;
        loses_its_place(&stage);
        has_memory_for_copies(1);
        if panics {
            stage.strategy.panics_in(Call::Ended);
        }
        let words = stage.waits(SECOND).await;
        has_memory_for_copies(usize::MAX);
        if panics {
            assert_eq!(words, "panic");
        } else {
            assert_eq!(words, "hubs-event");
            assert!(matches!(
                stage.error,
                Some(JoinedReadError::Hub(LiveReadError::Message(
                    LiveError::Memory(_)
                )))
            ));
        }
        assert_eq!(stage.shelf.listings(), 0);
        assert!(stage.read.next().await.is_none());
    }
}

/// Nothing comes after the break, so the hub is asked, and the strategy panics. In that moment the next events arrive.
#[tokio::test(start_paused = true)]
async fn a_failure_of_the_strategy_from_before_the_look_stays() {
    for lacks_memory in [false, true] {
        let mut stage = live().await;
        stage.hub.answers_no_question();
        stage.hub.brings(Some(3));
        loses_its_place(&stage);
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
        let (failure, panic) = a_panic();
        stage.hub.is_told_to_say([Err(failure)]);
        stage.hub.answers_questions();
        if lacks_memory {
            stage.shelf.fails_with(no_memory);
        }
        stage.hub.brings(None);
        stage.hub.gets(8, message(8));
        let words = stage.waits(SECOND).await;
        let expected = if lacks_memory {
            "panic"
        } else {
            "live-position-missing[3..6] 6l 7l 8l panic"
        };
        assert_eq!(words, expected);
        assert!(matches!(
            stage.error,
            Some(JoinedReadError::Hub(LiveReadError::StrategyPanicked(ref this))) if *this == panic
        ));
    }
}

/// The hub's next event ends the read, so it holds the files back at nothing.
#[tokio::test(start_paused = true)]
async fn a_next_event_of_the_hub_that_cannot_be_used_is_looked_at_too() {
    let mut stage = live().await;
    stage.shelf.gets(with(&[3, 8]));
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    for number in 4..=5 {
        stage.hub.gets(number, message(number));
    }
    stage.hub.gets(6, without_an_offset(6));
    stage.hub.removes_up_to(5);
    let words = stage.waits(SECOND).await;
    assert_eq!(words, "live-position-missing[3..6] hubs-event");
    assert_eq!(stage.read.last_way_back, Some(WayBack::ToTheFiles));
}

#[tokio::test(start_paused = true)]
async fn a_break_without_a_loss_lists_no_file() {
    let mut stage = live().await;
    stage.shelf.gets(with(&[3, 4]));
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    stage.hub.gets(4, message(4));
    assert_eq!(stage.waits(SECOND).await, "4l ");
    assert_eq!(stage.shelf.listings(), 0);
    assert_eq!(stage.read.last_way_back, None);
}
