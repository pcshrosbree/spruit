//! The whole check, with the list of delivered events.

use std::collections::BTreeMap;

use super::{Check, Finding, HOLES, Numbered, RUNS, name, plain};
use crate::check::repeats::content::{Content, Dropped};
use crate::check::repeats::delivered_events::DeliveredEvents;
use crate::check::repeats::fields::Fields;
use crate::check::repeats::keyed_hash::KeyedHash;
use crate::check::repeats::value::Value;
use crate::check::repeats::{Checked, EventCheck};

mod cost_tests;
mod form_tests;
mod key_tests;
mod list_tests;
mod places_tests;
mod properties_tests;
mod shared_lists_tests;

/// The length of the list on the page. It stands here as a number, so that a changed one in the check is noticed.
const EVENTS: u16 = 16_384;

/// The key of the shared cases: the bytes from 0 to 31.
fn shared_key(bytes: &mut [u8]) -> Result<(), getrandom::Error> {
    for (byte, value) in bytes.iter_mut().zip(0..) {
        *byte = value;
    }
    Ok(())
}

/// Every bit differs from the key of the shared cases.
fn another_key(bytes: &mut [u8]) -> Result<(), getrandom::Error> {
    for (byte, value) in bytes.iter_mut().zip(0..) {
        *byte = !value;
    }
    Ok(())
}

fn list(limit: u16) -> DeliveredEvents {
    DeliveredEvents::new(KeyedHash::draw(shared_key).unwrap(), limit)
}

fn check_with_room_for(events: u16) -> EventCheck {
    EventCheck::with(Check::with_limits(HOLES, RUNS), events, shared_key).unwrap()
}

/// A value, with the memory that an event would own. Two are equal if their kinds and their bytes are.
#[derive(Debug, Clone, PartialEq, Eq)]
enum OwnedValue {
    Null,
    String(String),
    Long(i64),
    Double(u64),
    Bytes(Vec<u8>),
}

impl OwnedValue {
    fn value(&self) -> Value<'_> {
        match self {
            Self::Null => Value::Null,
            Self::String(text) => Value::String(text),
            Self::Long(number) => Value::Long(*number),
            Self::Double(bits) => Value::Double(f64::from_bits(*bits)),
            Self::Bytes(bytes) => Value::Bytes(bytes),
        }
    }
}

/// How many fields are texts, in the order of [`OwnedFields::fields`].
const TEXTS: usize = 9;

#[derive(Debug, Clone, Default, PartialEq, Eq)]
struct OwnedFields {
    texts: [Option<String>; TEXTS],
    user_id: Option<Vec<u8>>,
    /// The expiry time and the creation time.
    times: [Option<i64>; 2],
    group_sequence: Option<u32>,
}

impl OwnedFields {
    fn fields(&self) -> Fields<'_> {
        let [
            message_id,
            to,
            subject,
            reply_to,
            correlation_id,
            content_type,
            content_encoding,
            group_id,
            reply_to_group_id,
        ] = self.texts.each_ref().map(Option::as_deref);
        let [absolute_expiry_time, creation_time] = self.times;
        Fields {
            message_id,
            user_id: self.user_id.as_deref(),
            to,
            subject,
            reply_to,
            correlation_id,
            content_type,
            content_encoding,
            absolute_expiry_time,
            creation_time,
            group_id,
            group_sequence: self.group_sequence,
            reply_to_group_id,
        }
    }
}

/// All that is in an event but its run and number. Two are equal if each part is, whatever the order of the names: this is what the check
/// is measured by, and it knows of no hash.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
struct Parts {
    partition_key: Option<String>,
    fields: OwnedFields,
    properties: BTreeMap<String, OwnedValue>,
    annotations: BTreeMap<String, OwnedValue>,
    body: Option<Vec<u8>>,
}

impl Parts {
    /// A small number as the body stands for all that is in an event.
    fn numbered(content: u32) -> Self {
        Self {
            body: Some(content.to_be_bytes().to_vec()),
            ..Self::default()
        }
    }

    /// Lets `take` see the content. Its names come in their order, or turned round.
    fn with<T>(
        &self,
        is_turned: bool,
        dropped: Dropped,
        take: impl FnOnce(&Content<'_>) -> T,
    ) -> T {
        let properties = entries(&self.properties, is_turned);
        let annotations = entries(&self.annotations, is_turned);
        take(&Content {
            partition_key: self.partition_key.as_deref(),
            fields: self.fields.fields(),
            properties: &properties,
            annotations: &annotations,
            body: self.body.as_deref(),
            dropped,
        })
    }
}

fn entries(entries: &BTreeMap<String, OwnedValue>, is_turned: bool) -> Vec<(&str, Value<'_>)> {
    let entries = entries.iter();
    let mut entries: Vec<_> = entries
        .map(|(name, value)| (name.as_str(), value.value()))
        .collect();
    if is_turned {
        entries.reverse();
    }
    entries
}

fn give(
    check: &mut EventCheck,
    event: &Numbered,
    parts: &Parts,
    dropped: Dropped,
) -> (Checked, Vec<Finding>) {
    let mut findings = Vec::new();
    let real = event.event();
    let checked = parts.with(false, dropped, |content| {
        check.take(&real.envelope(), content, &mut findings)
    });
    (checked, findings)
}

fn used_twice(run: i64, number: i64) -> Finding {
    Finding::NumberUsedTwice {
        run: name(run),
        number,
    }
}
