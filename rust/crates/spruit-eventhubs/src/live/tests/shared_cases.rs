//! The recorded messages in `testdata/pairs/`, and those of the shared live cases in `testdata/live/`, each read by itself. A program made them from a form for people,
//! and the expected streams are written by hand. `live_case_tests` reads the streams as a whole.

use std::collections::BTreeMap;
use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use super::super::reader::{LiveError, LiveEventReader, LiveFault, LiveReading};
use super::bytes::hex;
use crate::canonical_form::{cases, json_of, written, written_time};
use crate::capture::limits::Limits;
use crate::event::batch::{EventBatch, ReadState};
use crate::{CaptureFile, EventHubsEvent};

fn lines(path: &Path) -> Vec<Value> {
    let text = fs::read_to_string(path).unwrap();
    text.lines()
        .map(|line| serde_json::from_str(line).unwrap())
        .collect()
}

fn number(event: &Value) -> i64 {
    event["seq"].as_i64().unwrap()
}

/// The events that the hub has, by their numbers. If it has another one under a number, it is that one.
fn events_of(folder: &Path) -> BTreeMap<i64, Value> {
    let file = json_of(&folder.join("events.json"));
    ["events", "other_events"]
        .iter()
        .filter_map(|list| file[*list].as_array())
        .flatten()
        .map(|event| (number(event), event.clone()))
        .collect()
}

/// The events that the case's stream has from the hub.
fn expected_of(folder: &Path) -> BTreeMap<i64, Value> {
    lines(&folder.join("expected.jsonl"))
        .into_iter()
        .filter(|line| line["event"]["origin"] == "live")
        .map(|line| (number(&line["event"]), line))
        .collect()
}

/// What such a damage makes of the hub's three fields. `None`: they can be used, and the event is unreadable. The README of the
/// cases names them all.
fn fault_of(damage: &str) -> Option<LiveFault> {
    Some(match damage {
        "fault-before-the-number" | "number-twice" => LiveFault::SequenceNumberUnusable,
        "fault-before-the-time" | "no-time" | "time-and-offset-twice" => {
            LiveFault::EnqueuedTimeUnusable
        }
        "offset-twice-before-the-fault" | "offset-not-utf8" => LiveFault::OffsetUnusable,
        "value-past-the-end"
        | "unknown-type"
        | "second-annotations"
        | "sections-out-of-order"
        | "section-of-the-wrong-type"
        | "key-without-a-value"
        | "bytes-left-over"
        | "fault-in-the-annotations"
        | "count-too-high-in-the-annotations"
        | "count-too-low-in-the-annotations"
        | "fault-in-the-footer" => return None,
        other => panic!("no such damage is known: {other}"),
    })
}

/// The fault, if a message has one of the hub's three again among its other annotations. The value makes no difference: each
/// has to be there once, and a null is one too many.
fn fault_of_another(annotations: &Value) -> Option<LiveFault> {
    let keys = annotations
        .as_array()?
        .iter()
        .map(|pair| &pair[0]["symbol"]);
    keys.filter_map(Value::as_str).find_map(|key| match key {
        "x-opt-sequence-number" => Some(LiveFault::SequenceNumberUnusable),
        "x-opt-enqueued-time" => Some(LiveFault::EnqueuedTimeUnusable),
        "x-opt-offset" => Some(LiveFault::OffsetUnusable),
        _ => None,
    })
}

/// The event as its case has it, but for the merge time, which comes from the read as a whole.
fn check_form(event: EventHubsEvent<'_>, expected: &Value, name: &str) {
    let include_offset = !expected["event"]["offset"].is_null();
    let mut form = written(event, include_offset);
    form["event"]["origin"] = json!("live");
    form["event"]["merge_time"] = expected["event"]["merge_time"].clone();
    assert_eq!(&form, expected, "{name}");
}

/// What a person wrote of an ordinary event. Not every event is in its case's stream, so each is compared with this too.
fn check_plain(event: EventHubsEvent<'_>, written: &Value, name: &str) {
    assert_eq!(event.offset(), written["offset"], "{name}");
    assert_eq!(
        written_time(event.enqueued_time()),
        written["enqueued"],
        "{name}"
    );
    let body = hex(written["body"].as_str().unwrap());
    assert_eq!(event.body(), Some(body.as_slice()), "{name}");
    if written.get("message").is_none() {
        let properties = written["properties"].as_object().unwrap();
        assert_eq!(event.properties().len(), properties.len(), "{name}");
        for (key, value) in event.properties().iter() {
            let crate::PropertyValue::String(text) = value else {
                panic!("{name}: {key} is no text");
            };
            assert_eq!(properties[key], text, "{name}");
        }
        assert_eq!(event.annotations().len(), 0, "{name}");
        assert_eq!(event.dropped().count(), 0, "{name}");
    }
}

#[test]
fn each_message_of_the_live_cases_gives_what_its_case_says() {
    let (mut events, mut gaps, mut errors) = (0, 0, 0);
    for folder in cases("live") {
        let all = events_of(&folder);
        let mut expected = expected_of(&folder);
        for message in lines(&folder.join("messages.jsonl")) {
            let number = number(&message);
            let name = format!("{}, event {number}", folder.display());
            let written = &all[&number];
            // A message can name another number than that of its place.
            let own_number = written["message"]["number"].as_i64().unwrap_or(number);
            let mut batch = EventBatch::new();
            let found = LiveEventReader::new(Limits::default().max_map_entries).read(
                &hex(message["hex"].as_str().unwrap()),
                &mut ReadState::default(),
                &mut batch,
            );
            let damage = written["message"]["damage"].as_str();
            let another = fault_of_another(&written["message"]["annotations"]);
            match (found, another.map(Some).or(damage.map(fault_of))) {
                (Ok(LiveReading::Event), None) => {
                    let event = batch.events().next().unwrap();
                    assert_eq!(event.sequence_number(), own_number, "{name}");
                    check_plain(event, written, &name);
                    if let Some(expected) = expected.remove(&number) {
                        check_form(event, &expected, &name);
                    }
                    events += 1;
                }
                (Ok(LiveReading::Unreadable(gap)), Some(None)) => {
                    assert_eq!(gap.position.sequence_number, own_number, "{name}");
                    let time = written_time(gap.position.enqueued_time);
                    assert_eq!(time, written["enqueued"], "{name}");
                    assert_eq!(gap.offset, written["offset"], "{name}");
                    gaps += 1;
                }
                (Err(LiveError::Event { fault, .. }), Some(Some(expected))) => {
                    assert_eq!(fault, expected, "{name}");
                    errors += 1;
                }
                (found, _) => panic!("{name}: {found:?}, and the damage is {damage:?}"),
            }
        }
        assert!(expected.is_empty(), "{}: {expected:?}", folder.display());
    }
    // So that cases cannot get lost.
    assert!(
        events >= 40 && gaps >= 11 && errors >= 10,
        "{events}, {gaps}, {errors}"
    );
}

/// What a hub sent. Capture's file with the same event is read with the other files, against the same expected event. A message is named
/// after its file and its number, and each expected event has one.
#[test]
fn every_recorded_message_gives_its_expected_event() {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/pairs");
    let mut read = 0;
    for entry in fs::read_dir(&root).unwrap() {
        let path = entry.unwrap().path();
        if path.extension().is_none_or(|extension| extension != "json") {
            continue;
        }
        for expected in json_of(&path)["events"].as_array().unwrap() {
            let message = path.with_extension(format!("{}.bin", number(expected)));
            assert_eq!(&recorded_event(&message), expected, "{}", message.display());
            read += 1;
        }
    }
    assert!(read >= 59, "{read} messages");
}

/// The one event of a recorded message, without where it comes from, and without what depends on the read as a whole.
fn recorded_event(path: &Path) -> Value {
    let mut batch = EventBatch::new();
    let found = LiveEventReader::new(Limits::default().max_map_entries).read(
        &fs::read(path).unwrap(),
        &mut ReadState::default(),
        &mut batch,
    );
    assert_eq!(found, Ok(LiveReading::Event), "{}", path.display());
    assert_eq!(batch.events().count(), 1, "{}", path.display());
    let mut form = written(batch.events().next().unwrap(), true)["event"].take();
    for key in ["origin", "merge_time"] {
        assert!(form.as_object_mut().unwrap().remove(key).is_some());
    }
    form
}

/// A key without a name is for live messages alone. If one came out of a file, the decoder of files would have lost something.
#[test]
fn no_event_from_a_file_has_a_dropped_key_without_a_name() {
    let mut dropped = 0;
    for folder in cases("stream") {
        for file in json_of(&folder.join("case.json"))["files"]
            .as_array()
            .unwrap()
        {
            let bytes = fs::read(folder.join(file.as_str().unwrap())).unwrap();
            let Ok(file) = CaptureFile::open(&bytes) else {
                continue;
            };
            for block in file.blocks().map_while(Result::ok) {
                for key in block.events().flat_map(|event| event.dropped()) {
                    assert!(key.key.is_some(), "{}", folder.display());
                    dropped += 1;
                }
            }
        }
    }
    assert!(
        dropped > 0,
        "no file has a dropped key, so this has shown nothing"
    );
}
