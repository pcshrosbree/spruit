//! What the runners of the shared cases have in common: the canonical form of an item stream (`spec/stream-items.md`), and
//! where an event is stored.

use std::fs;
use std::path::{Path, PathBuf};

use serde_json::{Map, Value, json};

use crate::event::position::EventPosition;
use crate::event::time;
use crate::partition::resume::Reference;
use crate::partition::{Gap, GapReason};
use crate::{
    CaptureErrorKind, DroppedPlace, EventHubsEvent, EventProperties, MessageFields, PropertyValue,
    Timestamp,
};

/// The marker of the files, which ends the header and each block.
const SYNC: &[u8] = b"spruit-test-sync";

const BASE64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
const MILLISECONDS_IN_A_DAY: i64 = 86_400_000;

/// The folders of the cases in this part of `testdata/`.
pub(crate) fn cases(part: &str) -> Vec<PathBuf> {
    let root = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../../testdata")
        .join(part);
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
pub(crate) fn written_time(time: Timestamp) -> String {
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

pub(crate) fn written(event: EventHubsEvent<'_>, include_offset: bool) -> Value {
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
        "origin": "files",
        "partition_key": event.partition_key(),
        "offset": include_offset.then(|| event.offset()),
        "body": event.body().map(base64),
        "properties": written_properties(event.properties()),
        "annotations": written_properties(event.annotations()),
        "fields": written_fields(event.fields()),
        "dropped": dropped.collect::<Vec<_>>(),
    }})
}

fn bound(position: EventPosition) -> Value {
    json!({ "seq": position.sequence_number, "enqueued": written_time(position.enqueued_time) })
}

/// The name of the check that failed, and the number that a start asked for.
pub(crate) fn reason_of(gap: &Gap) -> (&'static str, Option<i64>) {
    let requested = if let GapReason::StartUnavailable { requested } = gap.reason {
        Some(requested)
    } else {
        None
    };
    (gap.reason.word(), requested)
}

pub(crate) fn written_gap(gap: &Gap) -> Value {
    let (reason, requested) = reason_of(gap);
    let mut form = json!({
        "last_known": gap.last_known.map(bound),
        "next_found": gap.next_found.map(bound),
        "reason": reason,
        "requested": requested,
    });
    if let GapReason::EventUnreadable { event } = gap.reason {
        form["unreadable_event"] = bound(event);
    }
    json!({ "gap": form })
}

/// A time of an event, with three digits after the second.
pub(crate) fn milliseconds(text: &Value) -> i64 {
    let text = text.as_str().unwrap().replace('Z', "0000Z");
    time::parse(&text).unwrap()
}

/// The event that a case gives with all three fields.
pub(crate) fn reference(event: &Value) -> Reference {
    let (position, offset) = named_event(event);
    Reference {
        position,
        offset: offset.unwrap().to_owned(),
    }
}

/// The same for an event that an error names. Without an offset, that one can't be used.
pub(crate) fn named_event(event: &Value) -> (EventPosition, Option<&str>) {
    let position = EventPosition {
        sequence_number: event["seq"].as_i64().unwrap(),
        enqueued_time: Timestamp::new(milliseconds(&event["enqueued"])),
    };
    let offset = &event["offset"];
    assert!(offset.is_string() || offset.is_null());
    (position, offset.as_str())
}

/// The name that the specification gives an error: `BadMagic` is `bad-magic`.
pub(crate) fn error_name(kind: CaptureErrorKind) -> String {
    let mut name = String::new();
    for sign in format!("{kind:?}").chars() {
        if sign.is_ascii_uppercase() && !name.is_empty() {
            name.push('-');
        }
        name.push(sign.to_ascii_lowercase());
    }
    name
}

/// The offsets of the first `given` stored events, and how many of them each block has. A block with none is left out.
pub(crate) fn stored(given: usize, blocks: &Value) -> (Vec<&str>, Vec<usize>) {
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
pub(crate) fn place_after(given: usize, file: &[u8], blocks: &Value) -> (u64, u64) {
    // A file with a header of its own has another marker, which also ends the file.
    let find = |marker: &[u8]| (0..file.len()).find(|at| file[*at..].starts_with(marker));
    let header = find(SYNC).or_else(|| find(&file[file.len() - SYNC.len()..]));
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

pub(crate) fn json_of(path: &Path) -> Value {
    serde_json::from_slice(&fs::read(path).unwrap()).unwrap()
}
