//! The names of the fields (ENV-1), and the look for one (ENV-2).

use crate::Property;

/// A field, with the names that its property can have.
pub(crate) struct Field {
    /// The name without a prefix.
    pub(crate) name: &'static str,
    /// The name with each of the three prefixes.
    properties: [&'static str; 3],
}

impl Field {
    /// The name under which a writer gives the field: with the first prefix (ENV-7).
    pub(crate) const fn written(&self) -> &'static str {
        let [name, ..] = self.properties;
        name
    }
}

/// A macro, since only one can put the prefixes before a name while the crate is compiled.
macro_rules! field {
    ($name:literal) => {
        Field {
            name: $name,
            properties: [
                concat!("cloudEvents:", $name),
                concat!("cloudEvents_", $name),
                concat!("ce_", $name),
            ],
        }
    };
}

/// The three prefixes. They are the names that a field without a name of its own would have.
pub(crate) const PREFIXES: [&str; 3] = field!("").properties;

/// The prefix that a writer uses.
pub(crate) const WRITTEN_PREFIX: &str = field!("").written();

pub(crate) const SPEC_VERSION: Field = field!("specversion");
pub(crate) const TYPE: Field = field!("type");
pub(crate) const SOURCE: Field = field!("source");
pub(crate) const ID: Field = field!("id");
pub(crate) const PARTITION_KEY: Field = field!("partitionkey");
pub(crate) const NUMBER: Field = field!("spruitnumber");
pub(crate) const RUN: Field = field!("spruitrun");
pub(crate) const CONFIRMED: Field = field!("spruitconfirmed");
pub(crate) const CHECK: Field = field!("spruitcheck");
pub(crate) const ENDED: Field = field!("spruitended");
pub(crate) const CLOSING: Field = field!("spruitclosing");

/// What the look for a field finds.
#[derive(Clone, Copy)]
pub(crate) enum Found<'e> {
    Absent,
    Text(&'e str),
    /// It is there, and is no text.
    NotText,
    /// It is there under more than one prefix.
    Twice,
}

impl<'e> Found<'e> {
    /// The text, if there is one and it isn't empty.
    pub(crate) fn filled(self) -> Option<&'e str> {
        match self {
            Self::Text(text) if !text.is_empty() => Some(text),
            Self::Text(_) | Self::Absent | Self::NotText | Self::Twice => None,
        }
    }
}

/// Looks for a field under each prefix, and stops at a second one that is there.
pub(crate) fn look_for<'e>(
    field: &Field,
    find: &mut impl FnMut(&str) -> Property<'e>,
) -> Found<'e> {
    let mut found = Property::Absent;
    for name in field.properties {
        match (found, find(name)) {
            (_, Property::Absent) => {}
            (
                Property::Absent,
                property @ (Property::Text(_) | Property::Bytes(_) | Property::NotText),
            ) => found = property,
            (
                Property::Text(_) | Property::Bytes(_) | Property::NotText,
                Property::Text(_) | Property::Bytes(_) | Property::NotText,
            ) => return Found::Twice,
        }
    }
    match found {
        Property::Absent => Found::Absent,
        Property::Text(text) => Found::Text(text),
        Property::Bytes(bytes) => str::from_utf8(bytes).map_or(Found::NotText, Found::Text),
        Property::NotText => Found::NotText,
    }
}

/// The version of CloudEvents, which is the one value of `specversion`.
pub(crate) const CLOUD_EVENTS_VERSION: &str = "1.0";

/// The one value of `spruitclosing`.
pub(crate) const IS_CLOSING: &str = "true";

/// The fields of an event with one of our own. Each that must be there is there, and each that is there is a text.
pub(crate) struct Texts<'e> {
    pub(crate) spec_version: &'e str,
    pub(crate) event_type: &'e str,
    pub(crate) check: &'e str,
    pub(crate) covered: Covered<'e>,
}

/// The fields that the check value covers (ENV-5).
pub(crate) struct Covered<'e> {
    pub(crate) source: &'e str,
    pub(crate) id: &'e str,
    pub(crate) partition_key: Option<&'e str>,
    pub(crate) number: &'e str,
    pub(crate) run: &'e str,
    pub(crate) confirmed: &'e str,
    pub(crate) ended: Option<&'e str>,
    pub(crate) closing: Option<&'e str>,
}
