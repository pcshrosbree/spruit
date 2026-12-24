//! An event that owns its values, to write into a file and to compare with what was read.

use proptest::prelude::*;

use super::{END, count, long, sized};
use crate::capture::PropertyValue;
use crate::capture::batch::{Batch, Event};

/// How a property map is cut into blocks.
#[derive(Debug, Clone, Copy)]
pub(super) enum MapForm {
    /// One block, without its size.
    Plain,
    /// One block, with its size.
    WithSize,
    /// A block for each entry, every other one with its size.
    Split,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) enum Value {
    Long(i64),
    /// By its bits, so that each NaN is equal to itself only, and the two zeros differ.
    Double(u64),
    String(String),
    Bytes(Vec<u8>),
    Null,
}

pub(super) type Entries = Vec<(String, Value)>;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct Stored {
    pub(super) sequence_number: i64,
    pub(super) offset: String,
    pub(super) enqueued_time_utc: String,
    pub(super) system_properties: Entries,
    pub(super) properties: Entries,
    pub(super) body: Option<Vec<u8>>,
}

/// An event with something in every field. Its properties have every type that the documented schema allows.
pub(super) fn sample(sequence_number: i64) -> Stored {
    Stored {
        sequence_number,
        offset: "100".into(),
        enqueued_time_utc: "12/17/2026 10:21:14 PM".into(),
        system_properties: vec![("x-opt-enqueued-time".into(), Value::Long(1_797_546_074_123))],
        properties: vec![
            ("text".into(), Value::String("é".into())),
            ("bytes".into(), Value::Bytes(vec![0, 0xff])),
            ("double".into(), Value::Double((-0.0_f64).to_bits())),
        ],
        body: Some(b"hello".to_vec()),
    }
}

/// The six smallest fields: a zero, two empty texts, two maps that end at once, and a null body.
pub(super) const SMALLEST: [u8; 6] = [0; 6];

impl Stored {
    pub(super) fn record(&self, form: MapForm) -> Vec<u8> {
        let body = self.body.as_ref();
        [
            long(self.sequence_number),
            sized(self.offset.as_bytes()),
            sized(self.enqueued_time_utc.as_bytes()),
            map(&self.system_properties, form),
            map(&self.properties, form),
            body.map_or_else(|| long(0), |body| [long(1), sized(body)].concat()),
        ]
        .concat()
    }
}

fn map(entries: &Entries, form: MapForm) -> Vec<u8> {
    let entries: Vec<Vec<u8>> = entries.iter().map(property).collect();
    let mut bytes = match form {
        _ if entries.is_empty() => Vec::new(),
        MapForm::Plain => [long(count(entries.len())), entries.concat()].concat(),
        MapForm::WithSize => with_size(&entries),
        MapForm::Split => entries
            .iter()
            .map(std::slice::from_ref)
            .enumerate()
            .flat_map(|(index, entry)| match index % 2 {
                0 => with_size(entry),
                _ => [long(1), entry.concat()].concat(),
            })
            .collect(),
    };
    bytes.push(END);
    bytes
}

fn with_size(entries: &[Vec<u8>]) -> Vec<u8> {
    [long(-count(entries.len())), sized(&entries.concat())].concat()
}

fn property((key, value): &(String, Value)) -> Vec<u8> {
    let (index, value) = match value {
        Value::Long(value) => (0, long(*value)),
        Value::Double(bits) => (1, bits.to_le_bytes().to_vec()),
        Value::String(value) => (2, sized(value.as_bytes())),
        Value::Bytes(value) => (3, sized(value)),
        Value::Null => (4, Vec::new()),
    };
    [sized(key.as_bytes()), long(index), value].concat()
}

pub(super) fn events(batch: &Batch) -> Vec<Stored> {
    batch.events().map(owned).collect()
}

fn owned(event: Event<'_>) -> Stored {
    Stored {
        sequence_number: event.sequence_number(),
        offset: event.offset().into(),
        enqueued_time_utc: event.enqueued_time_utc().into(),
        system_properties: event.system_properties().map(owned_entry).collect(),
        properties: event.properties().map(owned_entry).collect(),
        body: event.body().map(<[u8]>::to_vec),
    }
}

fn owned_entry((key, value): (&str, PropertyValue<'_>)) -> (String, Value) {
    let value = match value {
        PropertyValue::Long(value) => Value::Long(value),
        PropertyValue::Double(value) => Value::Double(value.to_bits()),
        PropertyValue::String(value) => Value::String(value.into()),
        PropertyValue::Bytes(value) => Value::Bytes(value.to_vec()),
        PropertyValue::Null => Value::Null,
    };
    (key.into(), value)
}

/// Any value that both unions have.
fn any_value() -> impl Strategy<Value = Value> {
    prop_oneof![
        any::<i64>().prop_map(Value::Long),
        any::<u64>().prop_map(Value::Double),
        ".{0,8}".prop_map(Value::String),
        prop::collection::vec(any::<u8>(), 0..8).prop_map(Value::Bytes),
    ]
}

/// Any event of the observed schema. Keys are short, so that some come twice.
pub(super) fn any_event() -> impl Strategy<Value = Stored> {
    let system = prop::collection::vec((".{0,2}", any_value()), 0..4);
    let value = prop_oneof![4 => any_value(), 1 => Just(Value::Null)];
    let own = prop::collection::vec((".{0,2}", value), 0..4);
    let body = prop::option::of(prop::collection::vec(any::<u8>(), 0..64));
    (any::<i64>(), ".{0,6}", ".{0,6}", system, own, body).prop_map(
        |(sequence_number, offset, enqueued_time_utc, system_properties, properties, body)| {
            Stored {
                sequence_number,
                offset,
                enqueued_time_utc,
                system_properties,
                properties,
                body,
            }
        },
    )
}

pub(super) fn any_map_form() -> impl Strategy<Value = MapForm> {
    prop_oneof![
        Just(MapForm::Plain),
        Just(MapForm::WithSize),
        Just(MapForm::Split)
    ]
}
