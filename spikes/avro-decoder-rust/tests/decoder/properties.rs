//! Property tests: random records decode to what was written, whichever encoder wrote them;
//! random damage to valid files never makes either reader path panic, and each path ends at the
//! end of the file or with a typed error.
//!
//! The damage tests change files written by the hand encoder, whose bytes depend only on the
//! generated values, so a damage offset hits the same byte when proptest replays a case from its
//! seed (with the same `flate2` version). Files written by `apache-avro` can differ between runs
//! in the order of map entries (see `support`).

use std::collections::BTreeMap;

use avro_decoder_spike::{FileReader, Limits, SchemaForm, read_file};
use proptest::prelude::*;

use crate::batches::compare_readers;
use crate::support::{
    Gen, GenRecord, OwnedRecord, TestCodec, append_empty_block, assert_records_equal, decode_avro,
    decode_ours, expected, write_capture, write_capture_by_hand,
};

fn double() -> impl Strategy<Value = f64> {
    prop_oneof![
        any::<f64>(),
        Just(f64::NAN),
        Just(-0.0),
        Just(f64::INFINITY),
        Just(f64::NEG_INFINITY),
        any::<u64>().prop_map(f64::from_bits),
    ]
}

fn value(form: SchemaForm) -> BoxedStrategy<Gen> {
    let common = prop_oneof![
        any::<i64>().prop_map(Gen::Long),
        double().prop_map(Gen::Double),
        ".{0,12}".prop_map(Gen::Str),
        prop::collection::vec(any::<u8>(), 0..16).prop_map(Gen::Bytes),
    ];
    match form {
        SchemaForm::Documented => common.boxed(),
        SchemaForm::Observed => prop_oneof![4 => common, 1 => Just(Gen::Null)].boxed(),
    }
}

fn system_value() -> BoxedStrategy<Gen> {
    value(SchemaForm::Documented)
}

/// Map entries with unique keys, in key order.
fn entries(value: BoxedStrategy<Gen>) -> impl Strategy<Value = Vec<(String, Gen)>> {
    prop::collection::btree_map(".{0,10}", value, 0..6)
        .prop_map(|map: BTreeMap<String, Gen>| map.into_iter().collect())
}

fn record(form: SchemaForm) -> impl Strategy<Value = GenRecord> {
    (
        any::<i64>(),
        "[0-9]{0,12}",
        ".{0,24}",
        entries(system_value()),
        entries(value(form)),
        prop::option::of(prop::collection::vec(any::<u8>(), 0..64)),
    )
        .prop_map(
            |(sequence_number, offset, enqueued_time_utc, system_properties, properties, body)| {
                GenRecord {
                    sequence_number,
                    offset,
                    enqueued_time_utc,
                    system_properties,
                    properties,
                    body,
                }
            },
        )
}

fn form() -> impl Strategy<Value = SchemaForm> {
    prop_oneof![Just(SchemaForm::Documented), Just(SchemaForm::Observed)]
}

fn codec() -> impl Strategy<Value = TestCodec> {
    prop_oneof![Just(TestCodec::Null), Just(TestCodec::Deflate)]
}

/// A file: form, codec, records and how many records go in each block.
fn file_parts() -> impl Strategy<Value = (SchemaForm, TestCodec, Vec<GenRecord>, Option<usize>)> {
    (form(), codec()).prop_flat_map(|(form, codec)| {
        (
            Just(form),
            Just(codec),
            prop::collection::vec(record(form), 0..12),
            prop::option::of(1usize..5),
        )
    })
}

proptest! {
    /// Random records decode to what was written, and the same as `apache-avro` reads them.
    ///
    /// **What this proves:** for files of either expected schema and either codec, the
    /// specialised reader returns every record and every field as written, and agrees with the
    /// library, both for a file the library writes and for the same records written by the hand
    /// encoder. Agreement is on unique map keys only: the library keeps one entry per key.
    ///
    /// **Why random inputs matter:** the hand-written cases use a few chosen values; random
    /// records reach odd doubles, empty and non-ASCII strings, empty maps and bodies, and block
    /// boundaries at every record count.
    ///
    /// **Parameters:** the schema form and codec; 0 to 11 records, each with any `i64` sequence
    /// number, an `Offset` of 0 to 12 digits, an `EnqueuedTimeUtc` of 0 to 24 characters, 0 to 5
    /// system and 0 to 5 application properties of every value kind (`null` in the observed form
    /// only), and a body of 0 to 63 bytes or `null`; a block after every 1 to 4 records, or one
    /// block.
    #[test]
    fn random_records_round_trip((form, codec, records, per_block) in file_parts()) {
        let written: Vec<OwnedRecord> = records.iter().map(|r| expected(r, form)).collect();
        let mut by_library = write_capture(form, codec, &records, per_block);
        if records.is_empty() {
            // The library writes no block then, and a file needs one.
            append_empty_block(&mut by_library, codec);
        }
        for (writer, file) in [
            ("apache-avro", by_library),
            ("hand encoder", write_capture_by_hand(form, codec, &records, per_block)),
        ] {
            let ours = decode_ours(&file, Limits::default()).unwrap();
            assert_records_equal(&ours, &written, &format!("{writer}: against what was written"));
            assert_records_equal(&ours, &decode_avro(&file), &format!("{writer}: against apache-avro"));
        }
    }
}

#[derive(Debug, Clone)]
enum Damage {
    Flip(prop::sample::Index, u8),
    Truncate(prop::sample::Index),
    Insert(prop::sample::Index, u8),
    Remove(prop::sample::Index),
}

fn damage() -> impl Strategy<Value = Damage> {
    prop_oneof![
        4 => (any::<prop::sample::Index>(), 1u8..).prop_map(|(i, x)| Damage::Flip(i, x)),
        1 => any::<prop::sample::Index>().prop_map(Damage::Truncate),
        1 => (any::<prop::sample::Index>(), any::<u8>()).prop_map(|(i, b)| Damage::Insert(i, b)),
        1 => any::<prop::sample::Index>().prop_map(Damage::Remove),
    ]
}

fn apply(file: &mut Vec<u8>, damage: &Damage) {
    if file.is_empty() {
        return;
    }
    match damage {
        Damage::Flip(i, x) => {
            let at = i.index(file.len());
            file[at] ^= x;
        }
        Damage::Truncate(i) => file.truncate(i.index(file.len())),
        Damage::Insert(i, b) => file.insert(i.index(file.len()), *b),
        Damage::Remove(i) => {
            file.remove(i.index(file.len()));
        }
    }
}

/// A damaged file, from the hand encoder so that its bytes are the same on every run.
fn damaged_file(
    (form, codec, records, per_block): &(SchemaForm, TestCodec, Vec<GenRecord>, Option<usize>),
    damages: &[Damage],
) -> Vec<u8> {
    let mut file = write_capture_by_hand(*form, *codec, records, *per_block);
    for d in damages {
        apply(&mut file, d);
    }
    file
}

/// Where reading a damaged file ended.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
enum Outcome {
    HeaderRefused,
    CaptureClean,
    CaptureError,
    GenericClean,
    GenericError,
}

/// More generic values than any damaged file here can hold: reaching it means the generic reader
/// did not stop.
const GENERIC_VALUES_CAP: usize = 1_000_000;

/// Reads everything `read_file` gives, through either path, until the end of the file or the
/// first error. A property map that was accepted with its record must iterate without error.
fn read_everything(file: &[u8]) -> Outcome {
    match read_file(file, Limits::default()) {
        Err(_) => Outcome::HeaderRefused,
        Ok(FileReader::Capture(mut reader)) => read_capture(&mut reader),
        Ok(FileReader::Generic(reader)) => {
            let mut values = 0;
            for value in reader {
                if value.is_err() {
                    return Outcome::GenericError;
                }
                values += 1;
                assert!(
                    values < GENERIC_VALUES_CAP,
                    "the generic reader did not stop"
                );
            }
            Outcome::GenericClean
        }
    }
}

fn read_capture(reader: &mut avro_decoder_spike::ContainerReader<'_>) -> Outcome {
    loop {
        let block = match reader.next_block() {
            Ok(Some(block)) => block,
            Ok(None) => return Outcome::CaptureClean,
            Err(_) => return Outcome::CaptureError,
        };
        for record in block.records() {
            let Ok(record) = record else {
                return Outcome::CaptureError;
            };
            for map in [&record.system_properties, &record.properties] {
                for entry in map {
                    entry.unwrap();
                }
            }
        }
    }
}

/// The damage test below is only worth something if damaged files get past the header, take
/// both readers, and sometimes still decode. This runs 2000 damaged files from a fixed seed and
/// checks that each outcome is reached.
#[test]
fn damage_reaches_every_outcome() {
    use proptest::strategy::ValueTree;
    use proptest::test_runner::TestRunner;
    let mut runner = TestRunner::deterministic();
    let strategy = (file_parts(), prop::collection::vec(damage(), 1..4));
    let mut seen = BTreeMap::new();
    let mut events_before_an_error = 0;
    for _ in 0..2000 {
        let (parts, damages) = strategy.new_tree(&mut runner).unwrap().current();
        let file = damaged_file(&parts, &damages);
        if let (1.., true) = compare_readers(&file, Limits::default(), 3) {
            events_before_an_error += 1;
        }
        *seen
            .entry(format!("{:?}", read_everything(&file)))
            .or_insert(0) += 1;
    }
    for outcome in [
        Outcome::HeaderRefused,
        Outcome::CaptureClean,
        Outcome::CaptureError,
        Outcome::GenericClean,
        Outcome::GenericError,
    ] {
        assert!(
            seen.contains_key(&format!("{outcome:?}")),
            "{outcome:?} never seen: {seen:?}"
        );
    }
    assert!(
        events_before_an_error > 100,
        "only {events_before_an_error}"
    );
    println!("outcomes of 2000 damaged files: {seen:?}");
}

proptest! {
    #![proptest_config(ProptestConfig::with_cases(2000))]

    /// Damaged files never make either reader path panic or run on.
    ///
    /// **What this proves:** whatever the damage, `read_file` and both readers return a typed
    /// error or read to the end of the file: no panic, no index out of bounds, no overflow, and
    /// the generic reader stops. Every property map the specialised reader accepts with its
    /// record iterates without error.
    ///
    /// **Why random inputs matter:** the malformed-file tests break one chosen field each;
    /// random damage breaks fields no one thought of, several at once, and reaches the generic
    /// path when it changes the schema text into another valid schema.
    ///
    /// **Parameters:** a valid file as in `random_records_round_trip`, written by the hand
    /// encoder, then 1 to 3 changes at random offsets: a byte XORed with 1 to 255 (weight 4), the
    /// file cut short, a random byte inserted, or a byte removed (weight 1 each).
    #[test]
    fn damaged_files_never_panic(
        parts in file_parts(),
        damages in prop::collection::vec(damage(), 1..4),
    ) {
        read_everything(&damaged_file(&parts, &damages));
    }

    /// The batch reader and the record reader agree on damaged files.
    ///
    /// **What this shows:** on the files tried, both give the same events, and end with the same error at the same
    /// place or both at the end of the file, at the batch size tried.
    ///
    /// **Why random inputs matter:** a fault can fall anywhere: in a batch's first or last event,
    /// between two batches of one block, or in a later block.
    ///
    /// **Parameters:** a file as in `random_records_round_trip`, with 0 to 3 changes as in
    /// `damaged_files_never_panic`, batches of at most 1 to 5 events, and a limit of 2 to 7 entries
    /// in a map, which some of the files' maps go over.
    #[test]
    fn batches_and_records_agree_on_damaged_files(
        parts in file_parts(),
        damages in prop::collection::vec(damage(), 0..4),
        size in 1usize..6,
        max_map_entries in 2u64..8,
    ) {
        let limits = Limits { max_map_entries, ..Limits::default() };
        compare_readers(&damaged_file(&parts, &damages), limits, size);
    }
}
