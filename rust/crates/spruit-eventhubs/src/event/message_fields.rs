//! The fields of the message that an event came in.

use std::fmt;

use super::EventHubsEvent;
use super::field::{Field, FieldValue};
use super::rows::Meaning;
use crate::Timestamp;

/// The fields that the message had beside its application properties. `None` is a field that is not set.
#[derive(Clone, Copy)]
pub struct MessageFields<'b> {
    event: EventHubsEvent<'b>,
}

impl<'b> MessageFields<'b> {
    pub(super) fn of(event: EventHubsEvent<'b>) -> Self {
        Self { event }
    }

    /// An id that the sender gave the message.
    #[must_use]
    pub fn message_id(&self) -> Option<&'b str> {
        self.text(Field::MessageId)
    }

    /// Where the sender wants the message to go.
    #[must_use]
    pub fn to(&self) -> Option<&'b str> {
        self.text(Field::To)
    }

    /// What the message is about. Some clients call it the label.
    #[must_use]
    pub fn subject(&self) -> Option<&'b str> {
        self.text(Field::Subject)
    }

    /// Where an answer is to go.
    #[must_use]
    pub fn reply_to(&self) -> Option<&'b str> {
        self.text(Field::ReplyTo)
    }

    /// An id that connects the message with others.
    #[must_use]
    pub fn correlation_id(&self) -> Option<&'b str> {
        self.text(Field::CorrelationId)
    }

    /// The type of the body, such as `application/json`.
    #[must_use]
    pub fn content_type(&self) -> Option<&'b str> {
        self.text(Field::ContentType)
    }

    /// How the body is encoded beside its type, such as `gzip`.
    #[must_use]
    pub fn content_encoding(&self) -> Option<&'b str> {
        self.text(Field::ContentEncoding)
    }

    /// The group that the message belongs to.
    #[must_use]
    pub fn group_id(&self) -> Option<&'b str> {
        self.text(Field::GroupId)
    }

    /// The group that an answer is to belong to.
    #[must_use]
    pub fn reply_to_group_id(&self) -> Option<&'b str> {
        self.text(Field::ReplyToGroupId)
    }

    /// Who sent the message, as the sender says.
    #[must_use]
    pub fn user_id(&self) -> Option<&'b [u8]> {
        match self.value(Field::UserId)? {
            FieldValue::Bytes(bytes) => Some(bytes),
            FieldValue::Text(_) | FieldValue::Number(_) | FieldValue::Time(_) => None,
        }
    }

    /// When the message is no longer of use, as the sender says.
    #[must_use]
    pub fn absolute_expiry_time(&self) -> Option<Timestamp> {
        self.time(Field::AbsoluteExpiryTime)
    }

    /// When the message was made, as the sender says.
    #[must_use]
    pub fn creation_time(&self) -> Option<Timestamp> {
        self.time(Field::CreationTime)
    }

    /// The message's place in its group.
    #[must_use]
    pub fn group_sequence(&self) -> Option<u32> {
        match self.value(Field::GroupSequence)? {
            FieldValue::Number(number) => Some(number),
            FieldValue::Text(_) | FieldValue::Bytes(_) | FieldValue::Time(_) => None,
        }
    }

    fn text(&self, field: Field) -> Option<&'b str> {
        match self.value(field)? {
            FieldValue::Text(text) => Some(text),
            FieldValue::Bytes(_) | FieldValue::Number(_) | FieldValue::Time(_) => None,
        }
    }

    fn time(&self, field: Field) -> Option<Timestamp> {
        match self.value(field)? {
            FieldValue::Time(time) => Some(Timestamp::new(time)),
            FieldValue::Text(_) | FieldValue::Bytes(_) | FieldValue::Number(_) => None,
        }
    }

    /// The value of a field that is set.
    fn value(&self, wanted: Field) -> Option<FieldValue<'b>> {
        self.event.system.iter().find_map(|row| match row.meaning {
            Meaning::Time(field, time) if field == wanted => Some(FieldValue::Time(time)),
            Meaning::Field(field) if field == wanted => {
                let (_, value) = self.event.stored.system_property(row.index)?;
                field.value(value)
            }
            Meaning::Annotation | Meaning::Time(..) | Meaning::Field(_) => None,
        })
    }
}

/// No field's value: those are the event's contents.
impl fmt::Debug for MessageFields<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("MessageFields").finish_non_exhaustive()
    }
}
