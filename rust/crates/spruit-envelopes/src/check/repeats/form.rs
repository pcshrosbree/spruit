//! The form of an event as bytes, over which its hash is taken (CHECK-14).

use super::content::Content;
use super::fields::Fields;
use super::value::Value;
use crate::RunName;

const ABSENT: u8 = 0;
const PRESENT: u8 = 1;

const NULL: u8 = 0;
const STRING: u8 = 1;
const LONG: u8 = 2;
const DOUBLE: u8 = 3;
const BYTES: u8 = 4;
const TIME: u8 = 5;

/// Gives the form to `sink`, piece by piece. Two events that differ never have the same bytes: each part has its length or its count before
/// it, and each value its kind.
///
/// `order` is room for the order of the names, and what is in it doesn't matter. With one for all events, it grows only for an event with
/// more names than any before it.
pub(in crate::check) fn write(
    run: RunName,
    number: i64,
    content: &Content<'_>,
    order: &mut Vec<usize>,
    sink: impl FnMut(&[u8]),
) {
    // A new part has to be named here. Whether a value was dropped is no part of the form: only an event without one has a form.
    let Content {
        partition_key,
        fields,
        properties,
        annotations,
        body,
        dropped: _,
    } = content;
    let mut form = Form { sink };
    form.put(&run.to_bytes());
    form.number(number);
    form.optional(*partition_key, Form::text);
    form.fields(fields);
    form.entries(properties, order);
    form.entries(annotations, order);
    form.optional(*body, Form::bytes);
}

struct Form<S> {
    sink: S,
}

impl<S: FnMut(&[u8])> Form<S> {
    fn put(&mut self, bytes: &[u8]) {
        (self.sink)(bytes);
    }

    fn byte(&mut self, byte: u8) {
        self.put(&[byte]);
    }

    fn number(&mut self, number: i64) {
        self.put(&number.to_be_bytes());
    }

    /// A length or a count.
    fn count(&mut self, count: usize) {
        // Rust has no platform on which a length doesn't fit into 64 bits.
        let count = u64::try_from(count).unwrap_or(u64::MAX);
        self.put(&count.to_be_bytes());
    }

    fn bytes(&mut self, bytes: &[u8]) {
        self.count(bytes.len());
        self.put(bytes);
    }

    fn text(&mut self, text: &str) {
        self.bytes(text.as_bytes());
    }

    fn optional<T>(&mut self, part: Option<T>, write: impl FnOnce(&mut Self, T)) {
        match part {
            None => self.byte(ABSENT),
            Some(part) => {
                self.byte(PRESENT);
                write(self, part);
            }
        }
    }

    fn value(&mut self, value: Value<'_>) {
        match value {
            Value::Null => self.byte(NULL),
            Value::String(text) => {
                self.byte(STRING);
                self.text(text);
            }
            Value::Long(number) => {
                self.byte(LONG);
                self.number(number);
            }
            Value::Double(number) => {
                self.byte(DOUBLE);
                self.put(&number.to_bits().to_be_bytes());
            }
            Value::Bytes(bytes) => {
                self.byte(BYTES);
                self.bytes(bytes);
            }
        }
    }

    fn fields(&mut self, fields: &Fields<'_>) {
        let fields = in_order(fields);
        self.count(fields.iter().filter(|(_, value)| value.is_some()).count());
        for (name, value) in fields {
            let Some(value) = value else { continue };
            self.text(name);
            match value {
                Field::Value(value) => self.value(value),
                Field::Time(milliseconds) => {
                    self.byte(TIME);
                    self.number(milliseconds);
                }
            }
        }
    }

    /// The application properties or the annotations, by their names.
    fn entries(&mut self, entries: &[(&str, Value<'_>)], order: &mut Vec<usize>) {
        self.count(entries.len());
        order.clear();
        order.extend(0..entries.len());
        // Texts in Rust compare by their bytes in UTF-8, as the page asks. This way of sorting takes nothing from the heap. A name should come
        // once only, but if it doesn't, all its entries are in the form.
        order.sort_unstable_by_key(|index| (entries.get(*index).map(|(name, _)| *name), *index));
        for (name, value) in order.iter().filter_map(|index| entries.get(*index)) {
            self.text(name);
            self.value(*value);
        }
    }
}

/// The value of a field. Only a field can have a time.
#[derive(Clone, Copy)]
enum Field<'e> {
    Value(Value<'e>),
    Time(i64),
}

/// The fields with their hyphenated names, which rise.
fn in_order<'e>(fields: &Fields<'e>) -> [(&'static str, Option<Field<'e>>); 13] {
    // A new field has to be named here.
    let Fields {
        message_id,
        user_id,
        to,
        subject,
        reply_to,
        correlation_id,
        content_type,
        content_encoding,
        absolute_expiry_time,
        creation_time,
        group_id,
        group_sequence,
        reply_to_group_id,
    } = *fields;
    let text = |text: Option<&'e str>| text.map(|text| Field::Value(Value::String(text)));
    let sequence = group_sequence.map(|number| Field::Value(Value::Long(number.into())));
    let user_id = user_id.map(|bytes| Field::Value(Value::Bytes(bytes)));
    [
        (
            "absolute-expiry-time",
            absolute_expiry_time.map(Field::Time),
        ),
        ("content-encoding", text(content_encoding)),
        ("content-type", text(content_type)),
        ("correlation-id", text(correlation_id)),
        ("creation-time", creation_time.map(Field::Time)),
        ("group-id", text(group_id)),
        ("group-sequence", sequence),
        ("message-id", text(message_id)),
        ("reply-to", text(reply_to)),
        ("reply-to-group-id", text(reply_to_group_id)),
        ("subject", text(subject)),
        ("to", text(to)),
        ("user-id", user_id),
    ]
}
