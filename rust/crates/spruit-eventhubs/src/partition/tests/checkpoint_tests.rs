//! The checkpoint behind an event: what it holds, and that a read from there gives the rest of the stream.

use std::fmt::Write as _;
use std::time::Duration;

use serde_json::{Value, json};
use tokio::time::timeout;

use super::joined_checkpoint_tests::file;
use super::joined_number_tests::{Stage, TIMES, written as in_words};
use super::{Files, seen_of, start_of};
use crate::canonical_form::{cases, json_of, written};
use crate::capture::limits::Limits;
use crate::event::batch::EventBatch;
use crate::event::position::EventPosition;
use crate::live::number_start::SoughtStart;
use crate::live::tests::messages::{message_with, time_of};
use crate::partition::checkpoint::Checkpoint;
use crate::partition::joined_read::{JoinedItem, JoinedRead};
use crate::partition::resume::Resume;
use crate::partition::search::Start;
use crate::partition::{FilesRead, GapReason, Item};

/// Each event in a batch of its own.
fn one_by_one(mut batch: EventBatch) -> Vec<EventBatch> {
    let mut cut = Vec::new();
    while !batch.is_empty() {
        let others = batch.split_off(1).unwrap();
        cut.push(batch);
        batch = others;
    }
    cut
}

/// The events of a batch in the form of the shared cases, with their offsets.
fn lines_of(batch: &EventBatch) -> Vec<Value> {
    batch.events().map(|event| written(event, true)).collect()
}

/// The start behind the event of this line, by the form of the shared cases (`testdata/partition/README.md`, "Checkpoints").
fn start_behind(line: &Value) -> Resume {
    let event = &line["event"];
    let after =
        ["seq", "offset", "enqueued", "merge_time"].map(|key| (key.to_owned(), event[key].clone()));
    let asked = json!({ "start": { "after_event": Value::Object(after.into_iter().collect()) } });
    let Start::Resume(resume) = start_of(&asked) else {
        panic!("{asked}");
    };
    resume
}

/// Compares the batch's checkpoint with the event of this line. The line comes from somewhere else than from the batch itself.
fn checkpoint_of(batch: &EventBatch, line: &Value) -> Checkpoint {
    let checkpoint = || Checkpoint::behind(batch).unwrap().unwrap();
    let (given, expected) = (checkpoint().resume(false), start_behind(line));
    let place = |resume: &Resume| (resume.event.position, resume.side);
    assert_eq!(place(&given), place(&expected));
    assert_eq!(given.event.offset, expected.event.offset, "the offset");
    checkpoint()
}

/// The offset of the event of this line, by the `events.json` of its case. The hub can have another event under a number than the files.
fn offset_in_the_case<'c>(events: &'c Value, event: &Value, is_from_the_hub: bool) -> &'c Value {
    let of_the_hub = events["other_events"].as_array();
    let of_the_hub = of_the_hub.filter(|_| is_from_the_hub).into_iter().flatten();
    let mut all = of_the_hub.chain(events["events"].as_array().unwrap());
    let same = |one: &&Value| ["seq", "enqueued"].iter().all(|key| one[key] == event[key]);
    &all.find(same).expect("the case has the event")["offset"]
}

/// Compares the checkpoint of a batch, as it is and cut behind each of its events, with the events that it had before the cuts. Their offsets are those of `events`,
/// the `events.json` of a case, if there is one.
pub(crate) fn has_a_checkpoint_behind_each_event(
    batch: EventBatch,
    events: Option<&Value>,
    is_from_the_hub: bool,
) {
    let mut lines = lines_of(&batch);
    if let Some(events) = events {
        for line in &mut lines {
            let event = &mut line["event"];
            event["offset"] = offset_in_the_case(events, event, is_from_the_hub).clone();
        }
    }
    checkpoint_of(&batch, lines.last().unwrap());
    let cut = one_by_one(batch);
    assert_eq!(cut.len(), lines.len());
    for (batch, line) in cut.iter().zip(&lines) {
        checkpoint_of(batch, line);
    }
}

#[test]
fn a_batch_without_an_event_has_no_checkpoint() {
    assert!(Checkpoint::behind(&EventBatch::new()).unwrap().is_none());
}

#[test]
fn the_program_chooses_anew_whether_to_go_past_unreadable_files() {
    let files = Files::of([super::file("step-of-one", "1.avro")]);
    let listed = files.listed();
    let mut read = FilesRead::new(&listed, Start::Earliest, Limits::default());
    let Some(Ok(Item::Events(batch))) = read.next() else {
        panic!("no event");
    };
    for past_unreadable in [false, true] {
        let checkpoint = Checkpoint::behind(&batch).unwrap().unwrap();
        let resume = checkpoint.resume(past_unreadable);
        assert_eq!(resume.past_unreadable, past_unreadable);
    }
}

/// The places where a read from the checkpoint doesn't give what was left of the first read: the case, the event's number, and what comes instead (see
/// [`short`]). In all of them, a number repeats or falls. The search for the checkpoint's event looks at fewer files than the first read did, or asks more of
/// the numbers (ITEM-19, "The search for a checkpoint's event").
const DIFFERENT: [(&str, i64, &str); 18] = [
    // The numbers don't rise from one file to the next. The first read ends with an error there, or at a damaged file before it. The search looks at the last
    // file whose first number is not greater than the checkpoint's (step 1), or begins at the last such file that isn't later than it (step 2). So it passes over
    // the files before that one, with their faults. At the four places where nothing comes but a normal end ("." alone), events can be left out without a sign:
    // those of the later file, and behind 5 in `lower-number` also event 6. Decision 0097 accepts that ("Some new beginnings still go unnoticed").
    (
        "falling-number-with-no-later-time",
        2,
        "position-mismatch[2@15.123..-] !position-mismatch",
    ),
    ("greatest-number-then-least", i64::MAX, "."),
    ("lower-number", 5, "."),
    ("lower-number", 6, "."),
    ("lower-number-and-a-bad-offset", 5, "."),
    (
        "new-start-behind-a-falling-number",
        4,
        "files-position-missing[4@14.123..8@14.123] 8/800@14.123 .",
    ),
    (
        "new-start-behind-a-falling-number",
        5,
        "files-position-missing[5@14.123..8@14.123] 8/800@14.123 .",
    ),
    (
        "no-new-start-at-a-lower-number",
        5,
        "files-position-missing[5@14.123..7@14.123] 7/700@14.123 .",
    ),
    ("same-event-again", 2, "3/300@14.123 ."),
    (
        "same-number",
        2,
        "position-unproven[2@14.123..3@14.123] 3/300@14.123 .",
    ),
    // The numbers don't rise inside a file, up to the event at which the first read started or right at it. A search for an offset takes the event that has
    // it, whatever the numbers before it are. On the way to a checkpoint's event, they have to rise (steps 1 and 3). So the search
    // ends with the error, or it has ended before that place, and the read comes to it.
    (
        "start-after-offset-of-a-lower-number",
        6,
        "!sequence-number-not-rising",
    ),
    (
        "start-at-offset-after-events-that-cannot-be-used",
        5,
        "!sequence-number-not-rising",
    ),
    (
        "start-at-offset-of-a-lower-number",
        4,
        "files-position-missing[4@14.123..5@14.123] 5/500@14.123 !sequence-number-not-rising",
    ),
    (
        "start-at-offset-of-a-lower-number",
        6,
        "!sequence-number-not-rising",
    ),
    (
        "start-at-offset-of-a-number-that-comes-twice",
        5,
        "position-unproven[5@14.123..-] !sequence-number-not-rising",
    ),
    (
        "start-at-offset-of-a-number-that-comes-twice",
        6,
        "!sequence-number-not-rising",
    ),
    (
        "start-at-offset-with-number-that-is-lower",
        4,
        "files-position-missing[4@14.123..5@14.123] 5/500@14.123 !sequence-number-not-rising",
    ),
    (
        "start-at-offset-with-number-that-is-lower",
        6,
        "!sequence-number-not-rising",
    ),
];

/// The lines of a stream. An event has its number, its offset and its enqueued time, and its merge time if that is another one. A gap item has its two events with
/// their times. Of a time in the minute of these cases, only the seconds are written.
fn short(lines: &[Value]) -> String {
    let second = |time: &Value| {
        let time = time.as_str().unwrap();
        let second = time.strip_prefix("2026-12-17T22:21:");
        second
            .map_or(time, |second| second.trim_end_matches('Z'))
            .to_owned()
    };
    let mut words = String::new();
    for line in lines {
        if let Some(event) = line.get("event") {
            let [enqueued, merge_time] = ["enqueued", "merge_time"].map(|key| second(&event[key]));
            let offset = event["offset"].as_str().unwrap();
            write!(words, "{}/{offset}@{enqueued}", event["seq"]).unwrap();
            if merge_time != enqueued {
                write!(words, "^{merge_time}").unwrap();
            }
            words += " ";
        } else if let Some(gap) = line.get("gap") {
            let [last, next] = ["last_known", "next_found"].map(|key| {
                let bound = &gap[key];
                if bound.is_null() {
                    "-".to_owned()
                } else {
                    format!("{}@{}", bound["seq"], second(&bound["enqueued"]))
                }
            });
            let reason = gap["reason"].as_str().unwrap();
            write!(words, "{reason}[{last}..{next}] ").unwrap();
        } else if let Some(error) = line["end"]["error"].as_str() {
            write!(words, "!{error}").unwrap();
        } else {
            words += ".";
        }
    }
    words
}

/// Each case in `testdata/partition/`, begun again behind each event that it gives.
#[test]
fn a_read_from_the_checkpoint_behind_any_event_gives_the_rest_of_the_stream() {
    let (mut restarts, mut different) = (0, Vec::new());
    for case in cases("partition") {
        let asked = json_of(&case.join("case.json"));
        let name = case.file_name().unwrap().to_str().unwrap();
        let files = Files::of_case(&case, &asked);
        let listed = files.listed();
        let read = |start| FilesRead::new(&listed, start, Limits::default());
        let past_unreadable = asked.get("past_unreadable").is_some();
        // `every_case_gives_its_expected_stream` compares this read with the case, and its offsets with the events of the case.
        let whole = seen_of(read(start_of(&asked)), true).lines;
        let mut line = 0;
        for item in read(start_of(&asked)) {
            let batch = match item {
                Ok(Item::Events(batch)) => batch,
                Ok(Item::Gap(_)) => {
                    line += 1;
                    continue;
                }
                Err(_) => break,
            };
            let last = line + batch.events().count() - 1;
            checkpoint_of(&batch, &whole[last]);
            for batch in one_by_one(batch) {
                let checkpoint = checkpoint_of(&batch, &whole[line]);
                let number = whole[line]["event"]["seq"].as_i64().unwrap();
                line += 1;
                let start = Start::Resume(checkpoint.resume(past_unreadable));
                let rest = seen_of(read(start), true).lines;
                restarts += 1;
                if rest != whole[line..] {
                    different.push((name.to_owned(), number, short(&rest)));
                }
            }
        }
        // All but the end.
        assert_eq!(line + 1, whole.len(), "{name}");
    }
    let expected = DIFFERENT.map(|(name, number, rest)| (name.to_owned(), number, rest.to_owned()));
    assert_eq!(different, expected);
    assert!(restarts >= 269, "{restarts}");
}

// A read of the files and the hub.

/// The time of the events 7 and 8. It is a little earlier than that of 6, so their merge time is that of 6.
fn earlier() -> i64 {
    time_of(3)
}

fn time(number: i64) -> i64 {
    if [7, 8].contains(&number) {
        earlier()
    } else {
        time_of(number)
    }
}

/// The offset of an event in both sources. It tells it from the number.
fn offset(number: i64) -> String {
    format!("{number}00")
}

/// A file with one block of these events.
fn file_with(numbers: &[i64]) -> Value {
    let events = numbers.iter();
    file(
        &events
            .map(|&number| json!([number, time(number), offset(number)]))
            .collect::<Vec<_>>(),
    )
}

/// What the files and the hub hold in such a read.
struct Sources {
    /// Files with one block each.
    files: Vec<Value>,
    /// The hub has had the events up to 10, and holds those from here on.
    oldest: i64,
    /// An event that it can't read.
    unreadable: Option<i64>,
}

impl Sources {
    /// A read from the number 5 on, or from a checkpoint.
    fn read(&self, from: Option<Resume>) -> Stage {
        Stage::reads(self.files.clone(), [0, 10], |later, hub, access| {
            for number in 5..=10 {
                let mut message = message_with(number, time(number), &offset(number));
                if self.unreadable == Some(number) {
                    message.push(0xff);
                }
                hub.holds_another(number, message);
            }
            hub.removes_up_to(self.oldest - 1);
            if let Some(resume) = from {
                JoinedRead::from_a_checkpoint(later, resume, hub, 10, TIMES, access)
            } else {
                let number = SoughtStart::at(Some(5)).unwrap();
                JoinedRead::at_a_number(later, number, hub, 10, TIMES, access)
            }
        })
    }
}

/// A checkpoint behind an event, its number, and how many words had come by then.
type Behind = (i64, Checkpoint, usize);

/// An event of a gap item, with its time.
fn bound(event: Option<EventPosition>) -> String {
    event.map_or_else(
        || "-".to_owned(),
        |EventPosition {
             sequence_number,
             enqueued_time,
         }| {
            let time = enqueued_time.unix_milliseconds() - time_of(0);
            format!("{sequence_number}@{time}")
        },
    )
}

/// What comes now. Each event has its merge time behind it, and each event of a gap item its own time, in milliseconds since that of event 0. There, an event has its number
/// as its time, but 7 and 8 have 3 (see [`time`]).
async fn all_of(mut stage: Stage) -> (Vec<String>, Vec<Behind>) {
    let (mut words, mut checkpoints) = (Vec::new(), Vec::new());
    while let Ok(next) = timeout(Duration::ZERO, stage.read.next()).await {
        let mut word = String::new();
        match next.unwrap().unwrap() {
            JoinedItem::Events { origin, events } => {
                let lines = lines_of(&events);
                for (events, line) in one_by_one(events).into_iter().zip(&lines) {
                    let event = events.events().last().unwrap();
                    let number = event.sequence_number();
                    let merge_time = event.merge_time().unix_milliseconds() - time_of(0);
                    let checkpoint = checkpoint_of(&events, line);
                    let resume = checkpoint_of(&events, line).resume(false);
                    assert_eq!(resume.event.offset, offset(number), "the offset");
                    let mut word = String::new();
                    in_words(&JoinedItem::Events { origin, events }, &mut word);
                    words.push(format!("{}@{merge_time}", word.trim()));
                    checkpoints.push((number, checkpoint, words.len()));
                }
                continue;
            }
            JoinedItem::Gap(gap) => {
                let (last, next) = (bound(gap.last_known), bound(gap.next_found));
                word = format!("{}[{last}..{next}]", gap.reason.word());
                if let GapReason::EventUnreadable { event } = gap.reason {
                    word = format!("{word}:{}", bound(Some(event)));
                }
            }
            change @ JoinedItem::ModeChange(_) => in_words(&change, &mut word),
        }
        words.push(word.trim().to_owned());
    }
    (words, checkpoints)
}

/// In the files, at the switch, in the hub, and around a gap item.
#[tokio::test(start_paused = true)]
async fn a_read_of_files_and_hub_goes_on_behind_each_event_too() {
    let five_to_seven = || vec![file_with(&[5]), file_with(&[6, 7])];
    let to_the_end = Sources {
        files: five_to_seven(),
        oldest: 0,
        unreadable: None,
    };
    let with_a_jump = Sources {
        files: [five_to_seven(), vec![file_with(&[9])]].concat(),
        oldest: 9,
        unreadable: None,
    };
    let with_an_unreadable_one = Sources {
        files: five_to_seven(),
        oldest: 0,
        unreadable: Some(9),
    };
    for (sources, expected, last_in_the_files) in [
        (to_the_end, "5f@5 6f@6 7f@6 live-at-7 8l@6 9l@9 10l@10", 7),
        (
            with_a_jump,
            "5f@5 6f@6 7f@6 files-continuity-unproven[7@3..9@9] 9f@9 live-at-9 10l@10",
            9,
        ),
        // No checkpoint names the unreadable one, so a read from behind 8 tells of it again (decision 0113, point 6).
        (
            with_an_unreadable_one,
            "5f@5 6f@6 7f@6 live-at-7 8l@6 event-unreadable[8@3..-]:9@9 10l@10",
            7,
        ),
    ] {
        let (whole, checkpoints) = all_of(sources.read(None)).await;
        assert_eq!(whole.join(" "), expected);
        for (number, checkpoint, place) in checkpoints {
            let (rest, _) = all_of(sources.read(Some(checkpoint.resume(false)))).await;
            // Nothing has come out before the switch in this read, so it is no mode change (ITEM-13).
            let is_at_the_switch = number == last_in_the_files;
            let due = &whole[place + usize::from(is_at_the_switch)..];
            assert_eq!(rest, due, "{expected}, behind {number}");
        }
    }
}
