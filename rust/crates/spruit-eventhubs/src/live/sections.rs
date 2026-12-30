//! Splits a message into its sections, by the AMQP 1.0 standard, part 3, section 3.2.

use std::fmt;

use super::cursor::Cursor;
use super::items::Items;
use super::message_error::{MessageError, MessageFault};
use super::value::{Compound, Value};

/// The code of the first section. The others follow it in the order of [`Section`].
const FIRST_CODE: u64 = 0x70;

/// The kinds of section. A message has them in this order.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Section {
    Header,
    DeliveryAnnotations,
    MessageAnnotations,
    Properties,
    ApplicationProperties,
    Data,
    Sequence,
    Value,
    Footer,
}

/// Each section with its name, in the same order.
const SECTIONS: [(Section, &str); 9] = [
    (Section::Header, "amqp:header:list"),
    (
        Section::DeliveryAnnotations,
        "amqp:delivery-annotations:map",
    ),
    (Section::MessageAnnotations, "amqp:message-annotations:map"),
    (Section::Properties, "amqp:properties:list"),
    (
        Section::ApplicationProperties,
        "amqp:application-properties:map",
    ),
    (Section::Data, "amqp:data:binary"),
    (Section::Sequence, "amqp:amqp-sequence:list"),
    (Section::Value, "amqp:amqp-value:*"),
    (Section::Footer, "amqp:footer:map"),
];

/// What an event needs of a message. The standard makes every section optional.
///
/// The other sections are only walked through, to find a message that is broken there. The entries of the three below have
/// not been looked at yet, so an error can still come out of them.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub(super) struct Sections<'m> {
    /// A map.
    pub(super) annotations: Option<Compound<'m>>,
    /// The fields that the standard names, such as the message id: a list.
    pub(super) properties: Option<Compound<'m>>,
    /// What the sending program added: a map.
    pub(super) application_properties: Option<Compound<'m>>,
    pub(super) body: Body<'m>,
}

/// The body, by the difference that EVENT-6 makes. Encoded sections come with their descriptors, as one piece of the message.
#[derive(Default, Clone, Copy, PartialEq, Eq)]
pub(super) enum Body<'m> {
    /// Not even an empty one.
    #[default]
    None,
    /// One section of bytes.
    Data(&'m [u8]),
    /// Several sections of bytes, for [`data_of`].
    SeveralData(&'m [u8]),
    /// One or more lists, or one value of any type.
    Encoded(&'m [u8]),
}

/// The kind of body alone, without the program's data.
impl fmt::Debug for Body<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::None => "None",
            Self::Data(_) => "Data",
            Self::SeveralData(_) => "SeveralData",
            Self::Encoded(_) => "Encoded",
        })
    }
}

impl<'m> Sections<'m> {
    /// Splits a whole message.
    pub(super) fn split(message: &'m [u8]) -> Result<Self, MessageError> {
        let mut sections = Self::default();
        let mut cursor = Cursor::new(message, 0);
        let mut last = None;
        let mut body_start = 0;
        while !cursor.at_end() {
            let start = cursor.position();
            let section = next_section(&mut cursor, last)?;
            let position = cursor.position();
            // The program gets such a body undecoded, so a list with a wrong count passes here. The type code decides.
            let is_list = cursor.is_at_list();
            let value = cursor.read()?;
            if section == Section::Sequence && !is_list {
                return Err(MessageFault::WrongType.at(position));
            }
            if !matches!(last, Some(Section::Data | Section::Sequence)) {
                body_start = start;
            }
            let encoded = message
                .get(body_start..cursor.position())
                .unwrap_or_default();
            sections.keep(section, value, position, encoded)?;
            last = Some(section);
        }
        Ok(sections)
    }

    /// Takes in one section. `encoded` is the body as far as it has been read, if the section is a part of it.
    fn keep(
        &mut self,
        section: Section,
        value: Value<'m>,
        position: usize,
        encoded: &'m [u8],
    ) -> Result<(), MessageError> {
        match section {
            Section::Header => read_to_end(list(value, position)?)?,
            Section::DeliveryAnnotations | Section::Footer => read_to_end(map(value, position)?)?,
            Section::MessageAnnotations => self.annotations = Some(map(value, position)?),
            Section::Properties => self.properties = Some(list(value, position)?),
            Section::ApplicationProperties => {
                self.application_properties = Some(map(value, position)?);
            }
            Section::Data => {
                let Value::Binary(bytes) = value else {
                    return Err(wrong_type(value, position));
                };
                self.body = if self.body == Body::None {
                    Body::Data(bytes)
                } else {
                    Body::SeveralData(encoded)
                };
            }
            Section::Sequence | Section::Value => self.body = Body::Encoded(encoded),
        }
        Ok(())
    }
}

/// For a message that [`Sections::split`] refuses: its annotations from the first on. Whoever goes through them may run
/// into the fault. A message in which they are missing gives [`Items::none`].
pub(super) fn find_annotations(message: &[u8]) -> Result<Items<'_>, MessageError> {
    let mut cursor = Cursor::new(message, 0);
    let mut last = None;
    while !cursor.at_end() {
        let section = next_section(&mut cursor, last)?;
        let position = cursor.position();
        match section {
            Section::Header => read_to_end(list(cursor.read()?, position)?)?,
            Section::DeliveryAnnotations => read_to_end(map(cursor.read()?, position)?)?,
            Section::MessageAnnotations => return cursor.open_map(),
            Section::Properties
            | Section::ApplicationProperties
            | Section::Data
            | Section::Sequence
            | Section::Value
            | Section::Footer => break,
        }
        last = Some(section);
    }
    Ok(Items::none())
}

/// The bytes of each data section, from the sections as the message has them.
pub(super) fn data_of(encoded: &[u8]) -> impl Iterator<Item = Result<&[u8], MessageError>> {
    let mut cursor = Cursor::new(encoded, 0);
    std::iter::from_fn(move || {
        if !cursor.take_descriptor() {
            return None;
        }
        let position = cursor.position();
        Some(match cursor.read().and_then(|_| cursor.read()) {
            Ok(Value::Binary(bytes)) => Ok(bytes),
            Ok(value) => Err(wrong_type(value, position)),
            Err(error) => Err(error),
        })
    })
}

/// Which section begins here, behind the section `last`.
fn next_section(cursor: &mut Cursor<'_>, last: Option<Section>) -> Result<Section, MessageError> {
    let start = cursor.position();
    let section = if cursor.take_descriptor() {
        section_of(cursor.read()?)
    } else {
        None
    };
    let section = section.ok_or(MessageFault::UnknownSection.at(start))?;
    if last.is_none_or(|last| can_follow(last, section)) {
        Ok(section)
    } else {
        Err(MessageFault::SectionOutOfOrder.at(start))
    }
}

/// The section that a descriptor names, by its number or by its name.
fn section_of(descriptor: Value<'_>) -> Option<Section> {
    let found = if let Value::Ulong(code) = descriptor {
        SECTIONS.get(usize::try_from(code.checked_sub(FIRST_CODE)?).ok()?)
    } else if let Value::Symbol(name) = descriptor {
        SECTIONS.iter().find(|(_, known)| *known == name)
    } else {
        None
    };
    found.map(|(section, _)| *section)
}

/// Bodies of different kinds exclude each other. Data sections and lists may repeat.
fn can_follow(last: Section, next: Section) -> bool {
    match (last, next) {
        (Section::Data | Section::Sequence, Section::Data | Section::Sequence | Section::Value) => {
            last == next
        }
        _ => next > last,
    }
}

/// Checks that the values follow each other to the end. An invalid value among them is no fault, as no event shows it.
fn read_to_end(compound: Compound<'_>) -> Result<(), MessageError> {
    let mut items = Items::new(compound);
    while items.next()?.is_some() {}
    Ok(())
}

fn list(value: Value<'_>, position: usize) -> Result<Compound<'_>, MessageError> {
    if let Value::List(compound) = value {
        Ok(compound)
    } else {
        Err(wrong_type(value, position))
    }
}

fn map(value: Value<'_>, position: usize) -> Result<Compound<'_>, MessageError> {
    if let Value::Map(compound) = value {
        Ok(compound)
    } else {
        Err(wrong_type(value, position))
    }
}

/// A value that breaks a rule of its own type is named by that rule.
fn wrong_type(value: Value<'_>, position: usize) -> MessageError {
    let fault = if let Value::Invalid(fault) = value {
        fault
    } else {
        MessageFault::WrongType
    };
    fault.at(position)
}
