//! Which schema a file has. The shared cases hold most of the rules; what is here goes through each part of the schema.

use serde_json::{Value, json};

use super::{CODEC_KEY, SCHEMA_KEY, entry, header};
use crate::capture::error::DecodeError;
use crate::capture::header::Header;
use crate::capture::limits::Limits;
use crate::capture::records::CaptureSchema;
use crate::capture::schema;
use crate::capture::window::Window;

/// Where the text starts, for the errors.
const OFFSET: usize = 42;
const UNEXPECTED: Result<CaptureSchema, DecodeError> =
    Err(DecodeError::UnexpectedSchema { offset: OFFSET });

fn observed() -> Value {
    let four = ["long", "double", "string", "bytes"];
    let five = ["long", "double", "string", "bytes", "null"];
    json!({
        "type": "record",
        "name": "EventData",
        "namespace": "Microsoft.ServiceBus.Messaging",
        "fields": [
            { "name": "SequenceNumber", "type": "long" },
            { "name": "Offset", "type": "string" },
            { "name": "EnqueuedTimeUtc", "type": "string" },
            { "name": "SystemProperties", "type": { "type": "map", "values": four } },
            { "name": "Properties", "type": { "type": "map", "values": five } },
            { "name": "Body", "type": ["null", "bytes"] },
        ],
    })
}

fn identified(schema: &Value) -> Result<CaptureSchema, DecodeError> {
    schema::identify(&schema.to_string(), OFFSET)
}

/// The observed schema with the value at `pointer` replaced.
fn with(pointer: &str, value: Value) -> Value {
    let mut schema = observed();
    *schema.pointer_mut(pointer).unwrap() = value;
    schema
}

/// The pointers to all values in `value`, itself included.
fn pointers(value: &Value, here: &str, all: &mut Vec<String>) {
    all.push(here.to_owned());
    match value {
        Value::Array(items) => {
            for (at, item) in items.iter().enumerate() {
                pointers(item, &format!("{here}/{at}"), all);
            }
        }
        Value::Object(members) => {
            for (name, member) in members {
                pointers(member, &format!("{here}/{name}"), all);
            }
        }
        Value::Null | Value::Bool(_) | Value::Number(_) | Value::String(_) => {}
    }
}

#[test]
fn both_schemas_are_told_apart() {
    assert_eq!(identified(&observed()), Ok(CaptureSchema::Observed));
    let mut documented = observed();
    let union = documented.pointer_mut("/fields/4/type/values").unwrap();
    union.as_array_mut().unwrap().pop();
    assert_eq!(identified(&documented), Ok(CaptureSchema::Documented));
}

/// Every value in the schema counts: none can be another text, a number, or of another kind.
#[test]
fn no_value_can_be_replaced_by_another() {
    let mut all = Vec::new();
    pointers(&observed(), "", &mut all);
    assert_eq!(all.len(), 38);
    for pointer in all {
        for other in [json!("other"), json!(1), json!([]), json!({}), Value::Null] {
            assert_eq!(
                identified(&with(&pointer, other.clone())),
                UNEXPECTED,
                "{pointer}: {other}"
            );
        }
    }
}

#[test]
fn no_member_and_no_item_can_be_missing() {
    let mut all = Vec::new();
    pointers(&observed(), "", &mut all);
    let mut tried = 0;
    for pointer in all.iter().filter(|pointer| !pointer.is_empty()) {
        // Without the last member of its union, it is the documented schema.
        if pointer == "/fields/4/type/values/4" {
            continue;
        }
        let (parent, last) = pointer.rsplit_once('/').unwrap();
        let mut schema = observed();
        match schema.pointer_mut(parent).unwrap() {
            #[expect(
                clippy::disallowed_methods,
                reason = "`pointers` counted the items of the same schema, so the place is below the length"
            )]
            Value::Array(items) => drop(items.remove(last.parse().unwrap())),
            Value::Object(members) => assert!(members.remove(last).is_some()),
            other @ (Value::Null | Value::Bool(_) | Value::Number(_) | Value::String(_)) => {
                panic!("{other} holds nothing")
            }
        }
        assert_eq!(identified(&schema), UNEXPECTED, "{pointer}");
        tried += 1;
    }
    assert_eq!(tried, 36);
}

#[test]
fn a_text_that_is_not_json_is_an_error_where_it_starts() {
    let invalid = Err(DecodeError::InvalidSchema { offset: OFFSET });
    assert_eq!(schema::identify("", OFFSET), invalid);
    let observed = observed().to_string();
    let rest = observed.strip_prefix('{').unwrap();
    assert_eq!(schema::identify(rest, OFFSET), invalid);
}

/// The header is read first here, with the codec before the schema, so that the place is a real one.
#[test]
fn a_refused_schema_of_a_file_is_placed_where_its_text_starts() {
    for text in [r#"{"type":"another"}"#, r#"{"type":"#] {
        let file = header(&[
            entry(CODEC_KEY, b"deflate"),
            entry(SCHEMA_KEY, text.as_bytes()),
        ]);
        let start = (0..file.len()).find(|&place| file[place..].starts_with(text.as_bytes()));
        let offset = start.unwrap();
        let expected = if text.ends_with('}') {
            DecodeError::UnexpectedSchema { offset }
        } else {
            DecodeError::InvalidSchema { offset }
        };
        let header = Header::read(Window::whole(&file), &Limits::default()).unwrap();
        assert_eq!(
            schema::identify(header.schema_json, header.schema_offset),
            Err(expected)
        );
    }
}

#[test]
fn a_full_name_counts_without_its_namespace() {
    let full = "Microsoft.ServiceBus.Messaging.EventData";
    for namespace in [json!("another"), json!(5), json!("")] {
        let mut schema = with("/name", json!(full));
        schema["namespace"] = namespace;
        assert_eq!(identified(&schema), Ok(CaptureSchema::Observed));
    }
    // With a dot in it, this is a full name too, but another one.
    let mut split = with("/name", json!("Messaging.EventData"));
    split["namespace"] = json!("Microsoft.ServiceBus");
    assert_eq!(identified(&split), UNEXPECTED);
    for name in [
        "Microsoft.ServiceBus.MessagingEventData",
        "Microsoft.ServiceBus.Messaging.EventData.",
        ".EventData",
    ] {
        assert_eq!(
            identified(&with("/name", json!(name))),
            UNEXPECTED,
            "{name}"
        );
    }
}

/// The types in the schema that are a name, with the name.
const NAMED_TYPES: [(&str, &str); 14] = [
    ("/fields/0/type", "long"),
    ("/fields/1/type", "string"),
    ("/fields/2/type", "string"),
    ("/fields/3/type/values/0", "long"),
    ("/fields/3/type/values/1", "double"),
    ("/fields/3/type/values/2", "string"),
    ("/fields/3/type/values/3", "bytes"),
    ("/fields/4/type/values/0", "long"),
    ("/fields/4/type/values/1", "double"),
    ("/fields/4/type/values/2", "string"),
    ("/fields/4/type/values/3", "bytes"),
    ("/fields/4/type/values/4", "null"),
    ("/fields/5/type/0", "null"),
    ("/fields/5/type/1", "bytes"),
];

#[test]
fn a_type_can_be_an_object_with_its_name() {
    for (pointer, name) in NAMED_TYPES {
        let object = json!({ "type": name });
        assert_eq!(
            identified(&with(pointer, object.clone())),
            Ok(CaptureSchema::Observed),
            "{pointer}"
        );
        let other = json!({ "type": if name == "long" { "string" } else { "long" } });
        assert_eq!(identified(&with(pointer, other)), UNEXPECTED, "{pointer}");
        let more = json!({ "type": name, "fields": 5, "values": 5, "name": 5 });
        assert_eq!(
            identified(&with(pointer, more)),
            Ok(CaptureSchema::Observed),
            "{pointer}"
        );
        let twice = json!({ "type": object });
        assert_eq!(identified(&with(pointer, twice)), UNEXPECTED, "{pointer}");
    }
}

#[test]
fn a_map_or_a_union_in_another_form_is_unexpected() {
    let map = observed().pointer("/fields/3/type").unwrap().clone();
    let union = observed().pointer("/fields/5/type").unwrap().clone();
    for (pointer, other) in [
        ("/fields/3/type", json!("map")),
        ("/fields/3/type", json!({ "type": map })),
        (
            "/fields/3/type",
            json!({ "type": "array", "values": map["values"] }),
        ),
        ("/fields/3/type/values", json!("long")),
        ("/fields/5/type", json!({ "type": union })),
        ("/fields/0/type", json!(["long"])),
    ] {
        assert_eq!(
            identified(&with(pointer, other.clone())),
            UNEXPECTED,
            "{pointer}: {other}"
        );
    }
}

/// Every logical type that Avro 1.12 defines, with the type that it needs. The schemas have no `int` and no `fixed`.
const LOGICAL_TYPES: [(&str, &str); 15] = [
    ("decimal", "bytes"),
    ("big-decimal", "bytes"),
    ("uuid", "string"),
    ("date", "int"),
    ("time-millis", "int"),
    ("time-micros", "long"),
    ("timestamp-millis", "long"),
    ("timestamp-micros", "long"),
    ("timestamp-nanos", "long"),
    ("local-timestamp-millis", "long"),
    ("local-timestamp-micros", "long"),
    ("local-timestamp-nanos", "long"),
    ("duration", "fixed"),
    // The names are compared character by character.
    ("UUID", "none"),
    ("made-up", "none"),
];

#[test]
fn a_logical_type_counts_on_the_type_that_it_is_for() {
    for (pointer, name) in NAMED_TYPES {
        for (logical, on) in LOGICAL_TYPES {
            let object = json!({ "type": name, "logicalType": logical });
            let expected = if on == name {
                UNEXPECTED
            } else {
                Ok(CaptureSchema::Observed)
            };
            assert_eq!(
                identified(&with(pointer, object)),
                expected,
                "{logical} at {pointer}"
            );
        }
    }
}

#[test]
fn a_logical_type_on_a_field_or_a_map_is_ignored() {
    let mut on_field = observed();
    on_field["fields"][0]["logicalType"] = json!("timestamp-millis");
    assert_eq!(identified(&on_field), Ok(CaptureSchema::Observed));
    let mut on_map = observed();
    on_map["fields"][3]["type"]["logicalType"] = json!("timestamp-millis");
    assert_eq!(identified(&on_map), Ok(CaptureSchema::Observed));
}
