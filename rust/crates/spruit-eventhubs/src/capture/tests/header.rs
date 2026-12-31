//! The file's header, beside what the shared cases cover.

use proptest::prelude::*;

use super::{CODEC_KEY, MAGIC, SCHEMA_KEY, SYNC, entry, header, long, same, sources};
use crate::capture::error::DecodeError;
use crate::capture::header::{Codec, Framing, Header, SYNC_BYTES};
use crate::capture::limits::{CaptureLimitName, DecompressedBlockBytes, Limits};

const SCHEMA: &str = "\"long\"";

fn schema() -> Vec<u8> {
    entry(SCHEMA_KEY, SCHEMA.as_bytes())
}

fn codec(name: &[u8]) -> Vec<u8> {
    entry(CODEC_KEY, name)
}

fn read(input: &[u8]) -> Result<Header<'_>, DecodeError> {
    read_with(input, &Limits::default())
}

fn read_with<'f>(input: &'f [u8], limits: &Limits) -> Result<Header<'f>, DecodeError> {
    same(sources(input).map(|mut source| source.read_header(limits)))
}

#[test]
fn a_header_gives_its_schema_codec_marker_and_end() {
    let input = header(&[entry(SCHEMA_KEY, "\"é\"".as_bytes()), codec(b"deflate")]);
    let expected = Header {
        schema_json: "\"é\"",
        schema_offset: 18,
        framing: Framing {
            codec: Codec::Deflate,
            sync: SYNC,
            end: input.len(),
        },
    };
    assert_eq!(read(&[input, b"rest".to_vec()].concat()), Ok(expected));
}

#[test]
fn no_codec_and_the_codec_null_mean_the_same() {
    for entries in [vec![schema()], vec![schema(), codec(b"null")]] {
        assert_eq!(
            read(&header(&entries)).map(|h| h.framing.codec),
            Ok(Codec::Null)
        );
    }
}

/// Its value may be any bytes: only keys are text.
#[test]
fn an_unknown_metadata_key_is_passed_over_however_often_it_comes() {
    let other = entry(b"writer", &[0xff]);
    let input = header(&[other.clone(), schema(), other]);
    assert_eq!(read(&input).map(|h| h.schema_json), Ok(SCHEMA));
}

/// Empty is not the same as absent: the schema is there, and is refused later as no JSON.
#[test]
fn an_empty_schema_is_a_schema() {
    let input = header(&[entry(SCHEMA_KEY, b"")]);
    assert_eq!(read(&input).map(|h| h.schema_json), Ok(""));
}

/// Empty is not the same as absent, which would mean `null`.
#[test]
fn an_empty_codec_is_no_codec_that_there_is() {
    let input = header(&[codec(b""), schema()]);
    let refused = Err(DecodeError::UnsupportedCodec {
        offset: 17,
        name: String::new(),
    });
    assert_eq!(read(&input), refused);
}

#[test]
fn a_header_with_no_metadata_has_no_schema() {
    assert_eq!(read(&header(&[])), Err(DecodeError::MissingSchema));
}

#[test]
fn a_repeated_key_is_refused_at_the_second_key() {
    let first = header(&[schema(), codec(b"null")]);
    // Before the second key are its length, and what ends the header after the first two entries.
    let offset = first.len() - SYNC_BYTES;
    for (key, name) in [(SCHEMA_KEY, "avro.schema"), (CODEC_KEY, "avro.codec")] {
        let input = header(&[schema(), codec(b"null"), entry(key, b"")]);
        let refused = Err(DecodeError::DuplicateMetadataKey { offset, key: name });
        assert_eq!(read(&input), refused);
    }
}

/// An error keeps the start of the name only, and nothing in it that could disturb a log.
#[test]
fn an_unknown_codec_is_named_in_short_and_escaped() {
    let long_name = [b"a\n\xff\"\\".as_slice(), &[b'z'; 50]].concat();
    let input = header(&[codec(&long_name), schema()]);
    let refused = Err(DecodeError::UnsupportedCodec {
        offset: 17,
        name: format!(r#"a\n\xff\"\\{}"#, "z".repeat(27)),
    });
    assert_eq!(read(&input), refused);
}

/// `avro.schema` has eleven bytes, so the key is within this limit too.
fn eleven_bytes() -> Limits {
    Limits {
        max_metadata_entries: 2,
        max_metadata_entry_bytes: 11,
        ..Limits::default()
    }
}

#[test]
fn a_metadata_entry_may_be_as_long_as_its_limit() {
    let input = header(&[entry(SCHEMA_KEY, &[b' '; 11])]);
    assert!(read_with(&input, &eleven_bytes()).is_ok());
}

#[test]
fn a_metadata_key_or_value_over_its_limit_is_refused() {
    for (entries, offset) in [
        (vec![entry(SCHEMA_KEY, &[b' '; 12])], 17),
        (vec![entry(&[b'k'; 12], b""), schema()], 5),
        // A value that is passed over has the same limit.
        (vec![entry(b"k", &[b' '; 12]), schema()], 7),
    ] {
        let refused = Err(DecodeError::LimitExceeded {
            offset,
            limit: CaptureLimitName::MetadataEntryBytes,
            value: 11,
        });
        assert_eq!(read_with(&header(&entries), &eleven_bytes()), refused);
    }
}

/// Order: a length is compared with the bytes that are left before it is compared with its limit.
#[test]
fn a_length_past_the_end_comes_before_its_limit() {
    let input = [MAGIC.to_vec(), long(1), long(12), vec![0; 3]].concat();
    let refused = Err(DecodeError::LengthExceedsInput {
        offset: 5,
        length: 12,
        available: 3,
        what: "header metadata entry",
    });
    assert_eq!(read_with(&input, &eleven_bytes()), refused);
}

#[test]
fn metadata_may_have_as_many_entries_as_its_limit() {
    let input = header(&[schema(), entry(b"k", b"v")]);
    assert!(read_with(&input, &eleven_bytes()).is_ok());
}

#[test]
fn metadata_over_its_limit_is_refused() {
    let input = header(&[schema(), entry(b"k", b"v"), entry(b"k", b"v")]);
    let refused = Err(DecodeError::LimitExceeded {
        offset: 4,
        limit: CaptureLimitName::MetadataEntries,
        value: 2,
    });
    assert_eq!(read_with(&input, &eleven_bytes()), refused);
}

/// The .NET decoder has the same ones.
#[test]
fn the_default_limits_are_these() {
    let expected = Limits {
        max_metadata_entries: 64,
        max_metadata_entry_bytes: 65_536,
        max_block_records: 1_048_576,
        max_block_bytes: 134_217_728,
        max_decompressed_block_bytes: DecompressedBlockBytes::new(134_217_728).unwrap(),
        max_decompressed_file_bytes: 1_073_741_824,
        max_map_entries: 16_384,
        max_batch_bytes: 536_870_912,
    };
    assert_eq!(Limits::default(), expected);
}

/// The text that a user reads must not keep an old value.
#[test]
fn the_documentation_of_each_limit_gives_its_default() {
    let limits = Limits::default();
    let bytes = |value: usize| in_bytes(u64::try_from(value).unwrap());
    let expected = [
        ("MetadataEntries", in_number(limits.max_metadata_entries)),
        ("MetadataEntryBytes", bytes(limits.max_metadata_entry_bytes)),
        ("BlockRecords", in_number(limits.max_block_records)),
        ("BlockBytes", bytes(limits.max_block_bytes)),
        (
            "DecompressedBlockBytes",
            bytes(limits.max_decompressed_block_bytes.get()),
        ),
        (
            "DecompressedFileBytes",
            in_bytes(limits.max_decompressed_file_bytes),
        ),
        ("MapEntries", in_number(limits.max_map_entries)),
        ("BatchBytes", bytes(limits.max_batch_bytes)),
    ]
    .map(|(name, value)| {
        let sentence = format!("Today {value}; this can change before the first release.");
        (name.to_owned(), vec![sentence])
    });

    // Each name of the enum, with the lines of its documentation that speak of today.
    let (_, body) = include_str!("../limits.rs")
        .split_once("pub enum CaptureLimitName {")
        .unwrap();
    let mut told = Vec::new();
    let mut lines = Vec::new();
    for line in body.lines().map(str::trim).take_while(|line| *line != "}") {
        if let Some(text) = line.strip_prefix("/// ") {
            if text.to_lowercase().contains("today") {
                lines.push(text.to_owned());
            }
        } else if let Some(name) = line.strip_suffix(',') {
            told.push((name.to_owned(), std::mem::take(&mut lines)));
        }
    }
    assert_eq!(told, expected);
}

/// A number as the documentation writes it, such as `16,384`.
fn in_number(value: u64) -> String {
    let digits = value.to_string();
    let mut text = String::new();
    for (index, digit) in digits.chars().enumerate() {
        if index > 0 && (digits.len() - index).is_multiple_of(3) {
            text.push(',');
        }
        text.push(digit);
    }
    text
}

/// A number of bytes in the largest unit that divides it.
fn in_bytes(value: u64) -> String {
    let (shift, unit) = [(30, "GiB"), (20, "MiB"), (10, "KiB")]
        .into_iter()
        .find(|(shift, _)| value.is_multiple_of(1 << shift))
        .unwrap();
    format!("{} {unit}", value >> shift)
}

/// The numbers are CAP-31's, and the same as in the .NET tests.
#[test]
fn a_decompressed_blocks_limit_over_its_highest_value_is_refused() {
    for bytes in [0, 2_147_483_590] {
        assert_eq!(DecompressedBlockBytes::new(bytes).unwrap().get(), bytes);
    }
    assert_eq!(DecompressedBlockBytes::new(2_147_483_591), None);
}

/// Order: the schema's text is checked before the codec.
#[test]
fn a_schema_that_is_not_utf8_comes_before_an_unknown_codec() {
    let input = header(&[entry(SCHEMA_KEY, &[0xff]), codec(b"snappy")]);
    let refused = Err(DecodeError::InvalidUtf8 {
        offset: 18,
        what: "avro.schema",
    });
    assert_eq!(read(&input), refused);
}

/// Order: the codec is checked before the marker.
#[test]
fn an_unknown_codec_comes_before_a_marker_that_is_cut_short() {
    let mut input = header(&[schema(), codec(b"snappy")]);
    input.pop();
    let mut names = input.array_windows::<6>();
    let refused = Err(DecodeError::UnsupportedCodec {
        offset: names.position(|name| name == b"snappy").unwrap(),
        name: "snappy".to_owned(),
    });
    assert_eq!(read(&input), refused);
}

/// No part of a header can be missing without a sign: every cut is refused, as bytes that ran out.
#[test]
fn a_header_cut_anywhere_is_refused() {
    let input = header(&[schema(), codec(b"null")]);
    let marker = input.len() - SYNC_BYTES;
    for end in 0..input.len() {
        let refused = read(&input[..end]).expect_err("a header that is cut");
        #[expect(
            clippy::wildcard_enum_match_arm,
            reason = "any other error fails the test, a new one too"
        )]
        match refused {
            DecodeError::Truncated { offset, .. } if end < MAGIC.len() => assert_eq!(offset, 0),
            DecodeError::Truncated { offset, .. } if end >= marker => assert_eq!(offset, marker),
            DecodeError::Truncated { .. }
            | DecodeError::LengthExceedsInput { .. }
            | DecodeError::MapCountExceedsData { .. }
                if (MAGIC.len()..marker).contains(&end) => {}
            other => panic!("cut at {end}: {other}"),
        }
    }
}

#[test]
fn other_magic_bytes_are_refused() {
    for other in [b"obj\x01", b"OBj\x01", b"ObJ\x01", b"Obj\x02"] {
        assert_eq!(read(other), Err(DecodeError::BadMagic), "{other:?}");
    }
}

/// Order: a key is checked before its value is read.
#[test]
fn a_key_that_is_not_utf8_comes_before_a_bad_value() {
    let input = [MAGIC.to_vec(), long(1), vec![2, 0xff], long(-1)].concat();
    let refused = Err(DecodeError::InvalidUtf8 {
        offset: 6,
        what: "header metadata key",
    });
    assert_eq!(read(&input), refused);
}

/// Order: a missing schema comes before an unknown codec and before a marker that is cut short.
#[test]
fn a_missing_schema_comes_before_what_follows_it() {
    let mut input = header(&[codec(b"snappy")]);
    input.pop();
    assert_eq!(read(&input), Err(DecodeError::MissingSchema));
}

/// The place is where the key starts, wherever in it the bad byte is.
#[test]
fn a_key_that_is_not_utf8_is_refused_at_its_first_byte() {
    let refused = Err(DecodeError::InvalidUtf8 {
        offset: 6,
        what: "header metadata key",
    });
    for key in [[0xff].as_slice(), b"k\xff"] {
        assert_eq!(read(&header(&[entry(key, b""), schema()])), refused);
    }
}

/// The place is where the schema starts, wherever in it the bad byte is.
#[test]
fn a_schema_that_is_not_utf8_is_refused_at_its_first_byte() {
    let refused = Err(DecodeError::InvalidUtf8 {
        offset: 18,
        what: "avro.schema",
    });
    assert_eq!(read(&header(&[entry(SCHEMA_KEY, b"{\xff")])), refused);
}

/// The error and its place for a cut in each part of the metadata.
#[test]
fn a_cut_in_the_metadata_is_refused_where_it_shows() {
    let input = header(&[schema(), codec(b"null")]);
    let truncated = |offset, what| DecodeError::Truncated {
        offset,
        end: offset,
        what,
    };
    let too_long = |offset, length, available| DecodeError::LengthExceedsInput {
        offset,
        length,
        available,
        what: "header metadata entry",
    };
    let too_many = DecodeError::MapCountExceedsData {
        offset: 4,
        count: 2,
        available: 3,
    };
    for (end, refused) in [
        (4, truncated(4, "map block count")),
        (8, too_many),
        (9, too_long(5, 11, 3)),
        (17, truncated(17, "header metadata entry")),
        (20, too_long(17, 6, 2)),
        (40, truncated(40, "map block count")),
    ] {
        assert_eq!(read(&input[..end]), Err(refused), "cut at {end}");
    }
}

proptest! {
    /// A damaged header gives a header or an error, and never a panic.
    ///
    /// **What this proves:** whatever is wrong with a header, reading it ends, and a header that is read
    /// ends inside the input.
    ///
    /// **Why random inputs matter:** nobody thinks of every way to damage a file. Changes to a sound
    /// header also get past its first checks, which bytes that are random altogether seldom do.
    ///
    /// **Parameters:** `changes`: 0 to 3 bytes, each set to any value at any place. `cut`: where the input
    /// ends, from no bytes to all of them. As many bytes follow the header as it has itself, so that about
    /// half of the cuts leave it whole.
    #[test]
    fn a_damaged_header_never_panics(
        changes in prop::collection::vec((any::<prop::sample::Index>(), any::<u8>()), 0..=3),
        cut in any::<prop::sample::Index>(),
    ) {
        let mut input = header(&[schema(), codec(b"null"), entry(b"k", b"v")]);
        input.resize(2 * input.len(), 0);
        for (place, byte) in changes {
            let place = place.index(input.len());
            input[place] = byte;
        }
        input.truncate(cut.index(input.len() + 1));
        if let Ok(header) = read(&input) {
            prop_assert!(header.framing.end <= input.len());
        }
    }
}
