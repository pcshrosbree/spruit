//! The stream cases in `testdata/stream/`, which the .NET implementation reads too. So far each reads one
//! file, which can be damaged. The events are written in the canonical form of the specification and compared as JSON.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Map, Value, json};

use crate::capture::batch::PropertyValue;
use crate::capture::format_error::Failure;
use crate::capture::header::Header;
use crate::capture::limits::Limits;
use crate::capture::reader::BlockReader;
use crate::capture::schema;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::error::{EventFault, ResolveError};
use crate::event::field::{Field, FieldValue};
use crate::event::{Event, Place};

/// So that a case cannot get lost: a change in the number of cases has to be made here too.
const CASES: usize = 59;

const BASE64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const MILLISECONDS_IN_A_DAY: i64 = 86_400_000;

fn cases() -> Vec<PathBuf> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/stream");
    let mut folders: Vec<PathBuf> = fs::read_dir(root)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.is_dir())
        .collect();
    folders.sort();
    folders
}

fn base64(bytes: &[u8]) -> String {
    let (whole, rest) = bytes.as_chunks::<3>();
    let mut text: String = whole
        .iter()
        .flat_map(|[a, b, c]| base64_digits([*a, *b, *c]))
        .collect();
    match rest {
        [a] => {
            text.extend(&base64_digits([*a, 0, 0])[..2]);
            text.push_str("==");
        }
        [a, b] => {
            text.extend(&base64_digits([*a, *b, 0])[..3]);
            text.push('=');
        }
        _ => {}
    }
    text
}

fn base64_digits([a, b, c]: [u8; 3]) -> [char; 4] {
    let bits = u32::from_be_bytes([0, a, b, c]);
    [18, 12, 6, 0].map(|shift| {
        let digit = usize::try_from((bits >> shift) & 63).unwrap();
        char::from(BASE64[digit])
    })
}

/// A time in the canonical form. Counts the days up to it, so that it shares nothing with the code under test.
fn written_time(milliseconds: i64) -> String {
    let (mut days, rest) = (
        milliseconds.div_euclid(MILLISECONDS_IN_A_DAY),
        milliseconds.rem_euclid(MILLISECONDS_IN_A_DAY),
    );
    let leap = |year: i64| (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
    let mut year = 1970;
    while days < 0 {
        year -= 1;
        days += if leap(year) { 366 } else { 365 };
    }
    while days >= if leap(year) { 366 } else { 365 } {
        days -= if leap(year) { 366 } else { 365 };
        year += 1;
    }
    let february = if leap(year) { 29 } else { 28 };
    let mut month = 1;
    for length in [31, february, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31] {
        if days < length {
            break;
        }
        days -= length;
        month += 1;
    }
    let (hour, minute) = (rest / 3_600_000, rest / 60_000 % 60);
    let (second, fraction) = (rest / 1000 % 60, rest % 1000);
    let day = days + 1;
    format!("{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}.{fraction:03}Z")
}

fn written_value(value: PropertyValue<'_>) -> Value {
    match value {
        PropertyValue::Long(value) => json!({ "long": value }),
        PropertyValue::Double(value) => json!({ "double": format!("{:016x}", value.to_bits()) }),
        PropertyValue::String(value) => json!({ "string": value }),
        PropertyValue::Bytes(value) => json!({ "bytes": base64(value) }),
        PropertyValue::Null => json!({ "null": null }),
    }
}

/// A map in the canonical form. A key that comes twice is a fault of the code under test, and must not vanish here.
fn written_map<'b>(entries: impl Iterator<Item = (&'b str, Value)>) -> Value {
    let mut map = Map::new();
    for (key, value) in entries {
        let before = map.insert(key.to_owned(), value);
        assert_eq!(before, None, "{key} comes twice");
    }
    Value::Object(map)
}

fn field_name(field: Field) -> &'static str {
    match field {
        Field::MessageId => "message-id",
        Field::UserId => "user-id",
        Field::To => "to",
        Field::Subject => "subject",
        Field::ReplyTo => "reply-to",
        Field::CorrelationId => "correlation-id",
        Field::ContentType => "content-type",
        Field::ContentEncoding => "content-encoding",
        Field::AbsoluteExpiryTime => "absolute-expiry-time",
        Field::CreationTime => "creation-time",
        Field::GroupId => "group-id",
        Field::GroupSequence => "group-sequence",
        Field::ReplyToGroupId => "reply-to-group-id",
    }
}

fn written_field(value: FieldValue<'_>) -> Value {
    match value {
        FieldValue::Text(value) => json!({ "string": value }),
        FieldValue::Bytes(value) => json!({ "bytes": base64(value) }),
        FieldValue::Number(value) => json!({ "long": value }),
        FieldValue::Time(value) => json!({ "time": written_time(value) }),
    }
}

fn place_name(place: Place) -> &'static str {
    match place {
        Place::Annotation => "annotation",
        Place::Field => "field",
        Place::Property => "property",
    }
}

fn written(event: Event<'_>, include_offset: bool) -> Value {
    let mut dropped: Vec<_> = event
        .dropped()
        .map(|(place, key)| (place_name(place), key))
        .collect();
    dropped.sort_unstable();
    let dropped = dropped
        .into_iter()
        .map(|(place, key)| json!({ "place": place, "key": key }));
    json!({ "event": {
        "seq": event.sequence_number(),
        "enqueued": written_time(event.enqueued_time()),
        "merge_time": written_time(event.merge_time()),
        "origin": "archive",
        "partition_key": event.partition_key(),
        "offset": include_offset.then(|| event.offset()),
        "body": event.body().map(base64),
        "properties": written_map(event.properties().map(|(key, value)| (key, written_value(value)))),
        "annotations": written_map(event.annotations().map(|(key, value)| (key, written_value(value)))),
        "fields": written_map(event.fields().map(|(field, value)| (field_name(field), written_field(value)))),
        "dropped": dropped.collect::<Vec<_>>(),
    }})
}

/// The names of the errors in ITEM-22.
fn error_name(fault: EventFault) -> &'static str {
    match fault {
        EventFault::SequenceNumberNotRising => "sequence-number-not-rising",
        EventFault::EnqueuedTimeUnusable => "enqueued-time-unusable",
        EventFault::OffsetUnusable => "offset-unusable",
    }
}

/// The name that the specification gives a decoder's error: `BadMagic` is `bad-magic`.
fn refusal_name(failure: impl Into<Failure>) -> String {
    let Failure::Refused(error) = failure.into() else {
        panic!("no memory");
    };
    let mut name = String::new();
    for sign in format!("{:?}", error.kind()).chars() {
        if sign.is_ascii_uppercase() && !name.is_empty() {
            name.push('-');
        }
        name.push(sign.to_ascii_lowercase());
    }
    name
}

/// The stream of one file, and the event at which it stopped.
fn read(file: &[u8], include_offset: bool) -> (Vec<Value>, Option<i64>) {
    let mut lines = Vec::new();
    match read_into(&mut lines, file, include_offset) {
        Ok(stopped_at) => (lines, stopped_at),
        Err(failure) => {
            lines.push(json!({ "end": { "error": refusal_name(failure) } }));
            (lines, None)
        }
    }
}

#[expect(
    clippy::panic_in_result_fn,
    reason = "a test reports failure by panicking; the error here is one that a case can expect"
)]
fn read_into(
    lines: &mut Vec<Value>,
    file: &[u8],
    include_offset: bool,
) -> Result<Option<i64>, Failure> {
    let limits = Limits::default();
    let header = Header::read(file, &limits)?;
    let schema = schema::identify(header.schema_json, header.schema_offset)?;
    let mut reader = BlockReader::new(file, &header, schema, limits);
    let (mut batch, mut state) = (EventBatch::new(), ReadState::default());
    while reader.read_block(batch.stored_mut())? {
        let result = batch.resolve(&mut state);
        let good = batch.events().count();
        lines.extend(batch.events().map(|event| written(event, include_offset)));
        match result {
            Ok(()) => {}
            Err(ResolveError::Event(error)) => {
                assert_eq!(error.place, good, "the good events are those before it");
                let at_fault = batch.stored_mut().events().nth(error.place).unwrap();
                assert_eq!(at_fault.sequence_number(), error.sequence_number);
                lines.push(json!({ "end": { "error": error_name(error.fault) } }));
                return Ok(Some(error.sequence_number));
            }
            Err(error @ ResolveError::Memory(_)) => panic!("{error}"),
        }
    }
    lines.push(json!({ "end": { "error": null } }));
    Ok(None)
}

#[test]
fn every_stream_case_gives_its_expected_stream() {
    let cases = cases();
    for case in &cases {
        let name = case.display();
        let asked: Value =
            serde_json::from_slice(&fs::read(case.join("case.json")).unwrap()).unwrap();
        assert_eq!(asked["read"], "file", "{name}");
        assert_eq!(asked["asks_hub"], false, "{name}");
        let files = asked["files"].as_array().unwrap();
        assert_eq!(files.len(), 1, "{name}");
        let file = fs::read(case.join(files[0].as_str().unwrap())).unwrap();
        let (given, stopped_at) = read(&file, asked["include_offset"].as_bool().unwrap());
        let expected_stop = asked.get("stopped_at").map(|at| at.as_i64().unwrap());
        assert_eq!(stopped_at, expected_stop, "{name}");
        let expected = fs::read_to_string(case.join("expected.jsonl")).unwrap();
        let expected: Vec<Value> = expected
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect();
        assert_eq!(given.len(), expected.len(), "{name}");
        for (given, expected) in given.iter().zip(&expected) {
            assert_eq!(given, expected, "{name}");
        }
    }
    assert_eq!(cases.len(), CASES);
}
