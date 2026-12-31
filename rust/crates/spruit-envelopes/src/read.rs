//! The steps of ENV-3.

use crate::content_type::{self, CONTENT_TYPE};
use crate::ended::Statement;
use crate::field::{
    self, CHECK, CLOSING, CLOUD_EVENTS_VERSION, CONFIRMED, Covered, ENDED, Found, ID, IS_CLOSING,
    NUMBER, PARTITION_KEY, RUN, SOURCE, SPEC_VERSION, TYPE, Texts,
};
use crate::{
    CloudEventFields, Envelope, EnvelopeFailure, NumberedEvent, Property, RunName, check_value,
    digits,
};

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
    let is_structured = content_type.is_some_and(content_type::begins_as_structured)
        || content_type::says_structured(find(CONTENT_TYPE));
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
        check,
        covered: Covered {
            source,
            id,
            partition_key: text_if_there(partition_key)?,
            number,
            run,
            confirmed,
            ended: text_if_there(own.ended)?,
            closing: text_if_there(own.closing)?,
        },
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
    let covered = &texts.covered;
    let number = digits::padded(covered.number)?;
    let confirmed = digits::padded(covered.confirmed)?;
    let run = RunName::from_text(covered.run)?;
    let has_empty = texts.event_type.is_empty()
        || covered.source.is_empty()
        || covered.id.is_empty()
        || covered.partition_key.is_some_and(str::is_empty);
    // No number is negative. So this also refuses the number 0, which has none below it.
    let has_wrong_number = confirmed >= number;
    if texts.spec_version != CLOUD_EVENTS_VERSION || has_empty || has_wrong_number {
        return None;
    }
    if covered.closing.is_some_and(|text| text != IS_CLOSING) {
        return None;
    }
    let ended = match covered.ended {
        // Only the first event of a run says how earlier ones ended.
        Some(text) if number == 1 => Some(Statement::from_text(text, run)?),
        Some(_) => return None,
        None => None,
    };
    Some(NumberedEvent {
        fields: CloudEventFields {
            event_type: texts.event_type,
            source: covered.source,
            id: covered.id,
        },
        run,
        number,
        partition_key: covered.partition_key,
        is_closing: covered.closing.is_some(),
        confirmed,
        ended,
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
pub(crate) mod tests;
