//! The streams of the cases in `testdata/live/` that need the hub alone.

use std::collections::VecDeque;
use std::fs;
use std::num::NonZeroUsize;
use std::path::Path;
use std::pin::pin;
use std::time::Duration;

use serde_json::{Value, json};
use tokio::time::{Instant, timeout_at};

use super::bytes::hex;
use super::speaking_hub::{SpeakingHub, WithAnswers, good_tokens, looks, settles};
use super::stand_in::{HandsOver, StandIn};
use super::strategies::{at_once, silence};
use crate::Timestamp;
use crate::canonical_form::{
    cases, json_of, milliseconds, named_event, reference, written, written_gap,
};
use crate::capture::limits::Limits;
use crate::live::hub::{EndingKind, HubPartition, Room};
use crate::live::hub_question::HubQuestion;
use crate::live::hub_tries::HubAccess;
use crate::live::live_read::{HubsWord, LiveRead, LiveReadError, OffsetStart};
use crate::live::number_start::SoughtStart;
use crate::live::reader::{LiveError, LiveFault};
use crate::live::steps::LiveStart;
use crate::live::time_start::first_millisecond;
use crate::partition::Item;
use crate::partition::resume::Side;
use crate::partition::tests::checkpoint_tests::has_a_checkpoint_behind_each_event;
use crate::partition::tests::first_checkpoint_tests::{first_checkpoint_of, what_the_step_gives};
use crate::partition::tests::moment;

/// The cases with a time that runs out: how often the reader opens the hub because of it, and how often it asks.
const TIMED: [(&str, usize, usize); 11] = [
    ("a-quiet-partition", 0, 2),
    (
        "a-slow-hub-loses-an-event-that-an-early-answer-has-named",
        2,
        3,
    ),
    ("at-a-time-and-earlier-events-go", 0, 3),
    ("at-a-time-and-everything-goes", 1, 2),
    ("everything-goes-and-nothing-follows", 1, 2),
    ("everything-goes-behind-a-first-unreadable-message", 1, 1),
    ("everything-goes-twice-and-one-gap-item", 2, 2),
    ("newest-and-everything-goes", 1, 2),
    ("resume-at-an-event-that-has-gone-and-nothing-follows", 1, 1),
    ("the-link-breaks-and-everything-goes", 0, 1),
    ("the-link-breaks-on-a-quiet-partition", 0, 1),
];

/// Beside the keys of a case, [`takes`] looks for its `events.json` under this one.
const EVENTS: &str = "events";

/// So often the receiver ends in the case.
pub(crate) fn breaks(asked: &Value) -> usize {
    let steps = asked["steps"].as_array().unwrap().iter();
    steps
        .filter(|step| step.get("link_breaks").is_some())
        .count()
}

enum Begins {
    At(LiveStart),
    AtNumber(SoughtStart),
    AtOffset(OffsetStart),
    AtTime(Timestamp),
}

fn start_of(asked: &Value) -> Begins {
    let start = &asked["start"];
    if let Some(word) = start.as_str() {
        return match word {
            "earliest" => Begins::At(LiveStart::Earliest),
            "newest" => Begins::AtNumber(SoughtStart::newest()),
            other => panic!("{other}"),
        };
    }
    let (kind, event) = start.as_object().unwrap().iter().next().unwrap();
    let side = match &**kind {
        "at_event" => Side::At,
        "after_event" => Side::After {
            merge_time: Some(milliseconds(&event["merge_time"])),
        },
        "after_undelivered_event" => Side::After { merge_time: None },
        "at_sequence_number" => return Begins::AtNumber(SoughtStart::at(event.as_i64()).unwrap()),
        "after_sequence_number" => {
            let next = event.as_i64().unwrap().checked_add(1);
            return Begins::AtNumber(SoughtStart::at(next).unwrap());
        }
        "at_offset" => {
            let (offset, number) = offset_of(event);
            return Begins::AtOffset(OffsetStart::at(offset, number));
        }
        "after_offset" => {
            let (offset, number) = offset_of(event);
            return Begins::AtOffset(OffsetStart::after(offset, number));
        }
        "at_time" => {
            let time = first_millisecond(moment(event.as_str().unwrap()));
            return Begins::AtTime(time.unwrap());
        }
        other => panic!("{other}"),
    };
    Begins::At(LiveStart::Event {
        event: reference(event),
        side,
    })
}

/// The offset alone, or with a number.
pub(crate) fn offset_of(start: &Value) -> (String, Option<i64>) {
    let offset = start.get("offset").unwrap_or(start);
    let number = start.get("seq").map(|number| number.as_i64().unwrap());
    (offset.as_str().unwrap().to_owned(), number)
}

/// The hub of a case, and the messages that it has not got yet.
pub(crate) struct Hub {
    pub(crate) stand_in: StandIn,
    /// Of all events of the case.
    messages: Vec<(i64, Vec<u8>)>,
    to_come: VecDeque<(i64, Vec<u8>)>,
    /// How it is once the stream has given its first event, if that differs from how it begins.
    then: Option<Value>,
    /// The greatest number that it has given to an event, also before it changed.
    greatest: i64,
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
            messages: messages.collect(),
            to_come: VecDeque::new(),
            then: None,
            greatest: -1,
        };
        // Also those of the events that it no longer holds.
        let events = json_of(&folder.join("events.json"));
        for event in events["events"].as_array().unwrap() {
            let number = event["seq"].as_i64().unwrap();
            (hub.stand_in).had_offset(number, event["offset"].as_str().unwrap_or_default());
        }
        let state = &asked["hub"];
        if let Some(at_first) = state.get("at_first") {
            hub.is_as(at_first);
            hub.then = Some(state.clone());
        } else {
            hub.is_as(state);
        }
        hub
    }

    /// The stream has given an event. The first one can change the hub.
    pub(crate) fn sees_an_event_come_out(&mut self) {
        if let Some(state) = self.then.take() {
            self.is_as(&state);
        }
    }

    /// Whether it has ever had an event behind the one with this number.
    pub(crate) fn has_been_ahead_of(&self, number: i64) -> bool {
        self.greatest.max(self.stand_in.last_given()) > number
    }

    /// Whatever it was before, it is as the case says here.
    fn is_as(&mut self, state: &Value) {
        self.greatest = self.greatest.max(self.stand_in.last_given());
        self.stand_in.begins_anew();
        self.to_come = self.messages.iter().cloned().collect();
        self.stand_in
            .brings(state.get("brings").and_then(Value::as_i64));
        if let Some(lost) = state["lacks"].as_array() {
            (self.to_come).retain(|(number, _)| !lost.iter().any(|lost| *lost == json!(number)));
        }
        self.stand_in
            .begins_early_with(state.get("begins_early").and_then(Value::as_i64));
        if let Some(held) = state["holds"].as_array() {
            let [oldest, newest] = [&held[0], &held[1]].map(|number| number.as_i64().unwrap());
            self.to_come.retain(|(number, _)| *number >= oldest);
            self.arrives(newest);
        }
        let last_given = state["last_given"].as_i64().unwrap();
        if state["holds"].is_null()
            && let Some((number, message)) =
                (self.to_come.iter()).find(|(number, _)| *number == last_given)
        {
            self.stand_in.has_had(*number, message);
        }
        self.stand_in.has_given(last_given);
        // Those that it held have gone to it. It gets none that it has removed.
        self.to_come.retain(|(number, _)| *number > last_given);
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
        let known = ["arrives", "ages_out", "loses", "brings"];
        assert!(parts.keys().all(|kind| known.contains(&&**kind)), "{step}");
        let [arrives, ages_out, loses, brings] =
            known.map(|kind| parts.get(kind).map(|number| number.as_i64().unwrap()));
        self.stand_in.falls_silent();
        assert!(arrives.is_some() || loses.or(brings).is_none(), "{step}");
        if let Some(number) = arrives {
            self.stand_in.brings(brings);
            self.arrives(number);
        }
        if let Some(number) = loses {
            self.stand_in.loses(number);
        }
        if let Some(number) = ages_out {
            self.stand_in.removes_up_to(number);
        }
        self.stand_in.goes_on();
    }
}

pub(crate) fn error_name(error: &LiveReadError) -> &'static str {
    match error {
        LiveReadError::Message(LiveError::Event { fault, .. }) => match fault {
            LiveFault::SequenceNumberUnusable => "sequence-number-unusable",
            LiveFault::EnqueuedTimeUnusable => "enqueued-time-unusable",
            LiveFault::OffsetUnusable => "offset-unusable",
            LiveFault::SequenceNumberNotRising => "sequence-number-not-rising",
        },
        LiveReadError::PositionMismatch(_) | LiveReadError::MismatchWithoutOffset(_) => {
            "position-mismatch"
        }
        LiveReadError::OffsetNotFound(_) => "offset-not-found",
        LiveReadError::HasGoneBack(_) | LiveReadError::NotStarted { .. } => {
            panic!("no case has this: {error}")
        }
        LiveReadError::Message(LiveError::Memory(_))
        | LiveReadError::NotOpened { .. }
        | LiveReadError::GaveUp { .. }
        | LiveReadError::NotReached { .. }
        | LiveReadError::StrategyPanicked(_)
        | LiveReadError::PlaceRefused { .. }
        | LiveReadError::NotTheSame { .. }
        | LiveReadError::AnotherEpoch { .. }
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
        if !notes(next, asked, lines) {
            return false;
        }
    }
}

/// The same, but the program waits for so long.
async fn waits<P: HubPartition<Receiver: 'static> + HubQuestion>(
    read: &mut LiveRead<P>,
    asked: &Value,
    lines: &mut Vec<Value>,
    time: Duration,
) -> bool {
    let end = Instant::now() + time;
    while let Ok(next) = timeout_at(end, read.next()).await {
        if !notes(next, asked, lines) {
            return false;
        }
    }
    takes(read, asked, lines).await
}

/// Writes down what has come. Whether the read goes on.
fn notes(next: Option<Result<Item, LiveReadError>>, asked: &Value, lines: &mut Vec<Value>) -> bool {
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
            has_a_checkpoint_behind_each_event(events, asked.get(EVENTS), true);
        }
        Some(Err(error)) => {
            if let LiveReadError::PositionMismatch(events) = &error {
                assert!(events.found == reference(&asked["other_event"]));
            }
            if let LiveReadError::MismatchWithoutOffset(events) = &error {
                assert_eq!((events.found, None), named_event(&asked["other_event"]));
            }
            if let LiveReadError::OffsetNotFound(word) = &error {
                let with_the_offset = asked.get("other_number").and_then(Value::as_i64);
                assert_eq!(*word, HubsWord::AnotherEvent { with_the_offset });
            }
            lines.push(json!({ "end": { "error": error_name(&error) } }));
        }
    }
    true
}

/// Only at the newest event does the step ask the hub.
async fn takes_the_step<P: HubPartition<Receiver: 'static> + HubQuestion>(
    read: &mut LiveRead<P>,
    hub: &Hub,
    asked: &Value,
    name: &str,
) {
    let Some(Ok(given)) = looks(pin!(read.finds_the_first_checkpoint())).await else {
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

async fn play<P: HubPartition<Receiver: 'static> + HubQuestion>(
    folder: &Path,
    asked: &Value,
    (hands_over, with_the_step): (HandsOver, bool),
    partition: impl FnOnce(&StandIn) -> P,
) {
    let name = format!("{}, {hands_over:?}, {with_the_step}", folder.display());
    let mut hub = Hub::of_case(folder, asked, hands_over);
    assert!(
        hub.then.is_none(),
        "{name}: no such case needs the hub alone"
    );
    let limit = Limits::default().max_map_entries;
    let start = start_of(asked);
    let (answer_time, silence_time) = (Duration::from_secs(10), Duration::from_secs(60));
    let partition = partition(&hub.stand_in);
    let access = HubAccess {
        silence: silence(silence_time),
        ..at_once()
    };
    let mut read = match start {
        Begins::At(start) => LiveRead::new(partition, start, limit, answer_time, access),
        Begins::AtNumber(start) => {
            LiveRead::at_a_number(partition, start, limit, answer_time, access)
        }
        Begins::AtOffset(start) => {
            LiveRead::at_an_offset(partition, start, limit, answer_time, access)
        }
        Begins::AtTime(time) => LiveRead::at_a_time(partition, time, limit, answer_time, access),
    };
    let timed = TIMED.iter().find(|(case, ..)| folder.ends_with(case));
    assert_eq!(
        timed.is_some(),
        asked["steps"].to_string().contains("time_runs_out")
    );
    let &(_, looks, questions) = timed.unwrap_or(&("", 0, 0));
    if with_the_step {
        takes_the_step(&mut read, &hub, asked, &name).await;
    }
    let mut lines = Vec::new();
    let mut at_rest = Vec::new();
    let mut rests = takes(&mut read, asked, &mut lines).await;
    let mut steps = asked["steps"].as_array().unwrap().iter();
    while rests {
        at_rest.push(lines.len());
        let Some(step) = steps.next() else {
            break;
        };
        let Some(time) = step.get("time_runs_out") else {
            hub.does(step);
            rests = takes(&mut read, asked, &mut lines).await;
            continue;
        };
        let before = hub.stand_in.openings();
        rests = match time.as_str().unwrap() {
            "silence-of-the-live-link" => waits(&mut read, asked, &mut lines, silence_time).await,
            "answer-time" => waits(&mut read, asked, &mut lines, answer_time).await,
            other => panic!("{other}"),
        };
        if rests && hub.stand_in.openings() > before {
            rests = waits(&mut read, asked, &mut lines, answer_time).await;
        }
    }
    assert!(steps.next().is_none(), "{name}: the read ended too early");
    assert!(!lines.is_empty(), "{name}: every such case gives something");
    assert!(
        read.first_checkpoint() == first_checkpoint_of(asked).as_ref(),
        "{name}: the first checkpoint"
    );
    let expected = fs::read_to_string(folder.join("expected.jsonl")).unwrap();
    let expected: Vec<Value> = expected
        .lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect();
    assert_eq!(lines, expected, "{name}");
    assert_eq!(json!(at_rest), asked["lines_at_rest"], "{name}");
    let openings = u64::try_from(1 + breaks(asked) + looks).unwrap();
    assert_eq!(hub.stand_in.openings(), openings, "{name}");
    if timed.is_some() {
        // The others can have asked at a jump.
        assert_eq!(hub.stand_in.questions(), questions, "{name}");
    }
    settles().await;
    // If the read has ended by itself, nothing waits until the program lets go of it.
    assert_eq!(hub.stand_in.still_open(), usize::from(rests), "{name}");
}

/// The clock of the runtime goes on only where a case says so. A read that waited for it elsewhere would rest too early.
#[tokio::test(start_paused = true)]
async fn the_cases_with_the_hub_alone_give_their_streams() {
    let mut played = 0;
    for folder in cases("live") {
        let mut asked = json_of(&folder.join("case.json"));
        if asked.get("files").is_some() {
            continue;
        }
        asked[EVENTS] = json_of(&folder.join("events.json"));
        for hands_over in [HandsOver::One, HandsOver::All] {
            for with_the_step in [false, true] {
                play(&folder, &asked, (hands_over, with_the_step), StandIn::clone).await;
            }
        }
        // The same hub, behind the real receiver and frames in memory.
        play(&folder, &asked, (HandsOver::One, true), |hub| {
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
    // So that cases cannot get lost.
    assert!(played >= 86, "{played}");
}
