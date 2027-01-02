//! A read of the files and the hub that goes on from a checkpoint, up to its first event (ITEM-19, decision 0177). The shared cases show the rest.
//!
//! The checkpoint names event 5 in each of these tests. The offset of each event is its number, if a test doesn't say otherwise.

use serde_json::{Value, json};

use super::joined_number_tests::{
    ANSWER_TIME, SECOND, Stage, TIMES, another_without_an_offset, event, without_a_time,
};
use crate::Timestamp;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Place, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::LiveReadError;
use crate::live::reader::{LiveError, LiveFault};
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of, unreadable, without_an_offset};
use crate::live::tests::stand_in::questions::{range, range_at};
use crate::live::tests::strategies::{Call, silence};
use crate::partition::joined_read::{JoinedItem, JoinedRead, JoinedReadError};
use crate::partition::resume::{Reference, Resume, Side};
use crate::question::PartitionRange;

const TIME: Option<i64> = None;
/// More than this is another history.
const TEN_SECONDS: i64 = 10_000;
/// The program has had the event.
pub(super) const AFTER: Side = Side::After {
    merge_time: Some(1),
};
/// It is still to get it.
pub(super) const AT: Side = Side::At;

/// A file with one block.
pub(super) fn file(events: &[Value]) -> Value {
    json!({ "blocks": [events], "fault": null })
}

pub(super) fn numbers(numbers: &[i64]) -> Value {
    let events = numbers.iter();
    file(
        &events
            .map(|number| event(*number, Some(time_of(*number))))
            .collect::<Vec<_>>(),
    )
}

fn fault(fault: &str) -> Value {
    json!({ "blocks": [], "fault": fault })
}

/// It can hold any event, and the read can't open it.
pub(super) fn hidden() -> Value {
    fault("file-in-archive-tier")
}

pub(super) fn checkpoint(side: Side) -> Resume {
    names(5, side)
}

fn names(number: i64, side: Side) -> Resume {
    Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: number,
                enqueued_time: Timestamp::new(time_of(number)),
            },
            offset: number.to_string(),
        },
        side,
        past_unreadable: false,
    }
}

/// The hub has had the events up to `newest`, and still holds those from `oldest` on.
fn from(resume: Resume, files: impl IntoIterator<Item = Value>, hub: [i64; 2]) -> Stage {
    Stage::reads(files, hub, |later, hub, access| {
        JoinedRead::from_a_checkpoint(later, resume, hub, 10, TIMES, access)
    })
}

pub(super) fn reads(side: Side, files: impl IntoIterator<Item = Value>, hub: [i64; 2]) -> Stage {
    from(checkpoint(side), files, hub)
}

/// The same behind a checkpoint that names another event than 5.
pub(super) fn reads_behind(
    number: i64,
    files: impl IntoIterator<Item = Value>,
    hub: [i64; 2],
) -> Stage {
    from(names(number, AFTER), files, hub)
}

/// It holds nothing, so it gives nothing until something comes.
const SILENT: [i64; 2] = [9, 8];

// The files settle it.

#[tokio::test(start_paused = true)]
async fn if_the_event_is_the_last_one_of_the_files_the_hub_goes_on_behind_it() {
    let mut stage = reads(AT, [numbers(&[4, 5])], [0, 7]);
    assert_eq!(stage.now().await, "5f live-at-5 6l 7l ");
    // The program has had it, so no event has come out before, and this is no mode change.
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 7]);
    assert_eq!(stage.now().await, "6l 7l ");
}

/// The hub is asked for the checkpoint's offset, not for the one that the files have.
#[tokio::test(start_paused = true)]
async fn the_switch_goes_by_the_checkpoints_own_event_until_one_has_come_out() {
    let other = json!([5, time_of(5), "secret"]);
    let mut stage = reads(AFTER, [file(&[other])], [0, 6]);
    assert_eq!(stage.now().await, "position-unproven[5..-] 6l ");
}

/// An event before the checkpoint's was later than all that follow. Whichever source goes on, and also behind a switch, no merge time is lower.
#[tokio::test(start_paused = true)]
async fn the_checkpoints_merge_time_holds_in_each_source() {
    let latest = time_of(100);
    let side = Side::After {
        merge_time: Some(latest),
    };
    for (files, oldest, count) in [
        (vec![numbers(&[5, 6])], 0, 3),
        (vec![numbers(&[5])], 0, 3),
        (vec![numbers(&[4])], 0, 3),
        (vec![numbers(&[6, 7])], 7, 3),
        (vec![numbers(&[4])], 7, 2),
        (vec![hidden(), numbers(&[6, 7])], 7, 3),
    ] {
        let mut stage = reads(side, files.clone(), [oldest, 8]);
        let mut met = 0;
        while met < count {
            let item = stage.read.next().await.unwrap().unwrap();
            if let JoinedItem::Events { events, .. } = item {
                for event in events.events() {
                    assert_eq!(event.merge_time(), Timestamp::new(latest), "{files:?}");
                    met += 1;
                }
            }
        }
    }
}

/// The files can still bring the later ones. Once they have been silent for too long, the read goes live without the event.
#[tokio::test(start_paused = true)]
async fn if_the_event_is_the_last_one_of_the_files_and_the_hub_lacks_it_the_read_waits() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [7, 8]);
    assert_eq!(stage.now().await, "");
    let words = stage.waits(TIMES.waits.silence).await;
    assert_eq!(words, "live-position-missing[5..7] 7l 8l ");
}

// The files end with the event, and the hub gives nothing. So the read stays there.

/// The partition has been quiet for longer than the hub keeps events. The hub says so at each check.
#[tokio::test(start_paused = true)]
async fn behind_the_files_a_quiet_hub_is_asked_again_and_again() {
    for (side, first) in [(AT, "5f "), (AFTER, "")] {
        let mut stage = reads(side, [numbers(&[4, 5])], [6, 5]);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, first);
        assert_eq!(stage.hub.still_open(), 1);
        for checks in 1..4 {
            // The check ends with its answer time, and its receiver closes.
            assert_eq!(stage.waits(SECOND).await, "");
            assert_eq!((stage.hub.openings(), stage.hub.still_open()), (checks, 0));
            assert_eq!(stage.hub.questions(), usize::try_from(checks).unwrap());
            // Each wait is a call that is dropped. None of them counts the interval anew.
            for _ in 1..12 {
                assert_eq!(stage.waits(SECOND).await, "");
                assert_eq!(stage.hub.openings(), checks);
            }
            assert_eq!(stage.waits(SECOND).await, "");
            assert_eq!(stage.hub.still_open(), 1);
            assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        }
        let places = stage.hub.places();
        assert!(places.iter().all(|place| *place == Place::AtNumber(5)));
        // Something comes at last. The files can still bring it.
        stage.hub.gets(6, message(6));
        assert_eq!(stage.now().await, "");
        let change = if first.is_empty() {
            ""
        } else {
            "stalled-at-5 "
        };
        let words = stage.waits(TIMES.waits.silence).await;
        assert_eq!(words, format!("{change}live-position-missing[5..6] 6l "));
    }
}

/// An answer of the hub was late, and a later check finds the event.
#[tokio::test(start_paused = true)]
async fn a_later_check_that_finds_the_event_goes_live() {
    for (side, first, change) in [(AT, "5f ", "live-at-5 "), (AFTER, "", "")] {
        let mut stage = reads(side, [numbers(&[4, 5])], [6, 5]);
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, first);
        stage.hub.finds_again(5, message(5));
        stage.hub.gets(6, message(6));
        assert_eq!(
            stage.waits(TIMES.waits.check_interval).await,
            format!("{change}6l ")
        );
    }
}

/// An event before the checkpoint's was later than the ones that follow. That holds at each check.
#[tokio::test(start_paused = true)]
async fn the_merge_time_holds_over_a_check_that_brought_nothing() {
    let latest = time_of(100);
    let side = Side::After {
        merge_time: Some(latest),
    };
    let mut stage = reads(side, [numbers(&[4, 5])], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    stage.hub.finds_again(5, message(5));
    stage.hub.gets(6, message(6));
    let next = stage.read.next().await.unwrap().unwrap();
    let JoinedItem::Events { events, .. } = next else {
        panic!("event 6 follows");
    };
    let times: Vec<_> = events.events().map(|event| event.merge_time()).collect();
    assert_eq!(times, [Timestamp::new(latest)]);
    assert_eq!(stage.hub.openings(), 2);
}

/// The program was away in the last moment of a check, and for long after that.
#[tokio::test(start_paused = true)]
async fn what_comes_at_the_end_of_a_check_counts_however_late_the_program_looks() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    stage.hub.finds_again(5, message(5));
    stage.hub.gets(6, message(6));
    tokio::time::advance(ANSWER_TIME * 6).await;
    assert_eq!(stage.now().await, "6l ");
    assert_eq!(stage.hub.openings(), 1);
}

/// All that the hub had behind the files' last event has gone.
const GONE: &str = "live-position-missing[5..-] ";

/// Only a later event shows that the hub is ahead, and so that Capture may have stalled. Any other answer leaves the read where it is (decision 0166, points 4 and 7).
#[tokio::test(start_paused = true)]
async fn only_a_later_event_leads_away_from_files_that_have_been_silent() {
    let newest = |number: i64, time| range_at(number.min(6), number, time);
    for (answer, expected) in [
        // The hub has had them, and has removed them.
        (newest(9, time_of(9)), GONE),
        (newest(6, time_of(6)), GONE),
        // It had another event under this number.
        (newest(5, time_of(5) + 1), ""),
        (newest(4, time_of(4)), ""),
        (Err(NoRange::TooBusy), ""),
        (Err(NoRange::RightRefused), ""),
        (Err(NoRange::OutOfMemory), "hub"),
        (Err(a_panic().0), "panic"),
    ] {
        let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
        // As often as it is asked.
        stage.hub.is_told_to_say((0..100).map(|_| answer.clone()));
        assert_eq!(stage.waits(ANSWER_TIME * 8).await, expected);
        assert_eq!(stage.hub.still_open() == 1, expected == GONE);
    }
}

/// An answer that doesn't reach the last event of the files is older than that event. The next one can settle it.
#[tokio::test(start_paused = true)]
async fn an_answer_older_than_the_last_event_is_no_answer_behind_the_files() {
    for old in [
        range_at(3, 4, time_of(4)),
        Ok(PartitionRange::NeverHadAnEvent),
    ] {
        let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
        stage.hub.is_told_to_say([old]);
        assert_eq!(stage.waits(ANSWER_TIME * 2).await, "");
        assert_eq!(stage.hub.questions(), 2);
    }
}

/// Two ways into the hub can give one event two offsets (decision 0098).
#[tokio::test(start_paused = true)]
async fn another_offset_of_the_newest_event_does_not_matter_behind_the_files() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
    stage.hub.has_had(5, &message_with(5, time_of(5), "secret"));
    assert_eq!(stage.waits(ANSWER_TIME * 2).await, "");
    assert_eq!(stage.hub.questions(), 1);
}

/// The program can go on from there.
#[tokio::test(start_paused = true)]
async fn a_failed_question_behind_the_files_names_the_last_event() {
    let mut stage = reads(AT, [numbers(&[5])], [6, 5]);
    stage.hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
    assert_eq!(stage.waits(ANSWER_TIME * 2).await, "5f hub");
    let Some(JoinedReadError::Hub(LiveReadError::NotAsked {
        last_sequence_number,
        ..
    })) = stage.error
    else {
        panic!("the question has failed");
    };
    assert_eq!(last_sequence_number, Some(5));
}

/// Events can come and go between two checks.
#[tokio::test(start_paused = true)]
async fn each_check_asks_the_hub_anew() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    stage.hub.has_had(6, &message(6));
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "");
    // The silence, and two receivers that bring nothing.
    assert_eq!(stage.waits(ANSWER_TIME * 10).await, GONE);
}

/// The hub says nothing for a while, and the program drops its calls meanwhile.
#[tokio::test(start_paused = true)]
async fn the_question_behind_an_empty_check_goes_on_over_dropped_calls() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
    stage.hub.answers_no_question();
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    for _ in 1..10 {
        assert_eq!(stage.waits(SECOND).await, "");
    }
    assert_eq!(stage.hub.questions(), 1);
    stage.hub.answers_questions();
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "");
    assert_eq!(stage.hub.openings(), 2);
}

/// A failure in a check by choice never ends the read (decision 0110, point 10).
#[tokio::test(start_paused = true)]
async fn a_hub_out_of_reach_ends_no_check_with_an_error() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [0, 5]);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    assert_eq!(stage.hub.questions(), 0);

    // So it does a later one.
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(TIMES.waits.check_interval).await, "");
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
}

/// The hub had event 9 as the read began, and has nothing now. So it is known to be ahead from the first moment on.
#[tokio::test(start_paused = true)]
async fn a_read_that_knows_of_a_later_event_does_not_stay_behind_the_files_for_ever() {
    let mut stage = reads(AFTER, [numbers(&[4]), numbers(&[6, 7])], [9, 9]);
    let gap = stage.read.next().await.unwrap().unwrap();
    assert!(matches!(gap, JoinedItem::Gap(_)));
    stage.hub.removes_up_to(9);
    assert_eq!(stage.waits(ANSWER_TIME).await, "6f 7f ");
    let words = stage.waits(ANSWER_TIME * 7).await;
    assert_eq!(words, "stalled-at-7 live-position-missing[7..-] ");
}

#[tokio::test(start_paused = true)]
async fn another_event_or_another_history_in_the_files_ends_the_read_without_the_hub() {
    let another = json!([5, time_of(5) + 1, "secret"]);
    let newer = json!([3, time_of(5) + TEN_SECONDS + 1, "secret"]);
    let six = event(6, Some(time_of(6)));
    for (events, next) in [(vec![another], "5"), (vec![newer, six], "3")] {
        for (side, last) in [(AT, "-"), (AFTER, "5")] {
            let mut stage = reads(side, [file(&events)], [0, 8]);
            let words = stage.now().await;
            let named = format!("position-mismatch[{last}..{next}] files");
            let unnamed = format!("position-mismatch[{last}..-] files");
            assert!(words == named || words == unnamed, "{words}");
            assert_eq!(stage.hub.openings(), 0);
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_file_that_ends_every_read_from_a_checkpoint_does_so_without_the_hub() {
    for why in [
        "file-gone",
        "file-changed",
        "file-refused",
        "not-what-was-asked-for",
        "file-length-unknown",
    ] {
        let mut stage = reads(AFTER, [fault(why), numbers(&[6])], [0, 8]);
        assert_eq!(stage.now().await, "files", "{why}");
        assert_eq!(stage.hub.openings(), 0);
    }
}

// The hub has the event.

/// If the hub skips the number of the files' next event, it still says that it has removed nothing there.
#[tokio::test(start_paused = true)]
async fn the_next_event_of_the_files_is_remembered_in_the_hub() {
    const MISSED: &str = "known-event-missing[5..7] 7l 8l ";
    let six = |time: i64, offset: Value| vec![file(&[json!([6, time, offset])])];
    let old = time_of(5) - TEN_SECONDS - 1;
    for (files, expected) in [
        (vec![numbers(&[4, 6, 7])], MISSED),
        (six(old + 1, json!("6")), MISSED),
        (six(time_of(6), Value::Null), MISSED),
        (vec![file(&[json!([6, TIME, "6"])])], MISSED),
        // It is from another history. That can't be said of one with a field that can't be used.
        (six(old, json!("6")), "7l 8l "),
        (six(old, Value::Null), MISSED),
        // The hub has the event, so the damaged file isn't needed.
        (vec![hidden(), numbers(&[6])], MISSED),
        (vec![hidden()], "7l 8l "),
        (vec![numbers(&[4]), hidden()], "7l 8l "),
    ] {
        for (side, first) in [(AT, "5l "), (AFTER, "")] {
            let mut stage = reads(side, files.clone(), [0, 5]);
            for number in [7, 8] {
                stage.hub.gets(number, message(number));
            }
            let whole = format!("{first}{expected}");
            assert_eq!(stage.now().await, whole, "{files:?}");
            // The item covers the jump, so the read asks nothing.
            let questions = usize::from(expected != MISSED);
            assert_eq!(stage.hub.questions(), questions, "{files:?}");
        }
    }
}

/// The hub has removed all up to 6. The files still have 6, so the item is the one for a known event, also if its time can't be used.
#[tokio::test(start_paused = true)]
async fn the_files_next_event_can_be_missing_in_the_hub_whatever_its_time_is() {
    for time in [None, Some(time_of(6))] {
        let mut stage = reads(AFTER, [file(&[event(6, time)])], [0, 5]);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.gets(7, message(7));
        stage.hub.removes_up_to(6);
        stage.hub.goes_on();
        assert_eq!(stage.now().await, "known-event-missing[5..7] 7l ");
        assert_eq!(stage.hub.questions(), 0);
    }
}

#[tokio::test(start_paused = true)]
async fn an_event_that_only_the_hub_has_and_cannot_read_counts_as_found() {
    for (side, expected) in [(AT, "event-unreadable[-..-] 6l 7l "), (AFTER, "6l 7l ")] {
        let mut stage = reads(side, [numbers(&[4, 7])], [0, 7]);
        stage.hub.holds_another(5, unreadable(5));
        assert_eq!(stage.now().await, expected);
    }
}

/// An event under its number that is another one goes before the file that can't be read.
#[tokio::test(start_paused = true)]
async fn another_event_of_the_hub_ends_the_read() {
    for files in [vec![numbers(&[4, 6])], vec![hidden(), numbers(&[6])]] {
        let mut stage = reads(AFTER, files, [0, 8]);
        stage
            .hub
            .holds_another(5, message_with(5, time_of(5) + 1, "secret"));
        assert_eq!(stage.now().await, "position-mismatch[5..-] hub");
    }
}

// Neither has it.

#[tokio::test(start_paused = true)]
async fn a_hub_that_goes_on_before_the_files_goes_first() {
    let hubs_six = |side, files: Value, time: i64| {
        let stage = reads(side, [files], [6, 8]);
        stage.hub.holds_another(6, message_with(6, time, "6"));
        stage
    };
    let limit = time_of(7) + TEN_SECONDS;
    assert_eq!(
        hubs_six(AFTER, numbers(&[4, 7]), limit).now().await,
        "live-position-missing[5..6] 6l 7l 8l "
    );
    for (side, last) in [(AT, "-"), (AFTER, "5")] {
        let mut stage = hubs_six(side, numbers(&[4, 7]), limit + 1);
        let expected = format!("position-mismatch[{last}..-] two-histories");
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.still_open(), 0);
    }
    // The files' event lacks a field that the error would name. So nothing is compared, and the hub's event comes first.
    for damaged in [json!([7, time_of(7), null]), json!([7, null, "7"])] {
        let files = file(&[event(4, Some(time_of(4))), damaged]);
        let words = hubs_six(AFTER, files, limit + 1).now().await;
        assert!(
            words.starts_with("live-position-missing[5..6] 6l "),
            "{words}"
        );
    }

    // The files' next event is still due.
    let mut stage = reads(AFTER, [numbers(&[4, 7])], [6, 6]);
    stage.hub.gets(8, message(8));
    assert_eq!(
        stage.now().await,
        "live-position-missing[5..6] 6l known-event-missing[6..8] 8l "
    );

    // It is due, and can't be used. That goes before all that the files lack.
    let old = file(&[json!([7, time_of(5) - TEN_SECONDS - 1, "7"])]);
    for files in [
        vec![numbers(&[4, 7])],
        vec![old],
        vec![hidden(), numbers(&[7])],
    ] {
        let mut stage = reads(AFTER, files, [6, 8]);
        stage.hub.holds_another(6, without_a_time(6));
        let expected = "live-position-missing[5..-] hubs-event";
        assert_eq!(stage.now().await, expected);
    }
}

/// Its number, its time and its offset are enough for the comparison. The error names it whole, and no item says that it can't be read.
#[tokio::test(start_paused = true)]
async fn an_unreadable_event_of_the_hub_shows_another_history_too() {
    let much_later = time_of(7) + TEN_SECONDS + 1;
    for (side, last) in [(AT, "-"), (AFTER, "5")] {
        let mut stage = reads(side, [numbers(&[4, 7])], [6, 8]);
        // The byte behind it makes the message unreadable, and its place stays usable.
        let six = [message_with(6, much_later, "six"), vec![0xff]].concat();
        stage.hub.holds_another(6, six);
        let expected = format!("position-mismatch[{last}..-] two-histories");
        assert_eq!(stage.now().await, expected);
        let Some(JoinedReadError::TwoHistories { hub, .. }) = &stage.error else {
            panic!("{:?}", stage.error);
        };
        let place = (
            hub.position.sequence_number,
            hub.position.enqueued_time.unix_milliseconds(),
        );
        assert_eq!((place, &*hub.offset), ((6, much_later), "six"));
    }
}

/// Only whole events are compared (decision 0162, point 4). So its own error ends the read, behind the item for what is missing.
#[tokio::test(start_paused = true)]
async fn an_event_of_the_hub_without_an_offset_shows_no_other_history() {
    for (side, last) in [(AT, "-"), (AFTER, "5")] {
        let mut stage = reads(side, [numbers(&[4, 7])], [6, 8]);
        let much_later = time_of(7) + TEN_SECONDS + 1;
        stage.hub.holds_another(6, message_with(6, much_later, ""));
        let expected = format!("live-position-missing[{last}..6] hubs-event");
        assert_eq!(stage.now().await, expected);
        assert!(matches!(
            stage.error,
            Some(JoinedReadError::Hub(LiveReadError::Message(
                LiveError::Event {
                    fault: LiveFault::OffsetUnusable,
                    sequence_number: Some(6),
                    ..
                }
            )))
        ));
    }
}

#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_hub_is_remembered_in_the_files() {
    const MISSED: &str = "known-event-missing[6..9] 9f live-at-9 ";
    let first = "files-position-missing[5..6] 6f ";
    for (behind, message, expected) in [
        (&[6, 8][..], None, "8f live-at-8 9l "),
        (&[6, 9], None, MISSED),
        (&[6, 8, 9], Some(without_a_time(8)), "8f 9f live-at-9 "),
        (&[6, 9], Some(without_a_time(8)), MISSED),
        (&[6, 9], Some(without_an_offset(8)), MISSED),
    ] {
        let mut stage = reads(AFTER, [numbers(&[4]), numbers(behind)], [8, 9]);
        if let Some(message) = message {
            stage.hub.finds_again(8, message);
        }
        assert_eq!(
            stage.now().await,
            format!("{first}{expected}"),
            "{behind:?}"
        );
    }
}

/// Both go on with event 6, and it isn't the same one.
#[tokio::test(start_paused = true)]
async fn two_events_under_the_next_number_end_the_read() {
    let other = message_with(6, time_of(6) + 1, "secret");
    for (side, last) in [(AT, "-"), (AFTER, "5")] {
        let mut stage = reads(side, [numbers(&[4, 6])], [6, 8]);
        stage.hub.holds_another(6, other.clone());
        let expected = format!("position-mismatch[{last}..-] two-events");
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.still_open(), 0);
    }
    // Its offset can't be used, so the error can't name it.
    let mut stage = reads(AFTER, [numbers(&[4, 6])], [6, 8]);
    stage.hub.holds_another(6, another_without_an_offset(6));
    let expected = "position-mismatch[5..-] two-events-one-offset";
    assert_eq!(stage.now().await, expected);

    // Without its time, nobody can tell. Then the files' one comes.
    let mut stage = reads(AFTER, [numbers(&[4, 6, 7])], [6, 8]);
    stage.hub.holds_another(6, without_a_time(6));
    assert_eq!(
        stage.now().await,
        "files-position-missing[5..6] 6f 7f live-at-7 8l "
    );
}

/// The files' next event is due then, and it can't be used.
#[tokio::test(start_paused = true)]
async fn the_error_for_the_files_next_event_follows_the_item() {
    for (six, expected) in [
        (json!([6, TIME, "6"]), "files-position-missing[5..-] files"),
        (
            json!([6, time_of(6), null]),
            "files-position-missing[5..6] files",
        ),
    ] {
        let mut stage = reads(AFTER, [file(&[six])], [7, 8]);
        assert_eq!(stage.now().await, expected);
    }
}

#[tokio::test(start_paused = true)]
async fn if_the_hub_gives_nothing_in_the_answer_time_the_files_go_on() {
    let mut stage = reads(AFTER, [numbers(&[4, 6, 7])], SILENT);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(
        stage.waits(SECOND).await,
        "files-position-missing[5..6] 6f 7f "
    );
}

/// The hub has fallen silent, and names the event as its newest one. A program that has had it misses nothing then. Another one does: the event has gone.
#[tokio::test(start_paused = true)]
async fn a_hub_whose_newest_event_is_the_checkpoints_confirms_it() {
    for (side, expected) in [(AFTER, "6l "), (AT, "live-position-missing[-..-] 6l ")] {
        let files = [numbers(&[4])];
        let mut stage = Stage::reads(files, [6, 5], |later, hub, access| {
            let access = HubAccess {
                silence: silence(ANSWER_TIME * 3),
                ..access
            };
            JoinedRead::from_a_checkpoint(later, checkpoint(side), hub, 10, TIMES, access)
        });
        let mut words = stage.waits(ANSWER_TIME * 5).await;
        assert_eq!(stage.hub.questions(), 1);
        stage.hub.gets(6, message(6));
        words += &stage.now().await;
        assert_eq!(words, expected);
    }
}

/// The same, and the event comes only later, as the strategy panics. Nobody else has to be asked, so the item comes.
#[tokio::test(start_paused = true)]
async fn a_late_event_at_which_the_strategy_panics_shows_what_is_missing() {
    let mut stage = reads(AFTER, [numbers(&[4])], SILENT);
    assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
    stage.strategy.panics_in(Call::Ended);
    stage.hub.gets(9, message(9));
    assert_eq!(stage.now().await, "live-position-missing[5..9] panic");
}

/// The hub has another event under the checkpoint's number. The program hears of that before it hears of the panic.
#[tokio::test(start_paused = true)]
async fn another_event_under_the_checkpoints_number_is_told_before_a_panic() {
    for (panics, expected) in [
        (false, "position-mismatch[5..-] hub"),
        (true, "position-mismatch[5..-] panic"),
    ] {
        let mut stage = reads(AFTER, [numbers(&[4])], [0, 8]);
        let another = message_with(5, time_of(5) + 1, "secret");
        stage.hub.holds_another(5, another);
        if panics {
            stage.strategy.panics_in(Call::Ended);
        }
        assert_eq!(stage.now().await, expected);
    }
}

/// The hub has the checkpoint's event with another offset. That item is due, and the event behind it isn't.
#[tokio::test(start_paused = true)]
async fn another_offset_of_the_checkpoints_event_is_told_before_a_panic() {
    for (side, expected) in [
        (AT, "position-unproven[-..5] panic"),
        (AFTER, "position-unproven[5..-] panic"),
    ] {
        let mut stage = reads(side, [numbers(&[4])], [0, 8]);
        stage
            .hub
            .holds_another(5, message_with(5, time_of(5), "other"));
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, expected);
    }
}

/// The hub may have another history then, and a later read may ask it nothing.
#[tokio::test(start_paused = true)]
async fn a_refused_checkpoint_goes_before_a_panic_of_the_strategy() {
    let refusal = (EndingKind::PlaceRefused, Step::OpeningTheReceiver, None);
    let mut stage = reads(AFTER, [numbers(&[4])], [0, 8]);
    stage.hub.fails_openings([refusal]);
    stage.strategy.panics_in(Call::Ended);
    assert_eq!(stage.now().await, "hub");
    assert!(stage.strategy.heard().ends_with("Answered"));
}

/// They have nothing behind it, so the read waits in the hub.
#[tokio::test(start_paused = true)]
async fn if_neither_gives_anything_the_read_waits_in_the_hub() {
    for (side, last) in [(AT, "-"), (AFTER, "5")] {
        let mut stage = reads(side, [numbers(&[4])], SILENT);
        assert_eq!(stage.waits(ANSWER_TIME + SECOND).await, "");
        stage.hub.gets(9, message(9));
        let expected = format!("live-position-missing[{last}..9] 9l ");
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.openings(), 1);
    }
}

#[tokio::test(start_paused = true)]
async fn a_failure_of_the_hub_ends_the_read() {
    let refusal = (EndingKind::RightRefused, Step::OpeningTheReceiver, None);
    for files in [
        numbers(&[4, 6]),
        file(&[json!([6, time_of(5) - TEN_SECONDS - 1, "6"])]),
        hidden(),
    ] {
        let mut stage = reads(AFTER, [files], [0, 8]);
        stage.hub.fails_openings([refusal]);
        assert_eq!(stage.now().await, "hub");
    }
}

/// The strategy panics as it hears of the hub's first event. What is missing is known only if nothing of the files comes before that one. What shows another history comes
/// out too.
#[tokio::test(start_paused = true)]
async fn behind_a_panic_at_the_hubs_first_event_comes_what_is_settled() {
    let missing = "live-position-missing[5..7] panic";
    let in_the_files = "files-position-missing[5..6] panic";
    let mismatch = "position-mismatch[5..-] panic";
    let old = file(&[json!([6, time_of(5) - TEN_SECONDS - 1, "6"])]);
    let timeless = file(&[event(9, TIME)]);
    let much_later = time_of(9) + TEN_SECONDS;
    let seven = |time| message_with(7, time, "7");
    let mut without_its_offset = seven(much_later + 1);
    let offset = without_its_offset
        .array_windows()
        .position(|name| name == b"x-opt-offset");
    without_its_offset[offset.unwrap()] = b'y';
    for (files, oldest, first, expected) in [
        (vec![numbers(&[4, 6])], 0, None, "panic"),
        // The files go on then, and the hub has only confirmed that 5 is gone.
        (vec![numbers(&[4, 6])], 6, None, in_the_files),
        (vec![numbers(&[4, 6])], 7, None, in_the_files),
        (vec![numbers(&[4, 9])], 7, None, missing),
        (vec![numbers(&[4])], 7, None, missing),
        // Without a time, its number is enough.
        (
            vec![numbers(&[4, 9])],
            7,
            Some(super::joined_number_tests::without_a_time(7)),
            "live-position-missing[5..-] panic",
        ),
        // The hub's 7 can be another event than that of the files, or much later than their next one.
        (
            vec![numbers(&[4, 7])],
            7,
            Some(seven(time_of(7) + 1)),
            mismatch,
        ),
        (vec![numbers(&[4, 9])], 7, Some(seven(much_later)), missing),
        (
            vec![numbers(&[4, 9])],
            7,
            Some(seven(much_later + 1)),
            mismatch,
        ),
        (vec![numbers(&[4, 9])], 7, Some(without_its_offset), missing),
        (vec![timeless], 7, Some(seven(much_later + 1)), missing),
        (vec![old], 7, None, mismatch),
        // The first file can hold 5.
        (vec![hidden(), numbers(&[9])], 7, None, "panic"),
        (
            vec![hidden(), numbers(&[9])],
            7,
            Some(seven(much_later + 1)),
            "panic",
        ),
    ] {
        let mut stage = reads(AFTER, files.clone(), [oldest, 8]);
        if let Some(first) = first {
            stage.hub.holds_another(7, first);
        }
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, expected, "{files:?}, {oldest}");
    }
}

// The files' next event is much older than the checkpoint's.

#[tokio::test(start_paused = true)]
async fn a_much_older_event_of_the_files_does_not_follow() {
    let six = |older: i64, offset: Value| file(&[json!([6, time_of(5) - older, offset])]);
    let mismatch = "position-mismatch[5..-] files";
    for (files, expected) in [
        (vec![six(TEN_SECONDS + 1, json!("6"))], mismatch),
        // It goes before the file that can't be read.
        (vec![hidden(), six(TEN_SECONDS + 1, json!("6"))], mismatch),
        (
            vec![six(TEN_SECONDS, json!("6"))],
            "files-position-missing[5..6] 6f stalled-at-6 live-position-missing[6..7] 7l 8l ",
        ),
        // The error would have to name all of it.
        (
            vec![six(TEN_SECONDS + 1, Value::Null)],
            "files-position-missing[5..6] files",
        ),
    ] {
        let mut stage = reads(AFTER, files.clone(), [7, 8]);
        assert_eq!(
            stage.waits(TIMES.waits.silence).await,
            expected,
            "{files:?}"
        );
    }
    let mut stage = reads(AFTER, [six(TEN_SECONDS + 1, json!("6"))], SILENT);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, mismatch);
}

/// Nobody could ask the hub, so it can still have the event.
#[tokio::test(start_paused = true)]
async fn a_hub_out_of_reach_goes_before_a_much_older_event() {
    let six = file(&[json!([6, time_of(5) - TEN_SECONDS - 1, "6"])]);
    let mut stage = reads(AFTER, [six], [0, 8]);
    stage.hub.answers_no_opening();
    assert_eq!(stage.waits(ANSWER_TIME).await, "no-answer");
}

// A file that can hold the event can't be read.

#[tokio::test(start_paused = true)]
async fn behind_a_file_that_cannot_be_read_only_the_next_number_goes_on() {
    let four = event(4, Some(time_of(5) + 1));
    let gone_back = file(&[four, event(6, Some(time_of(6)))]);
    for (side, files, expected) in [
        (AFTER, vec![numbers(&[6, 7])], "6f 7f live-at-7 8l "),
        (AT, vec![numbers(&[6, 7])], "files"),
        (AFTER, vec![numbers(&[7])], "files"),
        // This file has an earlier event too, so the event can't have been in the one before it.
        (
            AFTER,
            vec![numbers(&[4, 6, 7])],
            "files-position-missing[5..6] 6f 7f live-at-7 8l ",
        ),
        // Here it can: the clock went back between the two. And event 6 doesn't begin its file, so nothing shows where event 5 is.
        (AFTER, vec![gone_back], "files"),
        (AT, vec![], "files"),
        (AFTER, vec![], "files"),
    ] {
        let files = [hidden()].into_iter().chain(files);
        let mut stage = reads(side, files.collect::<Vec<_>>(), [7, 8]);
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.questions(), 0);
    }
    // The hub's newest event doesn't matter if the files go on.
    let mut stage = reads(AFTER, [hidden(), numbers(&[7])], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "files");
    assert_eq!(stage.hub.questions(), 0);
    assert!(stage.error().contains("10.avro"), "{}", stage.error());

    // Two events under the next number are still two.
    let mut stage = reads(AFTER, [hidden(), numbers(&[6])], [6, 8]);
    let other = message_with(6, time_of(6) + 1, "secret");
    stage.hub.holds_another(6, other);
    assert_eq!(stage.now().await, "position-mismatch[5..-] two-events");
}

/// The hub names the event as its newest one, so nothing is missing behind it. Only the program that has had it can go on then.
#[tokio::test(start_paused = true)]
async fn if_the_hub_names_the_hidden_event_as_its_newest_the_read_waits() {
    let mut stage = reads(AFTER, [hidden()], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.hub.questions(), 0);
    assert_eq!(stage.waits(SECOND).await, "");
    assert_eq!(stage.hub.questions(), 1);
    stage.hub.gets(6, message(6));
    assert_eq!(stage.now().await, "6l ");
    assert_eq!(stage.hub.openings(), 1);

    let mut stage = reads(AT, [hidden()], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "files");
    assert_eq!(stage.hub.questions(), 0);
}

/// It holds for the connection on which the hub has said so (decision 0166). Another hub can stand behind the next one.
#[tokio::test(start_paused = true)]
async fn a_confirmed_event_is_looked_for_anew_behind_a_break() {
    let mut stage = reads(AFTER, [hidden()], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME).await, "");
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    assert_eq!(stage.waits(SECOND).await, "");
    stage.hub.gets(6, message(6));
    assert_eq!(stage.now().await, "live-position-missing[5..6] 6l ");
    assert_eq!(stage.hub.openings(), 2);
}

/// The new receiver brings nothing either, so the hub is asked again.
#[tokio::test(start_paused = true)]
async fn an_event_can_be_confirmed_again_behind_a_break() {
    for (newest, item, last) in [(5, "", "6l "), (7, "live-position-missing[5..-] ", "8l ")] {
        let mut stage = reads(AFTER, [hidden()], [6, 5]);
        assert_eq!(stage.waits(ANSWER_TIME).await, "");
        // For event 7: the hub has had it, and has removed it by the time of the question.
        if newest > 5 {
            stage.hub.has_had(newest, &message(newest));
        }
        stage.hub.ends(EndingKind::ConnectionFailed, None);
        assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
        assert_eq!(stage.hub.questions(), 1);
        let mut words = stage.waits(ANSWER_TIME * 3).await;
        assert!(stage.hub.questions() > 1);
        assert_eq!(words, item);
        stage.hub.gets(newest + 1, message(newest + 1));
        words = stage.now().await;
        assert_eq!(words, last);
    }
}

/// Nobody can say to which connection the answer belongs then.
#[tokio::test(start_paused = true)]
async fn an_answer_beside_a_broken_connection_confirms_nothing() {
    let mut stage = reads(AFTER, [hidden()], [6, 5]);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    stage.hub.answers_no_opening();
    stage.hub.ends(EndingKind::ConnectionFailed, None);
    assert_eq!(stage.waits(SECOND * 2).await, "");
    assert_eq!(stage.hub.questions(), 1);
    stage.hub.answers_openings();
    stage.hub.gets(6, message(6));
    assert_eq!(stage.waits(SECOND).await, "live-position-missing[5..6] 6l ");
}

#[tokio::test(start_paused = true)]
async fn another_newest_event_does_not_help_a_hidden_one() {
    let hidden_beside = |answer| {
        let stage = reads(AFTER, [hidden()], [6, 5]);
        stage.hub.is_told_to_say([answer]);
        stage
    };
    let time = ANSWER_TIME * 2;
    let mut stage = hidden_beside(range(6, 7));
    assert_eq!(stage.waits(time).await, "files");
    assert_eq!(stage.hub.still_open(), 0);

    let mut stage = hidden_beside(range_at(6, 5, time_of(5) + 1));
    assert_eq!(stage.waits(time).await, "position-mismatch[5..-] hub");

    let mut stage = hidden_beside(Err(NoRange::RightRefused));
    assert_eq!(stage.waits(time).await, "files");
    let mut stage = hidden_beside(Err(NoRange::OutOfMemory));
    assert_eq!(stage.waits(time).await, "hub");
    let mut stage = hidden_beside(Err(a_panic().0));
    assert_eq!(stage.waits(time).await, "panic");

    // Its offset has changed.
    let mut stage = reads(AFTER, [hidden()], [6, 5]);
    stage.hub.has_had(5, &message_with(5, time_of(5), "secret"));
    assert_eq!(stage.waits(time).await, "position-unproven[5..-] ");
}

/// A program that goes past such files needs an item for them, and this read has none yet.
#[tokio::test(start_paused = true)]
async fn a_read_past_files_that_cannot_be_read_is_refused() {
    let resume = Resume {
        past_unreadable: true,
        ..checkpoint(AFTER)
    };
    let mut stage = from(resume, [numbers(&[4, 5, 6])], [0, 8]);
    assert_eq!(stage.now().await, "past-unreadable");
    assert_eq!(stage.hub.openings(), 0);
}

/// What has to come if the files hold these numbers and the hub those from `oldest` to 8, all the same events.
fn whole_stream(files: &[i64], oldest: i64, side: Side) -> String {
    let (first, last_known) = if side == AT { (5, "-") } else { (6, "5") };
    let live = |from: i64| (from..=8).map(|it| format!("{it}l ")).collect::<String>();
    let behind: Vec<_> = files.iter().filter(|it| **it >= first).collect();
    let next = behind.first().map(|it| **it);
    let mut words = String::new();
    let mut remembered = None;
    if !files.contains(&5) {
        if oldest <= 5 {
            return live(first);
        }
        if next.is_none_or(|next| oldest < next) {
            return format!("live-position-missing[{last_known}..{oldest}] ") + &live(oldest);
        }
        words = format!("files-position-missing[{last_known}..{}] ", behind[0]);
        remembered = Some(oldest);
    }
    let mut last = 5;
    for it in &behind {
        if remembered.is_some_and(|remembered| remembered < **it) {
            words += &format!("known-event-missing[{last}..{it}] ");
        }
        remembered = remembered.filter(|remembered| remembered > *it);
        words += &format!("{it}f ");
        last = **it;
    }
    if last < oldest {
        let change = if behind.is_empty() {
            String::new()
        } else {
            format!("stalled-at-{last} ")
        };
        return words
            + &change
            + &format!("live-position-missing[{last}..{oldest}] ")
            + &live(oldest);
    }
    if !behind.is_empty() {
        words += &format!("live-at-{last} ");
    }
    words + &live(last + 1)
}

/// Every set of the numbers 4 to 8 in the files, beside a hub that has had 0 to 8 and removed any part of the first eight.
#[tokio::test(start_paused = true)]
async fn the_streams_of_small_files_beside_a_hub_that_has_removed_events() {
    for set in 0_u8..32 {
        let files: Vec<i64> = (4..=8)
            .filter(|number| set & (1 << (number - 4)) != 0)
            .collect();
        for oldest in [0, 4, 5, 6, 7, 8] {
            for side in [AT, AFTER] {
                let mut stage = reads(side, [numbers(&files)], [oldest, 8]);
                // Each read has a turn of the runtime to itself.
                tokio::task::yield_now().await;
                assert_eq!(
                    stage.waits(TIMES.waits.silence).await,
                    whole_stream(&files, oldest, side),
                    "{files:?}, from {oldest}, {side:?}"
                );
            }
        }
    }
}
