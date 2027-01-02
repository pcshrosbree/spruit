//! A read of the files and the hub that starts at or after an offset, up to its first event (ITEM-19, decisions 0055, 0119, 0172 and 0190). The shared cases show
//! the rest.
//!
//! The offset of each event is its number, if a test doesn't say otherwise.

use std::time::Duration;

use serde_json::{Value, json};

use super::at_the_end_tests::with;
use super::joined_number_tests::{
    ANSWER_TIME, SECOND, Stage, TIMES, event, without_a_time, written,
};
use super::shelf::Break;
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Step};
use crate::live::live_read::{HubsWord, LiveReadError, OffsetStart};
use crate::live::tests::messages::{message, message_with, time_of, unreadable, without_an_offset};
use crate::live::tests::strategies::Call;
use crate::partition::GapReason;
use crate::partition::files_error::FilesError;
use crate::partition::joined_read::{JoinedItem, JoinedRead, JoinedReadError};
use crate::partition::listed_file::Unavailable;

const TIME: Option<i64> = None;
/// Long enough for the silence of the files, and too short for one of the hub behind it.
const UNTIL_THE_SWITCH: Duration = Duration::from_secs(60);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Begins {
    At,
    After,
}
use Begins::{After, At};

/// A file with one block.
fn file(events: &[Value]) -> Value {
    json!({ "blocks": [events], "fault": null })
}

fn numbers(numbers: &[i64]) -> Value {
    let events = numbers.iter();
    file(
        &events
            .map(|number| event(*number, Some(time_of(*number))))
            .collect::<Vec<_>>(),
    )
}

/// This event of the files has another offset than its number.
fn with_offset(number: i64, offset: &str) -> Value {
    json!([number, time_of(number), offset])
}

fn fault(fault: &str) -> Value {
    json!({ "blocks": [], "fault": fault })
}

/// The hub has had the events up to `newest`, and still holds those from `oldest` on.
fn reads(
    begins: Begins,
    (offset, number): (&str, Option<i64>),
    files: impl IntoIterator<Item = Value>,
    hub: [i64; 2],
) -> Stage {
    let start = match begins {
        At => OffsetStart::at(offset.to_owned(), number),
        After => OffsetStart::after(offset.to_owned(), number),
    };
    Stage::reads(files, hub, |later, hub, access| {
        JoinedRead::at_an_offset(later, start, hub, 10, TIMES, access)
    })
}

/// What the error says: the hub's word, the number of another event with the offset, and how many files couldn't be read.
fn not_found(stage: &Stage) -> (HubsWord, Option<i64>, usize) {
    let Some(JoinedReadError::OffsetNotFound {
        files:
            FilesError::OffsetNotFound {
                other_number,
                count,
                ..
            },
        hub,
    }) = &stage.error
    else {
        panic!("another error");
    };
    (*hub, *other_number, *count)
}

// The hub has the event.

/// The receiver of the look closes before anything comes out.
#[tokio::test(start_paused = true)]
async fn if_both_hold_the_event_the_read_begins_in_the_files() {
    for number in [None, Some(5)] {
        for (begins, first) in [(At, "5f 6f "), (After, "6f ")] {
            let mut stage = reads(begins, ("5", number), [numbers(&[3, 4, 5, 6])], [0, 8]);
            let item = stage.read.next().await.unwrap().unwrap();
            let mut words = String::new();
            written(&item, &mut words);
            assert_eq!((&*words, stage.hub.still_open()), (first, 0));
            assert_eq!(stage.now().await, "live-at-6 7l 8l ");
            assert_eq!((stage.hub.openings(), stage.hub.questions()), (2, 0));
        }
    }
}

#[tokio::test(start_paused = true)]
async fn behind_the_last_event_of_the_files_the_read_is_live_at_once() {
    let mut stage = reads(After, ("6", None), [numbers(&[5, 6])], [0, 8]);
    assert_eq!(stage.now().await, "7l 8l ");
    assert_eq!(stage.hub.openings(), 1);
    let mut stage = reads(At, ("6", None), [numbers(&[5, 6])], [0, 8]);
    assert_eq!(stage.now().await, "6f live-at-6 7l 8l ");
}

/// Files that end earlier, begin later, or have a hole there, or none at all. With the last ones, a lower number comes more than ten seconds later, as in
/// another history. The hub has given the event, so the read is in that one's history.
#[tokio::test(start_paused = true)]
async fn if_the_files_lack_the_event_the_read_is_live() {
    let much_later = json!([3, time_of(5) + 10_001, "3"]);
    for files in [
        vec![numbers(&[1, 2])],
        vec![numbers(&[7, 8])],
        vec![numbers(&[4, 6])],
        vec![numbers(&[4]), numbers(&[6])],
        vec![],
        vec![file(&[much_later])],
    ] {
        for (begins, expected) in [(At, "5l 6l 7l 8l "), (After, "6l 7l 8l ")] {
            let mut stage = reads(begins, ("5", None), files.clone(), [0, 8]);
            assert_eq!(stage.now().await, expected, "{files:?}");
            assert_eq!(stage.hub.openings(), 1);
        }
    }
}

#[tokio::test(start_paused = true)]
async fn if_only_the_offset_differs_an_item_says_so() {
    let probable = with_offset(5, "secret");
    let more = file(&[probable.clone(), event(6, Some(time_of(6)))]);
    for (begins, files, expected) in [
        (
            At,
            more.clone(),
            "position-unproven[-..5] 5f 6f live-at-6 7l 8l ",
        ),
        (After, more, "position-unproven[5..6] 6f live-at-6 7l 8l "),
        (
            After,
            file(&[probable]),
            "position-unproven[5..-] 6l 7l 8l ",
        ),
    ] {
        let mut stage = reads(begins, ("5", None), [files], [0, 8]);
        assert_eq!(stage.now().await, expected);
    }
}

/// A mismatch needs all three fields of both.
#[tokio::test(start_paused = true)]
async fn another_event_of_the_files_under_its_number_gives_an_item_if_all_of_it_can_be_used() {
    for (event, at, after) in [
        (
            json!([5, time_of(5) - 1, "5"]),
            "position-mismatch[-..5] ",
            "position-mismatch[5..-] ",
        ),
        (json!([5, null, "5"]), "", ""),
        (json!([5, time_of(5), null]), "", ""),
    ] {
        for (begins, item, rest) in [(At, at, "5l 6l 7l 8l "), (After, after, "6l 7l 8l ")] {
            let files = [file(std::slice::from_ref(&event)), numbers(&[6])];
            let mut stage = reads(begins, ("5", None), files, [0, 8]);
            assert_eq!(stage.now().await, format!("{item}{rest}"));
        }
    }
}

/// As at a checkpoint, a damaged file can be gone past, and one that is refused or gone can't.
#[tokio::test(start_paused = true)]
async fn a_file_that_could_hold_the_event_and_cannot_be_read() {
    for (why, expected) in [
        ("file-in-archive-tier", "5l 6l 7l 8l "),
        ("bad-sync-marker", "5l 6l 7l 8l "),
        ("file-gone", "files"),
        ("file-changed", "files"),
        ("unsupported-codec", "files"),
    ] {
        for behind in [vec![], vec![numbers(&[7])]] {
            let files = [fault(why)].into_iter().chain(behind);
            let mut stage = reads(At, ("5", None), files, [0, 8]);
            assert_eq!(stage.now().await, expected, "{why}");
        }
        // Where the files hold the event, it doesn't matter.
        let files = [fault(why), numbers(&[5, 6])];
        let mut stage = reads(At, ("5", None), files, [0, 8]);
        assert_eq!(stage.now().await, "5f 6f live-at-6 7l 8l ", "{why}");
    }
}

/// The read has begun in the files then, whether the hub had the event too or only they. So it doesn't go past that file, and the hub is let go.
#[tokio::test(start_paused = true)]
async fn a_file_right_behind_the_event_that_cannot_be_read_ends_the_read() {
    for oldest in [0, 6] {
        for why in ["file-gone", "file-in-archive-tier", "bad-sync-marker"] {
            for (begins, expected) in [(At, "5f files"), (After, "files")] {
                let files = [numbers(&[4, 5]), fault(why), numbers(&[7])];
                let mut stage = reads(begins, ("5", None), files, [oldest, 8]);
                assert_eq!(stage.now().await, expected, "{oldest}, {why}");
                assert_eq!((stage.hub.openings(), stage.hub.still_open()), (1, 0));
            }
        }
    }
}

/// The same if another event stands behind that file, and if the numbers don't rise before the event itself.
#[tokio::test(start_paused = true)]
async fn what_comes_before_the_events_number_in_the_files_counts_first() {
    // A file that begins earlier than the event would rule out those before it.
    let another = json!([5, time_of(5) + 1, "5"]);
    for (why, expected) in [
        (
            "file-in-archive-tier",
            "position-mismatch[-..5] 5l 6l 7l 8l ",
        ),
        ("file-gone", "files"),
    ] {
        let files = [fault(why), file(std::slice::from_ref(&another))];
        let mut stage = reads(At, ("5", None), files, [0, 8]);
        assert_eq!(stage.now().await, expected);
    }
    let mut stage = reads(At, ("5", None), [numbers(&[4, 3, 5, 6])], [0, 8]);
    assert_eq!(stage.now().await, "files");
}

/// If the hub skips the number of a later event of the files, it still says that it has removed nothing there.
#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_files_is_remembered_in_the_hub() {
    const MISSED: &str = "known-event-missing[5..7] 7l 8l ";
    let old = json!([6, time_of(5) - 10_001, "6"]);
    let just_not_old = json!([6, time_of(5) - 10_000, "6"]);
    let old_without_an_offset = json!([6, time_of(5) - 10_001, null]);
    let newer_history = json!([3, time_of(5) + 10_001, "3"]);
    let six = event(6, Some(time_of(6)));
    for (files, expected) in [
        (vec![numbers(&[4, 6, 7])], MISSED),
        (vec![file(&[just_not_old])], MISSED),
        (vec![file(&[old_without_an_offset])], MISSED),
        (vec![fault("file-in-archive-tier"), numbers(&[6])], MISSED),
        (vec![file(&[event(6, None)])], MISSED),
        (vec![file(&[old])], "7l 8l "),
        (vec![file(&[newer_history, six])], "7l 8l "),
    ] {
        for (begins, first) in [(At, "5l "), (After, "")] {
            let mut stage = reads(begins, ("5", None), files.clone(), [0, 5]);
            for number in [7, 8] {
                stage.hub.gets(number, message(number));
            }
            assert_eq!(stage.now().await, format!("{first}{expected}"), "{files:?}");
            // The item covers the jump, so the read asks nothing.
            let questions = usize::from(expected != MISSED);
            assert_eq!(stage.hub.questions(), questions, "{files:?}");
        }
    }
    // The hub has it, and that is all that was missing.
    let mut stage = reads(At, ("5", None), [numbers(&[7])], [0, 8]);
    assert_eq!(stage.now().await, "5l 6l 7l 8l ");
}

/// Other items for the same place come before that of an unreadable event, and can name it (ITEM-18, "An unreadable event").
#[tokio::test(start_paused = true)]
async fn a_mismatch_names_the_hubs_event_also_if_it_cannot_be_read() {
    let other = json!([5, time_of(5) - 1, "5"]);
    let mut stage = reads(At, ("5", None), [file(&[other])], [0, 6]);
    stage.hub.holds_another(5, unreadable(5));
    let of_the_hub = EventPosition {
        sequence_number: 5,
        enqueued_time: Timestamp::new(time_of(5)),
    };
    let Some(Ok(JoinedItem::Gap(gap))) = stage.read.next().await else {
        panic!("no gap item");
    };
    // The files' event has the same number, and another time.
    assert_eq!(gap.reason, GapReason::PositionMismatch);
    assert_eq!((gap.last_known, gap.next_found), (None, Some(of_the_hub)));
    assert_eq!(stage.now().await, "event-unreadable[-..-] 6l ");
}

/// An event that can't be read has a place all the same.
#[tokio::test(start_paused = true)]
async fn an_event_that_only_the_hub_cannot_read_comes_from_the_files() {
    let mut stage = reads(At, ("5", None), [numbers(&[5, 6])], [0, 5]);
    stage.hub.holds_another(5, unreadable(5));
    assert_eq!(stage.now().await, "5f 6f hub");
}

// The hub has another event there, or none.

/// The hub has given `had` the offset "a". In the files, it is that of event 5.
fn given_to(begins: Begins, had: i64, files: impl IntoIterator<Item = Value>) -> Stage {
    let stage = reads(begins, ("a", None), files, [0, 8]);
    stage.hub.had_offset(had, "a");
    stage
}

fn from_five(behind: &[i64]) -> [Value; 1] {
    let behind = behind.iter().map(|it| event(*it, Some(time_of(*it))));
    let events = [with_offset(5, "a")].into_iter().chain(behind);
    [file(&events.collect::<Vec<_>>())]
}

/// Event 7 of the hub is remembered, up to where the stream has it. It holds no check back.
#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_hub_is_remembered() {
    for (begins, first) in [(At, "5f "), (After, "")] {
        for (behind, expected) in [
            (&[6, 7][..], "6f 7f live-at-7 8l "),
            (&[6], "6f live-at-6 7l 8l "),
            (&[6, 8], "6f known-event-missing[6..8] 8f live-at-8 "),
        ] {
            let mut stage = given_to(begins, 7, from_five(behind));
            assert_eq!(stage.now().await, format!("{first}{expected}"));
        }
    }
}

/// It is much later than the files' event. That shows no other history.
#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_hub_is_remembered_however_late_it_is() {
    for (begins, first) in [(At, "5f "), (After, "")] {
        for (behind, expected) in [
            (&[6][..], "6f live-at-6 7l 8l "),
            (&[6, 8], "6f known-event-missing[6..8] 8f live-at-8 "),
        ] {
            let mut stage = given_to(begins, 7, from_five(behind));
            let much_later = message_with(7, time_of(5) + 10_001, "7");
            stage.hub.holds_another(7, much_later);
            assert_eq!(stage.now().await, format!("{first}{expected}"));
        }
    }
}

/// Its number is enough, and its own error doesn't come.
#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_hub_without_a_time_is_remembered_by_its_number() {
    for (behind, expected) in [
        (&[6, 7, 8][..], "5f 6f 7f 8f live-at-8 "),
        (&[6, 8], "5f 6f known-event-missing[6..8] 8f live-at-8 "),
    ] {
        let mut stage = given_to(At, 7, from_five(behind));
        stage.hub.holds_another(7, without_a_time(7));
        assert_eq!(stage.now().await, expected);
    }
}

/// With a number asked for, the hub's event is another one also if its offset can't be used. An event that can't be read counts too.
#[tokio::test(start_paused = true)]
async fn what_else_of_the_hubs_event_cannot_be_used_does_not_matter() {
    for message in [without_an_offset(7), unreadable(7)] {
        let mut stage = reads(At, ("a", Some(5)), from_five(&[6, 8]), [0, 8]);
        stage.hub.had_offset(7, "a");
        stage.hub.holds_another(7, message);
        let expected = "5f 6f known-event-missing[6..8] 8f live-at-8 ";
        assert_eq!(stage.now().await, expected);
    }
}

#[tokio::test(start_paused = true)]
async fn an_earlier_event_of_the_hub_is_not_remembered() {
    for message in [None, Some(without_a_time(3))] {
        let mut stage = given_to(At, 3, from_five(&[6]));
        if let Some(message) = message {
            stage.hub.holds_another(3, message);
        }
        assert_eq!(stage.now().await, "5f 6f live-at-6 7l 8l ");
    }
}

/// It is later than the files' event by more than ten seconds, or by just so much. The files have only the event itself, or more.
#[tokio::test(start_paused = true)]
async fn an_earlier_event_of_the_hub_that_is_clearly_later_shows_another_history() {
    for (begins, behind, last, all) in [
        (
            At,
            &[][..],
            "-",
            "5f live-at-5 position-unproven[5..-] 6l 7l 8l ",
        ),
        (After, &[], "5", "position-unproven[5..-] 6l 7l 8l "),
        (At, &[6], "-", "5f 6f live-at-6 7l 8l "),
        (After, &[6], "5", "6f live-at-6 7l 8l "),
    ] {
        let stage = |later| {
            let stage = given_to(begins, 3, from_five(behind));
            let other = message_with(3, time_of(5) + later, "secret");
            stage.hub.holds_another(3, other);
            stage
        };
        assert_eq!(stage(10_000).now().await, all);
        let mut stage = stage(10_001);
        let expected = format!("position-mismatch[{last}..-] two-histories");
        assert_eq!(stage.now().await, expected);
        assert_eq!((stage.hub.openings(), stage.hub.still_open()), (1, 0));
    }
}

/// The files hold the event, and the request for the next one fails for good. What the hub has given instead counts first: another event under that number gives its item, and one of another
/// history ends the read by itself.
#[tokio::test(start_paused = true)]
async fn what_the_hub_has_given_counts_before_a_failure_behind_it() {
    for (number, later, expected) in [
        (5, 1, "position-mismatch[5..-] storage"),
        (3, 10_001, "position-mismatch[5..-] two-histories"),
        (3, 10_000, "storage"),
    ] {
        let mut stage = given_to(After, number, [file(&[with_offset(5, "a")]), numbers(&[6])]);
        let other = message_with(number, time_of(5) + later, "secret");
        stage.hub.holds_another(number, other);
        stage.shelf.breaks(20, 0, Break::Fails);
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.still_open(), 0);
    }
}

/// Under the number of the files' event, the hub can have another one, or probably the same. Without its time, nobody can tell.
#[tokio::test(start_paused = true)]
async fn the_hubs_event_under_the_same_number_gives_an_item_only_if_it_is_another_one() {
    let other = message_with(5, 77, "secret");
    for (message, at, after) in [
        (
            Some(other),
            "position-mismatch[-..5] ",
            "position-mismatch[5..6] ",
        ),
        (Some(without_a_time(5)), "", ""),
        (None, "", ""),
    ] {
        for (begins, item, first) in [(At, at, "5f "), (After, after, "")] {
            let mut stage = given_to(begins, 5, from_five(&[6]));
            if let Some(message) = &message {
                stage.hub.holds_another(5, message.clone());
            }
            let expected = format!("{item}{first}6f live-at-6 7l 8l ");
            assert_eq!(stage.now().await, expected);
        }
    }
}

/// The item for the other event names the same next event as the one behind it.
#[tokio::test(start_paused = true)]
async fn an_item_of_the_files_can_follow_the_one_for_the_hubs_other_event() {
    let [first] = from_five(&[]);
    let mut stage = given_to(After, 5, [first, numbers(&[8])]);
    stage.hub.holds_another(5, message_with(5, 77, "secret"));
    let expected = "position-mismatch[5..8] files-continuity-unproven[5..8] 8f live-at-8 ";
    assert_eq!(stage.now().await, expected);
}

/// The hub was asked for the offset, but not for the event. So that is done at the switch, as behind any last event.
#[tokio::test(start_paused = true)]
async fn if_the_files_end_with_the_event_the_hub_is_asked_for_it() {
    let mut stage = given_to(After, 7, from_five(&[]));
    // No event has come out before, so this is no mode change.
    let expected = "position-unproven[5..-] 6l 7l 8l ";
    assert_eq!(stage.now().await, expected);

    let mut stage = given_to(After, 7, from_five(&[]));
    stage.hub.holds_another(5, message_with(5, time_of(5), "a"));
    assert_eq!(stage.now().await, "6l 7l 8l ");

    // It lacks the event. No file comes, so in the end the read goes on in the hub.
    let mut stage = given_to(After, 7, from_five(&[]));
    stage.hub.removes_up_to(6);
    assert_eq!(stage.now().await, "");
    let expected = "live-position-missing[5..7] 7l 8l ";
    assert_eq!(stage.waits(UNTIL_THE_SWITCH).await, expected);
}

/// The hub disagreed in the look, and still does. One item is enough, and the error has the two events.
#[tokio::test(start_paused = true)]
async fn if_the_hub_goes_on_disagreeing_the_error_has_the_event_of_the_look() {
    let mut stage = given_to(After, 5, from_five(&[]));
    stage.hub.holds_another(5, message_with(5, 77, "secret"));
    let mut words = String::new();
    written(&stage.read.next().await.unwrap().unwrap(), &mut words);
    // The hub hasn't been looked at again.
    assert_eq!(
        (&*words, stage.hub.openings()),
        ("position-mismatch[5..-] ", 1)
    );
    // What each check finds is another event again.
    stage.hub.holds_another(5, message_with(5, 78, "secret"));
    assert_eq!(stage.waits(UNTIL_THE_SWITCH).await, "hub");
    // Checks and the switch have.
    assert!(stage.hub.openings() > 2);
    let Some(JoinedReadError::Hub(LiveReadError::PositionMismatch(both))) = &stage.error else {
        panic!("another error");
    };
    let [files, hub] = [&both.expected, &both.found].map(|event| {
        let EventPosition {
            sequence_number,
            enqueued_time,
        } = event.position;
        (
            sequence_number,
            enqueued_time.unix_milliseconds(),
            &*event.offset,
        )
    });
    // The hub has given event 5 the offset "a", but its message says another one.
    assert_eq!((files, hub), ((5, time_of(5), "a"), (5, 77, "secret")));
}

/// The hub is asked nothing during the look. A check behind the files gets no event from it, but its answer names 8, and nothing any more after that. So the files may
/// not go past 8.
#[tokio::test(start_paused = true)]
async fn an_event_that_the_hub_only_names_later_is_remembered() {
    for (begins, first) in [(At, "5f 6f "), (After, "6f ")] {
        for (rest, expected) in [
            (&[7, 9][..], "7f known-event-missing[7..9] 9f "),
            (&[7, 8, 9], "7f 8f 9f "),
        ] {
            let mut stage = reads(begins, ("5", None), [numbers(&[5, 6])], [9, 8]);
            assert_eq!(stage.waits(ANSWER_TIME).await, first);
            assert_eq!(stage.hub.questions(), 0);
            assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
            assert_eq!(stage.hub.questions(), 1);
            stage.hub.has_given(9);
            stage.shelf.gets(with(rest));
            assert_eq!(stage.waits(2 * SECOND).await, expected);
        }
    }
}

/// The file that has the event comes in another version. What it adds stays out, and before the first event, the read ends. That holds whether the hub had the event
/// too or only the files.
#[tokio::test(start_paused = true)]
async fn another_version_of_the_file_with_the_event_is_not_read() {
    for has_it in [true, false] {
        let oldest = if has_it { 5 } else { 6 };
        let mut stage = reads(At, ("5", None), [numbers(&[4, 5])], [oldest, 5]);
        let mut words = String::new();
        written(&stage.read.next().await.unwrap().unwrap(), &mut words);
        assert_eq!(words, "5f ", "{has_it}");
        stage.hub.removes_up_to(5);
        assert_eq!(stage.now().await, "");
        stage.shelf.puts(10, 1, with(&[4, 5, 6]));
        assert_eq!(stage.waits(ANSWER_TIME * 2).await, "", "{has_it}");
        assert_eq!(stage.read.files_that_stay_out(), 1);
        assert!(stage.shelf.fetched_later().is_empty());
    }
    let mut stage = reads(After, ("5", None), [numbers(&[4, 5])], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    // As a new file, it would give both.
    stage.shelf.puts(10, 1, with(&[6, 7]));
    assert_eq!(stage.waits(ANSWER_TIME * 2).await, "files");
    let changed = Unavailable::Changed;
    assert!(matches!(
        &stage.error,
        Some(JoinedReadError::Files(FilesError::Unavailable(file))) if file.why == changed
    ));
    assert!(stage.shelf.fetched_later().is_empty());
}

#[tokio::test(start_paused = true)]
async fn an_offset_that_neither_has_is_not_found_and_the_error_says_what_the_hub_did() {
    let another = |with_the_offset| HubsWord::AnotherEvent { with_the_offset };
    // The hub no longer holds 5, and gives 7.
    let gone = |number, files: Vec<Value>| reads(At, ("5", number), files, [7, 8]);
    let mut stage = gone(None, vec![numbers(&[4, 6])]);
    assert_eq!(stage.now().await, "not-found");
    assert_eq!(not_found(&stage), (another(None), None, 0));
    assert_eq!(
        stage.error(),
        "the offset at which the read is to start was not found; 0 of the files could not be read to their end; the hub gave another event"
    );
    assert_eq!(stage.hub.still_open(), 0);

    // Damaged files are counted. The files' 5 has another number than the one asked for.
    let mut stage = gone(Some(9), vec![fault("file-gone"), numbers(&[4, 5])]);
    assert_eq!(stage.now().await, "not-found");
    assert_eq!(not_found(&stage), (another(None), Some(5), 1));

    // The hub came first.
    let mut stage = reads(At, ("5", Some(9)), [file(&[with_offset(4, "5")])], [0, 8]);
    assert_eq!(stage.now().await, "not-found");
    assert_eq!(not_found(&stage), (another(Some(5)), Some(5), 0));
}

/// Then only the files can have it.
#[tokio::test(start_paused = true)]
async fn if_the_hub_gives_nothing_or_refuses_the_offset_the_files_are_searched() {
    let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    let silent = || {
        let stage = reads(At, ("5", None), [numbers(&[5, 6])], [9, 8]);
        (stage, "5f 6f ", HubsWord::Nothing)
    };
    let refuses = |has_it| {
        let files = numbers(if has_it { &[5, 6] } else { &[4] });
        let stage = reads(At, ("5", None), [files], [0, 8]);
        stage.hub.fails_openings([refusal]);
        stage
    };
    let (mut stage, expected, _) = silent();
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, expected);

    let mut stage = refuses(true);
    assert_eq!(stage.now().await, "5f 6f live-at-6 7l 8l ");
    let mut stage = refuses(false);
    assert_eq!(stage.now().await, "not-found");
    assert_eq!(not_found(&stage), (HubsWord::Refused, None, 0));
}

/// Such an offset stands in no request, but a file can hold it.
#[tokio::test(start_paused = true)]
async fn an_offset_that_is_not_sent_is_looked_for_in_the_files() {
    let offset = "a' OR secret";
    let files = || [file(&[with_offset(5, offset), event(6, Some(time_of(6)))])];
    let mut stage = reads(At, (offset, None), files(), [0, 8]);
    assert_eq!(stage.now().await, "5f 6f live-at-6 7l 8l ");
    assert_eq!(stage.hub.openings(), 1);

    let mut stage = reads(At, ("@latest", None), files(), [0, 8]);
    assert_eq!(stage.now().await, "not-found");
    assert_eq!(not_found(&stage), (HubsWord::NotAsked, None, 0));
    assert_eq!(stage.hub.openings(), 0);
}

/// Nobody knows then what the hub holds, so the files aren't searched, although they have the event.
#[tokio::test(start_paused = true)]
async fn another_failure_of_the_hub_ends_the_read() {
    let mut stage = reads(At, ("5", None), [numbers(&[5, 6])], [0, 8]);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(ANSWER_TIME).await, "hub");
    assert!(stage.error().contains("could not be reached"));

    let mut stage = reads(At, ("5", None), [numbers(&[5, 6])], [0, 8]);
    let refusal = (EndingKind::RightRefused, Step::OpeningTheReceiver, None);
    stage.hub.fails_openings([refusal]);
    assert_eq!(stage.now().await, "hub");

    // Whether the hub gives the event, or another one.
    for oldest in [0, 7] {
        let mut stage = reads(At, ("5", None), [numbers(&[5, 6])], [oldest, 8]);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, "panic");
    }
}

/// In the files, the first event with the offset counts, and it has to be usable.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_files_with_the_offset_that_cannot_be_used_ends_the_read() {
    for begins in [At, After] {
        let mut stage = given_to(begins, 7, [file(&[json!([5, TIME, "a"])]), numbers(&[6])]);
        assert_eq!(stage.now().await, "files");
    }
}

/// What has to come if the files hold these numbers and the hub those from `oldest` to 6, all the same events: at once, and once the files have been silent.
fn whole_stream(files: &[i64], oldest: i64, begins: Begins, number: i64) -> [String; 2] {
    let at_once = |words: String| [words, String::new()];
    let (in_the_files, in_the_hub) = (files.contains(&number), oldest <= number);
    if !in_the_files && !in_the_hub {
        return at_once("not-found".to_owned());
    }
    let first = if begins == At { number } else { number + 1 };
    let live = |from: i64| (from..=6).map(|it| format!("{it}l ")).collect::<String>();
    let of_the_files: Vec<_> = files.iter().filter(|it| **it >= first).collect();
    if !in_the_files || (of_the_files.is_empty() && in_the_hub) {
        return at_once(live(first));
    }
    let mut words = String::new();
    // The hub's first event is another one then, and is remembered.
    let mut remembered = (!in_the_hub).then_some(oldest);
    let mut last = number;
    for it in of_the_files {
        if remembered.is_some_and(|remembered| remembered < *it) {
            words += &format!("known-event-missing[{last}..{it}] ");
        }
        remembered = remembered.filter(|remembered| remembered > it);
        words += &format!("{it}f ");
        last = *it;
    }
    if last < oldest {
        // Before the first event, no mode change comes.
        let stalled = if words.is_empty() {
            String::new()
        } else {
            format!("stalled-at-{last} ")
        };
        let gap = format!("live-position-missing[{last}..{oldest}] ");
        return [words, stalled + &gap + &live(oldest)];
    }
    at_once(words + &format!("live-at-{last} ") + &live(last + 1))
}

/// Every set of the numbers 1 to 5 in the files, beside a hub that has had 0 to 6 and removed any part of the first six.
#[tokio::test(start_paused = true)]
async fn the_streams_of_small_files_beside_a_hub_that_has_removed_events() {
    let mut count = 0;
    for set in 0_u8..32 {
        let files: Vec<i64> = (1..=5)
            .filter(|number| set & (1 << (number - 1)) != 0)
            .collect();
        for (oldest, number) in (0..=6).flat_map(|oldest| (1..=5).map(move |it| (oldest, it))) {
            for begins in [At, After] {
                let offset = number.to_string();
                let mut stage = reads(begins, (&offset, None), [numbers(&files)], [oldest, 6]);
                // Each read has a turn of the runtime to itself.
                tokio::task::yield_now().await;
                let [at_once, later] = whole_stream(&files, oldest, begins, number);
                let mut words = [stage.now().await, String::new()];
                if !later.is_empty() {
                    words[1] = stage.waits(UNTIL_THE_SWITCH).await;
                }
                assert_eq!(
                    words,
                    [at_once, later],
                    "{files:?}, from {oldest}, {begins:?} {number}"
                );
                count += 1;
            }
        }
    }
    assert_eq!(count, 2_240);
}
