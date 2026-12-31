//! The shared cases in `testdata/envelopes/read.json`, and what an event of a test is made of.

use std::fs;
use std::path::Path;

use serde_json::Value;

use crate::{CloudEventFields, Envelope, EnvelopeFailure, NumberedEvent, Property, crc32c};

mod properties_tests;
mod steps_tests;
mod values_tests;

/// So that cases cannot get lost. There can be more, and each is read.
const CASES_AT_LEAST: usize = 164;

const PREFIXES: [&str; 3] = ["cloudEvents:", "cloudEvents_", "ce_"];

/// The fields of ENV-1, in the order of its table.
const FIELDS: [&str; 11] = [
    "specversion",
    "type",
    "source",
    "id",
    "partitionkey",
    "spruitnumber",
    "spruitrun",
    "spruitconfirmed",
    "spruitcheck",
    "spruitended",
    "spruitclosing",
];

/// The fields under the check value, in their order.
const COVERED: [&str; 8] = [
    "source",
    "id",
    "spruitnumber",
    "partitionkey",
    "spruitrun",
    "spruitconfirmed",
    "spruitended",
    "spruitclosing",
];

/// The value of a property, with the memory that an event would own.
#[derive(Debug, Clone)]
pub(crate) enum Kept {
    Null,
    Text(String),
    Bytes(Vec<u8>),
    NotText,
}

/// An event, as far as a reader of these fields looks at it. The tests of the check make theirs with it too.
#[derive(Debug, Clone, Default)]
pub(crate) struct Event {
    content_type: Option<String>,
    properties: Vec<(String, Kept)>,
}

impl Event {
    /// An event with these texts as its fields, all under the first prefix.
    pub(crate) fn with(fields: &[(&str, &str)]) -> Self {
        let mut event = Self::default();
        for (name, text) in fields {
            event.set(name, Kept::Text((*text).to_owned()));
        }
        event
    }

    /// The smallest event with a number, and the right check value.
    fn numbered() -> Self {
        let mut event = Self::with(&[
            ("specversion", "1.0"),
            ("type", "com.example.reading"),
            ("source", "/plant-7/line-2"),
            ("id", "reading-7"),
            ("spruitnumber", "00000000000000000007"),
            ("spruitrun", "0f8c1b6e5d2a47939e10c4b7a6f3d852"),
            ("spruitconfirmed", "00000000000000000006"),
        ]);
        event.seal();
        event
    }

    /// The same, but the first of its run. So it can have the field `spruitended`.
    fn first() -> Self {
        let mut event = Self::numbered();
        event.set_text("spruitnumber", "00000000000000000001");
        event.set_text("spruitconfirmed", "00000000000000000000");
        event.seal();
        event
    }

    /// Puts a field under the first prefix, in place of the one that is there.
    pub(crate) fn set(&mut self, field: &str, value: Kept) {
        self.set_property(&format!("{}{field}", PREFIXES[0]), value);
    }

    pub(crate) fn set_text(&mut self, field: &str, text: &str) {
        self.set(field, Kept::Text(text.to_owned()));
    }

    pub(crate) fn set_property(&mut self, name: &str, value: Kept) {
        self.properties.retain(|(key, _)| key != name);
        self.properties.push((name.to_owned(), value));
    }

    /// Takes a field away under every prefix.
    pub(crate) fn remove(&mut self, field: &str) {
        self.properties.retain(|(key, _)| {
            !PREFIXES
                .iter()
                .any(|prefix| key.strip_prefix(*prefix) == Some(field))
        });
    }

    /// The bytes of a field that is there under any prefix and is a text. If there are several, it is one of them.
    fn text_of(&self, field: &str) -> Option<&[u8]> {
        PREFIXES.iter().find_map(|prefix| {
            let is_wanted = |key: &str| key.strip_prefix(*prefix) == Some(field);
            let (_, value) = self.properties.iter().find(|(key, _)| is_wanted(key))?;
            match value {
                Kept::Text(text) => Some(text.as_bytes()),
                Kept::Bytes(bytes) => str::from_utf8(bytes).ok().map(str::as_bytes),
                Kept::Null | Kept::NotText => None,
            }
        })
    }

    /// Gives the event the right check value for its fields, under any prefix, as texts or as bytes. It is worked out from ENV-5, with
    /// nothing of the product. If a field is there twice, a reader doesn't get that far.
    pub(crate) fn seal(&mut self) {
        let mut lines = b"1\n".to_vec();
        for field in COVERED {
            if let Some(text) = self.text_of(field) {
                lines.extend(format!("{field}:{}:", text.len()).into_bytes());
                lines.extend(text);
                lines.push(b'\n');
            }
        }
        self.remove("spruitcheck");
        let digits = crc32c::tests::bit_by_bit(&lines);
        self.set_text("spruitcheck", &format!("1-{digits:08x}"));
    }

    fn property(&self, name: &str) -> Property<'_> {
        let found = self.properties.iter().find(|(key, _)| key == name);
        match found {
            None | Some((_, Kept::Null)) => Property::Absent,
            Some((_, Kept::Text(text))) => Property::Text(text),
            Some((_, Kept::Bytes(bytes))) => Property::Bytes(bytes),
            Some((_, Kept::NotText)) => Property::NotText,
        }
    }

    pub(crate) fn envelope(&self) -> Envelope<'_> {
        super::read(self.content_type.as_deref(), |name| self.property(name))
    }

    /// The names that a reader looks for in this event, in its order.
    fn lookups(&self) -> Vec<String> {
        let mut names = Vec::new();
        let envelope = super::read(self.content_type.as_deref(), |name| {
            names.push(name.to_owned());
            self.property(name)
        });
        assert_eq!(envelope, self.envelope());
        names
    }

    /// The event as a Kafka sender's arrives: each text as its bytes.
    fn in_bytes(&self) -> Self {
        let mut event = self.clone();
        for (_, value) in &mut event.properties {
            if let Kept::Text(text) = value {
                *value = Kept::Bytes(text.clone().into_bytes());
            }
        }
        event
    }

    fn unwrap_numbered(&self) -> NumberedEvent<'_> {
        let envelope = self.envelope();
        let Envelope::Numbered(numbered) = envelope else {
            panic!("{envelope:?}: {self:?}");
        };
        numbered
    }
}

fn text_of<'v>(value: &'v Value, key: &str) -> &'v str {
    value[key].as_str().unwrap()
}

fn bytes_of(hexadecimal: &str) -> Vec<u8> {
    let (pairs, []) = hexadecimal.as_bytes().as_chunks::<2>() else {
        panic!("half a byte: {hexadecimal}");
    };
    pairs
        .iter()
        .map(|pair| u8::from_str_radix(str::from_utf8(pair).unwrap(), 16).unwrap())
        .collect()
}

fn event_of(case: &Value) -> Event {
    let mut event = Event {
        content_type: case
            .get("contentType")
            .map(|text| text.as_str().unwrap().to_owned()),
        properties: Vec::new(),
    };
    for property in case["properties"].as_array().unwrap() {
        let members = property.as_object().unwrap();
        assert_eq!(members.len(), 2, "a name and one value: {property}");
        let (kind, value) = members.iter().find(|(key, _)| *key != "name").unwrap();
        let kept = match kind.as_str() {
            "text" => Kept::Text(value.as_str().unwrap().to_owned()),
            "bytes" => Kept::Bytes(bytes_of(value.as_str().unwrap())),
            "null" => Kept::Null,
            "long" | "boolean" | "timestamp" | "dropped" => Kept::NotText,
            other => panic!("an unknown kind of value: {other}"),
        };
        event
            .properties
            .push((text_of(property, "name").to_owned(), kept));
    }
    event
}

fn failure_of(reason: &str) -> EnvelopeFailure {
    match reason {
        "two-prefixes" => EnvelopeFailure::TwoPrefixes,
        "missing-field" => EnvelopeFailure::MissingField,
        "not-text" => EnvelopeFailure::NotText,
        "unknown-version" => EnvelopeFailure::UnknownVersion,
        "wrong-check-value" => EnvelopeFailure::WrongCheckValue,
        "wrong-form" => EnvelopeFailure::WrongForm,
        other => panic!("an unknown reason: {other}"),
    }
}

/// The three values that each CloudEvent has are those of its properties.
fn check_common(name: &str, event: &Event, fields: CloudEventFields<'_>) {
    for (field, value) in [
        ("type", fields.event_type()),
        ("source", fields.source()),
        ("id", fields.id()),
    ] {
        assert_eq!(
            event.text_of(field),
            Some(value.as_bytes()),
            "{name}: {field}"
        );
    }
}

/// Each value that a reader gives is that of its property.
fn check_values(name: &str, event: &Event, numbered: &NumberedEvent<'_>) {
    check_common(name, event, numbered.fields());
    let number = format!("{:020}", numbered.number());
    let run = numbered.run().to_string();
    for (field, value) in [
        ("spruitnumber", Some(number.as_str())),
        ("spruitrun", Some(run.as_str())),
        ("partitionkey", numbered.partition_key()),
        ("spruitclosing", numbered.is_closing().then_some("true")),
    ] {
        assert_eq!(
            event.text_of(field),
            value.map(str::as_bytes),
            "{name}: {field}"
        );
    }
}

fn check(case: &Value, event: &Event) {
    let name = text_of(case, "name");
    let envelope = event.envelope();
    match text_of(case, "result") {
        "ours" => {
            let Envelope::Numbered(numbered) = envelope else {
                panic!("{name}: {envelope:?}");
            };
            check_values(name, event, &numbered);
            if let Some(closing) = case.get("closing") {
                assert_eq!(numbered.is_closing(), closing.as_bool().unwrap(), "{name}");
            }
        }
        "another-cloud-event" => {
            let Envelope::OtherCloudEvent(fields) = envelope else {
                panic!("{name}: {envelope:?}");
            };
            check_common(name, event, fields);
        }
        "ordinary" => assert_eq!(envelope, Envelope::Ordinary, "{name}"),
        "failed" => {
            let failure = failure_of(text_of(case, "reason"));
            assert_eq!(envelope, Envelope::Failed(failure), "{name}");
        }
        other => panic!("{name}: an unknown result: {other}"),
    }
}

fn cases() -> Vec<Value> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/envelopes/read.json");
    let cases: Vec<Value> = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
    assert!(cases.len() >= CASES_AT_LEAST, "{}", cases.len());
    cases
}

#[test]
fn each_shared_case_has_its_result() {
    for case in cases() {
        check(&case, &event_of(&case));
    }
}

/// A text and its bytes count as the same (ENV-2).
#[test]
fn each_shared_case_has_the_same_result_in_bytes() {
    for case in cases() {
        let event = event_of(&case);
        let in_bytes = event.in_bytes();
        check(&case, &in_bytes);
        assert_eq!(event.envelope(), in_bytes.envelope(), "{case}");
    }
}

#[test]
fn no_shared_case_costs_more_than_34_lookups() {
    for case in cases() {
        let mut names = event_of(&case).lookups();
        let count = names.len();
        assert!(count <= 34, "{count}: {case}");
        names.sort();
        names.dedup();
        assert_eq!(names.len(), count, "a name twice: {case}");
    }
}

/// Among others, CloudEvents' own `sequence` and `sequencetype` are never asked for (ENV-3).
#[test]
fn no_shared_case_makes_a_reader_ask_for_a_name_that_is_no_field() {
    for case in cases() {
        for name in event_of(&case).lookups() {
            let field = PREFIXES.iter().find_map(|prefix| name.strip_prefix(prefix));
            let is_known = field.map_or(name == "content-type", |field| FIELDS.contains(&field));
            assert!(is_known, "{name}: {case}");
        }
    }
}
