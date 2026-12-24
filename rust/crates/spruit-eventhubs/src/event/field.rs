//! The fields of a message's properties section (EVENT-10).

use super::rows::Meaning;
use super::{text, time};
use crate::capture::batch::PropertyValue;

/// A field, by AMQP's name for it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Field {
    MessageId,
    UserId,
    To,
    Subject,
    ReplyTo,
    CorrelationId,
    ContentType,
    ContentEncoding,
    AbsoluteExpiryTime,
    CreationTime,
    GroupId,
    GroupSequence,
    ReplyToGroupId,
}

/// A field's value.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum FieldValue<'b> {
    Text(&'b str),
    Bytes(&'b [u8]),
    Number(u32),
    /// In milliseconds since 1970-01-01T00:00:00Z.
    Time(i64),
}

impl Field {
    /// The field that an entry of `SystemProperties` with this key is, if it is one.
    pub(super) fn named(key: &str) -> Option<Self> {
        Some(match key {
            "message-id" => Self::MessageId,
            "user-id" => Self::UserId,
            "to" => Self::To,
            "subject" => Self::Subject,
            "reply-to" => Self::ReplyTo,
            "correlation-id" => Self::CorrelationId,
            "content-type" => Self::ContentType,
            "content-encoding" => Self::ContentEncoding,
            "absolute-expiry-time" => Self::AbsoluteExpiryTime,
            "creation-time" => Self::CreationTime,
            "group-id" => Self::GroupId,
            "group-sequence" => Self::GroupSequence,
            "reply-to-group-id" => Self::ReplyToGroupId,
            _ => return None,
        })
    }

    /// What a stored value is to this field. `None` if it does not fit, and is dropped.
    pub(super) fn meaning(self, value: PropertyValue<'_>) -> Option<Meaning> {
        match self.value(value)? {
            FieldValue::Time(time) => Some(Meaning::Time(self, time)),
            FieldValue::Text(_) | FieldValue::Bytes(_) | FieldValue::Number(_) => {
                Some(Meaning::Field(self))
            }
        }
    }

    /// The value that the program gets for this stored one. `None` if it does not fit.
    pub(super) fn value(self, value: PropertyValue<'_>) -> Option<FieldValue<'_>> {
        match (self, text::replaced(value)) {
            (Self::UserId, PropertyValue::Bytes(bytes)) => Some(FieldValue::Bytes(bytes)),
            (Self::GroupSequence, PropertyValue::Long(number)) => {
                u32::try_from(number).ok().map(FieldValue::Number)
            }
            (Self::AbsoluteExpiryTime | Self::CreationTime, PropertyValue::String(text)) => {
                time::parse(text).map(FieldValue::Time)
            }
            (
                Self::UserId | Self::GroupSequence | Self::AbsoluteExpiryTime | Self::CreationTime,
                _,
            ) => None,
            (_, PropertyValue::String(text)) if !text::says_lost(text) => {
                Some(FieldValue::Text(text))
            }
            _ => None,
        }
    }
}
