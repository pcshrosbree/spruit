//! Reads events that the fuzzer makes with `spruit_envelopes::read`, and compares each result with a second reading of the rules, which
//! follows `spec/envelopes.md` and calls nothing of the product (`outcome` in `src/rules.rs`).
//!
//! The input's first four bytes say how the last check below damages the event. The rest makes the event: which one to start from, and a list of
//! changes to it (`src/script.rs`). Each event is read as it is, and once more with the right check
//! value for what it holds then.
//!
//! **Crash contract,** for any event:
//!
//! - No panic, and `read` returns. It asks for names of ENV-1 and `content-type` alone, and for none of them twice. There are
//!   34, so it can't ask for more. For an event without any of the fields, it asks for 22 at most.
//! - It never asks for CloudEvents' own `sequence` and `sequencetype`, and gives the same result with them.
//! - The result is the one that ENV-3 gives, with the first reason that applies. A numbered event has the number, the run, the source,
//!   the identifier, the type and the key of the event's properties, and says whether it closes its run.
//! - A value as a string and the same value as bytes give the same result.
//! - With the right check value put in, the result is still the one of ENV-3. So the fuzzer also gets to what comes behind that check.
//! - The right check value with capital letters, or with a zero more or less in front, is a wrong one.
//! - If one byte of a covered field changes in an event with the right check value and a number, it no longer has a number.
//!
//! **Not checked:** how long a read takes, how often it passes over a value, and that it doesn't allocate (ENV-6). What a program does
//! that gives other values for the same name. And a mistake in the reading of the page that both readings share.
//!
//! From this package's folder, for five minutes:
//!
//! ```sh
//! cargo fuzz run --sanitizer none fuzz_envelopes_read -- -max_total_time=300
//! ```
//!
//! A run needs no seeds and no dictionary: without them it reaches every line of the crate that `read` can reach. Without a sanitizer, the
//! repository's own stable toolchain is enough, and the crate forbids unsafe code.
#![no_main]

use std::collections::HashSet;

use libfuzzer_sys::fuzz_target;
use spruit_envelopes::{Envelope, EnvelopeFailure, Property, read};
use spruit_envelopes_fuzz::event::{CONTENT_TYPE, Event, FIELDS, PREFIXES, Value};
use spruit_envelopes_fuzz::rules::{COVERED, Outcome, crc32c, outcome};
use spruit_envelopes_fuzz::script::{
    Script, event_with_the_number_alone, other_cloud_event, seal, sound_event,
};

/// The most names for an event that has none of the fields.
const NAMES_WITHOUT_FIELDS: usize = 22;

type Find<'f, 'e> = &'f mut dyn FnMut(&str) -> Property<'e>;

/// The product, or a reader with a fault that the checks have to notice.
type Reader = for<'e> fn(Option<&str>, Find<'_, 'e>) -> Envelope<'e>;

/// Which byte to change in an event with the right check value and a number, and how.
struct Damage {
    field: usize,
    place: usize,
    change: u8,
}

/// Reads an event, and checks what the reader asked for.
fn read_with(reader: Reader, event: &Event) -> Result<Outcome, String> {
    let mut asked = Vec::new();
    let envelope = reader(event.content_type.as_deref(), &mut |name| {
        asked.push(name.to_owned());
        event.property(name)
    });
    let is_known = |name: &String| {
        let field = PREFIXES.iter().find_map(|prefix| name.strip_prefix(prefix));
        name == CONTENT_TYPE || field.is_some_and(|field| FIELDS.contains(&field))
    };
    if !asked.iter().all(is_known) {
        return Err(format!("a name that is no field: {asked:?}"));
    }
    if asked.iter().collect::<HashSet<_>>().len() != asked.len() {
        return Err(format!("a name twice: {asked:?}"));
    }
    let has_no_field = FIELDS.iter().all(|field| event.names_of(field).is_empty());
    if has_no_field && asked.len() > NAMES_WITHOUT_FIELDS {
        return Err(format!("{} names for an event without fields", asked.len()));
    }
    Ok(envelope.into())
}

/// Checks an event as it is, with each string as bytes, and with a string for all bytes that are one.
fn check_result(reader: Reader, event: &Event) -> Result<Outcome, String> {
    let result = read_with(reader, event)?;
    let expected = outcome(event);
    if result != expected {
        return Err(format!("{result:?} and not {expected:?}: {event:?}"));
    }
    for same in [event.in_bytes(), event.in_texts()] {
        let other = read_with(reader, &same)?;
        if other != result {
            return Err(format!("{result:?}, but {other:?} for {same:?}"));
        }
    }
    Ok(result)
}

/// Checks an event as it is, then with the right check value, with that value in another spelling, and then with one wrong byte if it has a number.
fn check(reader: Reader, event: &Event, damage: &Damage) -> Result<(), String> {
    check_result(reader, event)?;
    let mut sealed = event.clone();
    seal(&mut sealed);
    check_respelled(reader, &sealed, damage)?;
    match check_result(reader, &sealed)? {
        Outcome::Numbered { .. } => check_damaged(reader, &sealed, damage),
        Outcome::Failed(_) | Outcome::OtherCloudEvent { .. } | Outcome::Ordinary => Ok(()),
    }
}

/// The right number in another spelling is no right check value.
fn check_respelled(reader: Reader, sealed: &Event, damage: &Damage) -> Result<(), String> {
    let name = &sealed.names_of("spruitcheck")[0];
    let check = sealed.get(name).and_then(Value::text);
    let digits = &check.expect("it was just put in")[2..];
    let respelled = match damage.place % 3 {
        0 => digits.to_ascii_uppercase(),
        1 => digits.strip_prefix('0').unwrap_or(digits).to_owned(),
        _ => format!("0{digits}"),
    };
    // Without a letter or a zero in front, the first two change nothing.
    let respelled = if respelled == digits {
        format!("0{digits}")
    } else {
        respelled
    };
    let mut event = sealed.clone();
    event.set(name, Value::Text(format!("1-{respelled}")));
    check_result(reader, &event).map(drop)
}

/// A CRC finds every change within one byte.
fn check_damaged(reader: Reader, event: &Event, damage: &Damage) -> Result<(), String> {
    let names: Vec<_> = COVERED
        .iter()
        .flat_map(|field| event.names_of(field))
        .collect();
    let name = &names[damage.field % names.len()];
    let value = event.get(name).and_then(Value::bytes);
    let mut bytes = value.expect("a numbered event has texts").to_vec();
    let place = damage.place % bytes.len();
    bytes[place] ^= damage.change;
    let mut damaged = event.clone();
    damaged.set(name, Value::Bytes(bytes));
    match check_result(reader, &damaged)? {
        Outcome::Numbered { .. } => Err(format!("a number in spite of a wrong byte: {damaged:?}")),
        Outcome::Failed(_) | Outcome::OtherCloudEvent { .. } | Outcome::Ordinary => Ok(()),
    }
}

/// The example of `spec/envelopes.md`, with the check value that stands there.
fn example() -> Event {
    let mut event = Event::default();
    for (field, text) in [
        ("specversion", "1.0"),
        ("type", "com.example.reading"),
        ("source", "/plant-7/line-2"),
        (
            "id",
            "0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001",
        ),
        ("partitionkey", "pump-é"),
        ("spruitnumber", "00000000000000000001"),
        ("spruitrun", "0f8c1b6e5d2a47939e10c4b7a6f3d852"),
        ("spruitconfirmed", "00000000000000000000"),
        (
            "spruitended",
            "all;b7e4419d02c85f6aa3317c0e9bd64f28,41,44,42-42,44-44",
        ),
        ("spruitcheck", "1-ad17421c"),
    ] {
        event.set(
            &format!("cloudEvents:{field}"),
            Value::Text(text.to_owned()),
        );
    }
    event
}

/// The example with another text in one field, and with the right check value for it.
fn example_with(field: &str, text: &str) -> Event {
    let mut event = example();
    event.set(
        &format!("cloudEvents:{field}"),
        Value::Text(text.to_owned()),
    );
    seal(&mut event);
    event
}

/// The longest text of ENV-4: eight runs with 16 ranges each, and numbers of 19 digits.
fn longest_ended() -> String {
    let first = 10_u64.pow(18);
    let run = |name: u64| {
        let ranges = (0..16).map(|index| first + 1 + 2 * index);
        let ranges: String = ranges.map(|number| format!(",{number}-{number}")).collect();
        format!(";{name:032x},{first},{}{ranges}", first + 31)
    };
    format!("more{}", (1..=8).map(run).collect::<String>())
}

/// The four fields without a limit of their own (ENV-6), each with a length that is 0 if it is cut to 16 bits. The fuzzer can't make such
/// a value.
fn check_long_values() {
    let long = "s".repeat(1 << 16);
    for field in ["type", "source", "id", "partitionkey"] {
        let numbered = check_result(read_all, &example_with(field, &long));
        let is_numbered = matches!(numbered, Ok(Outcome::Numbered { .. }));
        assert!(is_numbered, "a long {field} in a numbered event");
        let mut other = other_cloud_event("cloudEvents:");
        other.set(&format!("cloudEvents:{field}"), Value::Text(long.clone()));
        let other = check_result(read_all, &other);
        let is_other = matches!(other, Ok(Outcome::OtherCloudEvent { .. }));
        assert!(is_other, "a long {field} in another CloudEvent");
    }
}

/// The five fields with only one possible length (ENV-6), each with 65,536 bytes too many. If that length is cut to 16 bits, it is the
/// right one, and the rest of the text can still be taken for a good value. The fuzzer can't make such a value.
fn check_lengths_beyond_16_bits() {
    let zeros = "0".repeat(1 << 16);
    let run = "0f8c1b6e5d2a47939e10c4b7a6f3d852";
    for (field, text) in [
        ("spruitnumber", format!("{zeros}00000000000000000001")),
        ("spruitconfirmed", format!("{zeros}00000000000000000000")),
        ("spruitrun", format!("{zeros}{run}")),
        ("spruitclosing", format!("true{zeros}")),
    ] {
        let result = check_result(read_all, &example_with(field, &text));
        let is_wrong = result == Ok(Outcome::Failed(EnvelopeFailure::WrongForm));
        assert!(is_wrong, "65,536 bytes too many in {field}");
    }
    let mut event = example();
    event.set(
        "cloudEvents:spruitcheck",
        Value::Text(format!("1-{zeros}ad17421c")),
    );
    let result = check_result(read_all, &event);
    let is_wrong = result == Ok(Outcome::Failed(EnvelopeFailure::WrongCheckValue));
    assert!(is_wrong, "65,536 bytes too many in spruitcheck");
}

/// Shows that both readings are right about events whose results are known, and that the checks notice a faulty reader. Otherwise a
/// target that checks nothing would pass, and nobody would see it.
fn check_the_target() {
    assert_eq!(crc32c(b"123456789"), 0xE306_9283);
    let numbered = Outcome::Numbered {
        event_type: "com.example.reading".to_owned(),
        source: "/plant-7/line-2".to_owned(),
        id: "0f8c1b6e5d2a47939e10c4b7a6f3d852-00000000000000000001".to_owned(),
        run: "0f8c1b6e5d2a47939e10c4b7a6f3d852".to_owned(),
        number: 1,
        partition_key: Some("pump-é".to_owned()),
        is_closing: false,
    };
    let longest = longest_ended();
    assert_eq!(longest.len(), 5_708);
    let mut wrong_check = example();
    wrong_check.set(
        "cloudEvents:spruitcheck",
        Value::Text("1-ad17421d".to_owned()),
    );
    let mut twice = example();
    twice.set("ce_id", Value::NotText);
    let mut structured = example();
    structured.content_type = Some("\tApplication/CloudEvents".to_owned());
    let two = || Value::Text("00000000000000000002".to_owned());
    let mut with_a_sequence = example();
    with_a_sequence.set("cloudEvents:sequence", two());
    let mut with_a_sequence_twice = with_a_sequence.clone();
    with_a_sequence_twice.set("ce_sequence", Value::NotText);
    let mut sequence_for_the_number = with_a_sequence.clone();
    sequence_for_the_number.remove("cloudEvents:spruitnumber");
    let failed = Outcome::Failed;
    for (event, expected) in [
        (example(), numbered.clone()),
        (with_a_sequence, numbered.clone()),
        (with_a_sequence_twice, numbered.clone()),
        (
            sequence_for_the_number,
            failed(EnvelopeFailure::MissingField),
        ),
        (example_with("spruitended", &longest), numbered),
        (wrong_check, failed(EnvelopeFailure::WrongCheckValue)),
        (twice, failed(EnvelopeFailure::TwoPrefixes)),
        (
            example_with("spruitnumber", "00000000000000000002"),
            failed(EnvelopeFailure::WrongForm),
        ),
        (structured, Outcome::Ordinary),
        (Event::default(), Outcome::Ordinary),
    ] {
        assert_eq!(check_result(read_all, &event), Ok(expected));
    }
    check_long_values();
    check_lengths_beyond_16_bits();
    let damage = Damage {
        field: 0,
        place: 0,
        change: 1,
    };
    for prefix in PREFIXES {
        assert_eq!(check(read_all, &sound_event(prefix), &damage), Ok(()));
        // The maker of events has to leave none of Spruit's own fields in it.
        let result = check_result(read_all, &other_cloud_event(prefix));
        assert!(matches!(result, Ok(Outcome::OtherCloudEvent { .. })));
        let result = check_result(read_all, &event_with_the_number_alone(prefix));
        assert_eq!(result, Ok(failed(EnvelopeFailure::MissingField)));
    }
    let faulty: [(Reader, &str); 7] = [
        (|_, _| Envelope::Ordinary, "sees no field"),
        (asks_twice, "asks twice"),
        (takes_no_bytes, "takes no bytes"),
        (asks_for_the_body, "asks for another name"),
        (asks_for_sequence, "asks for `sequence`"),
        (takes_sequence, "takes `sequence` for the number"),
        (confuses_reasons, "gives another reason"),
    ];
    for (reader, fault) in faulty {
        let result = check(reader, &example(), &damage);
        assert!(result.is_err(), "not noticed: a reader that {fault}");
    }
}

fn read_all<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    read(content_type, find)
}

fn asks_twice<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    let _ = find(CONTENT_TYPE);
    read(content_type, find)
}

fn takes_no_bytes<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    read(content_type, |name| match find(name) {
        Property::Bytes(_) => Property::NotText,
        other @ (Property::Absent | Property::Text(_) | Property::NotText) => other,
    })
}

fn asks_for_the_body<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    let _ = find("body");
    read(content_type, find)
}

fn asks_for_sequence<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    let _ = find("ce_sequence");
    read(content_type, find)
}

fn takes_sequence<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    read(content_type, |name| {
        find(&name.replace("spruitnumber", "sequence"))
    })
}

fn confuses_reasons<'e>(content_type: Option<&str>, find: Find<'_, 'e>) -> Envelope<'e> {
    match read(content_type, find) {
        Envelope::Failed(EnvelopeFailure::WrongCheckValue) => {
            Envelope::Failed(EnvelopeFailure::WrongForm)
        }
        other => other,
    }
}

fuzz_target!(
    init: check_the_target(),
    |input: &[u8]| {
        let mut script = Script::new(input);
        let damage = Damage {
            field: script.below(COVERED.len()),
            place: script.place(1 << 16),
            // Never 0, which would change nothing.
            change: script.byte().max(1),
        };
        if let Err(fault) = check(read_all, &script.event(), &damage) {
            panic!("{fault}");
        }
    }
);
