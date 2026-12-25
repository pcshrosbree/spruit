//! A file that arrives in pieces: what the decoder asks for, and that the pieces change nothing (CAP-35).

use proptest::prelude::*;

use super::stored::{MapForm, Stored, events, sample};
use super::{
    CODEC_KEY, END, MAGIC, MORE, SCHEMA_KEY, SYNC, block, count, deflate, entry, file, header,
    long, sized,
};
use crate::capture::batch::Batch;
use crate::capture::blocks::Blocks;
use crate::capture::error::{BlockError, DecodeError};
use crate::capture::header_needs::HeaderNeeds;
use crate::capture::limits::Limits;
use crate::capture::pieces::Pieces;
use crate::capture::reader::BlockReader;
use crate::capture::records::CaptureSchema;
use crate::capture::window::{Stop, Window};

/// Small enough for a test to go over each of them.
fn small_limits() -> Limits {
    Limits {
        max_metadata_entries: 3,
        max_metadata_entry_bytes: 40,
        max_block_records: 4,
        max_block_bytes: 250,
        ..Limits::default()
    }
}

/// The events, how the read ended, and how much of the file had been brought by then.
type Read = (Vec<Stored>, Result<(), BlockError>, usize);

fn read(mut source: Pieces<'_>) -> Read {
    let limits = small_limits();
    let header = match source.read_header(&limits) {
        Ok(header) => header,
        Err(error) => return (Vec::new(), Err(error.into()), source.brought()),
    };
    let mut reader = BlockReader::new(header.framing, CaptureSchema::Observed, limits);
    let mut batch = Batch::new();
    let mut found = Vec::new();
    loop {
        match source.read_block(&mut reader, &mut batch) {
            Ok(true) => found.extend(events(&batch)),
            Ok(false) => return (found, Ok(()), source.brought()),
            Err(error) => return (found, Err(error), source.brought()),
        }
    }
}

/// Checks that a file whose bytes are brought only as they are asked for is refused as the whole file is, and how many
/// had been brought by then.
fn check_refused(name: &str, input: &[u8], needed: usize) {
    let (whole_events, whole, _) = read(Pieces::whole(input));
    let (events, result, brought) = read(Pieces::arriving(input, 0));
    assert!(result.is_err(), "{name}");
    assert_eq!((events, result), (whole_events, whole), "{name}");
    assert_eq!(brought, needed, "{name}");
}

/// A header up to the count of its only map block, then `rest`.
fn metadata(entries: i64, rest: &[Vec<u8>]) -> Vec<u8> {
    [MAGIC.to_vec(), long(entries), rest.concat()].concat()
}

/// A map block that gives its size is such an input: bytes after it are there, and are not its own.
#[test]
fn a_look_at_an_input_ends_where_the_input_does() {
    let window = Window::whole(&[MORE, 0, 0]);
    assert_eq!(window.long(0, 3), Ok((0, 2)));
    assert_eq!(window.long(0, 1), Err(Stop::Enough));
    assert_eq!(window.bytes(0, 2, 2), Ok(&[MORE, 0][..]));
    assert_eq!(window.bytes(0, 3, 2), Err(Stop::Enough));
    // One that starts later in the file: its end is a place too, and not a length.
    let window = Window::whole(&[9, 9, MORE, 0, 0]);
    assert_eq!(window.long(2, 4), Ok((0, 4)));
    assert_eq!(window.long(2, 3), Err(Stop::Enough));
    assert_eq!(window.bytes(2, 2, 4), Ok(&[MORE, 0][..]));
    assert_eq!(window.bytes(2, 3, 4), Err(Stop::Enough));
}

/// The rest of the item would end after the greatest place that there is.
#[test]
fn an_item_cut_short_at_the_end_of_the_longest_file_is_enough() {
    const END: usize = usize::MAX;
    let window = Window::part(&[0, MORE], END - 2, END);
    assert_eq!(window.bytes(END - 1, 16, END), Err(Stop::Enough));
    assert_eq!(window.long(END - 1, END), Err(Stop::Enough));
}

/// More than enough bytes to go on with, none of which may be asked for.
fn more() -> Vec<u8> {
    vec![2; 300]
}

/// In each file, the last byte before `more` is the first one that shows the fault.
#[test]
fn nothing_after_a_fault_in_the_header_is_asked_for() {
    let schema = || entry(SCHEMA_KEY, b"{}");
    let codec = || entry(CODEC_KEY, b"null");
    let too_large = [vec![MORE; 9], vec![2]].concat();
    for (name, input) in [
        ("other magic bytes", b"Obj\x02".to_vec()),
        ("a count of too many bits", [MAGIC, &too_large].concat()),
        ("a count over the limit", metadata(4, &[])),
        ("the lowest count", metadata(i64::MIN, &[])),
        ("a negative size", metadata(-1, &[long(-1)])),
        ("a size over the file", metadata(-1, &[long(9999)])),
        ("more entries than fit", metadata(-3, &[long(5)])),
        ("a negative length", metadata(1, &[long(-1)])),
        ("a length over the file", metadata(1, &[long(9999)])),
        ("a length over the limit", metadata(1, &[long(41)])),
        (
            "a length over its block",
            metadata(-1, &[long(3), sized(b"k"), long(1)]),
        ),
        (
            "a length one over its block",
            metadata(-1, &[long(4), sized(b"k"), long(2)]),
        ),
        (
            "a number that goes on after its block",
            metadata(-1, &[long(3), sized(b"k"), vec![MORE]]),
        ),
        ("a key that is not UTF-8", metadata(1, &[sized(&[0xff])])),
        (
            "a value's length over the limit",
            metadata(1, &[sized(b"k"), long(41)]),
        ),
        ("two schemas", metadata(3, &[schema(), schema()])),
        ("two codecs", metadata(3, &[codec(), codec()])),
        (
            "a block shorter than its size",
            metadata(-1, &[long(5), entry(b"k", b"v")]),
        ),
        (
            "two blocks over the limit",
            metadata(2, &[schema(), codec(), long(2)]),
        ),
        ("no schema", metadata(1, &[codec(), vec![END]])),
        ("no metadata", metadata(0, &[])),
        (
            "a schema that is not UTF-8",
            metadata(1, &[entry(SCHEMA_KEY, &[0xff]), vec![END]]),
        ),
        (
            "an unknown codec",
            metadata(2, &[schema(), entry(CODEC_KEY, b"snappy"), vec![END]]),
        ),
    ] {
        check_refused(name, &[input.clone(), more()].concat(), input.len());
    }
}

/// The number itself shows no fault: the file is too short for what it announces.
#[test]
fn nothing_after_a_number_that_the_file_is_too_short_for_is_asked_for() {
    for (name, input) in [
        ("more entries than the file has room for", metadata(3, &[])),
        ("a key", metadata(1, &[long(5)])),
        ("a block's size", metadata(-1, &[long(5)])),
    ] {
        check_refused(name, &[input.clone(), vec![2; 4]].concat(), input.len());
    }
}

/// A block shows that its marker is wrong only at the marker, and that its data is only then.
#[test]
fn nothing_after_a_fault_in_a_blocks_two_numbers_is_asked_for() {
    let start = file(b"null", &[block(1, &sample(1).record(MapForm::Plain))]);
    let too_large = [vec![MORE; 9], vec![2]].concat();
    for (name, framing) in [
        ("a count of too many bits", too_large.clone()),
        ("a negative count", long(-1)),
        ("a count over the limit", long(5)),
        ("a size of too many bits", [long(1), too_large].concat()),
        ("a negative size", [long(1), long(-1)].concat()),
        ("a size over the file", [long(1), long(9999)].concat()),
        ("a size over the limit", [long(1), long(251)].concat()),
    ] {
        let input = [start.clone(), framing].concat();
        check_refused(name, &[input.clone(), more()].concat(), input.len());
    }
}

/// The limits would let the size through, and the file has one byte too few for it.
#[test]
fn nothing_after_a_size_that_the_file_is_too_short_for_is_asked_for() {
    let start = file(b"null", &[block(1, &sample(1).record(MapForm::Plain))]);
    let input = [start, long(1), long(5)].concat();
    let name = "a size of 5 with 4 bytes left";
    check_refused(name, &[input.clone(), vec![2; 4]].concat(), input.len());
}

/// The marker shows it, and nothing behind it is needed for that.
#[test]
fn nothing_after_a_wrong_marker_is_asked_for() {
    let mut input = file(b"null", &[block(1, &sample(1).record(MapForm::Plain))]);
    *input.last_mut().unwrap() ^= 1;
    check_refused(
        "a wrong marker",
        &[input.clone(), more()].concat(),
        input.len(),
    );
}

/// The end of the file is the fault, so all of it is asked for, and no more.
#[test]
fn a_file_that_is_cut_short_is_asked_for_to_its_end() {
    let whole = file(b"null", &[block(1, &sample(1).record(MapForm::Plain))]);
    let empty = file(b"null", &[]);
    let in_a_number = [&empty[..], &[MORE]].concat();
    for (name, input) in [
        ("no bytes", &[][..]),
        ("in the magic bytes", &whole[..3]),
        ("after the magic bytes", &whole[..4]),
        ("in the header's first number", b"Obj\x01\x80"),
        ("in the header's marker", &whole[..empty.len() - 1]),
        ("before the first block", &whole[..empty.len()]),
        ("in the block's first number", &in_a_number),
        ("in the block's marker", &whole[..whole.len() - 1]),
    ] {
        check_refused(name, input, input.len());
    }
}

/// What is asked for ends with an item, or with the byte that shows whether a number goes on. So a header makes a source bring,
/// and hold, one item more than has been read, and not what its counts and lengths add up to.
#[test]
fn a_header_is_asked_for_item_by_item() {
    let long_value = [b'v'; 40];
    let input = header(&[entry(b"key", &long_value), entry(SCHEMA_KEY, b"{}")]);
    let mut needs = HeaderNeeds::new(&small_limits());
    let mut asked = Vec::new();
    let mut there = 0;
    while let Some(end) = needs.next(Window::part(&input[..there], 0, input.len())) {
        asked.push(end - there);
        there = end;
    }
    // The magic bytes and the count; two entries, each a length and its bytes twice; the map's end and the marker.
    assert_eq!(asked, [4, 1, 1, 3, 1, 40, 1, 11, 1, 2, 1, 16]);
    assert_eq!(there, input.len());
}

/// Its size has two bytes, each asked for alone. The first one says that another follows.
#[test]
fn a_block_is_asked_for_after_its_two_numbers() {
    let data = [0; 100];
    let empty = file(b"null", &[]);
    let input = file(b"null", &[block(1, &data)]);
    let limits = small_limits();
    let read = Pieces::whole(&input).read_header(&limits).unwrap();
    let blocks = Blocks::new(read.framing, limits);
    let start = empty.len();
    let mut asked = Vec::new();
    let mut there = start;
    while let Some(end) = blocks.needs(Window::part(&input[start..there], start, input.len())) {
        asked.push(end - there);
        there = end;
    }
    assert_eq!(asked, [1, 1, 1, 116]);
}

/// Whoever drives the decoder has not brought what it asks for. That is the driver's fault, but it must not look like a file
/// that is read to its end.
#[test]
fn only_the_end_of_the_file_is_its_end() {
    let input = file(b"null", &[block(0, b""), block(0, b"")]);
    let limits = small_limits();
    let header = Pieces::whole(&input).read_header(&limits).unwrap();
    let mut blocks = Blocks::new(header.framing, limits);
    let first = blocks.read(Window::whole(&input)).unwrap().unwrap();
    let after = first.after;
    blocks.pass(after);
    let second = blocks.offset();
    // One that ends before the block, too.
    let short = Window::part(&input[..second - 1], 0, input.len());
    assert_eq!(blocks.needs(short), Some(second + 1));
    let window = Window::part(&input[..second], 0, input.len());
    assert_eq!(blocks.needs(window), Some(second + 1));
    let error = blocks.read(window).unwrap_err();
    assert_eq!(
        error,
        DecodeError::Truncated {
            offset: second,
            end: input.len(),
            what: "block record count"
        }
    );
    let after = blocks.read(Window::whole(&input)).unwrap().unwrap().after;
    blocks.pass(after);
    // At the end of the file, nothing is needed, whatever the window has.
    let short = Window::part(&input[..input.len() - 1], 0, input.len());
    assert_eq!(blocks.needs(short), None);
    assert!(blocks.read(short).unwrap().is_none());
}

/// A file with every part that the framing has: one map block, or two of which one gives its size, and either codec.
fn form(sized_map: bool, packed: bool, blocks: usize) -> Vec<u8> {
    let schema = entry(SCHEMA_KEY, b"{}");
    let codec = entry(CODEC_KEY, if packed { b"deflate" } else { b"null" });
    let mut input = MAGIC.to_vec();
    if sized_map {
        input.extend([long(-1), sized(&schema), long(1), codec].concat());
    } else {
        input.extend([long(2), schema, codec].concat());
    }
    input.push(END);
    input.extend(SYNC);
    for number in 1..=blocks {
        let records = [2 * number, 2 * number + 1]
            .map(|number| sample(count(number)).record(MapForm::Plain))
            .concat();
        let data = if packed { deflate(&records) } else { records };
        input.extend(block(2, &data));
    }
    input
}

/// So that the damage of the test below falls on files that are read to their last event.
#[test]
fn each_form_without_damage_gives_all_events() {
    let events: Vec<_> = (2..=7).map(sample).collect();
    for (sized_map, packed) in [(false, false), (false, true), (true, false), (true, true)] {
        let input = form(sized_map, packed, 3);
        let (found, result, _) = read(Pieces::arriving(&input, 0));
        assert_eq!((&found, result), (&events, Ok(())), "{sized_map} {packed}");
    }
}

proptest! {
    /// How a file arrives changes nothing.
    ///
    /// **What this checks:** for a damaged file, the decoder gives the same events and the same error from a source that
    /// brings only what is asked for, from one that reads ahead, and from one that brings one byte at a time, as from the
    /// whole file. The second look at the
    /// framing, which says how much is needed, agrees with the parsing: if it stopped too early, the parsing would miss
    /// bytes.
    ///
    /// **Why random inputs matter:** the two know the same grammar twice. An example shows that they agree on one fault, and
    /// nobody thinks of all combinations.
    ///
    /// **Parameters:** `sized_map`, `packed` and `blocks`: the form of a file of up to three blocks. `changes`: 0 to
    /// 2 bytes set to a value that counts and lengths often have, or to any. Half of them fall into the header, whose
    /// numbers are few among its bytes. `cut`: where the file ends; in half of the cases it is whole. `ahead`: how far the
    /// third source reads ahead.
    #[test]
    fn a_file_in_pieces_gives_what_the_whole_file_gives(
        (sized_map, packed, blocks) in (any::<bool>(), any::<bool>(), 0..=3_usize),
        changes in prop::collection::vec(
            (
                any::<bool>(),
                any::<prop::sample::Index>(),
                prop_oneof![0..=12_u8, Just(MORE), Just(0xff), any::<u8>()],
            ),
            0..=2,
        ),
        cut in prop::option::of(any::<prop::sample::Index>()),
        ahead in 1..300_usize,
    ) {
        const HEADER: usize = 40;
        let mut input = form(sized_map, packed, blocks);
        for (in_header, place, byte) in changes {
            let place = place.index(if in_header { HEADER } else { input.len() });
            input[place] = byte;
        }
        if let Some(cut) = cut {
            input.truncate(cut.index(input.len()));
        }
        let (events, result, _) = read(Pieces::whole(&input));
        for (name, source) in [
            ("as asked for", Pieces::arriving(&input, 0)),
            ("ahead", Pieces::arriving(&input, ahead)),
            ("one by one", Pieces::one_by_one(&input)),
        ] {
            let (found, end, _) = read(source);
            prop_assert_eq!((&found, &end), (&events, &result), "{}", name);
        }
    }
}
