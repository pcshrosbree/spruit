//! What holds for every event, tried on random ones.

use std::collections::BTreeMap;

use proptest::prelude::*;

use super::{AttributeStorage, EnvelopeDetails, Place, Sent, WrittenEnvelope, look};
use crate::earlier_runs::{self, Before, EarlierRun};
use crate::{Property, RunName};

/// An event with the memory that a program would own.
#[derive(Debug, Clone)]
struct Given {
    event_type: String,
    source: String,
    id: Option<String>,
    partition_key: Option<String>,
    content_type: Option<String>,
    attributes: Vec<(String, String)>,
}

impl Given {
    fn attributes(&self) -> Vec<(&str, &str)> {
        let attributes = self.attributes.iter();
        attributes
            .map(|(name, text)| (name.as_str(), text.as_str()))
            .collect()
    }

    fn details<'e>(&'e self, attributes: &'e [(&'e str, &'e str)]) -> EnvelopeDetails<'e> {
        EnvelopeDetails {
            event_type: &self.event_type,
            source: &self.source,
            id: self.id.as_deref(),
            partition_key: self.partition_key.as_deref(),
            content_type: self.content_type.as_deref(),
            attributes,
        }
    }

    /// Whether the reader gives back what the program gave.
    fn check(&self, sent: &Sent<'_>, place: Place<'_>) -> Result<(), TestCaseError> {
        let numbered = sent.read_numbered();
        prop_assert_eq!(numbered.fields().event_type(), &self.event_type);
        prop_assert_eq!(numbered.fields().source(), &self.source);
        let made_id = format!("{}-{:020}", place.run, place.number);
        prop_assert_eq!(numbered.fields().id(), self.id.as_ref().unwrap_or(&made_id));
        prop_assert_eq!(numbered.partition_key(), self.partition_key.as_deref());
        prop_assert_eq!(numbered.run(), place.run);
        prop_assert_eq!(numbered.number(), place.number);
        // The reader looks at this field and doesn't give it to the program.
        let confirmed = sent
            .properties
            .iter()
            .find(|(key, _)| *key == "cloudEvents:spruitconfirmed");
        let expected = format!("{:020}", place.confirmed);
        let is_there = matches!(confirmed, Some((_, Property::Text(text))) if *text == expected);
        prop_assert!(is_there, "confirmed: {}", expected);
        for (name, text) in &self.attributes {
            let name = format!("cloudEvents:{name}");
            let found = sent.properties.iter().find(|(key, _)| *key == name);
            let is_there = matches!(found, Some((_, Property::Text(found))) if found == text);
            prop_assert!(is_there, "{}", name);
        }
        Ok(())
    }
}

/// Characters of the basic plane that a text can have.
fn good_character() -> impl Strategy<Value = char> {
    prop_oneof![
        prop::char::range(' ', '~'),
        prop::char::range('\u{a0}', '\u{d7ff}'),
        prop::char::range('\u{e000}', '\u{fdcf}'),
        prop::char::range('\u{fdf0}', '\u{fffd}'),
    ]
}

fn good_text(length: std::ops::Range<usize>) -> impl Strategy<Value = String> {
    prop::collection::vec(good_character(), length).prop_map(String::from_iter)
}

fn good_attributes() -> impl Strategy<Value = Vec<(String, String)>> {
    let is_good = |name: &String| {
        !name.starts_with("spruit") && !["id", "type", "data", "source"].contains(&name.as_str())
    };
    let others = prop::collection::btree_map(
        "[a-z0-9]{1,8}".prop_filter("a name of its own", is_good),
        good_text(0..20),
        0..5,
    );
    let time = "20[0-9]{2}-0[1-9]-[12][0-8]T[01][0-9]:[0-5][0-9]:[0-5][0-9](\\.[0-9]{1,9})?(Z|[+-][01][0-9]:[0-5][0-9])";
    let known = (
        prop::option::of(good_text(1..20)),
        prop::option::of(time),
        prop::option::of(
            "[a-z][a-z0-9+.-]{0,5}:(//[a-z.]{0,9}(:[0-9]{0,4})?)?(/[a-z0-9]{0,5})?(\\?[a-z/?=&]{0,9})?",
        ),
    );
    (others, known).prop_map(|(mut all, (subject, time, schema))| {
        for (name, value) in [("subject", subject), ("time", time), ("dataschema", schema)] {
            all.remove(name);
            all.extend(value.map(|value| (name.to_owned(), value)));
        }
        Vec::from_iter(BTreeMap::into_iter(all))
    })
}

fn good_event() -> impl Strategy<Value = Given> {
    (
        good_text(1..30),
        "(([a-z][a-z0-9]{0,5}:)?//[a-z0-9.]{0,9}(:[0-9]{0,4})?)?(/[a-z]([a-z0-9:@!$&'()*+,;=._~-]|%[0-9a-fA-F]{2}){0,9}){1,3}(\\?[a-z/?=]{0,9})?(#[a-z/?=]{0,9})?",
        prop::option::of(good_text(1..30)),
        prop::option::of(good_text(1..30)),
        prop::option::of("[a-z]{1,9}/[a-z0-9.+-]{1,9}( {0,2}; {0,2}[a-z]{1,5}=([a-z0-9]{1,5}|\"([ a-z;=/]|\\\\\"){0,5}\")){0,2}"),
        good_attributes(),
    )
        .prop_map(
            |(event_type, source, id, partition_key, content_type, attributes)| Given {
                event_type,
                source,
                id,
                partition_key,
                content_type,
                attributes,
            },
        )
}

fn numbers() -> impl Strategy<Value = (i64, i64)> {
    prop_oneof![
        Just((1, 0)),
        (1..=i64::MAX).prop_flat_map(|number| (Just(number), 0..number)),
    ]
}

/// A text that is good somewhere, or nearly so, or anything.
fn any_text() -> impl Strategy<Value = String> {
    prop_oneof![
        prop::sample::select(vec![
            "",
            "a",
            "a:b",
            "http://[::1]:80/a?b",
            "text/plain; a=\"b\\\"\"",
            "application/cloudevents",
            "2026-04-10T10:00:00.5+01:00",
            "9999-12-31T23:59:59.9999999",
            "x cannot be converted to an Avro type",
        ])
        .prop_map(str::to_owned),
        "[a-z0-9:/?#@%\\[\\]. ;=\"\\\\TZ+-]{0,30}",
        any::<String>(),
    ]
}

fn any_name() -> impl Strategy<Value = String> {
    prop_oneof![
        prop::sample::select(vec![
            "time",
            "subject",
            "dataschema",
            "data",
            "id",
            "spruitrun"
        ])
        .prop_map(str::to_owned),
        "[a-z0-9]{0,3}",
        "(ce_|cloudEvents:|cloudEvents_|content-type)[a-z]{0,2}",
        any::<String>(),
    ]
}

fn any_event() -> impl Strategy<Value = Given> {
    (
        any_text(),
        any_text(),
        prop::option::of(any_text()),
        prop::option::of(any_text()),
        prop::option::of(any_text()),
        prop::collection::vec((any_name(), any_text()), 0..4),
    )
        .prop_map(
            |(event_type, source, id, partition_key, content_type, attributes)| Given {
                event_type,
                source,
                id,
                partition_key,
                content_type,
                attributes,
            },
        )
}

proptest! {
    /// The look lets every good event through, and the reader gets each value as the program gave it. Random events bring texts, forms and
    /// numbers together that no single case has. Texts of up to 29 characters, up to 8 attributes, up to 9 earlier runs.
    #[test]
    fn a_good_event_arrives_as_it_was_given(
        given in good_event(),
        run in any::<u128>(),
        (number, confirmed) in numbers(),
        ended in prop::collection::vec((any::<u128>(), 0..=i64::MAX), 0..=9),
    ) {
        let name_of = |name: u128| RunName::from_text(&format!("{name:032x}")).unwrap();
        // Two equal names among a few random ones of 128 bits don't come.
        let earlier: Vec<_> = ended
            .iter()
            .map(|(name, last)| EarlierRun {
                run: name_of(*name),
                confirmed: last / 2,
                last: (*last).max(1),
            })
            .collect();
        let ended = earlier_runs::text(&earlier, Before::Nothing);
        let place = Place { run: name_of(run), number, confirmed, ended: ended.as_deref() };
        let attributes = given.attributes();
        let details = given.details(&attributes);
        let storage = &mut AttributeStorage::default();
        prop_assert_eq!(look(&details, [], storage), Ok(()), "{:?}", given);
        let written = WrittenEnvelope::new(details, place, storage);
        given.check(&Sent::new(details.content_type, &written), place)?;
    }

    /// Nothing panics, whatever the texts are, and what the look lets through, the reader reads. Random texts are near the forms, or
    /// anything. Up to 3 attributes and 3 properties, with any names.
    #[test]
    fn what_the_look_lets_through_is_read(
        given in any_event(),
        own in prop::collection::btree_map(any_name(), any_text(), 0..4),
        (number, confirmed) in numbers(),
    ) {
        let attributes = given.attributes();
        let details = given.details(&attributes);
        let place = super::place(number, confirmed);
        let storage = &mut AttributeStorage::default();
        prop_assert!(WrittenEnvelope::new(details, place, storage).iter().count() >= 8);
        let own = own.iter().map(|(name, text)| (name.as_str(), Property::Text(text)));
        if look(&details, own.clone(), storage).is_ok() {
            let written = WrittenEnvelope::new(details, place, storage);
            let mut sent = Sent::new(details.content_type, &written);
            sent.properties.extend(own);
            given.check(&sent, place)?;
        }
    }

    /// The same for a source, an attribute with a form and a content type alone, so that more of them get through.
    #[test]
    fn a_single_strange_text_is_refused_or_read(
        text in any_text(),
        name in prop::sample::select(vec!["time", "subject", "dataschema"]),
    ) {
        let base = Given {
            event_type: "a".to_owned(),
            source: "a".to_owned(),
            id: None,
            partition_key: None,
            content_type: None,
            attributes: Vec::new(),
        };
        let place = super::place(7, 6);
        for given in [
            Given { source: text.clone(), ..base.clone() },
            Given { content_type: Some(text.clone()), ..base.clone() },
            Given { attributes: vec![(name.to_owned(), text)], ..base },
        ] {
            let attributes = given.attributes();
            let details = given.details(&attributes);
            let storage = &mut AttributeStorage::default();
            if look(&details, [], storage).is_ok() {
                let written = WrittenEnvelope::new(details, place, storage);
                given.check(&Sent::new(details.content_type, &written), place)?;
            }
        }
    }

    /// An event has the same result with a used storage as with a new one, whatever the earlier event was and whether it was refused. Random
    /// pairs of events have names in many orders and lengths. Up to 3 attributes each, with any names.
    #[test]
    fn an_earlier_event_changes_nothing(before in any_event(), given in any_event()) {
        let place = super::place(7, 6);
        let used = &mut AttributeStorage::default();
        let earlier = before.attributes();
        let earlier = before.details(&earlier);
        let earlier_result = look(&earlier, [], used);
        prop_assert_eq!(earlier_result, look(&earlier, [], &mut AttributeStorage::default()));
        WrittenEnvelope::new(earlier, place, used);
        let attributes = given.attributes();
        let details = given.details(&attributes);
        let new = &mut AttributeStorage::default();
        prop_assert_eq!(look(&details, [], used), look(&details, [], new));
        let with_used = WrittenEnvelope::new(details, place, used);
        let with_new = WrittenEnvelope::new(details, place, new);
        prop_assert!(with_used.iter().eq(with_new.iter()));
    }
}
