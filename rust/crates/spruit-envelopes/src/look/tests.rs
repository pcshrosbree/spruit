//! The order of the reasons, and the name that a refusal has.

use super::look;
use crate::Property;
use crate::attribute_storage::AttributeStorage;
use crate::details::EnvelopeDetails;
use crate::refusal::{EnvelopeRefusal, RefusalReason};

const NO_PROPERTIES: [(&str, Property<'static>); 0] = [];
const SMILE: &str = "\u{1F600}";
const ERROR: &str = "x cannot be converted to an Avro type";

fn good() -> EnvelopeDetails<'static> {
    EnvelopeDetails {
        event_type: "com.example.reading",
        source: "/plant-7/line-2",
        ..EnvelopeDetails::default()
    }
}

type Refused<'e> = Option<(RefusalReason, &'e str)>;

fn refused_with<'e>(
    details: &EnvelopeDetails<'e>,
    properties: &[(&'e str, Property<'e>)],
) -> Refused<'e> {
    let storage = &mut AttributeStorage::default();
    let refusal = look(details, properties.iter().copied(), storage).err();
    refusal.map(|EnvelopeRefusal { reason, name }| (reason, name))
}

fn refused<'e>(details: &EnvelopeDetails<'e>) -> Refused<'e> {
    refused_with(details, &NO_PROPERTIES)
}

fn refused_attributes<'e>(attributes: &'e [(&'e str, &'e str)]) -> Refused<'e> {
    refused(&EnvelopeDetails {
        attributes,
        ..good()
    })
}

#[test]
fn a_program_can_give_two_texts_alone() {
    let storage = &mut AttributeStorage::default();
    assert_eq!(look(&good(), NO_PROPERTIES, storage), Ok(()));
}

/// The event has every reason. Each step takes the first one away, and then the next one is named.
#[test]
fn the_reasons_come_in_the_order_of_the_page() {
    let mut attributes = [
        ("a", "\u{1}"),
        ("b", SMILE),
        ("c", ERROR),
        ("time", "x"),
        ("Z", ""),
    ];
    let mut properties = [
        ("content-type", Property::Text("application/cloudevents")),
        ("ce_x", Property::NotText),
    ];
    let mut key = Some("");
    let mut seen = Vec::new();
    for step in 0..7 {
        match step {
            0 => {}
            1 => key = None,
            6 => properties[0].1 = Property::NotText,
            _ => attributes[step - 2].1 = "2026-04-10T10:00:00Z",
        }
        let details = EnvelopeDetails {
            partition_key: key,
            attributes: &attributes,
            ..good()
        };
        let (reason, name) = refused_with(&details, &properties).unwrap();
        seen.push((reason, name.to_owned()));
    }
    let expected = [
        (RefusalReason::Empty, "partitionkey"),
        (RefusalReason::ForbiddenCharacter, "a"),
        (RefusalReason::AboveTheBasicPlane, "b"),
        (RefusalReason::ReadsAsAnError, "c"),
        (RefusalReason::WrongFormat, "time"),
        (RefusalReason::OtherMode, "content-type"),
        (RefusalReason::NameNotAllowed, "Z"),
    ];
    assert_eq!(
        seen,
        expected.map(|(reason, name)| (reason, name.to_owned()))
    );
    assert!(expected.is_sorted_by(|before, behind| before.0 < behind.0));
}

#[test]
fn an_empty_field_is_named_in_the_order_of_the_table() {
    let mut details = EnvelopeDetails {
        id: Some(""),
        partition_key: Some(""),
        ..EnvelopeDetails::default()
    };
    assert_eq!(refused(&details), Some((RefusalReason::Empty, "type")));
    details.event_type = "a";
    assert_eq!(refused(&details), Some((RefusalReason::Empty, "source")));
    details.source = "a";
    assert_eq!(refused(&details), Some((RefusalReason::Empty, "id")));
    details.id = Some("a");
    assert_eq!(
        refused(&details),
        Some((RefusalReason::Empty, "partitionkey"))
    );
    details.partition_key = Some("a");
    assert_eq!(refused(&details), None);
}

/// For each of the three reasons that any text can have, each text has it, and the first is mended at each step.
#[test]
fn a_wrong_text_is_named_in_the_order_of_the_page() {
    for (wrong, reason) in [
        ("\u{1}", RefusalReason::ForbiddenCharacter),
        (SMILE, RefusalReason::AboveTheBasicPlane),
        (ERROR, RefusalReason::ReadsAsAnError),
    ] {
        let both = [("b", wrong), ("a", wrong)];
        let one = [("b", wrong), ("a", "")];
        let mut details = EnvelopeDetails {
            event_type: wrong,
            source: wrong,
            id: Some(wrong),
            partition_key: Some(wrong),
            content_type: Some(wrong),
            attributes: &both,
        };
        assert_eq!(refused(&details), Some((reason, "type")));
        details.event_type = "a";
        assert_eq!(refused(&details), Some((reason, "source")));
        details.source = "a";
        assert_eq!(refused(&details), Some((reason, "id")));
        details.id = Some("a");
        assert_eq!(refused(&details), Some((reason, "partitionkey")));
        details.partition_key = None;
        assert_eq!(refused(&details), Some((reason, "a")));
        details.attributes = &one;
        assert_eq!(refused(&details), Some((reason, "b")));
        details.attributes = &[];
        assert_eq!(refused(&details), Some((reason, "contentType")));
        details.content_type = None;
        assert_eq!(refused(&details), None);
    }
}

#[test]
fn a_wrong_format_is_named_in_the_order_of_the_page() {
    let mut attributes = [("time", ""), ("subject", ""), ("dataschema", "")];
    let good_values = ["2026-04-10T10:00:00Z", "a", "a:b"];
    for (source, mended, name) in [
        ("a b", 0, "source"),
        ("a", 0, "dataschema"),
        ("a", 1, "subject"),
        ("a", 2, "time"),
        ("a", 3, "contentType"),
    ] {
        for ((_, value), good) in attributes.iter_mut().zip(good_values).rev().take(mended) {
            *value = good;
        }
        let details = EnvelopeDetails {
            source,
            content_type: Some(""),
            attributes: &attributes,
            ..good()
        };
        assert_eq!(refused(&details), Some((RefusalReason::WrongFormat, name)));
    }
}

/// Only three attributes have a form. Others can be empty too, and none is a URI.
#[test]
fn another_attribute_can_have_any_good_text() {
    let attributes = [
        ("a", ""),
        ("subjects", ""),
        ("times", "x"),
        ("schema", "a b"),
    ];
    assert_eq!(refused_attributes(&attributes), None);
}

#[test]
fn an_attribute_with_the_name_of_a_field_is_another_attribute() {
    for name in [
        "specversion",
        "type",
        "source",
        "id",
        "partitionkey",
        "data",
        "datacontenttype",
    ] {
        let expected = Some((RefusalReason::NameNotAllowed, name));
        assert_eq!(refused_attributes(&[(name, "")]), expected);
        assert_eq!(refused_attributes(&[(name, "a b")]), expected);
        let expected = Some((RefusalReason::ForbiddenCharacter, name));
        assert_eq!(refused_attributes(&[(name, "\u{1}")]), expected);
    }
}

#[test]
fn an_attribute_has_a_name_of_small_letters_and_digits() {
    for name in [
        "a",
        "z",
        "0",
        "9",
        "sequence",
        "sequencetype",
        "spruce",
        "aspruit",
        "ce",
        "data1",
    ] {
        assert_eq!(refused_attributes(&[(name, "x")]), None, "{name}");
    }
    for name in [
        "", "A", "aB", "a-b", "a_b", "a b", "a:", "\u{e9}", "`", "{", "/", "spruit", "spruitx",
    ] {
        let expected = Some((RefusalReason::NameNotAllowed, name));
        assert_eq!(refused_attributes(&[(name, "x")]), expected, "{name}");
    }
}

/// The page doesn't look at the characters of a name before its last reason.
#[test]
fn a_character_in_a_name_is_no_forbidden_character() {
    for name in ["\u{1}", SMILE] {
        let expected = Some((RefusalReason::NameNotAllowed, name));
        assert_eq!(refused_attributes(&[(name, "x")]), expected);
    }
}

#[test]
fn an_attribute_comes_once() {
    let expected = Some((RefusalReason::NameNotAllowed, "b"));
    assert_eq!(refused_attributes(&[("b", "x"), ("b", "x")]), expected);
    assert_eq!(
        refused_attributes(&[("b", "x"), ("a", "x"), ("b", "x")]),
        expected
    );
    let two = [("c", "x"), ("b", "x"), ("b", "y"), ("c", "x")];
    assert_eq!(refused_attributes(&two), expected);
    // Another reason with a lower name comes first, and one with a higher name doesn't.
    let expected_upper = Some((RefusalReason::NameNotAllowed, "B"));
    assert_eq!(
        refused_attributes(&[("b", "x"), ("b", "x"), ("B", "x")]),
        expected_upper
    );
    assert_eq!(
        refused_attributes(&[("\u{e9}", "x"), ("b", "x"), ("b", "x")]),
        expected
    );
}

/// In UTF-16, the smile would come first.
#[test]
fn names_are_ordered_by_their_bytes_in_utf_8() {
    for names in [["\u{FFFD}", SMILE], [SMILE, "\u{FFFD}"]] {
        let attributes = names.map(|name| (name, "x"));
        let expected = Some((RefusalReason::NameNotAllowed, "\u{FFFD}"));
        assert_eq!(refused_attributes(&attributes), expected);
        let properties = [format!("ce_{}", names[0]), format!("ce_{}", names[1])];
        let properties = [0, 1].map(|place| (properties[place].as_str(), Property::NotText));
        let expected = Some((RefusalReason::NameNotAllowed, "ce_\u{FFFD}"));
        assert_eq!(refused_with(&good(), &properties), expected);
    }
}

#[test]
fn an_attribute_with_a_wrong_name_comes_before_a_property() {
    let details = EnvelopeDetails {
        attributes: &[("z-", "x")],
        ..good()
    };
    let properties = [("ce_a", Property::NotText)];
    let expected = Some((RefusalReason::NameNotAllowed, "z-"));
    assert_eq!(refused_with(&details, &properties), expected);
}

#[test]
fn a_property_with_a_prefix_is_refused_whatever_its_value_is() {
    for name in ["ce_", "ce_x", "cloudEvents:x", "cloudEvents_x"] {
        for value in [
            Property::Absent,
            Property::Text("x"),
            Property::Bytes(b"x"),
            Property::NotText,
        ] {
            let expected = Some((RefusalReason::NameNotAllowed, name));
            assert_eq!(refused_with(&good(), &[(name, value)]), expected);
        }
    }
    for name in [
        "",
        "ce",
        "CE_x",
        "ce:x",
        "cloudevents:x",
        "cloudEvents",
        "xce_",
        "id",
        "\u{1}",
    ] {
        assert_eq!(
            refused_with(&good(), &[(name, Property::Text("\u{1}"))]),
            None,
            "{name}"
        );
    }
}

#[test]
fn the_other_mode_is_found_in_the_content_type_and_then_in_the_property() {
    let mode = "application/cloudevents-batch+json";
    let details = EnvelopeDetails {
        content_type: Some(mode),
        ..good()
    };
    let properties = [
        ("ce_a", Property::NotText),
        ("content-type", Property::Text(mode)),
    ];
    let expected = Some((RefusalReason::OtherMode, "contentType"));
    assert_eq!(refused_with(&details, &properties), expected);
    let expected = Some((RefusalReason::OtherMode, "content-type"));
    assert_eq!(refused_with(&good(), &properties), expected);
}

#[test]
fn the_property_content_type_counts_as_a_reader_takes_it() {
    let expected = Some((RefusalReason::OtherMode, "content-type"));
    for (name, value, expected) in [
        (
            "content-type",
            Property::Text(" \tAPPLICATION/CloudEvents"),
            expected,
        ),
        (
            "content-type",
            Property::Bytes(b"application/cloudevents"),
            expected,
        ),
        (
            "content-type",
            Property::Bytes(b"application/cloudevents\xff"),
            None,
        ),
        ("content-type", Property::NotText, None),
        ("content-type", Property::Absent, None),
        ("content-type", Property::Text("no media type"), None),
        (
            "Content-Type",
            Property::Text("application/cloudevents"),
            None,
        ),
    ] {
        assert_eq!(
            refused_with(&good(), &[(name, value)]),
            expected,
            "{value:?}"
        );
    }
}

#[test]
fn debug_shows_a_refusal_with_its_name_and_no_text() {
    let attributes = [("a\n", "secret")];
    let details = EnvelopeDetails {
        attributes: &attributes,
        ..good()
    };
    assert_eq!(format!("{details:?}"), "EnvelopeDetails { .. }");
    let storage = &mut AttributeStorage::default();
    let refusal = look(&details, NO_PROPERTIES, storage).unwrap_err();
    assert_eq!(
        format!("{refusal:?}"),
        "EnvelopeRefusal { reason: NameNotAllowed, name: \"a\\n\" }"
    );
}
