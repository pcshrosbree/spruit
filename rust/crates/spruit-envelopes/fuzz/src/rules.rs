//! A second reading of ENV-1 to ENV-5, to compare the product with. It follows `spec/envelopes.md`. [`outcome`] calls nothing
//! of the product, and uses only its names of the reasons. Only the conversion of the product's own result calls the product. This
//! reading may be slow and may allocate: it takes a text apart first, and looks at the rules afterwards.

use spruit_envelopes::{Envelope, EnvelopeFailure};

use crate::event::{CONTENT_TYPE, Event, FIELDS, Value};

/// The greatest number of the format.
const GREATEST: u128 = 9_223_372_036_854_775_807;

/// The fields that only this format has.
pub const OWN: [&str; 6] = [
    "spruitnumber",
    "spruitrun",
    "spruitconfirmed",
    "spruitcheck",
    "spruitended",
    "spruitclosing",
];

const REQUIRED: [&str; 8] = [
    "specversion",
    "type",
    "source",
    "id",
    "spruitnumber",
    "spruitrun",
    "spruitconfirmed",
    "spruitcheck",
];

/// The fields under the check value, in the order of ENV-5.
pub const COVERED: [&str; 8] = [
    "source",
    "id",
    "spruitnumber",
    "partitionkey",
    "spruitrun",
    "spruitconfirmed",
    "spruitended",
    "spruitclosing",
];

/// What a reader makes of an event, with everything that the public interface shows of it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Outcome {
    Numbered {
        event_type: String,
        source: String,
        id: String,
        run: String,
        number: u128,
        partition_key: Option<String>,
        is_closing: bool,
    },
    OtherCloudEvent {
        event_type: String,
        source: String,
        id: String,
    },
    Failed(EnvelopeFailure),
    Ordinary,
}

/// What the product said, through its public interface.
impl From<Envelope<'_>> for Outcome {
    fn from(envelope: Envelope<'_>) -> Self {
        match envelope {
            Envelope::Numbered(event) => Self::Numbered {
                event_type: event.fields().event_type().to_owned(),
                source: event.fields().source().to_owned(),
                id: event.fields().id().to_owned(),
                run: event.run().to_string(),
                number: u128::try_from(event.number()).expect("no number is negative"),
                partition_key: event.partition_key().map(str::to_owned),
                is_closing: event.is_closing(),
            },
            Envelope::OtherCloudEvent(fields) => Self::OtherCloudEvent {
                event_type: fields.event_type().to_owned(),
                source: fields.source().to_owned(),
                id: fields.id().to_owned(),
            },
            Envelope::Failed(reason) => Self::Failed(reason),
            Envelope::Ordinary => Self::Ordinary,
        }
    }
}

/// The result that ENV-3 gives.
pub fn outcome(event: &Event) -> Outcome {
    let property = event.get(CONTENT_TYPE).and_then(Value::text);
    if [event.content_type.as_deref(), property]
        .into_iter()
        .flatten()
        .any(is_structured)
    {
        return Outcome::Ordinary;
    }
    if OWN.iter().all(|field| event.values_of(field).is_empty()) {
        return other_cloud_event(event).unwrap_or(Outcome::Ordinary);
    }
    if let Some(reason) = failure_before_the_forms(event) {
        return Outcome::Failed(reason);
    }
    numbered(event).unwrap_or(Outcome::Failed(EnvelopeFailure::WrongForm))
}

fn is_structured(content_type: &str) -> bool {
    content_type
        .trim_start_matches([' ', '\t'])
        .to_ascii_lowercase()
        .starts_with("application/cloudevents")
}

/// The text of a field that is there once.
fn text<'e>(event: &'e Event, field: &str) -> Option<&'e str> {
    match event.values_of(field)[..] {
        [value] => value.text(),
        _ => None,
    }
}

fn filled<'e>(event: &'e Event, field: &str) -> Option<&'e str> {
    text(event, field).filter(|text| !text.is_empty())
}

fn other_cloud_event(event: &Event) -> Option<Outcome> {
    let is_twice = |field: &&str| event.values_of(field).len() > 1;
    if FIELDS[..5].iter().any(is_twice) || text(event, "specversion") != Some("1.0") {
        return None;
    }
    Some(Outcome::OtherCloudEvent {
        event_type: filled(event, "type")?.to_owned(),
        source: filled(event, "source")?.to_owned(),
        id: filled(event, "id")?.to_owned(),
    })
}

/// The first five reasons of ENV-3's table, in their order.
fn failure_before_the_forms(event: &Event) -> Option<EnvelopeFailure> {
    let count = |field: &str| event.values_of(field).len();
    if FIELDS.iter().any(|field| count(field) > 1) {
        return Some(EnvelopeFailure::TwoPrefixes);
    }
    if REQUIRED.iter().any(|field| count(field) == 0) {
        return Some(EnvelopeFailure::MissingField);
    }
    if FIELDS
        .iter()
        .any(|field| count(field) == 1 && text(event, field).is_none())
    {
        return Some(EnvelopeFailure::NotText);
    }
    let check = text(event, "spruitcheck")?;
    if !check.starts_with("1-") {
        return Some(EnvelopeFailure::UnknownVersion);
    }
    (check != check_value(event)).then_some(EnvelopeFailure::WrongCheckValue)
}

/// The check value of ENV-5, over the covered fields that are there once and are text.
pub fn check_value(event: &Event) -> String {
    let mut covered = String::from("1\n");
    for field in COVERED {
        if let Some(value) = text(event, field) {
            covered += &format!("{field}:{}:{value}\n", value.len());
        }
    }
    format!("1-{:08x}", crc32c(covered.as_bytes()))
}

/// CRC-32C as RFC 3720 describes it, one bit at a time.
pub fn crc32c(bytes: &[u8]) -> u32 {
    let mut rest = u32::MAX;
    for byte in bytes {
        for place in 0..8 {
            let differs = (rest ^ u32::from(byte >> place)) & 1 == 1;
            rest = (rest >> 1) ^ if differs { 0x82F6_3B78 } else { 0 };
        }
    }
    !rest
}

/// The event, if each field has its form in ENV-1 and ENV-4.
fn numbered(event: &Event) -> Option<Outcome> {
    let run = text(event, "spruitrun").filter(|text| is_run(text))?;
    let number = padded(text(event, "spruitnumber")?)?;
    let confirmed = padded(text(event, "spruitconfirmed")?)?;
    let is_empty = |field: &str| text(event, field) == Some("");
    let closing = text(event, "spruitclosing");
    let has_its_ended = match text(event, "spruitended") {
        Some(ended) => number == 1 && is_ended(ended, run),
        None => true,
    };
    let is_sound = text(event, "specversion") == Some("1.0")
        && number >= 1
        && confirmed < number
        && !is_empty("partitionkey")
        && matches!(closing, None | Some("true"))
        && has_its_ended;
    if !is_sound {
        return None;
    }
    Some(Outcome::Numbered {
        event_type: filled(event, "type")?.to_owned(),
        source: filled(event, "source")?.to_owned(),
        id: filled(event, "id")?.to_owned(),
        run: run.to_owned(),
        number,
        partition_key: text(event, "partitionkey").map(str::to_owned),
        is_closing: closing.is_some(),
    })
}

fn is_run(text: &str) -> bool {
    text.len() == 32 && text.chars().all(|char| "0123456789abcdef".contains(char))
}

/// A number that is written as `write` would write it.
fn number(text: &str, write: impl Fn(u128) -> String) -> Option<u128> {
    let number = text.parse().ok()?;
    (number <= GREATEST && write(number) == text).then_some(number)
}

fn padded(text: &str) -> Option<u128> {
    number(text, |number| format!("{number:020}"))
}

fn plain(text: &str) -> Option<u128> {
    number(text, |number| number.to_string())
}

/// One part of `spruitended`, taken apart and not judged yet.
struct Ended<'e> {
    run: &'e str,
    confirmed: u128,
    last: u128,
    ranges: Vec<(u128, u128)>,
}

impl<'e> Ended<'e> {
    fn of(part: &'e str) -> Option<Self> {
        let entries: Vec<_> = part.split(',').collect();
        let [run, confirmed, last, ranges @ ..] = &entries[..] else {
            return None;
        };
        let range = |text: &&str| {
            let (first, last) = text.split_once('-')?;
            Some((plain(first)?, plain(last)?))
        };
        Some(Self {
            run,
            confirmed: plain(confirmed)?,
            last: plain(last)?,
            ranges: ranges.iter().map(range).collect::<Option<_>>()?,
        })
    }

    fn is_sound(&self) -> bool {
        let begins_rightly = match self.ranges.first() {
            Some((first, _)) => self.confirmed != self.last && *first == self.confirmed + 1,
            None => self.confirmed == self.last,
        };
        is_run(self.run)
            && self.last >= 1
            && self.confirmed <= self.last
            && self.ranges.len() <= 16
            && begins_rightly
            && self
                .ranges
                .iter()
                .all(|(first, last)| first <= last && *last <= self.last)
            && self
                .ranges
                .windows(2)
                .all(|pair| pair[1].0 >= pair[0].1 + 2)
    }
}

/// ENV-4.
fn is_ended(text: &str, own: &str) -> bool {
    let mut parts = text.split(';');
    let word = parts.next();
    let Some(runs) = parts.map(Ended::of).collect::<Option<Vec<_>>>() else {
        return false;
    };
    let mut names: Vec<_> = runs.iter().map(|run| run.run).chain([own]).collect();
    names.sort_unstable();
    text.len() <= 5_708
        && matches!(word, Some("all" | "more"))
        && (1..=8).contains(&runs.len())
        && runs.iter().all(Ended::is_sound)
        && names.windows(2).all(|pair| pair[0] != pair[1])
}
