//! The shared cases in `testdata/envelopes/write.json`.
//!
//! A `str` can't hold half of a surrogate pair, so a case with one could not be played here. The file has none, since JSON can't carry
//! one to every library. So no case is left out: each is played, whatever its name is, and one that can't be read fails the test.

use std::collections::BTreeMap;
use std::fs;
use std::path::Path;

use serde_json::Value;

use super::{AttributeStorage, EnvelopeDetails, Place, Sent, WrittenEnvelope, look};
use crate::refusal::{EnvelopeRefusal, RefusalReason};
use crate::{Property, RunName};

/// So that cases cannot get lost. There can be more, and each is played.
const CASES_AT_LEAST: usize = 143;

fn cases() -> Vec<Value> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../../testdata/envelopes/write.json");
    let cases: Vec<Value> = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
    assert!(cases.len() >= CASES_AT_LEAST, "{}", cases.len());
    cases
}

fn reason_of(text: &str) -> RefusalReason {
    match text {
        "empty" => RefusalReason::Empty,
        "forbidden-character" => RefusalReason::ForbiddenCharacter,
        "above-the-basic-plane" => RefusalReason::AboveTheBasicPlane,
        "reads-as-an-error" => RefusalReason::ReadsAsAnError,
        "wrong-format" => RefusalReason::WrongFormat,
        "other-mode" => RefusalReason::OtherMode,
        "name-not-allowed" => RefusalReason::NameNotAllowed,
        other => panic!("an unknown reason: {other}"),
    }
}

/// The names and the texts of a member of `given`, which may be missing.
fn pairs<'v>(given: &'v Value, member: &str) -> Vec<(&'v str, &'v str)> {
    let Some(member) = given.get(member) else {
        return Vec::new();
    };
    let pairs = member.as_object().unwrap().iter();
    pairs
        .map(|(name, text)| (name.as_str(), text.as_str().unwrap()))
        .collect()
}

/// A member that the test doesn't know would be left out silently.
fn check_members(value: &Value, known: &[&str]) {
    for name in value.as_object().unwrap().keys() {
        assert!(known.contains(&name.as_str()), "an unknown member: {name}");
    }
}

/// What the writer has to make. The program's own properties can be among them in the file, and stay as they are.
fn expected_properties(case: &Value) -> BTreeMap<&str, &str> {
    let mut expected = BTreeMap::new();
    for property in case["properties"].as_array().unwrap() {
        check_members(property, &["name", "text"]);
        expected.insert(
            property["name"].as_str().unwrap(),
            property["text"].as_str().unwrap(),
        );
    }
    for (name, text) in pairs(&case["given"], "properties") {
        if let Some(expected) = expected.remove(name) {
            assert_eq!(expected, text, "{name}");
        }
    }
    expected
}

fn check(case: &Value, storage: &mut AttributeStorage) {
    let name = case["name"].as_str().unwrap();
    check_members(
        case,
        &[
            "name",
            "rules",
            "about",
            "given",
            "run",
            "number",
            "confirmed",
            "properties",
            "refused",
        ],
    );
    let given = &case["given"];
    check_members(
        given,
        &[
            "type",
            "source",
            "id",
            "partitionkey",
            "contentType",
            "attributes",
            "properties",
        ],
    );
    let text = |member: &str| given.get(member).map(|text| text.as_str().unwrap());
    let attributes = pairs(given, "attributes");
    let details = EnvelopeDetails {
        event_type: text("type").unwrap_or_default(),
        source: text("source").unwrap_or_default(),
        id: text("id"),
        partition_key: text("partitionkey"),
        content_type: text("contentType"),
        attributes: &attributes,
    };
    let own: Vec<_> = pairs(given, "properties")
        .into_iter()
        .map(|(name, text)| (name, Property::Text(text)))
        .collect();
    let result = look(&details, own.iter().copied(), storage);
    if let Some(refused) = case.get("refused") {
        check_members(refused, &["field", "reason"]);
        let expected = EnvelopeRefusal {
            reason: reason_of(refused["reason"].as_str().unwrap()),
            name: refused["field"].as_str().unwrap(),
        };
        assert_eq!(result, Err(expected), "{name}");
        return;
    }
    assert_eq!(result, Ok(()), "{name}");
    let place = Place {
        run: RunName::from_text(case["run"].as_str().unwrap()).unwrap(),
        number: case["number"].as_i64().unwrap(),
        confirmed: case["confirmed"].as_i64().unwrap(),
        ended: None,
    };
    let written = WrittenEnvelope::new(details, place, storage);
    let expected = expected_properties(case);
    let count = written.iter().count();
    assert_eq!(BTreeMap::from_iter(written.iter()), expected, "{name}");
    assert_eq!(count, expected.len(), "{name}: a name twice");
    let mut sent = Sent::new(details.content_type, &written);
    sent.properties.extend(own);
    assert_eq!(sent.read_numbered().number(), place.number, "{name}");
}

/// One storage for all of them, as a program has it.
#[test]
fn each_shared_case_has_its_result() {
    let mut storage = AttributeStorage::default();
    for case in cases() {
        check(&case, &mut storage);
    }
}
