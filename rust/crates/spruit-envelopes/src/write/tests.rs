//! The properties that a writer makes, and what this crate's own reader makes of them.

use crate::attribute_storage::AttributeStorage;
use crate::details::EnvelopeDetails;
use crate::look::look;
use crate::write::{Place, WrittenEnvelope};
use crate::{Envelope, NumberedEvent, Property, RunName, read};

mod cases_tests;
mod properties_tests;
mod storage_tests;
mod values_tests;

const RUN: &str = "0f8c1b6e5d2a47939e10c4b7a6f3d852";

fn place(number: i64, confirmed: i64) -> Place<'static> {
    Place {
        run: RunName::from_text(RUN).unwrap(),
        number,
        confirmed,
        ended: None,
    }
}

/// The event as it goes out: the properties that the writer made, and the program's own.
#[derive(Default)]
struct Sent<'e> {
    content_type: Option<&'e str>,
    properties: Vec<(&'e str, Property<'e>)>,
}

impl<'e> Sent<'e> {
    fn new(content_type: Option<&'e str>, written: &'e WrittenEnvelope<'_>) -> Self {
        let properties = written.iter();
        Self {
            content_type,
            properties: properties
                .map(|(name, text)| (name, Property::Text(text)))
                .collect(),
        }
    }

    fn read(&self) -> Envelope<'e> {
        read(self.content_type, |name| {
            let mut found = self.properties.iter().filter(|(key, _)| *key == name);
            let value = found.next().map_or(Property::Absent, |(_, value)| *value);
            assert!(found.next().is_none(), "{name} comes twice");
            value
        })
    }

    fn read_numbered(&self) -> NumberedEvent<'e> {
        let envelope = self.read();
        let Envelope::Numbered(numbered) = envelope else {
            panic!("{envelope:?}");
        };
        numbered
    }
}
