//! The structured mode of CloudEvents, which a content type tells (ENV-3).

use crate::Property;

/// How a content type of the structured mode begins, in any mixture of capital and small letters.
const STRUCTURED: &[u8] = b"application/cloudevents";

/// The property in which a Kafka sender's content type can arrive.
pub(crate) const CONTENT_TYPE: &str = "content-type";

/// Whether the message's content type begins as one of the structured mode.
pub(crate) fn begins_as_structured(content_type: &str) -> bool {
    bytes_begin_as_structured(content_type.as_bytes())
}

fn bytes_begin_as_structured(content_type: &[u8]) -> bool {
    let blanks = |byte: &&u8| matches!(byte, b' ' | b'\t');
    let mut bytes = content_type.iter().skip_while(blanks);
    STRUCTURED.iter().all(|wanted| {
        bytes
            .next()
            .is_some_and(|byte| byte.eq_ignore_ascii_case(wanted))
    })
}

/// Whether the value of the property `content-type` begins so. Bytes count only if all of them are text (ENV-2).
pub(crate) fn says_structured(property: Property<'_>) -> bool {
    match property {
        Property::Text(text) => begins_as_structured(text),
        Property::Bytes(bytes) => bytes_begin_as_structured(bytes) && str::from_utf8(bytes).is_ok(),
        Property::Absent | Property::NotText => false,
    }
}
