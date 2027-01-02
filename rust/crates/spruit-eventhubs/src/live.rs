//! Makes events from the messages that a hub sends, by the rules in `spec/event-model.md`. [`hub`] says what the reader needs of
//! a hub. `connect` opens a connection to a real one, and no read uses it yet.
//!
//! Messages are untrusted input: every sender writes their own. No length is believed before the bytes for it are
//! there, and no count before there is a byte for each value. No message can
//! cause a panic. The code that makes the events knows nothing of a connection: it is given a whole message. [`amqp`] reads and writes
//! what goes over a connection, by the same rules.
//!
//! Why this is not left to an AMQP library: those give a map, in which a repeated key has already vanished or is an
//! error. EVENT-15 needs the single entries.

mod amqp;
#[cfg(feature = "storage")]
mod connect;
mod convert;
mod cursor;
#[cfg(all(feature = "storage", any(test, spruit_first_read)))]
pub(crate) mod first_hub_read;
pub(crate) mod hub;
mod hub_fields;
#[cfg(feature = "storage")]
mod hub_names;
#[cfg(feature = "storage")]
pub(crate) mod hub_question;
#[cfg(feature = "storage")]
mod hub_receiver;
#[cfg(feature = "storage")]
pub(crate) mod hub_start;
#[cfg(feature = "storage")]
mod hub_tokens;
#[cfg(feature = "storage")]
pub(crate) mod hub_tries;
mod items;
#[cfg(feature = "storage")]
pub(crate) mod jump_check;
#[cfg(feature = "storage")]
pub(crate) mod live_read;
mod message_error;
#[cfg(feature = "storage")]
mod names;
#[cfg(feature = "storage")]
pub(crate) mod number_start;
#[cfg(feature = "storage")]
mod progress;
#[cfg(feature = "storage")]
pub(crate) mod question_over_https;
pub(crate) mod reader;
mod sections;
#[cfg(feature = "storage")]
pub(crate) mod silence;
pub(crate) mod steps;
#[cfg(feature = "storage")]
mod talk;
#[cfg(test)]
#[allow(
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::indexing_slicing,
    clippy::arithmetic_side_effects,
    reason = "a test reports failure by panicking"
)]
pub(crate) mod tests;
#[cfg(feature = "storage")]
pub(crate) mod time_start;
#[cfg(feature = "storage")]
mod try_failure;
mod value;

/// Reads `input` as the frames of a hub, for the fuzz target.
#[cfg(fuzzing)]
pub(crate) fn check_frames(input: &[u8]) -> usize {
    amqp::check_frames(input)
}

#[cfg(fuzzing)]
pub use talk::rows::PlayedRow;

#[cfg(fuzzing)]
pub(crate) fn check_row(input: &[u8]) -> PlayedRow {
    talk::rows::check_row(input)
}

/// What came of a message, for the fuzz target.
#[cfg(fuzzing)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FuzzedMessage {
    /// An event.
    Event,
    /// An event that cannot be read.
    Unreadable,
    /// The end of the read.
    Error,
}

/// Reads `input` as a message, for the fuzz target.
#[cfg(fuzzing)]
pub(crate) fn check_message(input: &[u8]) -> FuzzedMessage {
    use crate::event::batch::{EventBatch, ReadState};
    use reader::{LiveEventReader, LiveReading};

    /// Its id is a number, which becomes text, and its body has two parts. So it uses all that the reader keeps.
    const BEFORE: &[u8] = b"\x00\x53\x72\xd1\x00\x00\x00\x53\x00\x00\x00\x06\
        \xa3\x15x-opt-sequence-number\x81\x00\x00\x00\x00\x00\x00\x00\x01\
        \xa3\x0cx-opt-offset\xa1\x011\
        \xa3\x13x-opt-enqueued-time\x83\x00\x00\x00\x00\x00\x00\x00\x00\
        \x00\x53\x73\xc0\x03\x01\x53\x07\
        \x00\x53\x75\xa0\x04left\x00\x53\x75\xa0\x04over";

    /// So few that the fuzzer comes to more.
    const MOST: u64 = 4;

    let mut batch = EventBatch::new();
    let first = LiveEventReader::new(MOST).read(input, &mut ReadState::default(), &mut batch);
    let event = batch.events().next().map(whole);
    assert_eq!(event.is_some(), first == Ok(LiveReading::Event));

    let mut reader = LiveEventReader::new(MOST);
    let before = reader.read(BEFORE, &mut ReadState::default(), &mut batch);
    assert_eq!(before, Ok(LiveReading::Event));
    let again = reader.read(input, &mut ReadState::default(), &mut batch);
    assert_eq!(again, first);
    assert_eq!(batch.events().next().map(whole), event);
    assert_eq!(batch.stored().len(), usize::from(event.is_some()));

    match first {
        Ok(LiveReading::Event) => {
            let place = batch.events().next().map(|event| {
                (
                    event.sequence_number(),
                    event.enqueued_time(),
                    event.offset().to_owned(),
                )
            });
            let broken = [input, b"\xff"].concat();
            let Ok(LiveReading::Unreadable(gap)) =
                reader.read(&broken, &mut ReadState::default(), &mut batch)
            else {
                panic!("a byte that begins no section was read over");
            };
            assert_eq!(gap.why.position, input.len());
            let position = gap.position;
            assert_eq!(
                Some((position.sequence_number, position.enqueued_time, gap.offset)),
                place
            );
            FuzzedMessage::Event
        }
        Ok(LiveReading::Unreadable(_)) => FuzzedMessage::Unreadable,
        Err(_) => FuzzedMessage::Error,
    }
}

/// All that a program can get of an event, as text that differs if anything does.
#[cfg(fuzzing)]
fn whole(event: crate::EventHubsEvent<'_>) -> String {
    use crate::PropertyValue;

    let entries = |properties: crate::EventProperties<'_>| {
        properties
            .iter()
            .map(|(key, value)| match value {
                // As a number, one NaN would look like any other.
                PropertyValue::Double(value) => format!("{key:?}: double {:x}", value.to_bits()),
                value => format!("{key:?}: {value:?}"),
            })
            .collect::<Vec<_>>()
    };
    let fields = event.fields();
    let texts = [
        fields.message_id(),
        fields.to(),
        fields.subject(),
        fields.reply_to(),
        fields.correlation_id(),
        fields.content_type(),
        fields.content_encoding(),
        fields.group_id(),
        fields.reply_to_group_id(),
        event.partition_key(),
        Some(event.offset()),
    ];
    let times = [
        Some(event.enqueued_time()),
        fields.absolute_expiry_time(),
        fields.creation_time(),
    ];
    format!(
        "{} {texts:?} {times:?} {:?} {:?} {:?} {:?} {:?} {:?}",
        event.sequence_number(),
        fields.user_id(),
        fields.group_sequence(),
        event.body(),
        entries(event.properties()),
        entries(event.annotations()),
        event.dropped().collect::<Vec<_>>(),
    )
}
