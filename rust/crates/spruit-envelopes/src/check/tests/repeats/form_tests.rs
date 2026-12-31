//! The shared events in `testdata/envelopes/form.json`, each with its form as bytes and its hash.

use std::fs;
use std::path::Path;

use serde_json::{Map, Value};

use super::{Dropped, OwnedFields, OwnedValue, Parts, list, shared_key};
use crate::RunName;
use crate::check::repeats::delivered_events::Delivery;
use crate::check::repeats::form;

/// So that cases cannot get lost. There can be more, and each is looked at.
const CASES_AT_LEAST: usize = 33;

const TEXT_FIELDS: [&str; super::TEXTS] = [
    "message-id",
    "to",
    "subject",
    "reply-to",
    "correlation-id",
    "content-type",
    "content-encoding",
    "group-id",
    "reply-to-group-id",
];
const TIME_FIELDS: [&str; 2] = ["absolute-expiry-time", "creation-time"];

const DIGITS_OF_BASE64: &str = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

fn from_base64(text: &str) -> Vec<u8> {
    let (mut bytes, mut bits, mut count) = (Vec::new(), 0_u32, 0);
    for digit in text.trim_end_matches('=').chars() {
        bits = (bits << 6) | DIGITS_OF_BASE64.find(digit).unwrap() as u32;
        count += 6;
        if count >= 8 {
            count -= 8;
            bytes.push((bits >> count) as u8);
            bits &= (1 << count) - 1;
        }
    }
    bytes
}

fn to_hexadecimal(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

/// The milliseconds since the beginning of 1970, by going through the years and the months.
fn milliseconds(text: &str) -> i64 {
    let parts: Vec<i64> = text
        .split(|letter: char| !letter.is_ascii_digit())
        .filter(|part| !part.is_empty())
        .map(|part| part.parse().unwrap())
        .collect();
    let [year, month, day, hour, minute, second, thousandths] = parts[..] else {
        panic!("{text}");
    };
    let is_leap = |year: i64| year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    let days_of_year = |year| if is_leap(year) { 366 } else { 365 };
    let february = if is_leap(year) { 29 } else { 28 };
    let months = [31, february, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    let mut days = day - 1;
    days += months.iter().take(month as usize - 1).sum::<i64>();
    days += (1970..year).map(days_of_year).sum::<i64>();
    days -= (year..1970).map(days_of_year).sum::<i64>();
    (((days * 24 + hour) * 60 + minute) * 60 + second) * 1000 + thousandths
}

fn value_of(value: &Value) -> OwnedValue {
    let object = value.as_object().unwrap();
    assert_eq!(object.len(), 1, "{value}");
    let (kind, value) = object.iter().next().unwrap();
    match kind.as_str() {
        "null" => OwnedValue::Null,
        "string" => OwnedValue::String(value.as_str().unwrap().to_owned()),
        "long" => OwnedValue::Long(value.as_i64().unwrap()),
        "double" => OwnedValue::Double(u64::from_str_radix(value.as_str().unwrap(), 16).unwrap()),
        "bytes" => OwnedValue::Bytes(from_base64(value.as_str().unwrap())),
        other => panic!("an unknown kind: {other}"),
    }
}

fn fields_of(fields: &Map<String, Value>) -> OwnedFields {
    let mut owned = OwnedFields::default();
    for (name, value) in fields {
        if let Some(index) = TEXT_FIELDS.iter().position(|field| field == name) {
            owned.texts[index] = Some(value["string"].as_str().unwrap().to_owned());
        } else if let Some(index) = TIME_FIELDS.iter().position(|field| field == name) {
            owned.times[index] = Some(milliseconds(value["time"].as_str().unwrap()));
        } else if name == "user-id" {
            owned.user_id = Some(from_base64(value["bytes"].as_str().unwrap()));
        } else {
            assert_eq!(name, "group-sequence");
            owned.group_sequence = Some(value["long"].as_u64().unwrap().try_into().unwrap());
        }
    }
    owned
}

fn parts_of(event: &Value) -> Parts {
    let entries = |key: &str| {
        let entries = event[key].as_object().unwrap().iter();
        entries
            .map(|(name, value)| (name.clone(), value_of(value)))
            .collect()
    };
    Parts {
        partition_key: event["partition_key"].as_str().map(str::to_owned),
        fields: fields_of(event["fields"].as_object().unwrap()),
        properties: entries("properties"),
        annotations: entries("annotations"),
        body: event["body"].as_str().map(from_base64),
    }
}

/// The form in one piece. `order` has something in it already, as after another event.
pub(super) fn form_of(run: RunName, number: i64, parts: &Parts, is_turned: bool) -> Vec<u8> {
    let mut bytes = Vec::new();
    let mut order = vec![7, 7, 7];
    parts.with(is_turned, Dropped::Nothing, |content| {
        form::write(run, number, content, &mut order, |piece| {
            bytes.extend_from_slice(piece);
        });
    });
    bytes
}

fn cases() -> Value {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/envelopes/form.json");
    serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap()
}

/// Each case is given with its names in their order, and turned round. The hash is the one that the list keeps.
#[test]
fn each_shared_event_has_its_form_and_its_hash() {
    let file = cases();
    let mut key = [0; 32];
    shared_key(&mut key).unwrap();
    assert_eq!(file["key"], to_hexadecimal(&key));

    let cases = file["cases"].as_array().unwrap();
    assert!(cases.len() >= CASES_AT_LEAST, "{}", cases.len());
    for case in cases {
        let (name, event) = (&case["name"], &case["event"]);
        let run = RunName::from_text(event["run"].as_str().unwrap()).unwrap();
        let number = event["number"].as_i64().unwrap();
        let parts = parts_of(event);
        let is_whole = event["dropped"].as_array().unwrap().is_empty();
        assert_eq!(is_whole, case.get("compared").is_none(), "{name}");
        for is_turned in [false, true] {
            let mut list = list(1);
            if !is_whole {
                let delivery = parts.with(is_turned, Dropped::SomethingOrUnknown, |content| {
                    list.take(run, number, content)
                });
                assert_eq!(delivery, Delivery::NotComparable, "{name}");
                assert!(list.in_order().is_empty(), "{name}");
                continue;
            }
            let form = form_of(run, number, &parts, is_turned);
            match case.get("bytes") {
                Some(bytes) => assert_eq!(*bytes, to_hexadecimal(&form), "{name}"),
                None => assert_eq!(case["length"], form.len(), "{name}"),
            }
            parts.with(is_turned, Dropped::Nothing, |content| {
                list.take(run, number, content)
            });
            let [(_, _, hash)] = list.in_order()[..] else {
                panic!("{name}");
            };
            assert_eq!(case["hash"], to_hexadecimal(&hash), "{name}");
        }
    }
}
