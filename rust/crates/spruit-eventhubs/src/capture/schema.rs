//! Which of the two expected schemas a file has (CAP-10 to CAP-14).
//!
//! It looks only at what decides how a file's bytes are read and what they mean. It does not check that the text is a
//! valid Avro schema (decision 0042): any other JSON is a schema that Spruit does not expect.

use super::error::DecodeError;
use super::json::{Json, JsonError};
use super::records::{CaptureSchema, ValueKind};

const NAMESPACE: &str = "Microsoft.ServiceBus.Messaging";
const RECORD: &str = "EventData";

/// The attributes of a schema that are looked at.
const TYPE: &str = "type";
const NAME: &str = "name";
const LOGICAL_TYPE: &str = "logicalType";

/// The logical types of Avro 1.12 for the types that the two schemas have (CAP-13). The list is the specification's, and
/// grows only with it: any other logical type is ignored.
const LOGICAL_TYPES: [(ValueKind, &[&str]); 3] = [
    (
        ValueKind::Long,
        &[
            "time-micros",
            "timestamp-millis",
            "timestamp-micros",
            "timestamp-nanos",
            "local-timestamp-millis",
            "local-timestamp-micros",
            "local-timestamp-nanos",
        ],
    ),
    (ValueKind::String, &["uuid"]),
    (ValueKind::Bytes, &["decimal", "big-decimal"]),
];

/// The type that a field has to have.
enum Expected {
    One(ValueKind),
    Union(&'static [ValueKind]),
    /// A map whose values are a union of these.
    Map(&'static [ValueKind]),
}

/// Finds which expected schema `text` is. It starts at byte `offset` of the file, and that is where an error points.
/// No error quotes the text.
pub(crate) fn identify(text: &str, offset: usize) -> Result<CaptureSchema, DecodeError> {
    let schema = Json::parse(text).map_err(|error| match error {
        JsonError::NotReadable => DecodeError::InvalidSchema { offset },
        JsonError::Allocation(bytes) => DecodeError::AllocationFailed { offset, bytes },
    })?;
    [CaptureSchema::Documented, CaptureSchema::Observed]
        .into_iter()
        .find(|expected| is_schema(&schema, *expected))
        .ok_or(DecodeError::UnexpectedSchema { offset })
}

fn fields_of(schema: CaptureSchema) -> [(&'static str, Expected); 6] {
    [
        ("SequenceNumber", Expected::One(ValueKind::Long)),
        ("Offset", Expected::One(ValueKind::String)),
        ("EnqueuedTimeUtc", Expected::One(ValueKind::String)),
        (
            "SystemProperties",
            Expected::Map(CaptureSchema::SYSTEM_PROPERTIES_UNION),
        ),
        ("Properties", Expected::Map(schema.properties_union())),
        (
            "Body",
            Expected::Union(&[ValueKind::Null, ValueKind::Bytes]),
        ),
    ]
}

fn is_schema(schema: &Json<'_>, expected: CaptureSchema) -> bool {
    let Some(Json::Array(fields)) = schema.member("fields") else {
        return false;
    };
    let expected = fields_of(expected);
    text_of(schema, TYPE) == Some("record")
        && has_full_name(schema)
        && fields.len() == expected.len()
        && fields.iter().zip(&expected).all(|(field, (name, kind))| {
            text_of(field, NAME) == Some(name)
                && field.member(TYPE).is_some_and(|given| is_type(given, kind))
        })
}

/// A name with a dot in it is a full name, and the namespace beside it does not count.
fn has_full_name(schema: &Json<'_>) -> bool {
    match text_of(schema, NAME) {
        Some(name) if name.contains('.') => {
            name.strip_prefix(NAMESPACE)
                .and_then(|rest| rest.strip_prefix('.'))
                == Some(RECORD)
        }
        Some(name) => name == RECORD && text_of(schema, "namespace") == Some(NAMESPACE),
        None => false,
    }
}

fn is_type(given: &Json<'_>, expected: &Expected) -> bool {
    match expected {
        Expected::One(kind) => is_kind(given, *kind),
        Expected::Union(kinds) => is_union(given, kinds),
        Expected::Map(kinds) => {
            text_of(given, TYPE) == Some("map")
                && given
                    .member("values")
                    .is_some_and(|values| is_union(values, kinds))
        }
    }
}

fn is_union(given: &Json<'_>, expected: &[ValueKind]) -> bool {
    let Json::Array(members) = given else {
        return false;
    };
    members.len() == expected.len()
        && members
            .iter()
            .zip(expected)
            .all(|(member, kind)| is_kind(member, *kind))
}

/// Whether `given` is this type, as its name or as an object that has the name, and with no logical type that changes
/// what a value means.
fn is_kind(given: &Json<'_>, expected: ValueKind) -> bool {
    let name = given.as_text().or_else(|| text_of(given, TYPE));
    name == Some(expected.avro_name())
        && !text_of(given, LOGICAL_TYPE).is_some_and(|logical| changes_meaning(expected, logical))
}

fn changes_meaning(kind: ValueKind, logical: &str) -> bool {
    LOGICAL_TYPES
        .iter()
        .any(|(on, names)| *on == kind && names.contains(&logical))
}

/// The value of a member, if it is a text.
fn text_of<'j>(object: &'j Json<'_>, member: &str) -> Option<&'j str> {
    object.member(member)?.as_text()
}
