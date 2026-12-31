//! The streams of the cases in `testdata/live/` that need the hub alone.

use std::collections::{BTreeSet, VecDeque};
use std::fs;
use std::num::NonZeroUsize;
use std::path::Path;
use std::pin::pin;
use std::time::Duration;

use serde_json::{Value, json};

use super::bytes::hex;
use super::speaking_hub::{SpeakingHub, WithAnswers, good_tokens, looks, settles};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::at_once;
use crate::canonical_form::{cases, json_of, milliseconds, reference, written, written_gap};
use crate::capture::limits::Limits;
use crate::live::hub::{EndingKind, HubPartition, Room};
use crate::live::hub_question::HubQuestion;
use crate::live::live_read::{LiveRead, LiveReadError};
use crate::live::reader::{LiveError, LiveFault};
use crate::live::steps::LiveStart;
use crate::partition::Item;
use crate::partition::resume::Side;

/// The cases that no run plays yet because of their start: the reader first has to ask the hub, or to look for the event.
const LEFT_OUT: [&str; 33] = [
    "a-start-that-has-gone-before-a-missing-time",
    "a-start-that-has-gone-before-a-wrong-offset",
    "a-start-that-has-gone-before-an-unreadable-message",
    "after-a-number",
    "after-a-number-that-has-gone",
    "after-an-offset",
    "after-an-offset-before-an-unreadable-message",
    "after-an-offset-without-a-time",
    "an-offset-that-only-another-event-has",
    "an-offset-with-a-number-that-cannot-be-used",
    "an-offset-with-the-number-of-the-next-event",
    "an-unreadable-message-while-the-read-waits",
    "at-a-number",
    "at-a-number-further-ahead",
    "at-a-number-that-cannot-be-read",
    "at-a-number-that-goes-while-the-reader-waits",
    "at-a-number-that-has-gone",
    "at-a-number-that-the-hub-leaves-out",
    "at-a-time",
    "at-a-time-ahead",
    "at-a-time-ahead-and-events-go",
    "at-a-time-before-everything",
    "at-a-time-on-a-partition-without-events",
    "at-an-offset",
    "at-an-offset-that-the-hub-has-twice",
    "at-an-offset-with-its-number",
    "at-the-next-number",
    "newest",
    "newest-on-a-partition-without-events",
    "newest-when-events-go-while-the-reader-waits",
    "newest-when-every-event-has-gone",
    "newest-without-events-when-the-first-ones-go",
    "right-after-a-number-that-has-gone",
];

/// Whether the reader notices in the case that the hub has been silent for long (decision 0166). It can't do that yet, so no run plays such a case.
fn needs_a_clock(asked: &Value) -> bool {
    let mut steps = asked["steps"].as_array().unwrap().iter();
    steps.any(|step| step.get("time_runs_out").is_some())
}

/// So often the receiver ends in the case.
pub(crate) fn breaks(asked: &Value) -> usize {
    let steps = asked["steps"].as_array().unwrap().iter();
    steps
        .filter(|step| step.get("link_breaks").is_some())
        .count()
}

/// `None` for a start that needs more than a receiver.
fn start_of(asked: &Value) -> Option<LiveStart> {
    let start = &asked["start"];
    if let Some(word) = start.as_str() {
        return (word == "earliest").then_some(LiveStart::Earliest);
    }
    let (kind, event) = start.as_object().unwrap().iter().next().unwrap();
    let side = match &**kind {
        "at_event" => Side::At,
        "after_event" => Side::After {
            merge_time: Some(milliseconds(&event["merge_time"])),
        },
        "after_undelivered_event" => Side::After { merge_time: None },
        _ => return None,
    };
    Some(LiveStart::Event {
        event: reference(event),
        side,
    })
}

/// The hub of a case, and the messages that it has not got yet.
pub(crate) struct Hub {
    pub(crate) stand_in: StandIn,
    to_come: VecDeque<(i64, Vec<u8>)>,
}

impl Hub {
    pub(crate) fn of_case(folder: &Path, asked: &Value, hands_over: HandsOver) -> Self {
        let text = fs::read_to_string(folder.join("messages.jsonl")).unwrap();
        let messages = text.lines().map(|line| {
            let message: Value = serde_json::from_str(line).unwrap();
            let bytes = hex(message["hex"].as_str().unwrap());
            (message["seq"].as_i64().unwrap(), bytes)
        });
        let mut hub = Self {
            stand_in: StandIn::new(hands_over, 3),
            to_come: messages.collect(),
        };
        let state = &asked["hub"];
        if let Some(held) = state["holds"].as_array() {
            let [oldest, newest] = [&held[0], &held[1]].map(|number| number.as_i64().unwrap());
            hub.to_come.retain(|(number, _)| *number >= oldest);
            hub.arrives(newest);
        }
        let last_given = state["last_given"].as_i64().unwrap();
        hub.stand_in.has_given(last_given);
        // Those that it held have gone to it. It gets none that it has removed.
        hub.to_come.retain(|(number, _)| *number > last_given);
        hub
    }

    fn arrives(&mut self, up_to: i64) {
        while let Some((number, message)) =
            self.to_come.pop_front_if(|(number, _)| *number <= up_to)
        {
            self.stand_in.gets(number, message);
        }
    }

    /// If events arrive and others age out in one step, both have happened before the receiver gives anything.
    pub(crate) fn does(&mut self, step: &Value) {
        let parts = step.as_object().unwrap();
        // The strategy of the tests waits for nothing, so the clock can stand still.
        if let Some(number) = parts.get("link_breaks") {
            let ages_out = parts.get("ages_out");
            assert_eq!(parts.len(), 1 + usize::from(ages_out.is_some()), "{step}");
            self.stand_in.ends(EndingKind::ClosedWithoutReason, None);
            self.arrives(number.as_i64().unwrap());
            if let Some(number) = ages_out {
                self.stand_in.removes_up_to(number.as_i64().unwrap());
            }
            return;
        }
        let known = ["arrives", "ages_out"];
        assert!(parts.keys().all(|kind| known.contains(&&**kind)), "{step}");
        let [arrives, ages_out] =
            known.map(|kind| parts.get(kind).map(|number| number.as_i64().unwrap()));
        self.stand_in.falls_silent();
        if let Some(number) = arrives {
            self.arrives(number);
        }
        if let Some(number) = ages_out {
            self.stand_in.removes_up_to(number);
        }
        self.stand_in.goes_on();
    }
}

fn error_name(error: &LiveReadError) -> &'static str {
    match error {
        LiveReadError::Message(LiveError::Event { fault, .. }) => match fault {
            LiveFault::SequenceNumberUnusable => "sequence-number-unusable",
            LiveFault::EnqueuedTimeUnusable => "enqueued-time-unusable",
            LiveFault::OffsetUnusable => "offset-unusable",
            LiveFault::SequenceNumberNotRising => "sequence-number-not-rising",
        },
        LiveReadError::PositionMismatch(_) => "position-mismatch",
        LiveReadError::Message(LiveError::Memory(_))
        | LiveReadError::NotOpened { .. }
        | LiveReadError::GaveUp { .. }
        | LiveReadError::StrategyPanicked(_)
        | LiveReadError::PlaceRefused { .. }
        | LiveReadError::NotTheSame { .. }
        | LiveReadError::NotAsked { .. }
        | LiveReadError::Ended { .. } => panic!("no case has this: {error}"),
    }
}

/// What came until the read rests, or until its end. Whether it rests.
pub(super) async fn takes<P: HubPartition<Receiver: 'static> + HubQuestion>(
    read: &mut LiveRead<P>,
    asked: &Value,
    lines: &mut Vec<Value>,
) -> bool {
    loop {
        let Some(next) = looks(pin!(read.next())).await else {
            return true;
        };
        match next {
            None => return false,
            Some(Ok(Item::Gap(gap))) => lines.push(written_gap(&gap)),
            Some(Ok(Item::Events(events))) => {
                let before = lines.len();
                for event in events.events() {
                    let mut line = written(event, asked["include_offset"].as_bool().unwrap());
                    line["event"]["origin"] = json!("live");
                    lines.push(line);
                }
                assert!(lines.len() > before, "a batch is empty");
            }
            Some(Err(error)) => {
                if let LiveReadError::PositionMismatch(events) = &error {
                    assert!(events.found == reference(&asked["other_event"]));
                }
                lines.push(json!({ "end": { "error": error_name(&error) } }));
            }
        }
    }
}

async fn play<P: HubPartition<Receiver: 'static> + HubQuestion>(
    folder: &Path,
    asked: &Value,
    hands_over: HandsOver,
    partition: impl FnOnce(&StandIn) -> P,
) {
    let name = format!("{}, {hands_over:?}", folder.display());
    let mut hub = Hub::of_case(folder, asked, hands_over);
    let limit = Limits::default().max_map_entries;
    let start = start_of(asked).unwrap();
    let answer_time = Duration::from_secs(10);
    let partition = partition(&hub.stand_in);
    let mut read = LiveRead::new(partition, start, limit, answer_time, at_once());
    let mut lines = Vec::new();
    let mut at_rest = Vec::new();
    let mut rests = takes(&mut read, asked, &mut lines).await;
    let mut steps = asked["steps"].as_array().unwrap().iter();
    while rests {
        at_rest.push(lines.len());
        let Some(step) = steps.next() else {
            break;
        };
        hub.does(step);
        rests = takes(&mut read, asked, &mut lines).await;
    }
    assert!(steps.next().is_none(), "{name}: the read ended too early");
    let expected = fs::read_to_string(folder.join("expected.jsonl")).unwrap();
    let expected: Vec<Value> = expected
        .lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect();
    assert_eq!(lines, expected, "{name}");
    assert_eq!(json!(at_rest), asked["lines_at_rest"], "{name}");
    let openings = u64::try_from(1 + breaks(asked)).unwrap();
    assert_eq!(hub.stand_in.openings(), openings, "{name}");
    settles().await;
    // If the read has ended by itself, nothing waits until the program lets go of it.
    assert_eq!(hub.stand_in.still_open(), usize::from(rests), "{name}");
}

/// The clock of the runtime stands still, so a read that waited for it would rest too early.
#[tokio::test(start_paused = true)]
async fn the_cases_with_the_hub_alone_give_their_streams() {
    let mut played = 0;
    let mut left_out = BTreeSet::new();
    for folder in cases("live") {
        let asked = json_of(&folder.join("case.json"));
        let name = folder.file_name().unwrap().to_str().unwrap();
        if asked.get("files").is_some() || needs_a_clock(&asked) {
            continue;
        }
        if start_of(&asked).is_none() {
            left_out.insert(name.to_owned());
            continue;
        }
        for hands_over in [HandsOver::One, HandsOver::All] {
            play(&folder, &asked, hands_over, StandIn::clone).await;
        }
        // The same hub, behind the real receiver and frames in memory.
        play(&folder, &asked, HandsOver::One, |hub| {
            let room = Room {
                messages: NonZeroUsize::new(3).unwrap(),
                bytes: usize::MAX,
            };
            WithAnswers {
                partition: SpeakingHub::new(hub.clone()).partition(good_tokens(), room),
                answers: hub.clone(),
            }
        })
        .await;
        played += 1;
    }
    assert_eq!(left_out, LEFT_OUT.map(str::to_owned).into());
    // So that cases cannot get lost.
    assert!(played >= 53, "{played}");
}
