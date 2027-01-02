//! A read that goes over the files and then the hub: its rules, the shared cases in `testdata/live/` that have files, and what these do not show.

use std::collections::BTreeSet;
use std::fmt::Write as _;
use std::fs;
use std::path::Path;
use std::pin::pin;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::task::{Context, Poll, Waker};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::time;

use super::checkpoint_tests::has_a_checkpoint_behind_each_event;
use super::first_checkpoint_tests::{first_checkpoint_of, what_the_step_gives};
use super::joined_number_tests::{another_without_an_offset, without_a_time};
use super::made_files::FileMaker;
use super::shared_time_tests::tries_of;
use super::shelf::{Answers, FAILURES, Shelf};
use super::{EventPosition, Files, Timestamp, moment, start_of, written_error};
use crate::canonical_form::{cases, json_of, named_event, reference, written, written_gap};
use crate::capture::limits::Limits;
use crate::live::hub::{Condition, Ending, EndingKind, HubPartition, Place, Step};
use crate::live::hub_question::{HubQuestion, NoRange};
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::{LiveReadError, OffsetStart};
use crate::live::number_start::SoughtStart;
use crate::live::tests::hub_question_tests::a_panic;
use crate::live::tests::live_case_tests::{Hub, error_name, offset_of};
use crate::live::tests::messages::{message, message_with, time_of, unreadable, without_an_offset};
use crate::live::tests::stand_in::questions::{Answer, range_at};
use crate::live::tests::stand_in::{HandsOver, StandIn, StandInReceiver};
use crate::live::tests::strategies::{Call, Noting, asking, at_once, silence, usual};
use crate::live::time_start::first_millisecond;
use crate::partition::behind_the_files::WaitTimes;
use crate::partition::files_error::FilesError;
use crate::partition::join::{Beginning, beginning};
use crate::partition::joined_read::at_the_end::LaterFiles;
use crate::partition::joined_read::{
    JoinedItem, JoinedRead, JoinedReadError, JoinedTimes, Origin, WhyElsewhere,
};
use crate::partition::resume::Reference;
use crate::partition::search::Start;
use crate::partition::{Gap, GapReason};

const BOTH_WAYS: [HandsOver; 2] = [HandsOver::One, HandsOver::All];
const ANSWER_TIME: Duration = Duration::from_secs(10);
/// How long the read waits in these tests.
const TIMES: JoinedTimes = JoinedTimes {
    answer: ANSWER_TIME,
    waits: WaitTimes {
        listing_interval: Duration::from_secs(1),
        check_interval: Duration::from_secs(12),
        silence: Duration::from_secs(30),
    },
};

pub(super) fn at(sequence_number: i64, milliseconds: i64) -> EventPosition {
    EventPosition {
        sequence_number,
        enqueued_time: Timestamp::new(milliseconds),
    }
}

#[test]
fn a_read_begins_at_the_lowest_number_that_either_source_holds() {
    for (files, hub, expected) in [
        (at(3, 50_000), at(3, 50_000), Beginning::InTheFiles),
        (at(3, 50_000), at(3, 50_001), Beginning::TwoEvents),
        (at(3, 50_000), at(4, 50_001), Beginning::InTheFiles),
        // A clock that went back is no other history.
        (at(3, 50_000), at(4, 1), Beginning::InTheFiles),
        // Later events have greater numbers, so this shows nothing either.
        (at(3, 50_000), at(4, 60_001), Beginning::InTheFiles),
        (at(3, 50_000), at(2, 49_999), Beginning::InTheHub),
        (at(3, 50_000), at(2, 60_000), Beginning::InTheHub),
        (at(3, 50_000), at(2, 60_001), Beginning::TwoHistories),
    ] {
        assert_eq!(beginning(files, hub), expected, "{files:?}, {hub:?}");
    }
}

/// The look at the hub has the answer time, and a silence that is over before that asks nothing (decision 0067, point 2).
#[tokio::test(start_paused = true)]
async fn no_silence_counts_while_the_read_only_looks_at_the_hub() {
    let hub = hub_with(HandsOver::All, []);
    let files = files_with(&[&[1]]);
    let listed = files.listed();
    let access = HubAccess {
        silence: silence(ANSWER_TIME / 5),
        ..at_once()
    };
    let mut read = JoinedRead::new(Shelf::with(&listed).later(), hub.clone(), 10, TIMES, access);
    let first = time::timeout(ANSWER_TIME * 2, read.next()).await;
    assert!(matches!(
        first,
        Ok(Some(Err(JoinedReadError::NoAnswer { .. })))
    ));
    assert_eq!((hub.openings(), hub.questions()), (1, 0));
}

/// The hub begins with 1 and the files with 3, so the read remembers 3. Then the hub removes all up to 5, and nothing follows for a while.
#[tokio::test(start_paused = true)]
async fn the_item_behind_a_silence_covers_the_remembered_event() {
    for (next, expected) in [(6, "6l "), (3, "known-event-missing 3l ")] {
        let hub = hub_with(HandsOver::All, [1]);
        let files = files_with(&[&[3]]);
        let listed = files.listed();
        let access = HubAccess {
            silence: silence(Duration::from_secs(60)),
            ..at_once()
        };
        let mut read =
            JoinedRead::new(Shelf::with(&listed).later(), hub.clone(), 10, TIMES, access);
        assert_eq!(all(&mut read).0, "1l ");
        hub.removes_up_to(1);
        hub.has_given(2);
        hub.is_told_to_say([range_at(5, 5, time_of(5))]);
        let item = time::timeout(Duration::from_secs(80), read.next()).await;
        let Ok(Some(Ok(JoinedItem::Gap(gap)))) = item else {
            panic!("{item:?}");
        };
        assert_eq!(
            (gap.reason, gap.last_known, gap.next_found),
            (
                GapReason::LivePositionMissing,
                Some(at(1, time_of(1))),
                None
            )
        );
        // The item doesn't cover the remembered one if another event comes under its number.
        hub.gets(next, message_with(next, time_of(next) + 1, "another"));
        let (words, error) = all(&mut read);
        assert_eq!((&*words, error.is_some()), (expected, false));
    }
}

/// The cases with files that no run plays yet, each with what the read lacks for it.
const LEFT_OUT: [(&str, &str); 10] = [
    (
        "events-go-behind-the-files-and-a-file-holds-them",
        LIVE_FIRST,
    ),
    (
        "events-go-behind-the-files-and-the-next-file-lacks-them-too",
        LIVE_FIRST,
    ),
    ("live-first-and-both-hold-the-start", LIVE_FIRST),
    ("live-first-and-the-hub-lacks-the-start", LIVE_FIRST),
    (
        "the-files-end-before-an-event-that-the-hub-never-gives",
        LIVE_FIRST,
    ),
    (
        "the-files-hold-an-event-that-the-hub-never-gives",
        LIVE_FIRST,
    ),
    (
        "the-hub-has-another-event-under-the-files-first-number",
        WAY_BACK,
    ),
    ("the-link-breaks-and-the-files-go-on-first", WAY_BACK),
    ("the-link-breaks-and-the-files-have-begun-again", WAY_BACK),
    (
        "the-link-breaks-and-the-hub-goes-on-lower-and-later",
        WAY_BACK,
    ),
];
const LIVE_FIRST: &str = "it knows no read that is live first";
const WAY_BACK: &str =
    "what the files show ends no live read, and takes none back unless they hold its last event";

type Read = JoinedRead<StandIn>;

/// One call. `None` if it waits, and then it is dropped.
fn call<P: HubPartition<Receiver: 'static> + HubQuestion + Clone>(
    read: &mut JoinedRead<P>,
) -> Option<Option<Result<JoinedItem, JoinedReadError>>> {
    match pin!(read.next()).poll(&mut Context::from_waker(Waker::noop())) {
        Poll::Ready(next) => Some(next),
        Poll::Pending => None,
    }
}

fn whole(event: &Reference) -> (EventPosition, Option<&str>) {
    (event.position, Some(&event.offset))
}

/// The name of the specification, and the hub's event, if the error has one. Without an offset, that one can't be used.
fn named(error: &JoinedReadError) -> (String, Option<(EventPosition, Option<&str>)>) {
    let hub = match error {
        JoinedReadError::TwoEvents { hub, .. } | JoinedReadError::TwoHistories { hub, .. } => {
            Some(whole(hub))
        }
        JoinedReadError::TwoEventsOneWithoutOffset { hub, .. } => Some((*hub, None)),
        JoinedReadError::HubBehindTheFiles { hub, .. } => hub.as_ref().map(whole),
        JoinedReadError::Files(FilesError::PositionMismatch(both)) => Some(whole(&both.found)),
        JoinedReadError::Hub(LiveReadError::PositionMismatch(both)) => Some(whole(&both.found)),
        JoinedReadError::Hub(LiveReadError::MismatchWithoutOffset(both)) => {
            Some((both.found, None))
        }
        JoinedReadError::OffsetNotFound { .. } => return ("offset-not-found".to_owned(), None),
        JoinedReadError::Files(error) => return (written_error(error), None),
        JoinedReadError::Hub(error) => return (error_name(error).to_owned(), None),
        JoinedReadError::Storage(_) => return ("request-failed".to_owned(), None),
        JoinedReadError::NoAnswer { .. } | JoinedReadError::PastUnreadable => {
            panic!("no case has this: {error}")
        }
    };
    ("position-mismatch".to_owned(), hub)
}

/// What a case asks, and its events.
struct Case<'c> {
    asked: &'c Value,
    events: Value,
}

impl Case<'_> {
    /// The first event of the files that fits the start. At a resume, that is the first one behind the event.
    fn first_of_the_files(&self) -> Reference {
        let start = &self.asked["start"];
        let part = |kind: &str| start.get(kind);
        let fits = |event: &Value| {
            let number = event["seq"].as_i64();
            if let Some(from) = part("at_sequence_number") {
                number >= from.as_i64()
            } else if let Some(time) = part("at_time") {
                let moments = [&event["enqueued"], time].map(|time| moment(time.as_str().unwrap()));
                moments[0] >= moments[1]
            } else if let Some(at) = part("at_offset").or(part("after_offset")) {
                let (offset, its_number) = offset_of(at);
                event["offset"] == *offset && (its_number.is_none() || number == its_number)
            } else if let Some(known) = part("at_event").or(part("after_event")) {
                number > known["seq"].as_i64()
            } else {
                assert_eq!(start, "earliest");
                true
            }
        };
        let files = self.asked["files"].as_array().unwrap().iter();
        let blocks = files.flat_map(|file| {
            self.events["files"][file.as_str().unwrap()]
                .as_array()
                .unwrap()
        });
        let events = self.events["events"].as_array().unwrap();
        blocks
            .flat_map(|block| block.as_array().unwrap())
            .map(|number| events.iter().find(|event| event["seq"] == *number).unwrap())
            .find(|event| fits(event))
            .map(reference)
            .unwrap()
    }

    /// The files whose requests fail, by the seconds that they have on the shelf, and how often they do. `None` for each time.
    fn failing(&self) -> Vec<(u64, Option<usize>)> {
        let fails = self.asked.get("requests_fail").and_then(Value::as_object);
        let files = self.asked["files"].as_array().unwrap();
        let of_one = |(path, how): (&String, &Value)| {
            let place = files.iter().position(|file| file == path).unwrap();
            let times = match how.as_str().unwrap() {
                "every-time" => None,
                "until-asked-again" => Some(1),
                other => panic!("{other}"),
            };
            (10 * (u64::try_from(place).unwrap() + 1), times)
        };
        fails.into_iter().flatten().map(of_one).collect()
    }

    /// The stream alone doesn't show that the reader has asked again for each of these files, nor that it has left the hub alone.
    fn checks_the_requests(&self, shelf: &Shelf, hub: &StandIn, lines: &[Value], name: &str) {
        let failing = self.failing();
        for (second, _) in &failing {
            let requests = shelf.searches_of(*second);
            assert!(requests > 1, "{name}: asks for {second}.avro again");
        }
        if !failing.is_empty() && !lines.iter().any(|line| line.get("event").is_some()) {
            assert_eq!((hub.questions(), hub.openings()), (0, 0), "{name}: the hub");
        }
    }

    /// What the line in the stream and the hub's event leave open about the error at the end.
    fn checks_the_end(&self, error: &JoinedReadError, hub: &StandIn) {
        if let JoinedReadError::TwoEvents { files, .. }
        | JoinedReadError::TwoEventsOneWithoutOffset { files, .. } = error
        {
            // By the number of the hub's event, so that no other event of the files passes.
            let mut events = self.events["events"].as_array().unwrap().iter();
            let number = &self.asked["other_event"]["seq"];
            let expected = events.find(|event| event["seq"] == *number).unwrap();
            assert_eq!(whole(files), whole(&reference(expected)));
        } else if let JoinedReadError::TwoHistories { files, .. } = error {
            assert_eq!(whole(files), whole(&self.first_of_the_files()));
        } else if let JoinedReadError::Storage(error) = error {
            let second = tries_of(error) / FAILURES;
            assert!(self.failing().iter().any(|(failing, _)| *failing == second));
        } else if let JoinedReadError::Files(files) = error
            && !matches!(files, FilesError::PositionMismatch(_))
        {
            // A damaged first event of the files ends the read whatever the hub has (decision 0182).
            assert_eq!((hub.questions(), hub.openings()), (0, 0), "{files}");
        }
    }
}

/// What came until the read rests, or until its end. Whether it rests.
fn takes(read: &mut Read, hub: &mut Hub, case: &Case<'_>, lines: &mut Vec<Value>) -> bool {
    let next = call(read);
    goes_on_with(next, read, hub, case, lines)
}

/// The same behind what has come already.
fn goes_on_with(
    mut next: Option<Option<Result<JoinedItem, JoinedReadError>>>,
    read: &mut Read,
    hub: &mut Hub,
    case: &Case<'_>,
    lines: &mut Vec<Value>,
) -> bool {
    let asked = case.asked;
    while let Some(come) = next {
        match come {
            None => return false,
            Some(Ok(JoinedItem::Gap(gap))) => lines.push(written_gap(&gap)),
            Some(Ok(JoinedItem::ModeChange(change))) => {
                let (from, to) = if change.reason.is_to_the_hub() {
                    ("files", "live")
                } else {
                    ("live", "files")
                };
                lines.push(json!({ "mode_change": {
                    "from": from,
                    "to": to,
                    "reason": change.reason.word(),
                    "reference": change.reference,
                }}));
            }
            Some(Ok(JoinedItem::Events { origin, events })) => {
                assert!(events.events().next().is_some(), "a batch is empty");
                for event in events.events() {
                    let mut line = written(event, asked["include_offset"].as_bool().unwrap());
                    line["event"]["origin"] = json!(match origin {
                        Origin::Files => "files",
                        Origin::Live => "live",
                    });
                    lines.push(line);
                }
                has_a_checkpoint_behind_each_event(
                    events,
                    Some(&case.events),
                    origin == Origin::Live,
                );
                hub.sees_an_event_come_out();
            }
            Some(Err(error)) => {
                let (name, found) = named(&error);
                assert_eq!(found, asked.get("other_event").map(named_event));
                case.checks_the_end(&error, &hub.stand_in);
                if let JoinedReadError::OffsetNotFound { files, .. } = &error {
                    assert_eq!(asked["unread"], json!([]), "no case has such files here");
                    let FilesError::OffsetNotFound {
                        count: 0,
                        other_number,
                        ..
                    } = files
                    else {
                        panic!("{files}");
                    };
                    assert_eq!(json!(other_number), asked["other_number"]);
                }
                lines.push(json!({ "end": { "error": name } }));
            }
        }
        next = call(read);
    }
    true
}

/// Whether the read has come to the end of its files and waits there. No receiver is open between two checks. In the hub, one is.
fn rests_behind_the_files(lines: &[Value]) -> bool {
    let mut lines = lines.iter().rev();
    lines
        .find(|line| line.get("event").is_some() || line.get("mode_change").is_some())
        .is_some_and(|line| line["event"]["origin"] == "files")
}

/// Of the last event that came.
fn last_number(lines: &[Value]) -> i64 {
    let mut numbers = lines.iter().rev().map(|line| &line["event"]["seq"]);
    numbers.find_map(Value::as_i64).unwrap()
}

/// If a file comes in this step, it is there now, and the time goes on up to the next listing. No other time runs out meanwhile.
async fn comes(step: &Value, folder: &Path, shelf: &Shelf) -> bool {
    let Some(file) = step.get("file_comes") else {
        return false;
    };
    shelf.gets(Ok(fs::read(folder.join(file.as_str().unwrap())).unwrap()));
    time::advance(TIMES.waits.listing_interval).await;
    true
}

/// Waits until the silence of the files is over, and gives what comes then. If the read waits for the hub, that is nothing yet. The silence counts only while the program
/// waits, and stands still during a check, so nobody can say beforehand how long it takes. It never ends if the hub has had no event
/// behind the `last` one. Then nothing has come after a time that is long enough for any silence. Otherwise it takes its whole time from here on: what has passed before
/// was no silence, or it has begun anew since.
async fn after_the_silence(
    read: &mut Read,
    hub: &Hub,
    last: i64,
    name: &str,
) -> Option<Option<Result<JoinedItem, JoinedReadError>>> {
    let begun = time::Instant::now();
    while begun.elapsed() < TIMES.waits.silence * 5 {
        if let Ok(next) = time::timeout(TIMES.waits.listing_interval / 10, read.next()).await {
            is_due(hub, last, begun, name);
            return Some(next);
        }
        if read.decides_a_switch() {
            is_due(hub, last, begun, name);
            return None;
        }
    }
    assert!(
        !hub.has_been_ahead_of(last),
        "{name}: the silence does not end"
    );
    None
}

/// The silence that began at this moment or later has ended, and may have.
fn is_due(hub: &Hub, last: i64, begun: time::Instant, name: &str) {
    assert!(
        hub.has_been_ahead_of(last),
        "{name}: the silence has ended, and the hub had no later event"
    );
    assert!(
        begun.elapsed() >= TIMES.waits.silence,
        "{name}: the silence was too short"
    );
}

/// The read of a case, by its start.
fn begun(later: LaterFiles, hub: &Hub, asked: &Value) -> Read {
    let (stand_in, entries) = (hub.stand_in.clone(), Limits::default().max_map_entries);
    let start = &asked["start"];
    let number = start["at_sequence_number"]
        .as_i64()
        .or_else(|| Some(start["after_sequence_number"].as_i64()? + 1));
    if let Some(number) = number {
        let start = SoughtStart::at(Some(number)).unwrap();
        return JoinedRead::at_a_number(later, start, stand_in, entries, TIMES, at_once());
    }
    if start == "newest" {
        return JoinedRead::at_the_newest(later, stand_in, entries, TIMES, at_once());
    }
    if let Some(time) = start["at_time"].as_str().map(moment) {
        let time = first_millisecond(time).unwrap();
        return JoinedRead::at_a_time(later, time, stand_in, entries, TIMES, at_once());
    }
    match start_of(asked) {
        Start::AtOffset {
            offset,
            sequence_number,
        } => {
            let start = OffsetStart::at(offset, sequence_number);
            JoinedRead::at_an_offset(later, start, stand_in, entries, TIMES, at_once())
        }
        Start::AfterOffset {
            offset,
            sequence_number,
        } => {
            let start = OffsetStart::after(offset, sequence_number);
            JoinedRead::at_an_offset(later, start, stand_in, entries, TIMES, at_once())
        }
        Start::Resume(resume) => {
            JoinedRead::from_a_checkpoint(later, resume, stand_in, entries, TIMES, at_once())
        }
        Start::Earliest | Start::Newest | Start::AtNumber(_) | Start::AtTime(_) => {
            JoinedRead::new(later, stand_in, entries, TIMES, at_once())
        }
    }
}

/// The checkpoint is that of the case, or still the start if nothing has come out. Behind an offset, it can have changed by then.
fn checks_the_first_checkpoint(read: &Read, asked: &Value, lines: &[Value], name: &str) {
    if !lines.is_empty() {
        let expected = first_checkpoint_of(asked);
        assert!(
            read.first_checkpoint() == expected.as_ref(),
            "{name}: the first checkpoint"
        );
    } else if asked["start"].get("after_offset").is_none() {
        let expected = what_the_step_gives(asked);
        assert!(
            read.first_checkpoint() == expected.as_ref(),
            "{name}: the checkpoint before the first item"
        );
    }
}

/// The step never waits here, since the hub answers at once. Only at the newest event is it asked.
fn takes_the_step(read: &mut Read, hub: &Hub, asked: &Value, name: &str) {
    let step =
        pin!(read.finds_the_first_checkpoint()).poll(&mut Context::from_waker(Waker::noop()));
    let Poll::Ready(Ok(given)) = step else {
        panic!("{name}: the step");
    };
    assert!(
        given == what_the_step_gives(asked).as_ref(),
        "{name}: what the step gives"
    );
    let questions = usize::from(asked["start"] == "newest");
    let asked = (hub.stand_in.questions(), hub.stand_in.openings());
    assert_eq!(asked, (questions, 0), "{name}: the step");
}

async fn play(folder: &Path, asked: &Value, hands_over: HandsOver, with_the_step: bool) {
    let name = format!("{}, {hands_over:?}, {with_the_step}", folder.display());
    let files = Files::of_case(folder, asked);
    let listed = files.listed();
    let shelf = Shelf::with(&listed);
    let mut hub = Hub::of_case(folder, asked, hands_over);
    if let HandsOver::One = hands_over {
        // No file comes in one piece then either.
        shelf.gives_parts_of(150);
    }
    let later = if asked["start"] == "newest" {
        shelf.unlisted()
    } else {
        shelf.later()
    };
    let case = Case {
        asked,
        events: json_of(&folder.join("events.json")),
    };
    // Each first request for such a file is for its first byte too.
    let answers = case.failing().into_iter().map(|(second, fails)| Answers {
        second,
        bytes: 0..1,
        fails,
        with: None,
    });
    shelf.answers_by(answers.collect(), None);
    let mut read = begun(later, &hub, asked);
    if with_the_step {
        takes_the_step(&mut read, &hub, asked, &name);
    }
    let (mut lines, mut at_rest) = (Vec::new(), Vec::new());
    let mut rests = takes(&mut read, &mut hub, &case, &mut lines);
    let mut steps = asked["steps"].as_array().unwrap().iter();
    while rests {
        at_rest.push(lines.len());
        checks_the_first_checkpoint(&read, asked, &lines, &name);
        let Some(step) = steps.next() else {
            break;
        };
        match step.get("time_runs_out") {
            Some(time) if time == "silence-of-the-files" => {
                let next = after_the_silence(&mut read, &hub, last_number(&lines), &name).await;
                rests = goes_on_with(next, &mut read, &mut hub, &case, &mut lines);
                continue;
            }
            Some(time) => {
                assert_eq!(time, "answer-time", "{name}");
                time::advance(ANSWER_TIME).await;
            }
            None if comes(step, folder, &shelf).await => {}
            None => {
                hub.does(step);
                // Before the hub is opened, a start at a number asks how far it goes, once a second.
                if step.get("arrives").is_some() && hub.stand_in.openings() == 0 {
                    time::advance(Duration::from_secs(1)).await;
                }
            }
        }
        rests = takes(&mut read, &mut hub, &case, &mut lines);
    }
    assert!(steps.next().is_none(), "{name}: the read ended too early");
    checks_the_first_checkpoint(&read, asked, &lines, &name);
    let expected = fs::read_to_string(folder.join("expected.jsonl")).unwrap();
    let expected = expected
        .lines()
        .map(|line| serde_json::from_str(line).unwrap());
    assert_eq!(lines, expected.collect::<Vec<Value>>(), "{name}");
    assert_eq!(json!(at_rest), asked["lines_at_rest"], "{name}");
    let open = usize::from(rests && !rests_behind_the_files(&lines));
    assert_eq!(hub.stand_in.still_open(), open, "{name}");
    case.checks_the_requests(&shelf, &hub.stand_in, &lines, &name);
}

#[tokio::test(start_paused = true)]
async fn the_cases_with_files_from_any_start_but_those_left_out_give_their_streams() {
    let left_out: BTreeSet<_> = LEFT_OUT.iter().map(|(name, _)| *name).collect();
    let mut played = 0;
    let mut not_met = left_out.clone();
    for folder in cases("live") {
        let asked = json_of(&folder.join("case.json"));
        let name = folder.file_name().unwrap().to_str().unwrap();
        if asked.get("files").is_none() || not_met.remove(name) {
            continue;
        }
        for hands_over in BOTH_WAYS {
            for with_the_step in [false, true] {
                // Each read has a turn of the runtime to itself.
                tokio::task::yield_now().await;
                play(&folder, &asked, hands_over, with_the_step).await;
            }
        }
        played += 1;
    }
    assert!(not_met.is_empty(), "there are no such cases: {not_met:?}");
    // So that cases cannot get lost.
    assert!(played >= 139, "{played}");
}

/// Files with one block each. The events have the times and the offsets of [`message`].
fn files_with(blocks: &[&[i64]]) -> Files {
    let events = |numbers: &[i64]| {
        let events = numbers.iter();
        json!(
            events
                .map(|number| json!([number, time_of(*number), number.to_string()]))
                .collect::<Vec<_>>()
        )
    };
    made(
        blocks
            .iter()
            .map(|numbers| json!({ "blocks": [events(numbers)], "fault": null })),
    )
}

fn made(files: impl IntoIterator<Item = Value>) -> Files {
    let maker = FileMaker::new();
    Files::with_states(files.into_iter().map(|file| maker.make(&file)))
}

fn hub_with(hands_over: HandsOver, numbers: impl IntoIterator<Item = i64>) -> StandIn {
    let hub = StandIn::new(hands_over, 10);
    gets(&hub, numbers);
    hub
}

fn gets(hub: &StandIn, numbers: impl IntoIterator<Item = i64>) {
    for number in numbers {
        hub.gets(number, message(number));
    }
}

/// All that comes until the read waits, or until its end. An event is its number with the first letter of its origin.
fn all<P: HubPartition<Receiver: 'static> + HubQuestion + Clone>(
    read: &mut JoinedRead<P>,
) -> (String, Option<JoinedReadError>) {
    let mut words = String::new();
    while let Some(Some(next)) = call(read) {
        match next {
            Ok(JoinedItem::Events { origin, events }) => {
                for event in events.events() {
                    let letter = match origin {
                        Origin::Files => 'f',
                        Origin::Live => 'l',
                    };
                    write!(words, "{}{letter} ", event.sequence_number()).unwrap();
                }
            }
            Ok(JoinedItem::Gap(gap)) => write!(words, "{} ", gap.reason.word()).unwrap(),
            Ok(JoinedItem::ModeChange(change)) => {
                write!(words, "caught-up-at-{} ", change.reference).unwrap();
            }
            Err(error) => {
                assert!(matches!(call(read), Some(None)), "the error is the last");
                return (words, Some(error));
            }
        }
    }
    (words, None)
}

/// Runs the test with a read over these files and this hub.
fn with<T>(files: &Files, hub: &StandIn, test: impl FnOnce(&mut Read) -> T) -> T {
    let listed = files.listed();
    test(&mut JoinedRead::new(
        Shelf::with(&listed).later(),
        hub.clone(),
        10,
        TIMES,
        at_once(),
    ))
}

#[tokio::test(start_paused = true)]
async fn a_files_error_comes_before_the_look_at_the_hub() {
    let hub = hub_with(HandsOver::All, 1..4);
    let gone = made([json!({ "blocks": [], "fault": "file-gone" })]);
    let (words, error) = with(&gone, &hub, all);
    assert_eq!(words, "");
    assert!(matches!(error, Some(JoinedReadError::Files(_))));
    assert_eq!(hub.openings(), 0);
}

/// Each call is dropped while it waits for a file. The next file is asked for only once the events before it have come out, and the hub only once there is an event to
/// compare with its own.
#[tokio::test(start_paused = true)]
async fn each_file_is_fetched_once_in_its_turn_whatever_calls_are_dropped() {
    let hub = hub_with(HandsOver::All, 1..5);
    let files = files_with(&[&[], &[1], &[2], &[3]]);
    let shelf = Shelf::with(&files.listed());
    let mut read = JoinedRead::new(shelf.later(), hub.clone(), 10, TIMES, at_once());
    for (answered, words, asked) in [
        (0, "", &["10.avro"][..]),
        (1, "", &["10.avro", "20.avro"]),
        (2, "1f ", &["10.avro", "20.avro", "30.avro"]),
        (3, "2f ", &["10.avro", "20.avro", "30.avro", "40.avro"]),
    ] {
        shelf.answers_so_many_fetches(answered);
        assert!(matches!(all(&mut read), (came, None) if came == words));
        assert!(call(&mut read).is_none());
        assert_eq!(shelf.fetched(), asked);
        assert_eq!(hub.openings(), u64::from(answered > 1));
    }
    shelf.answers_so_many_fetches(4);
    assert_eq!(all(&mut read).0, "3f caught-up-at-3 4l ");
    assert_eq!(shelf.fetched().len(), 4);
}

/// A block may have one record here. The second file has two, and the hub isn't read for that.
#[tokio::test(start_paused = true)]
async fn the_first_files_have_the_limits_of_the_program() {
    let hub = hub_with(HandsOver::All, 1..5);
    let shelf = Shelf::with(&files_with(&[&[1], &[2, 3]]).listed());
    for (max_block_records, expected) in [(1, "1f "), (2, "1f 2f 3f caught-up-at-3 4l ")] {
        let limits = Limits {
            max_block_records,
            ..Limits::default()
        };
        let mut read = JoinedRead::new(shelf.read_by(limits), hub.clone(), 10, TIMES, at_once());
        let (words, error) = all(&mut read);
        assert_eq!(words, expected);
        let kind = error.map(|error| {
            let JoinedReadError::Files(FilesError::Read(crate::ReadError::Capture(of_the_file))) =
                &error
            else {
                panic!("{error:?}");
            };
            of_the_file.kind()
        });
        let too_many = crate::CaptureErrorKind::LimitExceeded;
        assert_eq!(kind, (max_block_records == 1).then_some(too_many));
    }
}

/// A request for the third file has failed for good.
#[tokio::test(start_paused = true)]
async fn the_events_before_a_failed_request_come_out() {
    for (answered, expected, openings) in [(0, "", 0), (2, "1f 2f ", 1)] {
        let hub = hub_with(HandsOver::All, 1..5);
        let shelf = Shelf::with(&files_with(&[&[1], &[2], &[3]]).listed());
        let mut read = JoinedRead::new(shelf.later(), hub.clone(), 10, TIMES, at_once());
        shelf.answers_so_many_fetches(answered);
        assert!(matches!(all(&mut read), (words, None) if words == expected));
        shelf.fails();
        let (words, error) = all(&mut read);
        assert_eq!(words, "");
        assert!(
            matches!(error, Some(JoinedReadError::Storage(_))),
            "{error:?}"
        );
        assert_eq!((hub.openings(), hub.still_open()), (openings, 0));
    }
}

#[tokio::test(start_paused = true)]
async fn a_files_error_does_not_lead_to_the_hub() {
    let hub = hub_with(HandsOver::All, 1..4);
    let events = json!([[1, time_of(1), "1"]]);
    let files = made([
        json!({ "blocks": [events], "fault": null }),
        json!({ "blocks": [], "fault": "file-gone" }),
    ]);
    let (words, error) = with(&files, &hub, all);
    assert_eq!(words, "1f ");
    assert!(matches!(error, Some(JoinedReadError::Files(_))));
    // That was the look at the beginning.
    assert_eq!((hub.openings(), hub.still_open()), (1, 0));
}

/// A step in the numbers between two files gives its gap item here too.
#[tokio::test(start_paused = true)]
async fn the_receiver_of_the_look_closes_before_the_files_give_an_event() {
    let hub = hub_with(HandsOver::All, [2, 5, 6]);
    with(&files_with(&[&[1, 2], &[5]]), &hub, |read| {
        let Some(Some(Ok(JoinedItem::Events { origin, events }))) = call(read) else {
            panic!("the files' events come first");
        };
        let numbers = events.events().map(|event| event.sequence_number());
        assert_eq!((origin, numbers.collect()), (Origin::Files, vec![1, 2]));
        assert_eq!((hub.openings(), hub.still_open()), (1, 0));
        let (words, error) = all(read);
        assert_eq!(words, "files-continuity-unproven 5f caught-up-at-5 6l ");
        assert!(error.is_none());
        assert_eq!((hub.openings(), hub.still_open()), (2, 1));
    });
}

#[tokio::test(start_paused = true)]
async fn a_silent_hub_ends_the_read_before_the_first_event() {
    let hub = hub_with(HandsOver::All, []);
    let files = files_with(&[&[1]]);
    let listed = files.listed();
    let mut read = JoinedRead::new(
        Shelf::with(&listed).later(),
        hub.clone(),
        10,
        TIMES,
        usual(),
    );
    // One answer time covers the whole look, with all its openings (decision 0067, point 2).
    hub.answers_no_opening();
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_secs(4)).await;
    hub.answers_openings();
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_secs(2)).await;
    hub.ends(EndingKind::ConnectionFailed, None);
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_millis(3_999)).await;
    assert_eq!(hub.still_open(), 0);
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_millis(1)).await;
    let (words, error) = all(&mut read);
    assert_eq!(words, "");
    assert_eq!(
        error.unwrap().to_string(),
        "the hub gave no event for 10 seconds"
    );
    assert_eq!((hub.openings(), hub.still_open()), (2, 0));
}

/// The program was away for longer than the answer time, and the event came in between.
#[tokio::test(start_paused = true)]
async fn an_event_that_has_come_counts_however_late_the_program_looks() {
    let hub = hub_with(HandsOver::All, []);
    let files = files_with(&[&[1]]);
    let listed = files.listed();
    let mut read = JoinedRead::new(
        Shelf::with(&listed).later(),
        hub.clone(),
        10,
        TIMES,
        usual(),
    );
    assert!(call(&mut read).is_none());
    time::advance(ANSWER_TIME * 6).await;
    gets(&hub, [1]);
    let (words, error) = all(&mut read);
    assert_eq!(words, "1f caught-up-at-1 ");
    assert!(error.is_none());
}

/// The error says that the hub was away, and not that it was silent.
#[tokio::test(start_paused = true)]
async fn a_hub_that_lets_nobody_in_ends_the_read_with_why() {
    for has_failed in [false, true] {
        let hub = hub_with(HandsOver::All, [1]);
        hub.answers_no_opening();
        let files = files_with(&[&[1]]);
        let listed = files.listed();
        let strategy = Noting::waiting([Some(Duration::ZERO), Some(ANSWER_TIME * 2)]);
        let access = asking(strategy, None);
        let mut read =
            JoinedRead::new(Shelf::with(&listed).later(), hub.clone(), 10, TIMES, access);
        assert!(call(&mut read).is_none());
        let why = if has_failed {
            hub.fails_openings([(EndingKind::TooBusy, Step::OpeningTheReceiver, None)]);
            hub.answers_openings();
            assert!(call(&mut read).is_none());
            "the hub is too busy, while Spruit opened the receiver"
        } else {
            "no receiver was open yet"
        };
        time::advance(ANSWER_TIME).await;
        let error = all(&mut read).1.unwrap();
        assert_eq!(
            error.to_string(),
            format!("the hub gave no event for 10 seconds; the last trouble: {why}")
        );
        assert_eq!(hub.still_open(), 0);
    }
}

#[tokio::test(start_paused = true)]
async fn tries_that_end_before_the_answer_time_end_the_read() {
    let hub = hub_with(HandsOver::All, [1]);
    hub.answers_no_opening();
    let files = files_with(&[&[1]]);
    let listed = files.listed();
    let access = asking(Noting::waiting([]), Some(ANSWER_TIME / 2));
    let mut read = JoinedRead::new(Shelf::with(&listed).later(), hub.clone(), 10, TIMES, access);
    assert!(call(&mut read).is_none());
    time::advance(ANSWER_TIME / 2).await;
    let (words, error) = all(&mut read);
    assert_eq!(words, "");
    let error = error.unwrap();
    assert!(
        matches!(error, JoinedReadError::Hub(LiveReadError::GaveUp { .. })),
        "{error}"
    );
}

#[tokio::test(start_paused = true)]
async fn an_ending_in_the_look_ends_the_read() {
    let hub = hub_with(HandsOver::All, []);
    with(&files_with(&[&[1]]), &hub, |read| {
        assert!(call(read).is_none());
        hub.ends(EndingKind::TakenOver, Some(Condition::LinkStolen));
        let (words, error) = all(read);
        assert_eq!(words, "");
        assert!(matches!(
            error,
            Some(JoinedReadError::Hub(LiveReadError::Ended { .. }))
        ));
    });
}

/// The hub was deleted and made again under its name. Without this, all events of the files would be passed over without a sign.
#[tokio::test(start_paused = true)]
async fn a_hub_with_another_history_ends_the_read() {
    for (later, is_another) in [(10_000, false), (10_001, true)] {
        let hub = StandIn::new(HandsOver::All, 10);
        hub.gets(0, message_with(0, time_of(5) + later, "0"));
        let (words, error) = with(&files_with(&[&[5]]), &hub, all);
        assert_eq!(
            words,
            if is_another {
                "position-mismatch "
            } else {
                "0l "
            }
        );
        let seen = matches!(error, Some(JoinedReadError::TwoHistories { files, hub })
            if files.position == at(5, time_of(5)) && whole(&hub) == (at(0, time_of(5) + later), Some("0")));
        assert_eq!(seen, is_another);
    }
}

/// The hub goes on with a greater number, and much later. That is no other history.
#[tokio::test(start_paused = true)]
async fn a_later_number_of_the_hub_shows_no_other_history_however_late_it_is() {
    for later in [1, 10_001] {
        let hub = StandIn::new(HandsOver::All, 10);
        hub.gets(7, message_with(7, time_of(5) + later, "7"));
        let (words, error) = with(&files_with(&[&[5]]), &hub, all);
        assert_eq!((&*words, error.is_some()), ("5f ", false), "{later}");
    }
}

#[tokio::test(start_paused = true)]
async fn a_read_that_begins_in_the_hub_can_begin_with_an_event_that_cannot_be_read() {
    let hub = StandIn::new(HandsOver::All, 10);
    hub.gets(1, unreadable(1));
    gets(&hub, [2, 3]);
    let (words, error) = with(&files_with(&[&[2]]), &hub, all);
    assert_eq!(words, "event-unreadable 2l 3l ");
    assert!(error.is_none());
}

/// The item stands right before the event that comes in place of the missing one, also in the middle of a block.
#[tokio::test(start_paused = true)]
async fn the_files_do_not_go_past_an_event_that_the_hub_has_shown() {
    let hub = hub_with(HandsOver::All, 4..8);
    for blocks in [&[&[1, 2, 3, 5, 6][..]][..], &[&[1, 2, 3], &[5, 6]]] {
        let (words, error) = with(&files_with(blocks), &hub, all);
        // Between two files, one item stands for both matters.
        let expected = "1f 2f 3f known-event-missing 5f 6f caught-up-at-6 7l ";
        assert_eq!(words, expected);
        assert!(error.is_none());
    }
    let another = json!([[3, time_of(3), "3"], [4, time_of(9), "4"]]);
    let files = made([json!({ "blocks": [another], "fault": null })]);
    let (words, error) = with(&files, &hub, all);
    // Behind the files, the hub's event 4 is another one than theirs. So the check finds two histories.
    assert_eq!(words, "3f known-event-missing 4f position-mismatch ");
    assert!(error.is_none());
}

#[tokio::test(start_paused = true)]
async fn the_hub_does_not_go_past_the_first_event_of_the_files() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [3, 4, 6]);
        let (words, error) = with(&files_with(&[&[5, 6]]), &hub, all);
        assert_eq!(words, "3l 4l known-event-missing 6l ");
        assert!(error.is_none());

        let hub = hub_with(hands_over, [3]);
        hub.gets(6, unreadable(6));
        let (words, error) = with(&files_with(&[&[5, 6]]), &hub, all);
        assert_eq!(words, "3l known-event-missing event-unreadable ");
        assert!(error.is_none());
    }
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_lacks_the_last_event_is_read_once_the_files_have_been_silent() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [1, 2, 3, 6]);
        let files = files_with(&[&[1, 2, 3]]);
        let listed = files.listed();
        let later = Shelf::with(&listed).later();
        let mut read = JoinedRead::new(later, hub.clone(), 10, TIMES, at_once());
        assert!(matches!(call(&mut read), Some(Some(Ok(_)))));
        hub.removes_up_to(3);
        assert!(matches!(all(&mut read), (words, None) if words.is_empty()));
        let next = time::timeout(TIMES.waits.silence * 2, read.next()).await;
        assert!(matches!(next, Ok(Some(Ok(JoinedItem::ModeChange(change))))
            if change.reason == WhyElsewhere::FilesStalled && change.reference == 3));
        assert_eq!(all(&mut read).0, "live-position-missing 6l ");
        // The first look, the check, and the switch.
        assert_eq!((hub.openings(), hub.still_open()), (3, 1));
    }
}

/// The hub's first event can't be used, and the files hold the same one or an earlier one. The read begins there, and the hub's event is remembered. If it comes before the files'
/// first one, its error ends the read.
#[tokio::test(start_paused = true)]
async fn the_files_are_enough_if_the_hubs_first_event_cannot_be_used() {
    const MISSED: &str = "2f known-event-missing 4f caught-up-at-4 5l ";
    for hands_over in BOTH_WAYS {
        for (number, message, files, expected) in [
            (
                3,
                without_an_offset(3),
                vec![2, 3, 4],
                "2f 3f 4f caught-up-at-4 5l ",
            ),
            (
                3,
                without_a_time(3),
                vec![2, 3, 4],
                "2f 3f 4f caught-up-at-4 5l ",
            ),
            (
                3,
                without_an_offset(3),
                vec![3, 4],
                "3f 4f caught-up-at-4 5l ",
            ),
            (3, without_a_time(3), vec![3, 4], "3f 4f caught-up-at-4 5l "),
            // The files lack it.
            (3, without_an_offset(3), vec![2, 4], MISSED),
            (3, without_a_time(3), vec![2, 4], MISSED),
            // Its error stands.
            (2, without_an_offset(2), vec![3, 4], ""),
            (2, without_a_time(2), vec![3, 4], ""),
        ] {
            let hub = hub_with(hands_over, []);
            hub.gets(number, message);
            gets(&hub, number + 1..6);
            let (words, error) = with(&files_with(&[&files]), &hub, all);
            assert_eq!(words, expected, "{number}, {files:?}");
            let is_its_own = matches!(error, Some(JoinedReadError::Hub(LiveReadError::Message(_))));
            assert_eq!(
                (is_its_own, error.is_some()),
                (words.is_empty(), words.is_empty())
            );
        }
    }
}

/// Behind the lost place comes a message that can't be placed, and the strategy panics as it hears of the hub's answer.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_goes_before_a_missing_last_event() {
    for panics in [false, true] {
        let hub = hub_with(HandsOver::All, [1, 2, 3]);
        let files = files_with(&[&[1, 2, 3]]);
        let listed = files.listed();
        let strategy = Noting::waiting([]);
        let access = asking(Arc::clone(&strategy), None);
        let mut read =
            JoinedRead::new(Shelf::with(&listed).later(), hub.clone(), 10, TIMES, access);
        assert!(matches!(call(&mut read), Some(Some(Ok(_)))));
        hub.removes_up_to(3);
        hub.gets(6, without_an_offset(6));
        if panics {
            strategy.panics_in(Call::Ended);
        }
        let next = time::timeout(TIMES.waits.silence * 2, read.next()).await;
        if panics {
            assert!(matches!(
                next,
                Ok(Some(Err(JoinedReadError::Hub(
                    LiveReadError::StrategyPanicked(_)
                ))))
            ));
        } else {
            assert!(matches!(next, Ok(Some(Ok(JoinedItem::ModeChange(_))))));
            let (words, error) = all(&mut read);
            assert_eq!(words, "live-position-missing ");
            assert!(matches!(
                error,
                Some(JoinedReadError::Hub(LiveReadError::Message(_)))
            ));
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_hub_with_another_event_at_the_end_of_the_files_gives_an_item() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [1]);
        hub.gets(2, message_with(2, 7, "secret-1"));
        gets(&hub, [3]);
        let last = json!([[1, time_of(1), "1"], [2, time_of(2), "secret-2"]]);
        let files = made([json!({ "blocks": [last], "fault": null })]);
        let (words, error) = with(&files, &hub, all);
        assert_eq!(words, "1f 2f position-mismatch ");
        assert!(error.is_none());
        assert_eq!(hub.still_open(), 0);
    }
}

/// The error has all three fields of both events with the number 2, and shows no offset.
#[track_caller]
fn two_events(error: &JoinedReadError, files: (i64, &str), hub: (i64, &str)) {
    let expected = [files, hub].map(|(time, offset)| Reference {
        position: at(2, time),
        offset: offset.to_owned(),
    });
    let JoinedReadError::TwoEvents { files, hub } = error else {
        panic!("{error}");
    };
    assert!([files, hub] == [&expected[0], &expected[1]]);
    assert!(!format!("{error} {error:?}").contains("secret"));
}

#[tokio::test(start_paused = true)]
async fn two_first_events_under_one_number_end_the_read_with_both() {
    let readable = message_with(2, 7, "secret-1");
    let unreadable = [&readable[..], &[0xff]].concat();
    for message in [readable, unreadable] {
        let hub = StandIn::new(HandsOver::All, 10);
        hub.gets(2, message);
        let first = json!([[2, time_of(2), "secret-2"]]);
        let files = made([json!({ "blocks": [first], "fault": null })]);
        let (words, error) = with(&files, &hub, all);
        assert_eq!(words, "position-mismatch ");
        two_events(&error.unwrap(), (time_of(2), "secret-2"), (7, "secret-1"));
        assert_eq!(hub.still_open(), 0);
    }
}

/// The error can't name the offset of the hub's event.
#[tokio::test(start_paused = true)]
async fn another_first_event_without_a_usable_offset_ends_the_read() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 10);
        hub.gets(2, another_without_an_offset(2));
        let (words, error, still_open) = with(&files_with(&[&[2]]), &hub, |read| {
            let gap = call(read).flatten().unwrap().unwrap();
            assert!(matches!(gap, JoinedItem::Gap(gap)
                if gap == Gap { reason: GapReason::PositionMismatch, last_known: None, next_found: None }));
            // The receiver is closed before the item comes out, and the read itself is still there.
            let still_open = hub.still_open();
            let (words, error) = all(read);
            (words, error, still_open)
        });
        assert_eq!((&*words, still_open), ("", 0));
        let Some(JoinedReadError::TwoEventsOneWithoutOffset { files, hub: other }) = error else {
            panic!("it is that error");
        };
        assert_eq!(files.position, at(2, time_of(2)));
        // The maker's own time.
        assert_eq!(other, at(2, 77));
    }
}

#[tokio::test(start_paused = true)]
async fn a_hub_that_has_not_come_so_far_ends_the_read() {
    let hub = hub_with(HandsOver::All, 1..3);
    let (words, error) = with(&files_with(&[&[1, 2, 3]]), &hub, all);
    assert_eq!(words, "1f 2f 3f ");
    let error = error.unwrap();
    assert!(
        matches!(error, JoinedReadError::Hub(LiveReadError::NotOpened { .. })),
        "{error}"
    );
}

#[tokio::test(start_paused = true)]
async fn a_silent_hub_keeps_the_read_behind_the_files() {
    let hub = hub_with(HandsOver::All, 1..4);
    let files = files_with(&[&[1, 2, 3]]);
    let listed = files.listed();
    let mut read = JoinedRead::new(
        Shelf::with(&listed).later(),
        hub.clone(),
        10,
        TIMES,
        usual(),
    );
    assert!(matches!(call(&mut read), Some(Some(Ok(_)))));
    hub.removes_up_to(3);
    assert!(call(&mut read).is_none());
    time::advance(ANSWER_TIME).await;
    assert!(call(&mut read).is_none());
    assert_eq!((hub.openings(), hub.still_open()), (2, 0));
    time::advance(TIMES.waits.check_interval).await;
    assert!(call(&mut read).is_none());
    assert_eq!((hub.openings(), hub.still_open()), (3, 1));
}

#[tokio::test(start_paused = true)]
async fn the_merge_time_goes_on_over_the_switch() {
    let hub = StandIn::new(HandsOver::All, 10);
    let late = 9_000_000;
    gets(&hub, [2, 3]);
    let events = json!([[1, late, "1"], [2, time_of(2), "2"]]);
    let files = made([json!({ "blocks": [events], "fault": null })]);
    with(&files, &hub, |read| {
        let mut found = Vec::new();
        while let Some(Some(next)) = call(read) {
            if let JoinedItem::Events { origin, events } = next.unwrap() {
                let of = events.events();
                found.extend(of.map(|event| (event.sequence_number(), origin, event.merge_time())));
            }
        }
        let late = Timestamp::new(late);
        assert_eq!(
            found,
            [
                (1, Origin::Files, late),
                (2, Origin::Files, late),
                (3, Origin::Live, late)
            ]
        );
    });
}

/// The program lets go of each wait, and time passes between them. One receiver opens for the look and one for the switch.
#[tokio::test(start_paused = true)]
async fn a_dropped_wait_loses_nothing_and_opens_nothing_again() {
    for hands_over in BOTH_WAYS {
        let hub = StandIn::new(hands_over, 2);
        let files = files_with(&[&[1, 2]]);
        let listed = files.listed();
        let mut read = JoinedRead::new(
            Shelf::with(&listed).later(),
            hub.clone(),
            10,
            TIMES,
            usual(),
        );
        // It waits for the opening of the look, and then for its event.
        hub.answers_no_opening();
        assert!(call(&mut read).is_none());
        time::advance(Duration::from_secs(5)).await;
        hub.answers_openings();
        assert!(call(&mut read).is_none());
        time::advance(Duration::from_secs(4)).await;
        assert!(call(&mut read).is_none());
        gets(&hub, [1, 2]);
        // The same at the switch, where the hub has nothing behind the last event yet.
        hub.answers_no_opening();
        let mut words = all(&mut read).0;
        time::advance(Duration::from_secs(9)).await;
        assert!(call(&mut read).is_none());
        hub.answers_openings();
        words += &all(&mut read).0;
        time::advance(Duration::from_secs(60)).await;
        assert!(call(&mut read).is_none());
        gets(&hub, [3]);
        words += &all(&mut read).0;
        assert_eq!(words, "1f 2f caught-up-at-2 3l ");
        assert_eq!((hub.openings(), hub.still_open()), (2, 1));
    }
}

#[tokio::test(start_paused = true)]
async fn a_read_that_is_dropped_leaves_nothing_open() {
    let hub = hub_with(HandsOver::All, []);
    with(&files_with(&[&[1]]), &hub, |read| {
        assert!(call(read).is_none());
        assert_eq!(hub.still_open(), 1);
    });
    assert_eq!(hub.still_open(), 0);
}

#[tokio::test(start_paused = true)]
async fn an_ending_behind_the_switch_names_the_last_event() {
    // Also if that is still one of the files.
    for (last, expected) in [
        (3, "1f 2f caught-up-at-2 3l "),
        (2, "1f 2f caught-up-at-2 "),
    ] {
        let hub = hub_with(HandsOver::All, 1..=last);
        with(&files_with(&[&[1, 2]]), &hub, |read| {
            assert_eq!(all(read).0, expected);
            hub.ends(EndingKind::TakenOver, None);
            let error = all(read).1.unwrap();
            assert_eq!(
                error.to_string(),
                format!(
                    "the read ended behind the event with the sequence number {last}: another reader has taken over the partition, while the receiver was open"
                )
            );
        });
    }
}

/// Right behind the switch, the last event is still one of the files. The hub has shown it, and has to show it again.
#[tokio::test(start_paused = true)]
async fn a_break_behind_the_switch_leaves_no_sign() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, 1..3);
        with(&files_with(&[&[1, 2]]), &hub, |read| {
            assert_eq!(all(read).0, "1f 2f caught-up-at-2 ");
            hub.ends(EndingKind::ConnectionFailed, None);
            gets(&hub, [3]);
            let (words, error) = all(read);
            assert_eq!(words, "3l ");
            assert!(error.is_none());
            hub.ends(EndingKind::ConnectionFailed, None);
            gets(&hub, [4]);
            assert_eq!(all(read).0, "4l ");
        });
        assert_eq!(hub.openings(), 4);
    }
}

/// The item for the lost place covers the remembered event, and the read goes on.
#[tokio::test(start_paused = true)]
async fn the_item_for_a_lost_place_covers_the_remembered_event() {
    let hub = hub_with(HandsOver::All, [3, 4]);
    with(&files_with(&[&[5, 6]]), &hub, |read| {
        assert_eq!(all(read).0, "3l 4l ");
        hub.ends(EndingKind::ConnectionFailed, None);
        gets(&hub, [6]);
        hub.removes_up_to(4);
        let (words, error) = all(read);
        assert_eq!(words, "live-position-missing 6l ");
        assert!(error.is_none());
    });
}

/// The hub has another event under the number of the files' first one. The item says that the files' event is missing, and the hub's comes behind it. So begins the shared
/// case `the-hub-has-another-event-under-the-files-first-number`, which then needs the way back to the files.
#[tokio::test(start_paused = true)]
async fn another_event_of_the_hub_under_the_files_first_number_comes_behind_an_item() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, 3..6);
        hub.gets(6, message_with(6, time_of(6) + 1, "another"));
        gets(&hub, [7]);
        with(&files_with(&[&[6]]), &hub, |read| {
            assert_eq!(all(read).0, "3l 4l 5l known-event-missing 6l 7l ");
        });
        assert_eq!(hub.questions(), 0);
    }
}

/// The remembered event is back, so the stream doesn't go past it. But its offset can't be used, and what was before it has gone.
#[tokio::test(start_paused = true)]
async fn a_remembered_event_that_is_back_hides_no_lost_place() {
    let hub = hub_with(HandsOver::All, [3, 4]);
    with(&files_with(&[&[6, 7]]), &hub, |read| {
        assert_eq!(all(read).0, "3l 4l ");
        hub.ends(EndingKind::ConnectionFailed, None);
        gets(&hub, [5]);
        hub.gets(6, without_an_offset(6));
        hub.removes_up_to(5);
        let (words, error) = all(read);
        assert_eq!(words, "live-position-missing ");
        assert!(matches!(
            error,
            Some(JoinedReadError::Hub(LiveReadError::Message(_)))
        ));
    });
}

/// The files can't hold the first event. So nobody needs them, and a storage that fails ends no such read.
#[tokio::test(start_paused = true)]
async fn a_read_from_the_newest_event_never_lists_the_files() {
    let hub = hub_with(HandsOver::All, [3, 4]);
    let files = files_with(&[&[1, 2, 3]]);
    let shelf = Shelf::with(&files.listed());
    shelf.fails();
    let later = shelf.unlisted();
    let mut read = JoinedRead::at_the_newest(later, hub.clone(), 10, TIMES, at_once());
    assert_eq!(read.file_count(), None);
    assert_eq!(all(&mut read).0, "");
    gets(&hub, [5]);
    assert_eq!(all(&mut read).0, "5l ");
    // Long after the silence of any file.
    let more = time::timeout(TIMES.waits.silence * 3, read.next()).await;
    assert!(more.is_err(), "{more:?}");
    gets(&hub, [6]);
    assert_eq!(all(&mut read).0, "6l ");
    assert_eq!((shelf.listings(), shelf.fetched().len()), (0, 0));
}

#[test]
fn the_count_of_the_files_says_whether_the_list_had_any() {
    for (blocks, count) in [(&[][..], 0), (&[&[1][..], &[2]], 2)] {
        let hub = hub_with(HandsOver::All, []);
        assert_eq!(
            with(&files_with(blocks), &hub, |read| read.file_count()),
            Some(count)
        );
    }
}

/// The item for the remembered event covers the jump. If the hub were asked, the failure of the question could come in its place.
#[tokio::test(start_paused = true)]
async fn no_question_goes_out_at_a_jump_over_the_remembered_event() {
    for hands_over in BOTH_WAYS {
        for (bytes, last) in [(message(6), "6l"), (unreadable(6), "event-unreadable")] {
            let hub = hub_with(hands_over, [3, 4]);
            hub.gets(6, bytes);
            hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
            let (words, error) = with(&files_with(&[&[5, 6]]), &hub, all);
            assert_eq!(words, format!("3l 4l known-event-missing {last} "));
            assert!(error.is_none());
            assert_eq!(hub.questions(), 0);
        }
    }
}

/// The remembered event comes right behind the jump, so the stream goes on, and what the jump means has to be known.
#[tokio::test(start_paused = true)]
async fn a_jump_to_the_remembered_event_is_asked_about_like_any_other() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [3, 5, 6, 8]);
        let (words, error) = with(&files_with(&[&[5, 6]]), &hub, all);
        assert_eq!(words, "3l 5l 6l 8l ");
        assert!(error.is_none());
        assert!(hub.questions() > 0);

        let hub = hub_with(hands_over, [3]);
        with(&files_with(&[&[5, 6]]), &hub, |read| {
            assert_eq!(all(read).0, "3l ");
            hub.falls_silent();
            gets(&hub, 4..7);
            hub.removes_up_to(4);
            hub.goes_on();
            let (words, error) = all(read);
            assert_eq!(words, "live-position-missing 5l 6l ");
            assert!(error.is_none());
        });
    }
}

/// The last event of the files is the one before the jump, and the last known one.
#[tokio::test(start_paused = true)]
async fn a_jump_right_behind_the_files_counts_from_their_last_event() {
    for hands_over in BOTH_WAYS {
        let hub = hub_with(hands_over, [1, 2]);
        with(&files_with(&[&[1, 2]]), &hub, |read| {
            assert_eq!(all(read).0, "1f 2f caught-up-at-2 ");
            hub.falls_silent();
            gets(&hub, 3..6);
            hub.removes_up_to(4);
            hub.goes_on();
            let Some(Some(Ok(JoinedItem::Gap(gap)))) = call(read) else {
                panic!("the hub has removed two events");
            };
            assert_eq!(gap.reason.word(), "live-position-missing");
            assert_eq!(gap.last_known, Some(at(2, time_of(2))));
            assert_eq!(gap.next_found, Some(at(5, time_of(5))));
            assert_eq!(all(read).0, "5l ");
            assert_eq!(hub.questions(), 1);
        });
    }
}

/// The hub gets the answer time that the joined read has.
#[tokio::test(start_paused = true)]
async fn a_jump_in_the_hub_has_the_answer_time_of_the_read() {
    let hub = hub_with(HandsOver::All, [1, 3]);
    hub.answers_no_question();
    let files = files_with(&[]);
    let listed = files.listed();
    let answer_time = Duration::from_secs(3);
    let times = JoinedTimes {
        answer: answer_time,
        ..TIMES
    };
    let mut read = JoinedRead::new(
        Shelf::with(&listed).later(),
        hub.clone(),
        10,
        times,
        usual(),
    );
    assert_eq!(all(&mut read).0, "1l ");
    time::advance(answer_time - Duration::from_millis(1)).await;
    assert!(call(&mut read).is_none());
    time::advance(Duration::from_millis(1)).await;
    assert_eq!(all(&mut read).0, "live-continuity-unproven 3l ");
}

/// A hub that another one replaces after the first opening, as at a failover to a copy that lags behind.
#[derive(Clone)]
struct Moves {
    first: StandIn,
    then: StandIn,
    has_moved: Arc<AtomicBool>,
}

impl HubPartition for Moves {
    type Receiver = StandInReceiver;

    fn open(
        &self,
        place: Place,
    ) -> impl Future<Output = Result<StandInReceiver, Ending>> + Send + 'static {
        if self.has_moved.swap(true, Ordering::Relaxed) {
            self.then.open(place)
        } else {
            self.first.open(place)
        }
    }
}

impl HubQuestion for Moves {
    fn asks(&self) -> impl Future<Output = Answer> + Send + 'static {
        self.then.asks()
    }
}

/// The reader has seen event 4 in the hub before it read the files. Behind them, the hub goes past it.
#[tokio::test(start_paused = true)]
async fn no_question_goes_out_behind_the_files_either_at_a_jump_over_the_remembered_event() {
    for hands_over in BOTH_WAYS {
        let hub = Moves {
            first: hub_with(hands_over, [4]),
            then: hub_with(hands_over, [2, 6]),
            has_moved: Arc::default(),
        };
        let files = files_with(&[&[1, 2]]);
        let listed = files.listed();
        let mut read = JoinedRead::new(
            Shelf::with(&listed).later(),
            hub.clone(),
            10,
            TIMES,
            usual(),
        );
        let mut gaps = Vec::new();
        loop {
            match pin!(read.next()).poll(&mut Context::from_waker(Waker::noop())) {
                Poll::Ready(Some(Ok(JoinedItem::Gap(gap)))) => gaps.push(gap),
                Poll::Ready(Some(Ok(_))) => {}
                Poll::Ready(end) => panic!("{end:?}"),
                Poll::Pending => break,
            }
        }
        let expected = Gap {
            reason: GapReason::KnownEventMissing,
            last_known: Some(at(2, time_of(2))),
            next_found: Some(at(6, time_of(6))),
        };
        assert_eq!(gaps, [expected]);
        assert_eq!(hub.then.questions(), 0);
    }
}

/// The read had been in the hub before, so the error says how far it had come. It knows the events of the files too.
#[tokio::test(start_paused = true)]
async fn an_opening_that_is_refused_after_a_break_names_the_last_event() {
    for (last, expected) in [
        (3, "1f 2f caught-up-at-2 3l "),
        (2, "1f 2f caught-up-at-2 "),
    ] {
        let hub = hub_with(HandsOver::All, 1..=last);
        with(&files_with(&[&[1, 2]]), &hub, |read| {
            assert_eq!(all(read).0, expected);
            hub.fails_openings([(EndingKind::RightRefused, Step::OpeningTheReceiver, None)]);
            hub.ends(EndingKind::ConnectionFailed, None);
            let error = all(read).1.unwrap().to_string();
            let begin =
                format!("no receiver opened behind the event with the sequence number {last}: ");
            assert!(error.starts_with(&begin), "{error}");
        });
    }
}

/// The strategy gives up at the third opening. The first two were for the look and for the switch.
#[tokio::test(start_paused = true)]
async fn tries_that_end_right_behind_the_files_name_their_last_event() {
    let hub = hub_with(HandsOver::All, [1, 2]);
    let files = files_with(&[&[1, 2]]);
    let listed = files.listed();
    let now = Some(Duration::ZERO);
    let access = asking(Noting::waiting([now, now, None]), None);
    let mut read = JoinedRead::new(Shelf::with(&listed).later(), hub.clone(), 10, TIMES, access);
    assert_eq!(all(&mut read).0, "1f 2f caught-up-at-2 ");
    hub.ends(EndingKind::ConnectionFailed, None);
    let error = all(&mut read).1.unwrap();
    let JoinedReadError::Hub(LiveReadError::GaveUp {
        last_sequence_number,
        ..
    }) = error
    else {
        panic!("another error");
    };
    assert_eq!(last_sequence_number, Some(2));
}

/// At the look at where the hub begins, with the files still to come, and behind the switch.
#[tokio::test(start_paused = true)]
async fn a_panic_of_the_strategy_at_a_question_gets_through_the_joined_read() {
    let is_it = |error, panic| matches!(error, Some(JoinedReadError::Hub(LiveReadError::StrategyPanicked(found))) if found == panic);
    let hub = hub_with(HandsOver::All, [3, 5, 6]);
    let (panicked, panic) = a_panic();
    hub.is_told_to_say([Err(panicked)]);
    let (words, error) = with(&files_with(&[&[5, 6]]), &hub, all);
    assert_eq!(words, "3l ");
    assert!(is_it(error, panic));

    let hub = hub_with(HandsOver::All, [1, 2]);
    with(&files_with(&[&[1, 2]]), &hub, |read| {
        assert_eq!(all(read).0, "1f 2f caught-up-at-2 ");
        let (panicked, panic) = a_panic();
        hub.is_told_to_say([Err(panicked)]);
        gets(&hub, [5]);
        let (words, error) = all(read);
        assert_eq!(words, "");
        assert!(is_it(error, panic));
    });
}

/// The hub has given no event of its own yet, but the program has had those of the files.
#[tokio::test(start_paused = true)]
async fn an_error_right_behind_the_files_names_their_last_event() {
    for is_asked in [false, true] {
        let hub = hub_with(HandsOver::All, [1, 2]);
        with(&files_with(&[&[1, 2]]), &hub, |read| {
            assert_eq!(all(read).0, "1f 2f caught-up-at-2 ");
            if is_asked {
                hub.is_told_to_say([Err(NoRange::OutOfMemory)]);
                gets(&hub, [5]);
            } else {
                hub.ends(EndingKind::TakenOver, None);
            }
            let (words, error) = all(read);
            assert_eq!(words, "");
            let error = error.unwrap().to_string();
            let why = if is_asked {
                ", since the hub could not be asked whether events are missing there: memory ran out"
            } else {
                ": another reader has taken over the partition, while the receiver was open"
            };
            let begin = "the read ended behind the event with the sequence number 2";
            assert_eq!(error, format!("{begin}{why}"));
            assert_eq!(hub.questions(), usize::from(is_asked));
        });
    }
}
