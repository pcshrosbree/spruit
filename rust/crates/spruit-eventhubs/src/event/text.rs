//! The three texts that Capture stores in place of a value (EVENT-9). They are compared exactly.

use crate::capture::batch::PropertyValue;

/// How the text ends that stands for a value without an Avro type. The space belongs to it.
const NOT_CONVERTED: &str = " cannot be converted to an Avro type";
/// What a time after the year 9999 becomes.
const LATEST: &str = "9999-12-31T23:59:59.9999999";
/// What a time before the year 1 becomes.
const EARLIEST: &str = "0001-01-01T00:00:00.0000000";
/// What the reader gives for [`EARLIEST`] in an annotation or a field, as live does.
const EARLIEST_UTC: &str = "0001-01-01T00:00:00.0000000Z";

/// Whether this text says only that a value was lost, in a property, an annotation or a field. In a partition key it is
/// text like any other (EVENT-17).
pub(super) fn says_lost(text: &str) -> bool {
    text == LATEST || text.ends_with(NOT_CONVERTED)
}

/// Whether an application property with this value is dropped.
pub(super) fn drops_property(value: PropertyValue<'_>) -> bool {
    matches!(value, PropertyValue::String(text) if text == EARLIEST || says_lost(text))
}

/// The value of an annotation or a field, with the earliest time in the form that live gives.
pub(super) fn replaced(value: PropertyValue<'_>) -> PropertyValue<'_> {
    if value == PropertyValue::String(EARLIEST) {
        PropertyValue::String(EARLIEST_UTC)
    } else {
        value
    }
}
