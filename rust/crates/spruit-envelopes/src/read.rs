//! The steps of ENV-3.

use crate::field::{
    self, CHECK, CLOSING, CONFIRMED, ENDED, Found, ID, NUMBER, PARTITION_KEY, RUN, SOURCE,
    SPEC_VERSION, TYPE, Texts,
};
use crate::{
    CloudEventFields, Envelope, EnvelopeFailure, NumberedEvent, Property, RunName, check_value,
    digits, ended,
};

/// How a content type of the structured mode begins, in any mixture of capital and small letters.
const STRUCTURED: &[u8] = b"application/cloudevents";

/// The property in which a Kafka sender's content type can arrive.
const CONTENT_TYPE: &str = "content-type";

/// The version of CloudEvents.
const CLOUD_EVENTS_VERSION: &str = "1.0";

/// The one value of `spruitclosing`.
const IS_CLOSING: &str = "true";

/// Reads what the sender of an event says about it: its identifier, its run and its number.
///
/// `content_type` is the content type of the message, if it has one. `find` looks for the application property with exactly the name that
/// it gets, capital and small letters included. It is called up to 34 times, and at most 22 times for an event that has none of the fields.
///
/// This never fails and never panics by itself, whatever the event holds. What it returns borrows from the event.
///
/// # Examples
///
/// ```
/// use spruit_envelopes::{Envelope, Property, read};
///
/// let properties = [
///     ("cloudEvents:specversion", "1.0"),
///     ("cloudEvents:type", "com.example.reading"),
///     ("cloudEvents:source", "/plant-7/line-2"),
///     ("cloudEvents:id", "a-1"),
/// ];
/// let envelope = read(Some("application/json"), |name| {
///     let found = properties.iter().find(|(key, _)| *key == name);
///     found.map_or(Property::Absent, |(_, text)| Property::Text(text))
/// });
/// let Envelope::OtherCloudEvent(fields) = envelope else {
///     panic!("it has the four fields of a CloudEvent, and none of Spruit's");
/// };
/// assert_eq!(fields.id(), "a-1");
/// ```
#[must_use]
pub fn read<'e>(
    content_type: Option<&str>,
    mut find: impl FnMut(&str) -> Property<'e>,
) -> Envelope<'e> {
    let is_structured = content_type.is_some_and(|text| begins_as_structured(text.as_bytes()))
        || says_structured(find(CONTENT_TYPE));
    if is_structured {
        return Envelope::Ordinary;
    }
    let own = OwnFields::look_for(&mut find);
    if own.are_absent() {
        return other_cloud_event(&mut find).map_or(Envelope::Ordinary, Envelope::OtherCloudEvent);
    }
    texts(&own, &mut find)
        .and_then(|texts| numbered(&texts))
        .map_or_else(Envelope::Failed, Envelope::Numbered)
}

fn begins_as_structured(content_type: &[u8]) -> bool {
    let blanks = |byte: &&u8| matches!(byte, b' ' | b'\t');
    let mut bytes = content_type.iter().skip_while(blanks);
    STRUCTURED.iter().all(|wanted| {
        bytes
            .next()
            .is_some_and(|byte| byte.eq_ignore_ascii_case(wanted))
    })
}

/// Bytes count only if all of them are text (ENV-2).
fn says_structured(property: Property<'_>) -> bool {
    match property {
        Property::Text(text) => begins_as_structured(text.as_bytes()),
        Property::Bytes(bytes) => begins_as_structured(bytes) && str::from_utf8(bytes).is_ok(),
        Property::Absent | Property::NotText => false,
    }
}

/// The six fields that only this format has.
struct OwnFields<'e> {
    number: Found<'e>,
    run: Found<'e>,
    confirmed: Found<'e>,
    check: Found<'e>,
    ended: Found<'e>,
    closing: Found<'e>,
}

impl<'e> OwnFields<'e> {
    fn look_for(find: &mut impl FnMut(&str) -> Property<'e>) -> Self {
        Self {
            number: field::look_for(&NUMBER, find),
            run: field::look_for(&RUN, find),
            confirmed: field::look_for(&CONFIRMED, find),
            check: field::look_for(&CHECK, find),
            ended: field::look_for(&ENDED, find),
            closing: field::look_for(&CLOSING, find),
        }
    }

    fn are_absent(&self) -> bool {
        [
            self.number,
            self.run,
            self.confirmed,
            self.check,
            self.ended,
            self.closing,
        ]
        .iter()
        .all(|found| matches!(found, Found::Absent))
    }
}

/// The fields of a CloudEvent without Spruit's own. It stops looking at the first one that rules it out, which in most events is
/// `specversion`.
fn other_cloud_event<'e>(
    find: &mut impl FnMut(&str) -> Property<'e>,
) -> Option<CloudEventFields<'e>> {
    if field::look_for(&SPEC_VERSION, find).filled()? != CLOUD_EVENTS_VERSION {
        return None;
    }
    let fields = CloudEventFields {
        event_type: field::look_for(&TYPE, find).filled()?,
        source: field::look_for(&SOURCE, find).filled()?,
        id: field::look_for(&ID, find).filled()?,
    };
    let has_key_twice = matches!(field::look_for(&PARTITION_KEY, find), Found::Twice);
    (!has_key_twice).then_some(fields)
}

/// The texts of all fields, or the first of the reasons `TwoPrefixes`, `MissingField` and `NotText` that applies.
fn texts<'e>(
    own: &OwnFields<'e>,
    find: &mut impl FnMut(&str) -> Property<'e>,
) -> Result<Texts<'e>, EnvelopeFailure> {
    let required = [
        field::look_for(&SPEC_VERSION, find),
        field::look_for(&TYPE, find),
        field::look_for(&SOURCE, find),
        field::look_for(&ID, find),
        own.number,
        own.run,
        own.confirmed,
        own.check,
    ];
    let partition_key = field::look_for(&PARTITION_KEY, find);
    let mut all = required
        .iter()
        .chain([&partition_key, &own.ended, &own.closing]);
    if all.any(|found| matches!(found, Found::Twice)) {
        return Err(EnvelopeFailure::TwoPrefixes);
    }
    if required.iter().any(|found| matches!(found, Found::Absent)) {
        return Err(EnvelopeFailure::MissingField);
    }
    let [
        Found::Text(spec_version),
        Found::Text(event_type),
        Found::Text(source),
        Found::Text(id),
        Found::Text(number),
        Found::Text(run),
        Found::Text(confirmed),
        Found::Text(check),
    ] = required
    else {
        return Err(EnvelopeFailure::NotText);
    };
    Ok(Texts {
        spec_version,
        event_type,
        source,
        id,
        partition_key: text_if_there(partition_key)?,
        number,
        run,
        confirmed,
        check,
        ended: text_if_there(own.ended)?,
        closing: text_if_there(own.closing)?,
    })
}

/// The text of a field that may be absent.
fn text_if_there(found: Found<'_>) -> Result<Option<&str>, EnvelopeFailure> {
    match found {
        Found::Absent => Ok(None),
        Found::Text(text) => Ok(Some(text)),
        Found::NotText => Err(EnvelopeFailure::NotText),
        Found::Twice => Err(EnvelopeFailure::TwoPrefixes),
    }
}

/// The check value comes before the forms, so that the reason tells more.
fn numbered<'e>(texts: &Texts<'e>) -> Result<NumberedEvent<'e>, EnvelopeFailure> {
    check_value::compare(texts)?;
    in_its_form(texts).ok_or(EnvelopeFailure::WrongForm)
}

/// The event, if each field has its form in ENV-1.
fn in_its_form<'e>(texts: &Texts<'e>) -> Option<NumberedEvent<'e>> {
    let number = digits::padded(texts.number)?;
    let confirmed = digits::padded(texts.confirmed)?;
    let run = RunName::from_text(texts.run)?;
    let has_empty = texts.event_type.is_empty()
        || texts.source.is_empty()
        || texts.id.is_empty()
        || texts.partition_key.is_some_and(str::is_empty);
    // No number is negative. So this also refuses the number 0, which has none below it.
    let has_wrong_number = confirmed >= number;
    if texts.spec_version != CLOUD_EVENTS_VERSION || has_empty || has_wrong_number {
        return None;
    }
    if texts.closing.is_some_and(|text| text != IS_CLOSING) {
        return None;
    }
    // Only the first event of a run says how earlier ones ended.
    if texts
        .ended
        .is_some_and(|text| number != 1 || !ended::has_its_form(text, run))
    {
        return None;
    }
    Some(NumberedEvent {
        fields: CloudEventFields {
            event_type: texts.event_type,
            source: texts.source,
            id: texts.id,
        },
        run,
        number,
        partition_key: texts.partition_key,
        is_closing: texts.closing.is_some(),
    })
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
mod tests;
