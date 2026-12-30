//! The properties of an event with a number (ENV-7).

use std::fmt;

use crate::attribute_storage::AttributeStorage;
use crate::details::EnvelopeDetails;
use crate::digits::PADDED;
use crate::field::{
    self, CHECK, CLOSING, CLOUD_EVENTS_VERSION, CONFIRMED, Covered, ENDED, ID, IS_CLOSING, NUMBER,
    PARTITION_KEY, RUN, SOURCE, SPEC_VERSION, TYPE,
};
use crate::look::look;
use crate::refusal::EnvelopeRefusal;
use crate::short_text::ShortText;
use crate::{Property, RunName, check_value, digits, run_name};

/// The type of the event that closes a run.
pub(crate) const CLOSING_TYPE: &str = "spruit.run.closed";

/// The content type of the event that closes a run.
pub(crate) const CLOSING_CONTENT_TYPE: &str = "application/json";

/// The body of the event that closes a run.
pub(crate) const CLOSING_BODY: &[u8] = b"{}";

/// What stands between the run and the number in an identifier that the writer makes.
const HYPHEN: &str = "-";

/// How many characters such an identifier has.
const MADE_ID: usize = run_name::DIGITS + HYPHEN.len() + PADDED;

/// Where an event stands in its run.
#[derive(Clone, Copy)]
pub(crate) struct Place<'e> {
    pub(crate) run: RunName,
    /// The event's number, from 1 on.
    pub(crate) number: i64,
    /// The last number of the run that the hub has confirmed, or 0. It is lower than `number`.
    pub(crate) confirmed: i64,
    /// What the run says about earlier ones, as [`earlier_runs::text`](crate::earlier_runs::text) makes it once for each run. Only the event with the
    /// number 1 gets it, so it can be here for every event of the run.
    pub(crate) ended: Option<&'e str>,
}

/// The fields of one event, as the properties that a sender puts into it.
///
/// It borrows the program's texts and the names of the further attributes, and has the others in itself.
pub struct WrittenEnvelope<'e> {
    details: EnvelopeDetails<'e>,
    made_id: ShortText<MADE_ID>,
    number: ShortText<PADDED>,
    run: ShortText<{ run_name::DIGITS }>,
    confirmed: ShortText<PADDED>,
    check: ShortText<{ check_value::LENGTH }>,
    ended: Option<&'e str>,
    closing: Option<&'static str>,
    /// The names of the further attributes with their prefix, one behind the other.
    attribute_names: &'e str,
}

impl<'e> WrittenEnvelope<'e> {
    /// Looks at an event, and makes its properties if it is good. This is the only way to them, but for a closing event, so no event goes out
    /// that nobody has looked at.
    ///
    /// Without a place, there is no number left. The event is looked at all the same, since its mistake would stay (COUNT-4), and `None` says that it
    /// is good.
    pub(crate) fn look_and_write<'p>(
        details: &EnvelopeDetails<'p>,
        own_properties: impl IntoIterator<Item = (&'p str, Property<'p>)>,
        place: Option<Place<'e>>,
        storage: &'e mut AttributeStorage,
    ) -> Result<Option<Self>, EnvelopeRefusal<'p>>
    where
        'p: 'e,
    {
        look(details, own_properties, storage)?;
        Ok(place.map(|place| Self::new(*details, place, storage)))
    }

    /// The properties of an event that [`look`] found good. Nothing is looked at again here.
    ///
    /// # Allocations
    ///
    /// None, but for the growth of `storage` if the names of the further attributes are longer together than those of any event before it.
    /// It is lent for as long as the properties are used.
    fn new(
        details: EnvelopeDetails<'e>,
        place: Place<'e>,
        storage: &'e mut AttributeStorage,
    ) -> Self {
        let attribute_names = storage.names_with_prefix(details.attributes);
        Self::with(details, place, attribute_names, None)
    }

    /// The properties of the event that closes a run. Beside them, it has [`CLOSING_CONTENT_TYPE`] and [`CLOSING_BODY`].
    ///
    /// `source` is that of an event that was good. It has no further attributes, and allocates nothing.
    pub(crate) fn closing(source: &'e str, place: Place<'e>) -> Self {
        let details = EnvelopeDetails {
            event_type: CLOSING_TYPE,
            source,
            ..EnvelopeDetails::default()
        };
        Self::with(details, place, "", Some(IS_CLOSING))
    }

    fn with(
        details: EnvelopeDetails<'e>,
        place: Place<'e>,
        attribute_names: &'e str,
        closing: Option<&'static str>,
    ) -> Self {
        let number = digits::to_padded(place.number);
        let run = place.run.to_text();
        let confirmed = digits::to_padded(place.confirmed);
        let made_id = ShortText::joined(&[run.as_str(), HYPHEN, number.as_str()]);
        let ended = place.ended.filter(|_| place.number == 1);
        let check = check_value::of(&Covered {
            source: details.source,
            id: details.id.unwrap_or(made_id.as_str()),
            partition_key: details.partition_key,
            number: number.as_str(),
            run: run.as_str(),
            confirmed: confirmed.as_str(),
            ended,
            closing,
        });
        Self {
            details,
            made_id,
            number,
            run,
            confirmed,
            check,
            ended,
            closing,
            attribute_names,
        }
    }

    /// The name of each property and its text, in the order of ENV-1, and then the further attributes as the program gave them. Every
    /// text is to be sent as a string.
    pub fn iter(&self) -> impl Iterator<Item = (&str, &str)> {
        let fields = [
            (SPEC_VERSION.written(), Some(CLOUD_EVENTS_VERSION)),
            (TYPE.written(), Some(self.details.event_type)),
            (SOURCE.written(), Some(self.details.source)),
            (
                ID.written(),
                Some(self.details.id.unwrap_or(self.made_id.as_str())),
            ),
            (PARTITION_KEY.written(), self.details.partition_key),
            (NUMBER.written(), Some(self.number.as_str())),
            (RUN.written(), Some(self.run.as_str())),
            (CONFIRMED.written(), Some(self.confirmed.as_str())),
            (CHECK.written(), Some(self.check.as_str())),
            (ENDED.written(), self.ended),
            (CLOSING.written(), self.closing),
        ];
        let mut names = self.attribute_names;
        let attributes = self
            .details
            .attributes
            .iter()
            .filter_map(move |(name, value)| {
                // The names were put together from the same attributes, so each has its place.
                let (name, behind) = names.split_at_checked(length_with_prefix(name))?;
                names = behind;
                Some((name, *value))
            });
        fields
            .into_iter()
            .filter_map(|(name, text)| Some((name, text?)))
            .chain(attributes)
    }
}

/// The name alone. The texts are the event's contents, which a log should not get by accident.
impl fmt::Debug for WrittenEnvelope<'_> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("WrittenEnvelope").finish_non_exhaustive()
    }
}

fn length_with_prefix(name: &str) -> usize {
    field::WRITTEN_PREFIX.len().saturating_add(name.len())
}

#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::panic,
    clippy::indexing_slicing,
    reason = "a test reports failure by panicking"
)]
mod tests;
