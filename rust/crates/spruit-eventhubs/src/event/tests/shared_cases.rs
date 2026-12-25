//! The stream cases in `testdata/stream/`, which the .NET implementation reads too. So far each reads one
//! file, which can be damaged. The events are written in the canonical form of the specification and compared as JSON.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Map, Value, json};

use crate::{
    CaptureErrorKind, CaptureFile, CaptureFormatError, DroppedPlace, EventHubsEvent,
    EventProperties, MessageFields, PropertyValue, ReadError, Timestamp,
};

/// So that cases cannot get lost. There can be more, and each folder there is read.
const AT_LEAST: usize = 59;

/// The marker of the files, which ends the header and each block.
const SYNC: &[u8] = b"spruit-test-sync";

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
fn written_time(time: Timestamp) -> String {
    let milliseconds = time.unix_milliseconds();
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
        // Neither the key nor the value is printed: a test's output is a log, and these are an event's contents.
        assert!(before.is_none(), "a key comes twice");
    }
    Value::Object(map)
}

fn written_properties(properties: EventProperties<'_>) -> Value {
    written_map(
        properties
            .iter()
            .map(|(key, value)| (key, written_value(value))),
    )
}

fn written_fields(fields: MessageFields<'_>) -> Value {
    let texts = [
        ("message-id", fields.message_id()),
        ("to", fields.to()),
        ("subject", fields.subject()),
        ("reply-to", fields.reply_to()),
        ("correlation-id", fields.correlation_id()),
        ("content-type", fields.content_type()),
        ("content-encoding", fields.content_encoding()),
        ("group-id", fields.group_id()),
        ("reply-to-group-id", fields.reply_to_group_id()),
    ];
    let times = [
        ("absolute-expiry-time", fields.absolute_expiry_time()),
        ("creation-time", fields.creation_time()),
    ];
    let texts = texts
        .into_iter()
        .filter_map(|(name, value)| Some((name, json!({ "string": value? }))));
    let times = times
        .into_iter()
        .filter_map(|(name, value)| Some((name, json!({ "time": written_time(value?) }))));
    let user_id = fields
        .user_id()
        .map(|value| ("user-id", json!({ "bytes": base64(value) })));
    let group_sequence = fields
        .group_sequence()
        .map(|value| ("group-sequence", json!({ "long": value })));
    written_map(texts.chain(times).chain(user_id).chain(group_sequence))
}

fn place_name(place: DroppedPlace) -> &'static str {
    match place {
        DroppedPlace::Annotation => "annotation",
        DroppedPlace::Field => "field",
        DroppedPlace::Property => "property",
    }
}

fn written(event: EventHubsEvent<'_>, include_offset: bool) -> Value {
    let mut dropped: Vec<_> = event
        .dropped()
        .map(|dropped| (place_name(dropped.place), dropped.key))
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
        "properties": written_properties(event.properties()),
        "annotations": written_properties(event.annotations()),
        "fields": written_fields(event.fields()),
        "dropped": dropped.collect::<Vec<_>>(),
    }})
}

/// The name that the specification gives an error: `BadMagic` is `bad-magic`.
fn error_name(kind: CaptureErrorKind) -> String {
    let mut name = String::new();
    for sign in format!("{kind:?}").chars() {
        if sign.is_ascii_uppercase() && !name.is_empty() {
            name.push('-');
        }
        name.push(sign.to_ascii_lowercase());
    }
    name
}

/// What a read of one file gave.
struct Seen {
    lines: Vec<Value>,
    /// How many events each block had.
    blocks: Vec<usize>,
    /// The offset of each event.
    offsets: Vec<String>,
    error: Option<CaptureFormatError>,
}

fn read(file: &[u8], include_offset: bool) -> Seen {
    let (mut lines, mut blocks, mut offsets) = (Vec::new(), Vec::new(), Vec::new());
    let mut last = None;
    let end = match CaptureFile::open(file) {
        Err(error) => Err(error),
        Ok(opened) => {
            let mut given = opened.blocks();
            let end = given.try_for_each(|block| {
                let block = block?;
                blocks.push(block.events().count());
                for event in block.events() {
                    lines.push(written(event, include_offset));
                    offsets.push(event.offset().to_owned());
                    last = Some(event.sequence_number());
                }
                Ok(())
            });
            let after = given.next();
            assert!(after.is_none(), "nothing comes after the end: {after:?}");
            end
        }
    };
    let error = match end {
        Ok(()) => None,
        Err(ReadError::Capture(error)) => Some(error),
        Err(error @ ReadError::OutOfMemory) => panic!("{error}"),
    };
    let name = error.as_ref().map(|error| error_name(error.kind()));
    lines.push(json!({ "end": { "error": name } }));
    if let Some(error) = &error {
        assert_eq!(error.last_sequence_number(), last);
    }
    Seen {
        lines,
        blocks,
        offsets,
        error,
    }
}

/// The offsets of the first `given` stored events, and how many of them each block has. A block with none is left out.
fn stored(given: usize, blocks: &Value) -> (Vec<&str>, Vec<usize>) {
    let (mut offsets, mut counts) = (Vec::new(), Vec::new());
    for block in blocks.as_array().unwrap() {
        let before = offsets.len();
        let rest = block.as_array().unwrap().iter().take(given - before);
        offsets.extend(rest.map(|event| event["offset"].as_str().unwrap()));
        if offsets.len() > before {
            counts.push(offsets.len() - before);
        }
    }
    (offsets, counts)
}

/// Where the event is that is stored right after the first `given` ones: the start of its block in the file, and its place
/// in the block.
fn place_after(given: usize, file: &[u8], blocks: &Value) -> (u64, u64) {
    let header = (0..file.len()).find(|at| file[*at..].starts_with(SYNC));
    let mut at = header.unwrap() + SYNC.len();
    let mut before = 0;
    for block in blocks.as_array().unwrap() {
        let start = at;
        let count = block.as_array().unwrap().len();
        assert_eq!(read_long(file, &mut at), count);
        at += read_long(file, &mut at) + SYNC.len();
        if given < before + count {
            let numbers = [start, given - before].map(|number| u64::try_from(number).unwrap());
            return numbers.into();
        }
        before += count;
    }
    panic!("no event is stored after the first {given}");
}

/// Reads a number as Avro writes it, and goes past it. It has to be at least 0.
fn read_long(file: &[u8], at: &mut usize) -> usize {
    let (mut bits, mut shift) = (0, 0);
    loop {
        let next = usize::from(file[*at]);
        *at += 1;
        bits |= (next & 0x7f) << shift;
        shift += 7;
        if next < 0x80 {
            assert_eq!(bits % 2, 0, "less than 0");
            return bits / 2;
        }
    }
}

fn json_of(path: &Path) -> Value {
    serde_json::from_slice(&fs::read(path).unwrap()).unwrap()
}

#[test]
fn every_stream_case_gives_its_expected_stream() {
    let cases = cases();
    for case in &cases {
        let name = case.display();
        let asked = json_of(&case.join("case.json"));
        assert_eq!(asked["read"], "file", "{name}");
        assert_eq!(asked["asks_hub"], false, "{name}");
        let files = asked["files"].as_array().unwrap();
        assert_eq!(files.len(), 1, "{name}");
        let path = files[0].as_str().unwrap();
        let file = fs::read(case.join(path)).unwrap();
        let seen = read(&file, asked["include_offset"].as_bool().unwrap());
        let events = json_of(&case.join("events.json"));
        // The reader has every event's offset, also if the case does not ask for it.
        let (offsets, blocks) = stored(seen.offsets.len(), &events[path]);
        assert_eq!(seen.offsets, offsets, "{name}");
        assert_eq!(seen.blocks, blocks, "{name}");
        if seen.error.is_none() {
            let (all, _) = stored(usize::MAX, &events[path]);
            assert_eq!(
                offsets, all,
                "{name}: a sound file gives every event stored in it"
            );
        }
        let stopped_at = seen
            .error
            .as_ref()
            .and_then(CaptureFormatError::sequence_number);
        let expected_stop = asked.get("stopped_at").map(|at| at.as_i64().unwrap());
        assert_eq!(stopped_at, expected_stop, "{name}");
        if let (Some(error), Some(_)) = (seen.error, stopped_at) {
            let (block, place) = place_after(offsets.len(), &file, &events[path]);
            assert_eq!(
                (error.offset(), error.record()),
                (Some(block), Some(place)),
                "{name}"
            );
        }
        let expected = fs::read_to_string(case.join("expected.jsonl")).unwrap();
        let expected: Vec<Value> = expected
            .lines()
            .map(|line| serde_json::from_str(line).unwrap())
            .collect();
        assert_eq!(seen.lines.len(), expected.len(), "{name}");
        for (given, expected) in seen.lines.iter().zip(&expected) {
            assert_eq!(given, expected, "{name}");
        }
    }
    assert!(cases.len() >= AT_LEAST, "{} cases", cases.len());
}
