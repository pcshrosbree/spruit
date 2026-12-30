//! What a writer refuses (ENV-8), before the event gets a number.

use crate::Property;
use crate::attribute_storage::AttributeStorage;
use crate::content_type::{self, CONTENT_TYPE};
use crate::details::EnvelopeDetails;
use crate::field::{self, ID, PARTITION_KEY, SOURCE, SPEC_VERSION, TYPE};
use crate::form::{characters, media_type, time, uri};
use crate::refusal::{EnvelopeRefusal, RefusalReason};

/// The name that a refusal has for the message's content type. No event goes out with an attribute of this name.
const MESSAGE_CONTENT_TYPE: &str = "contentType";

/// The attributes of CloudEvents whose values have a form.
const DATA_SCHEMA: &str = "dataschema";
const SUBJECT: &str = "subject";
const TIME: &str = "time";

/// The attribute that is the message's content type.
const DATA_CONTENT_TYPE: &str = "datacontenttype";

/// The name under which CloudEvents' JSON form can have the body.
const DATA: &str = "data";

/// How the names of our own fields begin.
const OWN_NAMES: &str = "spruit";

/// Looks whether an event can get a number. If not, the refusal has the first reason in the order of the page, and the first name with
/// that reason.
///
/// `properties` are the application properties that the program gives the event by itself, each with its name. A program that has none
/// gives an empty array. They are gone through once, unless an earlier reason has been found already. Of the values, only that of
/// `content-type` counts, as [`read`](crate::read()) would get it. Every other value can be [`Property::NotText`].
///
/// # Allocations
///
/// None, but for the growth of `storage` if the event has more attributes than any before it. It holds nothing of an earlier event that
/// counts, and is only used to find a name that comes twice.
pub(crate) fn look<'e>(
    details: &EnvelopeDetails<'e>,
    properties: impl IntoIterator<Item = (&'e str, Property<'e>)>,
    storage: &mut AttributeStorage,
) -> Result<(), EnvelopeRefusal<'e>> {
    use RefusalReason::{
        AboveTheBasicPlane, Empty, ForbiddenCharacter, NameNotAllowed, OtherMode, ReadsAsAnError,
        WrongFormat,
    };
    refuse(Empty, first_empty(details))?;
    refuse(
        ForbiddenCharacter,
        first_text(details, characters::has_forbidden),
    )?;
    refuse(
        AboveTheBasicPlane,
        first_text(details, characters::has_above_the_basic_plane),
    )?;
    refuse(
        ReadsAsAnError,
        first_text(details, characters::reads_as_an_error),
    )?;
    refuse(WrongFormat, first_in_a_wrong_format(details))?;
    let is_structured = |text: &&str| content_type::begins_as_structured(text);
    refuse(
        OtherMode,
        details
            .content_type
            .filter(is_structured)
            .map(|_| MESSAGE_CONTENT_TYPE),
    )?;
    let mut first_property = None;
    for (name, value) in properties {
        if name == CONTENT_TYPE && content_type::says_structured(value) {
            return refuse(OtherMode, Some(name));
        }
        if field::PREFIXES
            .iter()
            .any(|prefix| name.starts_with(prefix))
        {
            first_property = Some(first_property.map_or(name, |first| name.min(first)));
        }
    }
    refuse(
        NameNotAllowed,
        first_name_not_allowed(details.attributes, storage).or(first_property),
    )
}

fn refuse<'e>(reason: RefusalReason, name: Option<&'e str>) -> Result<(), EnvelopeRefusal<'e>> {
    name.map_or(Ok(()), |name| Err(EnvelopeRefusal { reason, name }))
}

/// The program's own fields that are there, in the order of ENV-1.
fn fields<'e>(details: &EnvelopeDetails<'e>) -> impl Iterator<Item = (&'static str, &'e str)> {
    [
        (TYPE.name, Some(details.event_type)),
        (SOURCE.name, Some(details.source)),
        (ID.name, details.id),
        (PARTITION_KEY.name, details.partition_key),
    ]
    .into_iter()
    .filter_map(|(name, text)| Some((name, text?)))
}

/// A type or a source that isn't given is empty here.
fn first_empty(details: &EnvelopeDetails<'_>) -> Option<&'static str> {
    fields(details)
        .find(|(_, text)| text.is_empty())
        .map(|(name, _)| name)
}

/// The first text for which the closure says yes: a field, then an attribute, then the content type.
fn first_text<'e>(details: &EnvelopeDetails<'e>, is_wrong: fn(&str) -> bool) -> Option<&'e str> {
    let field = fields(details).find(|(_, text)| is_wrong(text));
    field
        .map(|(name, _)| name)
        .or_else(|| first_attribute(details.attributes, |_, text| is_wrong(text)))
        .or_else(|| {
            let content_type = details.content_type.filter(|text| is_wrong(text));
            content_type.map(|_| MESSAGE_CONTENT_TYPE)
        })
}

/// The attribute with the lowest name among those for which the closure says yes. Texts are ordered by their bytes.
fn first_attribute<'e>(
    attributes: &[(&'e str, &'e str)],
    is_wrong: impl Fn(&'e str, &'e str) -> bool,
) -> Option<&'e str> {
    let wrong = attributes
        .iter()
        .filter(|(name, value)| is_wrong(name, value));
    wrong.map(|(name, _)| *name).min()
}

fn first_in_a_wrong_format<'e>(details: &EnvelopeDetails<'e>) -> Option<&'e str> {
    if !uri::is_reference(details.source) {
        return Some(SOURCE.name);
    }
    let is_wrong = |name, value: &str| match name {
        DATA_SCHEMA => !uri::is_absolute(value),
        SUBJECT => value.is_empty(),
        TIME => !time::is_time(value),
        _ => false,
    };
    first_attribute(details.attributes, is_wrong).or_else(|| {
        let is_wrong = |text: &&str| !media_type::is_media_type(text);
        details
            .content_type
            .filter(is_wrong)
            .map(|_| MESSAGE_CONTENT_TYPE)
    })
}

/// The first attribute whose name ENV-7 doesn't allow, or that comes twice: the event would have two properties with one name, and
/// Spruit's reader keeps the value of neither.
fn first_name_not_allowed<'e>(
    attributes: &[(&'e str, &'e str)],
    storage: &mut AttributeStorage,
) -> Option<&'e str> {
    let first_wrong = first_attribute(attributes, |name, _| !is_allowed_name(name));
    let first_repeated = storage.first_repeated(attributes);
    first_wrong.into_iter().chain(first_repeated).min()
}

fn is_allowed_name(name: &str) -> bool {
    let has_allowed_characters = name
        .bytes()
        .all(|byte| byte.is_ascii_lowercase() || byte.is_ascii_digit());
    let is_taken = [
        SPEC_VERSION.name,
        TYPE.name,
        SOURCE.name,
        ID.name,
        PARTITION_KEY.name,
        DATA,
        DATA_CONTENT_TYPE,
    ]
    .contains(&name);
    !name.is_empty() && has_allowed_characters && !is_taken && !name.starts_with(OWN_NAMES)
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    reason = "a test reports failure by panicking"
)]
mod tests;
