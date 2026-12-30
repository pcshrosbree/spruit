//! Whole messages and the events that come of them. The shared cases have more of them.

use super::super::message_error::MessageFault;
use super::super::reader::{
    LiveError, LiveEventReader, LiveFault, LiveReading, UnreadableEvent, number_of,
};
use super::bytes::{NULL, TRUE, binary, hex, list, long_compound, section, string, symbol};
use crate::capture::limits::Limits;
use crate::event::batch::{EventBatch, ReadState};
use crate::event::position::EventPosition;
use crate::{DroppedPlace, EventHubsEvent, EventProperties, PropertyValue, Timestamp};

/// 2026-12-27T21:56:40.292Z.
const TIME: i64 = 1_798_408_600_292;
/// A string that is not UTF-8.
const WRONG_TEXT: &[u8] = &[0xa1, 1, 0xff];
/// A string that says it has 200 bytes, and has one. It always stands in something shorter.
const TOO_LONG: &[u8] = &[0xa1, 200, 0x61];

fn long(number: i64) -> Vec<u8> {
    [&[0x81], number.to_be_bytes().as_slice()].concat()
}

fn timestamp(milliseconds: i64) -> Vec<u8> {
    [&[0x83], milliseconds.to_be_bytes().as_slice()].concat()
}

/// A section with the long form of a map.
fn map_section(code: u8, entries: &[&[u8]]) -> Vec<u8> {
    section(code, &long_compound(0xd1, entries))
}

/// The annotations of the event with this number: the hub's three, and `more`.
fn annotations_of(number: i64, more: &[&[u8]]) -> Vec<u8> {
    let hubs = [
        symbol("x-opt-sequence-number"),
        long(number),
        symbol("x-opt-offset"),
        string("100"),
        symbol("x-opt-enqueued-time"),
        timestamp(TIME),
    ];
    let entries: Vec<&[u8]> = hubs
        .iter()
        .map(Vec::as_slice)
        .chain(more.iter().copied())
        .collect();
    map_section(0x72, &entries)
}

fn annotations(more: &[&[u8]]) -> Vec<u8> {
    annotations_of(7, more)
}

fn properties(entries: &[&[u8]]) -> Vec<u8> {
    map_section(0x74, entries)
}

/// Reads the message in a read of its own.
fn read(sections: &[Vec<u8>]) -> (Result<LiveReading, LiveError>, EventBatch) {
    let mut batch = EventBatch::new();
    let found = LiveEventReader::new(Limits::default().max_map_entries).read(
        &sections.concat(),
        &mut ReadState::default(),
        &mut batch,
    );
    (found, batch)
}

/// The batch with the event of this message.
#[track_caller]
fn event_of(sections: &[Vec<u8>]) -> EventBatch {
    let (found, batch) = read(sections);
    assert_eq!(found, Ok(LiveReading::Event));
    assert_eq!(batch.events().count(), 1);
    batch
}

fn only(batch: &EventBatch) -> EventHubsEvent<'_> {
    batch.events().next().unwrap()
}

fn entries(properties: EventProperties<'_>) -> Vec<(&str, PropertyValue<'_>)> {
    let mut entries: Vec<_> = properties.iter().collect();
    entries.sort_by_key(|(key, _)| *key);
    entries
}

fn dropped(event: EventHubsEvent<'_>) -> Vec<(DroppedPlace, Option<&str>)> {
    let mut keys: Vec<_> = event
        .dropped()
        .map(|dropped| (dropped.place, dropped.key))
        .collect();
    keys.sort_unstable();
    keys
}

fn unreadable(fault: MessageFault, position: usize) -> LiveReading {
    LiveReading::Unreadable(UnreadableEvent {
        position: EventPosition {
            sequence_number: 7,
            enqueued_time: Timestamp::new(TIME),
        },
        offset: "100".to_owned(),
        why: fault.at(position),
    })
}

#[test]
fn each_part_of_a_message_comes_to_its_place_in_the_event() {
    let batch = event_of(&[
        section(0x70, &list(&[TRUE])),
        annotations(&[
            &symbol("x-opt-partition-key"),
            &string("key"),
            &symbol("x-opt-sequence-number-epoch"),
            &hex("54 ff"),
            &symbol("own"),
            TRUE,
        ]),
        section(
            0x73,
            &list(&[
                &hex("53 07"),
                &binary(&[1, 2]),
                &string("to"),
                &string("subject"),
                &string("reply-to"),
                &binary(&[0xab]),
                &symbol("type"),
                &symbol("encoding"),
                &timestamp(0),
                &timestamp(1500),
                &string("group"),
                &hex("70 ffffffff"),
                &string("reply-group"),
            ]),
        ),
        properties(&[&string("k"), &string("v")]),
        section(0x75, &binary(&[9, 8])),
        section(0x78, &long_compound(0xd1, &[&symbol("f"), TRUE])),
    ]);
    let event = only(&batch);
    assert_eq!(event.sequence_number(), 7);
    assert_eq!(event.enqueued_time(), Timestamp::new(TIME));
    assert_eq!(event.offset(), "100");
    assert_eq!(event.partition_key(), Some("key"));
    assert_eq!(event.body(), Some(&[9, 8][..]));
    assert_eq!(
        entries(event.properties()),
        [("k", PropertyValue::String("v"))]
    );
    assert_eq!(
        entries(event.annotations()),
        [("own", PropertyValue::Long(1))]
    );
    let fields = event.fields();
    assert_eq!(fields.message_id(), Some("7"));
    assert_eq!(fields.user_id(), Some(&[1, 2][..]));
    assert_eq!(fields.to(), Some("to"));
    assert_eq!(fields.subject(), Some("subject"));
    assert_eq!(fields.reply_to(), Some("reply-to"));
    assert_eq!(fields.correlation_id(), Some("AB"));
    assert_eq!(fields.content_type(), Some("type"));
    assert_eq!(fields.content_encoding(), Some("encoding"));
    assert_eq!(fields.absolute_expiry_time(), Some(Timestamp::new(0)));
    assert_eq!(fields.creation_time(), Some(Timestamp::new(1500)));
    assert_eq!(fields.group_id(), Some("group"));
    assert_eq!(fields.group_sequence(), Some(u32::MAX));
    assert_eq!(fields.reply_to_group_id(), Some("reply-group"));
    assert_eq!(dropped(event), []);
}

/// EVENT-6. What is no plain data comes as its encoded sections.
#[test]
fn each_kind_of_body_gives_its_bytes() {
    let value = section(0x77, &string("v"));
    let sequences = section(0x76, &list(&[TRUE])).repeat(2);
    let several = [
        section(0x75, &binary(&[1])),
        section(0x75, &binary(&[2, 3])),
    ]
    .concat();
    let cases: [(Vec<u8>, Option<&[u8]>); 5] = [
        (vec![], None),
        (section(0x75, &binary(&[])), Some(&[])),
        (several, Some(&[1, 2, 3])),
        (value.clone(), Some(&value)),
        (sequences.clone(), Some(&sequences)),
    ];
    for (body, expected) in cases {
        let batch = event_of(&[annotations(&[]), body]);
        assert_eq!(only(&batch).body(), expected);
    }
}

/// EVENT-10, step 1. The annotation is hidden also if it comes twice, or if the field's own value is then dropped.
#[test]
fn a_field_of_the_message_hides_an_annotation_of_its_name() {
    let subject = symbol("subject");
    let hidden = annotations(&[
        &subject,
        &string("a"),
        &subject,
        &string("b"),
        &symbol("to"),
        &string("there"),
    ]);
    let fields = |subject: &[u8]| section(0x73, &list(&[NULL, NULL, NULL, subject]));

    let batch = event_of(&[hidden.clone(), fields(&string("own"))]);
    assert_eq!(only(&batch).fields().subject(), Some("own"));
    assert_eq!(
        only(&batch).fields().to(),
        Some("there"),
        "the message leaves it open"
    );
    assert_eq!(dropped(only(&batch)), []);

    let batch = event_of(&[hidden.clone(), fields(WRONG_TEXT)]);
    assert_eq!(only(&batch).fields().subject(), None);
    assert_eq!(
        dropped(only(&batch)),
        [(DroppedPlace::Field, Some("subject"))]
    );

    // A null sets nothing, so both annotations count, and there are two.
    let batch = event_of(&[hidden, fields(NULL)]);
    assert_eq!(only(&batch).fields().subject(), None);
    assert_eq!(
        dropped(only(&batch)),
        [(DroppedPlace::Field, Some("subject"))]
    );
}

#[test]
fn a_value_that_cannot_be_stored_is_dropped_under_its_key() {
    let batch = event_of(&[
        annotations(&[
            &symbol("a"),
            WRONG_TEXT,
            &symbol("creation-time"),
            WRONG_TEXT,
            &symbol("user-id"),
            WRONG_TEXT,
        ]),
        properties(&[&string("p"), &hex("45"), &string("q"), TRUE]),
    ]);
    let event = only(&batch);
    assert_eq!(entries(event.annotations()), []);
    assert_eq!(entries(event.properties()), [("q", PropertyValue::Long(1))]);
    let expected = [
        (DroppedPlace::Annotation, Some("a")),
        (DroppedPlace::Field, Some("creation-time")),
        (DroppedPlace::Field, Some("user-id")),
        (DroppedPlace::Property, Some("p")),
    ];
    assert_eq!(dropped(event), expected);
}

/// EVENT-17. The text that stands for a lost value must not become a key.
#[test]
fn a_partition_key_that_cannot_be_used_is_dropped_as_the_field() {
    let name = symbol("x-opt-partition-key");
    for wrong in [WRONG_TEXT, &hex("45"), TRUE] {
        let batch = event_of(&[annotations(&[&name, wrong])]);
        assert_eq!(only(&batch).partition_key(), None);
        assert_eq!(
            dropped(only(&batch)),
            [(DroppedPlace::Field, Some("partition-key"))]
        );
    }
    // A Kafka key decides alone, and one that cannot be used is no Kafka key.
    let batch = event_of(&[annotations(&[
        &name,
        &string("key"),
        &symbol("x-opt-kafka-key"),
        WRONG_TEXT,
    ])]);
    assert_eq!(only(&batch).partition_key(), Some("key"));
    assert_eq!(
        dropped(only(&batch)),
        [(DroppedPlace::Annotation, Some("x-opt-kafka-key"))]
    );
    let batch = event_of(&[annotations(&[
        &name,
        WRONG_TEXT,
        &symbol("x-opt-kafka-key"),
        &binary(b"kafka"),
    ])]);
    assert_eq!(only(&batch).partition_key(), Some("kafka"));
    assert_eq!(dropped(only(&batch)), []);
}

/// EVENT-17, by the annotations that decide, and whether anything is lost.
#[test]
fn the_partition_key_is_chosen_as_for_a_record() {
    let name = symbol("x-opt-partition-key");
    let kafka = symbol("x-opt-kafka-key");
    let (text, other, bytes) = (string("text"), string("other"), binary(b"kafka"));
    let (empty, no_text) = (binary(&[]), binary(&[0xff]));
    let field = (DroppedPlace::Field, Some("partition-key"));
    let annotation = (DroppedPlace::Annotation, Some("x-opt-kafka-key"));
    let lost = string("a list cannot be converted to an Avro type");
    let latest = string("9999-12-31T23:59:59.9999999");
    let cases: [(&[&[u8]], _, _); 9] = [
        (&[&name, &text], Some("text"), vec![]),
        (&[&name, NULL], None, vec![]),
        (&[&name, &text, &kafka, &bytes], Some("kafka"), vec![]),
        (&[&name, &text, &kafka, &empty], Some(""), vec![]),
        (&[&name, &text, &kafka, &no_text], None, vec![]),
        (&[&name, &text, &name, &other], None, vec![field]),
        (
            &[&name, &text, &name, &other, &kafka, &bytes],
            Some("kafka"),
            vec![],
        ),
        (
            &[&name, &text, &kafka, &bytes, &kafka, &bytes],
            Some("text"),
            vec![annotation],
        ),
        // Here these two are texts like any other.
        (
            &[&name, &lost],
            Some("a list cannot be converted to an Avro type"),
            vec![],
        ),
    ];
    for (place, (more, expected, lost)) in cases.into_iter().enumerate() {
        let batch = event_of(&[annotations(more)]);
        assert_eq!(only(&batch).partition_key(), expected, "case {place}");
        assert_eq!(dropped(only(&batch)), lost, "case {place}");
    }
    let batch = event_of(&[annotations(&[&name, &latest])]);
    assert_eq!(
        only(&batch).partition_key(),
        Some("9999-12-31T23:59:59.9999999")
    );

    // The bytes of a Kafka key that is no text are not lost.
    let batch = event_of(&[annotations(&[&kafka, &no_text])]);
    let expected = [("x-opt-kafka-key", PropertyValue::Bytes(&[0xff]))];
    assert_eq!(entries(only(&batch).annotations()), expected);
}

/// EVENT-15. A symbol and a string with the same letters are one key.
#[test]
fn a_repeated_key_is_dropped_with_all_its_values() {
    let batch = event_of(&[
        annotations(&[
            &symbol("a"),
            TRUE,
            &string("a"),
            WRONG_TEXT,
            &symbol("b"),
            TRUE,
        ]),
        properties(&[&string("p"), NULL, &symbol("p"), TRUE, &string("q"), NULL]),
    ]);
    let event = only(&batch);
    assert_eq!(
        entries(event.annotations()),
        [("b", PropertyValue::Long(1))]
    );
    assert_eq!(entries(event.properties()), [("q", PropertyValue::Null)]);
    let expected = [
        (DroppedPlace::Annotation, Some("a")),
        (DroppedPlace::Property, Some("p")),
    ];
    assert_eq!(dropped(event), expected);
}

/// EVENT-21: once for each place, however many there are.
#[test]
fn a_key_that_cannot_be_used_is_dropped_without_a_name() {
    let number = hex("53 01");
    let two = [WRONG_TEXT, TRUE, &number, TRUE];
    let batch = event_of(&[annotations(&two), properties(&two)]);
    let expected = [
        (DroppedPlace::Annotation, None),
        (DroppedPlace::Property, None),
    ];
    assert_eq!(dropped(only(&batch)), expected);

    // Capture stores nothing for an annotation that is null, so nothing is lost. A property with a null is something.
    let null = [WRONG_TEXT, NULL];
    let batch = event_of(&[annotations(&null), properties(&[])]);
    assert_eq!(dropped(only(&batch)), []);
    let batch = event_of(&[annotations(&[]), properties(&null)]);
    assert_eq!(dropped(only(&batch)), [(DroppedPlace::Property, None)]);
}

/// Behind the thirteenth, the standard has no names, and what is there is nobody's.
#[test]
fn more_fields_than_the_standard_has_are_not_looked_at() {
    let mut values: Vec<&[u8]> = vec![NULL; 12];
    let last = string("last");
    values.push(&last);
    let exact = section(0x73, &list(&values));
    values.push(TOO_LONG);
    let one_more = section(0x73, &list(&values));
    for fields in [exact, one_more] {
        let batch = event_of(&[annotations(&[]), fields]);
        assert_eq!(only(&batch).fields().reply_to_group_id(), Some("last"));
    }
    // With thirteen or fewer, a byte behind the last one is a fault.
    let front = annotations(&[]);
    for (count, bytes) in [
        (13, [&[0x40; 13][..], &[0x41]].concat()),
        (1, vec![0x40, 0x41]),
    ] {
        let size = u8::try_from(bytes.len() + 1).unwrap();
        let value = [&[0xc0, size, count], bytes.as_slice()].concat();
        let (found, _) = read(&[front.clone(), section(0x73, &value)]);
        let place = front.len() + 6 + usize::from(count);
        assert_eq!(found, Ok(unreadable(MessageFault::BytesLeftOver, place)));
    }
}

/// EVENT-20, by the place of the fault. Behind the hub's three, it leaves a gap item, wherever it is.
#[test]
fn a_fault_behind_the_hubs_three_leaves_an_unreadable_event() {
    let front = annotations(&[]);
    let at = front.len();
    let cases = [
        (vec![0xff], MessageFault::UnknownSection, at),
        (front.clone(), MessageFault::SectionOutOfOrder, at),
        (
            section(0x73, &list(&[TOO_LONG])),
            MessageFault::Truncated,
            at + 6,
        ),
        (
            properties(&[&string("k"), &[0x99]]),
            MessageFault::UnknownType,
            at + 15,
        ),
        (section(0x78, &list(&[])), MessageFault::WrongType, at + 3),
    ];
    for (back, fault, position) in cases {
        let (found, batch) = read(&[front.clone(), back]);
        assert_eq!(found, Ok(unreadable(fault, position)));
        assert!(
            batch.is_empty(),
            "{fault:?} leaves nothing of the message behind"
        );
    }
}

#[test]
fn a_message_without_a_usable_field_ends_the_read() {
    let error = |fault, sequence_number, enqueued_time: Option<i64>| {
        Err(LiveError::Event {
            fault,
            sequence_number,
            enqueued_time: enqueued_time.map(Timestamp::new),
        })
    };
    let (number, offset, time) = (
        [symbol("x-opt-sequence-number"), long(7)].concat(),
        [symbol("x-opt-offset"), string("100")].concat(),
        [symbol("x-opt-enqueued-time"), timestamp(TIME)].concat(),
    );
    // Each piece is a key with its value.
    let with = |pieces: &[&[u8]]| {
        let inside = pieces.concat();
        let size = u8::try_from(inside.len() + 1).unwrap();
        let count = u8::try_from(2 * pieces.len()).unwrap();
        section(0x72, &[&[0xc1, size, count], inside.as_slice()].concat())
    };
    let cut = [symbol("k").as_slice(), TOO_LONG].concat();
    let cases = [
        (vec![], error(LiveFault::SequenceNumberUnusable, None, None)),
        (
            with(&[&offset, &time]),
            error(LiveFault::SequenceNumberUnusable, None, Some(TIME)),
        ),
        (
            with(&[&number, &offset]),
            error(LiveFault::EnqueuedTimeUnusable, Some(7), None),
        ),
        (
            with(&[&number, &time]),
            error(LiveFault::OffsetUnusable, Some(7), Some(TIME)),
        ),
        // The fault hides what stands behind it.
        (
            with(&[&number, &cut, &offset, &time]),
            error(LiveFault::EnqueuedTimeUnusable, Some(7), None),
        ),
        (
            with(&[&cut, &number, &offset, &time]),
            error(LiveFault::SequenceNumberUnusable, None, None),
        ),
    ];
    for (message, expected) in cases {
        let (found, batch) = read(&[message]);
        assert_eq!(found, expected);
        assert!(batch.is_empty());
    }
}

#[test]
fn the_number_of_a_message_needs_nothing_else_of_it() {
    let whole = annotations(&[]);
    assert_eq!(number_of(&whole), Some(7));
    assert_eq!(number_of(&[&whole[..], &[0xff]].concat()), Some(7));
    let (key, nine) = (symbol("x-opt-sequence-number"), long(9));
    let once = map_section(0x72, &[&key, &nine]);
    assert_eq!(number_of(&once), Some(9));
    let twice = map_section(0x72, &[&key, &nine, &key, &nine]);
    assert_eq!(number_of(&twice), None);
    assert_eq!(number_of(&[0xff]), None);
    assert_eq!(number_of(&[]), None);
}

#[test]
fn a_number_that_does_not_rise_ends_the_read() {
    for number in [7, 6] {
        let mut read = ReadState::default();
        let mut batch = EventBatch::new();
        let mut reader = LiveEventReader::new(Limits::default().max_map_entries);
        let first = reader.read(&annotations(&[]), &mut read, &mut batch);
        assert_eq!(first, Ok(LiveReading::Event));
        let second = reader.read(&annotations_of(number, &[]), &mut read, &mut batch);
        let expected = LiveError::Event {
            fault: LiveFault::SequenceNumberNotRising,
            sequence_number: Some(number),
            enqueued_time: Some(Timestamp::new(TIME)),
        };
        assert_eq!(second, Err(expected));
        assert!(batch.is_empty());
    }
}

/// Whatever came before: a full event, one with a fault at each place, or none.
#[test]
fn nothing_of_a_message_shows_in_the_next_one() {
    let full = [
        annotations(&[&symbol("a"), &string("lost"), WRONG_TEXT, TRUE]),
        section(0x73, &list(&[&string("id")])),
        properties(&[&string("k"), &string("v"), WRONG_TEXT, TRUE]),
        section(0x75, &binary(&[1])),
        section(0x75, &binary(&[2])),
    ]
    .concat();
    let two_parts = [section(0x75, &binary(&[3])), section(0x75, &binary(&[4]))].concat();
    let second = [annotations_of(8, &[]), two_parts].concat();
    let sound = annotations_of(6, &[]);
    let mut outcomes = std::collections::BTreeSet::new();
    for length in 0..=full.len() {
        let mut read = ReadState::default();
        let mut batch = EventBatch::new();
        let mut reader = LiveEventReader::new(Limits::default().max_map_entries);
        // One that is sound comes before it, so that there is something to leave behind.
        let sound = reader.read(&sound, &mut read, &mut batch);
        assert_eq!(sound, Ok(LiveReading::Event));
        let first = reader.read(&full[..length], &mut read, &mut batch);
        outcomes.insert(match first {
            Ok(LiveReading::Event) => "event",
            Ok(LiveReading::Unreadable(_)) => "gap item",
            Err(_) => "error",
        });

        if first != Ok(LiveReading::Event) {
            assert!(batch.is_empty());
            assert_eq!(batch.stored().events().count(), 0, "after {length} bytes");
        }

        let next = reader.read(&second, &mut read, &mut batch);

        assert_eq!(next, Ok(LiveReading::Event), "after {length} bytes");
        let event = only(&batch);
        assert_eq!(event.sequence_number(), 8);
        assert_eq!(event.body(), Some(&[3, 4][..]));
        assert_eq!(event.fields().message_id(), None);
        assert_eq!(entries(event.properties()), []);
        assert_eq!(entries(event.annotations()), []);
        assert_eq!(dropped(event), []);
    }
    assert_eq!(outcomes.len(), 3, "{outcomes:?}");
}

#[test]
fn nothing_shows_what_a_message_had() {
    let mut reader = LiveEventReader::new(9);
    let message = [
        annotations(&[]),
        section(0x75, &binary(b"made-up-")),
        section(0x75, &binary(b"secret")),
    ];
    // Now its memory has the joined body.
    let mut batch = EventBatch::new();
    let found = reader.read(&message.concat(), &mut ReadState::default(), &mut batch);
    assert_eq!(found, Ok(LiveReading::Event));
    assert_eq!(only(&batch).body(), Some(&b"made-up-secret"[..]));
    let shown = format!("{reader:?}");
    assert_eq!(shown, "LiveEventReader { max_map_entries: 9, .. }");
    let gap = UnreadableEvent {
        position: EventPosition {
            sequence_number: 7,
            enqueued_time: Timestamp::new(0),
        },
        offset: "made-up-secret".to_owned(),
        why: MessageFault::Truncated.at(3),
    };
    let shown = format!("{:?}", LiveReading::Unreadable(gap));
    assert!(shown.contains('7') && !shown.contains("secret"), "{shown}");
}
