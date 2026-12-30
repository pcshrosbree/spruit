//! The steps of ENV-3 and the cost of ENV-6, where the shared cases leave something open.

use super::{Event, Kept, PREFIXES};
use crate::{Envelope, EnvelopeFailure, Property};

const STRUCTURED: &str = "application/cloudevents";
const OWN: [&str; 5] = [
    "spruitrun",
    "spruitconfirmed",
    "spruitcheck",
    "spruitended",
    "spruitclosing",
];
const REQUIRED: [&str; 4] = ["specversion", "type", "source", "id"];

fn another_cloud_event() -> Event {
    Event::with(&[
        ("specversion", "1.0"),
        ("type", "com.example.reading"),
        ("source", "/plant-7/line-2"),
        ("id", "reading-7"),
    ])
}

fn text(value: &str) -> Kept {
    Kept::Text(value.to_owned())
}

/// How many names a reader looks for.
fn cost(event: &Event) -> usize {
    event.lookups().len()
}

#[test]
fn an_event_without_a_field_costs_19_lookups() {
    let mut event = Event::default();
    event.set_property("temperature", text("21.5"));
    let names = event.lookups();
    assert_eq!(names.len(), 19);
    assert_eq!(names[0], "content-type");
    assert!(
        names[1..16].iter().all(|name| name.contains("spruit")),
        "{names:?}"
    );
    assert!(
        names[16..].iter().all(|name| name.ends_with("specversion")),
        "{names:?}"
    );
}

#[test]
fn another_version_of_cloudevents_costs_no_more() {
    let mut event = another_cloud_event();
    event.set_text("specversion", "0.3");
    assert_eq!(cost(&event), 19);
}

#[test]
fn an_event_with_a_number_and_another_cloud_event_cost_34_lookups() {
    assert_eq!(cost(&Event::numbered()), 34);
    assert_eq!(cost(&another_cloud_event()), 34);
}

#[test]
fn the_structured_mode_costs_one_lookup_at_most() {
    let mut event = Event::numbered();
    event.set_property("content-type", text(STRUCTURED));
    assert_eq!(cost(&event), 1);
    event.content_type = Some(STRUCTURED.to_owned());
    assert_eq!(cost(&event), 0);
}

#[test]
fn the_structured_mode_is_known_by_how_the_content_type_begins() {
    for (content_type, is_structured) in [
        (STRUCTURED, true),
        ("application/cloudevents+json; charset=utf-8", true),
        ("application/cloudevents-batch+json", true),
        ("Application/CloudEvents", true),
        (" \t application/cloudevents", true),
        ("\napplication/cloudevents", false),
        ("\u{a0}application/cloudevents", false),
        ("application /cloudevents", false),
        ("application/cloudevent", false),
        ("application/json", false),
        ("", false),
    ] {
        let mut by_field = Event::numbered();
        by_field.content_type = Some(content_type.to_owned());
        let mut by_property = Event::numbered();
        by_property.set_property("content-type", text(content_type));
        for event in [&by_field, &by_property, &by_property.in_bytes()] {
            let is_ordinary = event.envelope() == Envelope::Ordinary;
            assert_eq!(is_ordinary, is_structured, "{content_type:?}");
        }
    }
}

#[test]
fn a_content_type_property_that_is_no_text_does_not_count() {
    for value in [
        Kept::NotText,
        Kept::Null,
        Kept::Bytes(b"application/cloudevents\xff".to_vec()),
    ] {
        let mut event = Event::numbered();
        event.set_property("content-type", value);
        event.unwrap_numbered();
    }
}

/// The content type itself says the structured mode, and the property another type.
#[test]
fn the_content_type_counts_also_if_the_property_differs() {
    let mut event = Event::numbered();
    event.content_type = Some(STRUCTURED.to_owned());
    event.set_property("content-type", text("application/json"));
    assert_eq!(event.envelope(), Envelope::Ordinary);
}

#[test]
fn each_field_of_ours_alone_makes_an_event_fail() {
    for prefix in PREFIXES {
        for field in OWN {
            let mut event = another_cloud_event();
            event.set_property(&format!("{prefix}{field}"), Kept::NotText);
            let failed = Envelope::Failed(EnvelopeFailure::MissingField);
            assert_eq!(event.envelope(), failed, "{prefix}{field}");
        }
    }
}

#[test]
fn a_field_under_two_prefixes_fails_whichever_two_they_are() {
    let mut whole = Event::first();
    whole.set_text("partitionkey", "pump");
    whole.set_text("spruitended", "all;b7e4419d02c85f6aa3317c0e9bd64f28,7,7");
    whole.set_text("spruitclosing", "true");
    whole.seal();
    whole.unwrap_numbered();
    for (name, value) in &whole.properties {
        let field = name.strip_prefix(PREFIXES[0]).unwrap();
        for prefix in &PREFIXES[1..] {
            let mut event = whole.clone();
            event.set_property(&format!("{prefix}{field}"), value.clone());
            let failed = Envelope::Failed(EnvelopeFailure::TwoPrefixes);
            assert_eq!(event.envelope(), failed, "{prefix}{field}");
        }
        let mut event = whole.clone();
        event.set(field, Kept::Null);
        event.set_property(&format!("ce_{field}"), value.clone());
        event.unwrap_numbered();
        event.set_property(&format!("cloudEvents_{field}"), value.clone());
        let failed = Envelope::Failed(EnvelopeFailure::TwoPrefixes);
        assert_eq!(event.envelope(), failed, "the second and third: {field}");
    }
}

/// Such a field is there, also if no other one of ours is.
#[test]
fn a_field_of_ours_under_two_prefixes_is_not_absent() {
    for field in OWN {
        let mut event = another_cloud_event();
        event.set_text(field, "a");
        event.set_property(&format!("ce_{field}"), text("a"));
        let failed = Envelope::Failed(EnvelopeFailure::TwoPrefixes);
        assert_eq!(event.envelope(), failed, "{field}");
    }
}

/// What stands under the second prefix counts whatever it is, as long as it is there.
#[test]
fn a_second_prefix_counts_also_if_its_value_is_no_text() {
    for second in [Kept::NotText, Kept::Bytes(vec![0xff])] {
        let mut event = Event::numbered();
        event.set_property("ce_source", second);
        let failed = Envelope::Failed(EnvelopeFailure::TwoPrefixes);
        assert_eq!(event.envelope(), failed, "{event:?}");
    }
}

/// The first reason counts, also for a field that may be absent.
#[test]
fn a_field_under_two_prefixes_comes_before_the_other_reasons() {
    for field in ["partitionkey", "spruitended", "spruitclosing"] {
        for other in [Kept::Null, Kept::NotText] {
            let mut event = Event::numbered();
            event.set_text(field, "a");
            event.set_property(&format!("ce_{field}"), text("a"));
            event.set("source", other);
            let failed = Envelope::Failed(EnvelopeFailure::TwoPrefixes);
            assert_eq!(event.envelope(), failed, "{field}");
        }
    }
}

#[test]
fn each_field_that_is_there_has_to_be_a_text() {
    let fields = [
        "specversion",
        "type",
        "source",
        "id",
        "sequence",
        "partitionkey",
    ];
    for field in fields.iter().chain(&OWN) {
        for value in [Kept::NotText, Kept::Bytes(vec![0xff])] {
            let mut event = Event::numbered();
            event.set(field, value);
            let failed = Envelope::Failed(EnvelopeFailure::NotText);
            assert_eq!(event.envelope(), failed, "{field}");
        }
    }
}

#[test]
fn another_cloud_event_needs_its_four_fields() {
    for field in REQUIRED {
        for value in [Kept::Null, Kept::NotText, text("")] {
            let mut event = another_cloud_event();
            event.set(field, value);
            assert_eq!(event.envelope(), Envelope::Ordinary, "{field}");
        }
    }
}

#[test]
fn another_cloud_event_has_none_of_six_fields_twice() {
    for field in [
        "specversion",
        "type",
        "source",
        "id",
        "sequence",
        "partitionkey",
    ] {
        let mut event = another_cloud_event();
        event.set_text("sequence", "a");
        event.set("partitionkey", Kept::NotText);
        assert!(matches!(event.envelope(), Envelope::OtherCloudEvent(_)));
        event.set_property(&format!("ce_{field}"), text("1.0"));
        assert_eq!(event.envelope(), Envelope::Ordinary, "{field}");
    }
}

/// A form is looked at only behind the check value, so each of these events has the right one.
#[test]
fn each_form_counts_by_itself() {
    let failed = Envelope::Failed(EnvelopeFailure::WrongForm);
    for (field, value) in [
        ("specversion", "1.00"),
        ("type", ""),
        ("source", ""),
        ("id", ""),
        ("partitionkey", ""),
        ("sequence", "7"),
        ("spruitrun", "0f8c"),
        ("spruitconfirmed", "6"),
        ("spruitconfirmed", "00000000000000000007"),
        ("spruitconfirmed", "00000000000000000008"),
        ("spruitclosing", "True"),
        ("spruitclosing", ""),
        // Good in the first event of a run, and this is the seventh.
        ("spruitended", "all;b7e4419d02c85f6aa3317c0e9bd64f28,7,7"),
    ] {
        let mut event = Event::numbered();
        event.set_text(field, value);
        event.seal();
        assert_eq!(event.envelope(), failed, "{field}: {value:?}");
    }
}

#[test]
fn a_run_has_no_number_zero() {
    let mut event = Event::first();
    event.set_text("sequence", "00000000000000000000");
    event.seal();
    assert_eq!(
        event.envelope(),
        Envelope::Failed(EnvelopeFailure::WrongForm)
    );
}

#[test]
fn what_the_first_event_says_of_earlier_runs_is_checked() {
    for (ended, good) in [
        ("all;b7e4419d02c85f6aa3317c0e9bd64f28,7,7", true),
        ("all;b7e4419d02c85f6aa3317c0e9bd64f28,7,8", false),
        ("all;0f8c1b6e5d2a47939e10c4b7a6f3d852,7,7", false),
    ] {
        let mut event = Event::first();
        event.set_text("spruitended", ended);
        event.seal();
        let is_numbered = matches!(event.envelope(), Envelope::Numbered(_));
        assert_eq!(is_numbered, good, "{ended}");
    }
}

/// An event whose checksum begins with 0, and its eight digits. With one 0 more or less, they still have the same value.
fn with_a_zero_in_front() -> (Event, String) {
    (0..1000)
        .find_map(|number| {
            let mut event = Event::numbered();
            event.set_text("id", &format!("reading-{number}"));
            event.seal();
            let Property::Text(check) = event.property("cloudEvents:spruitcheck") else {
                panic!("{event:?}");
            };
            let digits = check.strip_prefix("1-").unwrap().to_owned();
            digits.starts_with('0').then_some((event, digits))
        })
        .unwrap()
}

#[test]
fn a_check_value_with_a_zero_too_few_is_wrong() {
    let (mut event, digits) = with_a_zero_in_front();
    event.unwrap_numbered();
    event.set_text("spruitcheck", &format!("1-{}", &digits[1..]));
    let failed = Envelope::Failed(EnvelopeFailure::WrongCheckValue);
    assert_eq!(event.envelope(), failed);
}

#[test]
fn a_check_value_with_a_zero_too_many_is_wrong() {
    let (mut event, digits) = with_a_zero_in_front();
    event.unwrap_numbered();
    event.set_text("spruitcheck", &format!("1-0{digits}"));
    let failed = Envelope::Failed(EnvelopeFailure::WrongCheckValue);
    assert_eq!(event.envelope(), failed);
}

#[test]
fn a_check_value_begins_with_its_version_and_has_eight_small_digits() {
    let sealed = Event::numbered();
    let Property::Text(good) = sealed.property("cloudEvents:spruitcheck") else {
        panic!("{sealed:?}");
    };
    let digits = &good[2..];
    for (check, failure) in [
        (String::new(), EnvelopeFailure::UnknownVersion),
        (digits.to_owned(), EnvelopeFailure::UnknownVersion),
        (format!("2-{digits}"), EnvelopeFailure::UnknownVersion),
        (format!(" {good}"), EnvelopeFailure::UnknownVersion),
        ("1-".to_owned(), EnvelopeFailure::WrongCheckValue),
        (format!("{good} "), EnvelopeFailure::WrongCheckValue),
        (good.to_uppercase(), EnvelopeFailure::WrongCheckValue),
    ] {
        let mut event = Event::numbered();
        event.set_text("spruitcheck", &check);
        assert_eq!(event.envelope(), Envelope::Failed(failure), "{check}");
    }
}
