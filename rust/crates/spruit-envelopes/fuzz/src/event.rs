//! An event as the program sees it: a content type, and properties with a name and a value.

use spruit_envelopes::Property;

/// The prefixes of ENV-1.
pub const PREFIXES: [&str; 3] = ["cloudEvents:", "cloudEvents_", "ce_"];

/// The fields of ENV-1, in the order of its table.
pub const FIELDS: [&str; 11] = [
    "specversion",
    "type",
    "source",
    "id",
    "partitionkey",
    "spruitnumber",
    "spruitrun",
    "spruitconfirmed",
    "spruitcheck",
    "spruitended",
    "spruitclosing",
];

/// The property of ENV-3's first step.
pub const CONTENT_TYPE: &str = "content-type";

/// The value of a property that is there.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Value {
    Text(String),
    Bytes(Vec<u8>),
    NotText,
}

impl Value {
    /// The bytes of a string or of bytes, sound UTF-8 or not.
    pub fn bytes(&self) -> Option<&[u8]> {
        match self {
            Self::Text(text) => Some(text.as_bytes()),
            Self::Bytes(bytes) => Some(bytes),
            Self::NotText => None,
        }
    }

    /// The text by ENV-2: a string, or bytes that are valid UTF-8.
    pub fn text(&self) -> Option<&str> {
        self.bytes().and_then(|bytes| str::from_utf8(bytes).ok())
    }
}

/// An event. No name comes twice in it.
#[derive(Debug, Clone, Default)]
pub struct Event {
    pub content_type: Option<String>,
    properties: Vec<(String, Value)>,
}

impl Event {
    /// Gives the event a property, in place of one with the same name.
    pub fn set(&mut self, name: &str, value: Value) {
        self.remove(name);
        self.properties.push((name.to_owned(), value));
    }

    pub fn remove(&mut self, name: &str) -> Option<Value> {
        let place = self.properties.iter().position(|(key, _)| key == name)?;
        Some(self.properties.remove(place).1)
    }

    pub fn get(&self, name: &str) -> Option<&Value> {
        let (_, value) = self.properties.iter().find(|(key, _)| key == name)?;
        Some(value)
    }

    /// What the program's closure would say to `read`.
    pub fn property(&self, name: &str) -> Property<'_> {
        match self.get(name) {
            None => Property::Absent,
            Some(Value::Text(text)) => Property::Text(text),
            Some(Value::Bytes(bytes)) => Property::Bytes(bytes),
            Some(Value::NotText) => Property::NotText,
        }
    }

    /// The names under which a field is there.
    pub fn names_of(&self, field: &str) -> Vec<String> {
        self.properties_of(field)
            .map(|(name, _)| name.clone())
            .collect()
    }

    /// The values of a field, one for each prefix under which it is there.
    pub fn values_of(&self, field: &str) -> Vec<&Value> {
        self.properties_of(field).map(|(_, value)| value).collect()
    }

    fn properties_of(&self, field: &str) -> impl Iterator<Item = &(String, Value)> {
        self.properties.iter().filter(move |(name, _)| {
            PREFIXES
                .iter()
                .any(|prefix| name.strip_prefix(prefix) == Some(field))
        })
    }

    /// The same event with each string as bytes.
    pub fn in_bytes(&self) -> Self {
        self.with_each(|value| match value {
            Value::Text(text) => Value::Bytes(text.clone().into_bytes()),
            Value::Bytes(_) | Value::NotText => value.clone(),
        })
    }

    /// The same event with a string in place of all bytes that are valid UTF-8.
    pub fn in_texts(&self) -> Self {
        self.with_each(|value| match value.text() {
            Some(text) => Value::Text(text.to_owned()),
            None => value.clone(),
        })
    }

    fn with_each(&self, change: impl Fn(&Value) -> Value) -> Self {
        let changed = |(name, value): &(String, Value)| (name.clone(), change(value));
        Self {
            content_type: self.content_type.clone(),
            properties: self.properties.iter().map(changed).collect(),
        }
    }
}
