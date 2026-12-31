//! The messages in `testdata/message-limits/`, with as many entries as Spruit takes, and with more (EVENT-22). A case says how
//! its message is put together, since most are long.

use std::path::Path;

use serde_json::Value;

use super::super::message_error::MessageFault;
use super::super::reader::{LiveError, LiveEventReader, LiveFault, LiveReading};
use super::bytes::{NULL, binary, hex, long_compound, section, string, symbol};
use super::sha256::sha256;
use crate::Timestamp;
use crate::canonical_form::json_of;
use crate::event::batch::{EventBatch, ReadState};

/// The hub's three in every case where they can be used.
const NUMBER: i64 = 7;
const OFFSET: &str = "100";
/// 2026-12-27T21:56:40.292Z.
const TIME: i64 = 1_798_408_600_292;

/// The one key of an object, and its value.
fn only(object: &Value) -> (&str, &Value) {
    let object = object.as_object().unwrap();
    assert_eq!(object.len(), 1);
    let (key, value) = object.iter().next().unwrap();
    (key, value)
}

fn message_of(case: &Value) -> Vec<u8> {
    let sections = case["sections"].as_array().unwrap();
    sections.iter().flat_map(section_of).collect()
}

fn section_of(one: &Value) -> Vec<u8> {
    let (name, content) = only(one);
    match name {
        "annotations" => section(0x72, &map_of(content)),
        "application-properties" => section(0x74, &map_of(content)),
        "data" => section(0x75, &binary(&hex(content.as_str().unwrap()))),
        "footer" => section(0x78, &encoded(content)),
        other => panic!("no such section is known: {other}"),
    }
}

fn map_of(entries: &Value) -> Vec<u8> {
    let mut items = Vec::new();
    for entry in entries.as_array().unwrap() {
        let value = encoded(&entry["value"]);
        let Some(times) = entry.get("repeat") else {
            items.extend([encoded(&entry["key"]), value]);
            continue;
        };
        let (kind, text) = only(&entry["key"]);
        for place in 0..times.as_u64().unwrap() {
            let name = format!("{}{place:05}", text.as_str().unwrap());
            items.push(if kind == "symbol" {
                symbol(&name)
            } else {
                string(&name)
            });
            items.push(value.clone());
        }
    }
    let items: Vec<&[u8]> = items.iter().map(Vec::as_slice).collect();
    long_compound(0xd1, &items)
}

fn encoded(typed: &Value) -> Vec<u8> {
    let (kind, value) = only(typed);
    match kind {
        "string" => string(value.as_str().unwrap()),
        "symbol" => symbol(value.as_str().unwrap()),
        "long" => vec![0x55, u8::try_from(value.as_u64().unwrap()).unwrap()],
        "null" => NULL.to_vec(),
        "raw" => hex(value.as_str().unwrap()),
        "list-of-nulls" => {
            let count = usize::try_from(value.as_u64().unwrap()).unwrap();
            long_compound(0xd0, &vec![NULL; count])
        }
        other => panic!("no such type is known: {other}"),
    }
}

#[test]
fn each_message_with_very_many_entries_gives_what_its_case_says() {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/message-limits");
    let file = json_of(&root.join("cases.json"));
    let (mut events, mut gaps, mut errors) = (0, 0, 0);
    for case in file["cases"].as_array().unwrap() {
        let name = case["name"].as_str().unwrap();
        let message = message_of(case);
        assert_eq!(message.len() as u64, case["length"], "{name}");
        assert_eq!(sha256(&message), case["sha256"], "{name}");
        let mut batch = EventBatch::new();
        let mut reader = LiveEventReader::new(file["limit"].as_u64().unwrap());
        match reader.read(&message, &mut ReadState::default(), &mut batch) {
            Ok(LiveReading::Event) => {
                assert_eq!(case["result"], "event", "{name}");
                let event = batch.events().next().unwrap();
                assert_eq!(event.sequence_number(), NUMBER, "{name}");
                assert_eq!(event.offset(), OFFSET, "{name}");
                assert_eq!(event.enqueued_time(), Timestamp::new(TIME), "{name}");
                events += 1;
            }
            Ok(LiveReading::Unreadable(gap)) => {
                assert_eq!(case["result"], "unreadable", "{name}");
                assert_eq!(gap.position.sequence_number, NUMBER, "{name}");
                assert_eq!(gap.position.enqueued_time, Timestamp::new(TIME), "{name}");
                assert_eq!(gap.offset, OFFSET, "{name}");
                // One case has another fault behind that one, and the reader may name either.
                let has_two = name == "one-over-with-a-fault-behind-it";
                let fault = gap.why.fault;
                assert!(
                    fault == MessageFault::TooManyEntries
                        || (has_two && fault == MessageFault::InvalidCount),
                    "{name}: {fault:?}"
                );
                gaps += 1;
            }
            Err(LiveError::Event { fault, .. }) => {
                assert_eq!(
                    case["result"]["error"], "sequence-number-unusable",
                    "{name}"
                );
                assert_eq!(fault, LiveFault::SequenceNumberUnusable, "{name}");
                errors += 1;
            }
            Err(LiveError::Memory(error)) => panic!("{name}: {error}"),
        }
    }
    // So that cases cannot get lost.
    assert!(
        events >= 5 && gaps >= 8 && errors >= 2,
        "{events}, {gaps}, {errors}"
    );
}

/// The limit is a setting. The fault says that it was the limit, and which of the two maps is too long.
#[test]
fn the_limit_is_the_one_that_was_set() {
    let hubs = [
        symbol("x-opt-sequence-number"),
        vec![0x55, 7],
        symbol("x-opt-offset"),
        string("1"),
        symbol("x-opt-enqueued-time"),
        vec![0x83, 0, 0, 0, 0, 0, 0, 0, 0],
    ];
    let own = [symbol("a"), vec![0x55, 1], symbol("b"), vec![0x55, 2]];
    let slices = |items: &[Vec<u8>]| {
        long_compound(0xd1, &items.iter().map(Vec::as_slice).collect::<Vec<_>>())
    };
    let annotations = section(0x72, &slices(&[&hubs[..], &own[..]].concat()));
    let short = section(0x72, &slices(&hubs));
    let properties = section(0x74, &slices(&own));
    // Before the first key stand the section's descriptor with three bytes, and the map's code, size and count with nine. Of the
    // hub's three, the time counts.
    for (message, enough, place) in [
        (annotations, 3, 12),
        ([short.clone(), properties].concat(), 2, short.len() + 12),
    ] {
        let read = |limit| {
            LiveEventReader::new(limit).read(
                &message,
                &mut ReadState::default(),
                &mut EventBatch::new(),
            )
        };
        assert_eq!(read(enough), Ok(LiveReading::Event), "{enough}");
        let Ok(LiveReading::Unreadable(gap)) = read(enough - 1) else {
            panic!("{enough}: one more than the limit was read");
        };
        assert_eq!(gap.why.fault, MessageFault::TooManyEntries, "{enough}");
        assert_eq!(gap.why.position, place, "{enough}");
    }
}
