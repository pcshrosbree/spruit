//! A read of the files and the hub that goes on from a checkpoint, up to its first event (ITEM-19, decision 0177). The shared cases show the rest.
//!
//! The checkpoint names event 5 in each of these tests. The offset of each event is its number, if a test doesn't say otherwise.

use serde_json::{Value, json};

use super::joined_number_tests::{
    ANSWER_TIME, SECOND, Stage, another_without_an_offset, event, without_a_time,
};
use crate::Timestamp;
use crate::capture::limits::Limits;
use crate::event::position::EventPosition;
use crate::live::hub::{EndingKind, Step};
use crate::live::hub_question::NoRange;
use crate::live::hub_tries::HubAccess;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::messages::{message, message_with, time_of, unreadable, without_an_offset};
use crate::live::tests::stand_in::questions::{range, range_at};
use crate::live::tests::strategies::{Call, silence};
use crate::partition::FilesRead;
use crate::partition::joined_read::{JoinedItem, JoinedRead};
use crate::partition::resume::{Reference, Resume, Side};
use crate::partition::search::Start;

const TIME: Option<i64> = None;
/// More than this is another history.
const TEN_SECONDS: i64 = 10_000;
/// The program has had the event.
const AFTER: Side = Side::After {
    merge_time: Some(1),
};
/// It is still to get it.
const AT: Side = Side::At;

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

fn fault(fault: &str) -> Value {
    json!({ "blocks": [], "fault": fault })
}

/// It can hold any event, and the read can't open it.
fn hidden() -> Value {
    fault("file-in-archive-tier")
}

fn checkpoint(side: Side) -> Resume {
    Resume {
        event: Reference {
            position: EventPosition {
                sequence_number: 5,
                enqueued_time: Timestamp::new(time_of(5)),
            },
            offset: "5".to_owned(),
        },
        side,
        past_unreadable: false,
    }
}

/// The hub has had the events up to `newest`, and still holds those from `oldest` on.
fn from(resume: Resume, files: impl IntoIterator<Item = Value>, hub: [i64; 2]) -> Stage {
    Stage::reads(files, hub, |files, hub, access| {
        let files = FilesRead::new(files, Start::Earliest, Limits::default());
        JoinedRead::from_a_checkpoint(files, resume, hub, 10, ANSWER_TIME, access)
    })
}

fn reads(side: Side, files: impl IntoIterator<Item = Value>, hub: [i64; 2]) -> Stage {
    from(checkpoint(side), files, hub)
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

/// Until the read can stay behind the files, it ends there.
#[tokio::test(start_paused = true)]
async fn if_the_event_is_the_last_one_of_the_files_and_the_hub_lacks_it_the_read_ends() {
    let mut stage = reads(AFTER, [numbers(&[4, 5])], [7, 8]);
    assert_eq!(stage.now().await, "hub-lacks-the-last");
    let mut stage = reads(AFTER, [numbers(&[4, 5])], SILENT);
    assert_eq!(stage.waits(ANSWER_TIME - SECOND).await, "");
    assert_eq!(stage.waits(SECOND).await, "no-answer");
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
    for why in ["file-gone", "file-changed"] {
        let mut stage = reads(AFTER, [fault(why), numbers(&[6])], [0, 8]);
        assert_eq!(stage.now().await, "files", "{why}");
        assert_eq!(stage.hub.openings(), 0);
    }
}

// The hub has the event.

/// If the hub skips the number of the files' next event, it still says that it has removed nothing there.
#[tokio::test(start_paused = true)]
async fn the_next_event_of_the_files_is_remembered_in_the_hub() {
    let six = |time: i64, offset: Value| vec![file(&[json!([6, time, offset])])];
    let old = time_of(5) - TEN_SECONDS - 1;
    for (files, expected) in [
        (vec![numbers(&[4, 6, 7])], "would-miss"),
        (six(old + 1, json!("6")), "would-miss"),
        (six(time_of(6), Value::Null), "would-miss"),
        (vec![file(&[json!([6, TIME, "6"])])], "files"),
        // It is from another history. That can't be said of one with a field that can't be used.
        (six(old, json!("6")), "7l 8l "),
        (six(old, Value::Null), "would-miss"),
        // The hub has the event, so the damaged file isn't needed.
        (vec![hidden(), numbers(&[6])], "would-miss"),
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
            // The read ends there whatever the hub says, so it asks nothing.
            let questions = usize::from(expected != "would-miss");
            assert_eq!(stage.hub.questions(), questions, "{files:?}");
        }
    }
}

/// The hub has removed all up to 6, and an item can say so. But the files still have 6, so the program has to hear what is wrong with it.
#[tokio::test(start_paused = true)]
async fn an_item_of_the_hub_does_not_cover_the_files_next_event() {
    for (time, expected, questions) in [
        (None, "live-position-missing[5..7] files", 1),
        // The read ends at that jump whatever the hub says, so it asks nothing.
        (Some(time_of(6)), "would-miss", 0),
    ] {
        let mut stage = reads(AFTER, [file(&[event(6, time)])], [0, 5]);
        assert_eq!(stage.now().await, "");
        stage.hub.falls_silent();
        stage.hub.gets(7, message(7));
        stage.hub.removes_up_to(6);
        stage.hub.goes_on();
        assert_eq!(stage.now().await, expected);
        assert_eq!(stage.hub.questions(), questions);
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
    let hubs_six = |time: i64| {
        let stage = reads(AFTER, [numbers(&[4, 7])], [6, 8]);
        stage.hub.holds_another(6, message_with(6, time, "6"));
        stage
    };
    let limit = time_of(7) + TEN_SECONDS;
    assert_eq!(
        hubs_six(limit).now().await,
        "live-position-missing[5..6] 6l 7l 8l "
    );
    assert_eq!(hubs_six(limit + 1).now().await, "two-histories");

    // The files' next event is still due.
    let mut stage = reads(AFTER, [numbers(&[4, 7])], [6, 6]);
    stage.hub.gets(8, message(8));
    assert_eq!(
        stage.now().await,
        "live-position-missing[5..6] 6l would-miss"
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

#[tokio::test(start_paused = true)]
async fn a_later_event_of_the_hub_is_remembered_in_the_files() {
    let first = "files-position-missing[5..6] 6f ";
    for (behind, message, expected) in [
        (&[6, 8][..], None, "8f live-at-8 9l "),
        (&[6, 9], None, "would-miss"),
        (&[6, 8, 9], Some(without_a_time(8)), "8f 9f live-at-9 "),
        (&[6, 9], Some(without_a_time(8)), "hubs-event"),
        (&[6, 9], Some(without_an_offset(8)), "would-miss"),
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
        let mut stage = Stage::reads(files, [6, 5], |files, hub, access| {
            let files = FilesRead::new(files, Start::Earliest, Limits::default());
            let access = HubAccess {
                silence: silence(ANSWER_TIME * 3),
                ..access
            };
            JoinedRead::from_a_checkpoint(files, checkpoint(side), hub, 10, ANSWER_TIME, access)
        });
        let mut words = stage.waits(ANSWER_TIME * 5).await;
        assert_eq!(stage.hub.questions(), 1);
        stage.hub.gets(6, message(6));
        words += &stage.now().await;
        assert_eq!(words, expected);
    }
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
    // Whether the hub has the event, or a later one.
    for oldest in [0, 6, 7] {
        let mut stage = reads(AFTER, [numbers(&[4, 6])], [oldest, 8]);
        stage.strategy.panics_in(Call::Ended);
        assert_eq!(stage.now().await, "panic", "{oldest}");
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
            "files-position-missing[5..6] 6f hub-lacks-the-last",
        ),
        // The error would have to name all of it.
        (
            vec![six(TEN_SECONDS + 1, Value::Null)],
            "files-position-missing[5..6] files",
        ),
    ] {
        let mut stage = reads(AFTER, files.clone(), [7, 8]);
        assert_eq!(stage.now().await, expected, "{files:?}");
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
    assert!(stage.error().contains("00.avro"), "{}", stage.error());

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
            return words + "would-miss";
        }
        remembered = remembered.filter(|remembered| remembered != *it);
        words += &format!("{it}f ");
        last = **it;
    }
    if last < oldest {
        return words + "hub-lacks-the-last";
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
                    stage.now().await,
                    whole_stream(&files, oldest, side),
                    "{files:?}, from {oldest}, {side:?}"
                );
            }
        }
    }
}
