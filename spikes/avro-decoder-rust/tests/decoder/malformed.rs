//! Malformed files. Each case starts from one valid file and changes one field, or the limits, so
//! that it trips one guard; the comment on each test names the guard (`// guard: NAME` in the
//! source). The starting files are checked against `apache-avro` by the controls. The files of
//! other schemas, which the generic reader reads, are in [`generic`].

mod generic;

use avro_decoder_spike::{ContainerReader, DecodeError, Limits, SchemaForm, read_file};

use crate::support::{
    Gen, MARKER, METADATA_COUNT_AT, MapStyle, RecordParts, SCHEMA_KEY_LENGTH_AT, TestCodec,
    assert_records_equal, block, bytes, capture_like, capture_schema_json, check_against_library,
    decode_avro, decode_error, decode_ours, deflate_raw, expected, file_with_records, header,
    header_with, long, map, splice, two_entry_blocks, write_capture,
};

fn parts() -> RecordParts {
    RecordParts::new(&capture_like(1), SchemaForm::Documented, MapStyle::OneBlock)
}

fn file_of(parts: &RecordParts) -> Vec<u8> {
    file_with_records(&[parts.encode()])
}

/// The starting file: one record of `capture_like(1)`, documented form, null codec.
fn valid_file() -> Vec<u8> {
    file_of(&parts())
}

fn file_with_header(header: Vec<u8>) -> Vec<u8> {
    let mut file = header;
    file.extend(block(1, &parts().encode()));
    file
}

fn deflate_file(blocks: &[(i64, Vec<u8>)]) -> Vec<u8> {
    let mut file = header(SchemaForm::Documented, TestCodec::Deflate);
    for (count, data) in blocks {
        file.extend(block(*count, data));
    }
    file
}

/// Where the starting file's block starts: its record count, then its size.
fn block_start() -> usize {
    header(SchemaForm::Documented, TestCodec::Null).len()
}

fn error(file: &[u8]) -> DecodeError {
    decode_error(file, Limits::default())
}

macro_rules! assert_root {
    ($error:expr, $pattern:pat $(if $guard:expr)?) => {{
        let error = $error;
        assert!(
            matches!(error.root(), $pattern $(if $guard)?),
            "got {error:?}"
        );
    }};
}

#[test]
fn the_starting_files_are_valid() {
    let written = [expected(&capture_like(1), SchemaForm::Documented)];
    check_against_library(&valid_file(), Some(&written), "starting file");
    let deflated = deflate_file(&[(1, deflate_raw(&parts().encode()))]);
    check_against_library(&deflated, Some(&written), "starting deflate file");
    check_against_library(&file_of(&sized_parts()), Some(&written), "sized map blocks");
    check_against_library(
        &with_extra_key(b"x-key"),
        Some(&written),
        "extra metadata key",
    );
}

// ---- Header ---------------------------------------------------------------------------------

#[test]
fn bad_magic() {
    // guard: bad-magic
    let mut file = valid_file();
    file[3] = 2;
    assert_root!(error(&file), DecodeError::BadMagic);
}

#[test]
fn header_cut_inside_its_sync_marker() {
    // The cursor's own bound: `take` past the end. The error names where the marker starts and
    // where the input ends.
    let file = header(SchemaForm::Documented, TestCodec::Null);
    let cut = &file[..file.len() - 5];
    let error = error(cut);
    let (start, end) = (file.len() - 16, file.len() - 5);
    assert_root!(
        &error,
        DecodeError::Truncated {
            what: "header sync marker",
            offset,
            end: input_end,
        } if *offset == start && *input_end == end
    );
    assert_eq!(
        error.to_string(),
        format!("header sync marker at byte {start} runs past the end of its input at byte {end}")
    );
}

#[test]
fn metadata_value_over_the_limit() {
    // guard: metadata-entry-too-large
    let limits = Limits {
        max_metadata_entry_bytes: 32,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&valid_file(), limits),
        DecodeError::MetadataEntryTooLarge { limit: 32, .. }
    );
}

#[test]
fn too_many_metadata_entries() {
    // guard: map-too-large (the header's map)
    let limits = Limits {
        max_metadata_entries: 1,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&valid_file(), limits),
        DecodeError::MapTooLarge { limit: 1, .. }
    );
}

/// The starting file with the length of its first metadata key, `avro.schema`, replaced.
fn with_schema_key_length(length: i64) -> Vec<u8> {
    splice(
        &valid_file(),
        SCHEMA_KEY_LENGTH_AT,
        &long(11),
        &long(length),
    )
}

#[test]
fn metadata_length_negative() {
    // guard: negative-length
    assert_root!(
        error(&with_schema_key_length(-3)),
        DecodeError::NegativeLength {
            offset: SCHEMA_KEY_LENGTH_AT,
            value: -3,
            what: "header metadata entry",
        }
    );
}

#[test]
fn metadata_length_past_the_end() {
    // guard: length-exceeds-input. The entry limit is raised above the length, so that only the
    // bytes present bound it.
    let limits = Limits {
        max_metadata_entry_bytes: 1_000_000,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&with_schema_key_length(100_000), limits),
        DecodeError::LengthExceedsInput {
            offset: SCHEMA_KEY_LENGTH_AT,
            length: 100_000,
            what: "header metadata entry",
            ..
        }
    );
}

#[test]
fn metadata_count_overflow() {
    // guard: map-count-overflow (the header's map)
    let file = splice(&valid_file(), METADATA_COUNT_AT, &long(2), &long(i64::MIN));
    assert_root!(
        error(&file),
        DecodeError::MapCountOverflow {
            offset: METADATA_COUNT_AT
        }
    );
}

#[test]
fn metadata_count_past_the_end() {
    // guard: map-count-exceeds-data (the header's map). The entry limit is raised so that only
    // the bytes present bound the count.
    let file = splice(&valid_file(), METADATA_COUNT_AT, &long(2), &long(30_000));
    let limits = Limits {
        max_metadata_entries: 1_000_000,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&file, limits),
        DecodeError::MapCountExceedsData { count: 30_000, .. }
    );
}

#[test]
fn duplicate_schema_key() {
    // guard: duplicate-metadata-key
    let schema = capture_schema_json(SchemaForm::Documented);
    let file = file_with_header(header_with(&[
        (b"avro.schema", schema.as_bytes()),
        (b"avro.schema", schema.as_bytes()),
        (b"avro.codec", b"null"),
    ]));
    assert_root!(
        error(&file),
        DecodeError::DuplicateMetadataKey { key: "avro.schema" }
    );
}

#[test]
fn missing_schema() {
    // guard: missing-schema
    let file = file_with_header(header_with(&[(b"avro.codec", b"null")]));
    assert_root!(error(&file), DecodeError::MissingSchema);
}

#[test]
fn bad_codec_name() {
    // guard: unsupported-codec
    let schema = capture_schema_json(SchemaForm::Documented);
    let file = file_with_header(header_with(&[
        (b"avro.schema", schema.as_bytes()),
        (b"avro.codec", b"defl8"),
    ]));
    assert_root!(error(&file), DecodeError::UnsupportedCodec { .. });
}

#[test]
fn schema_not_json() {
    // guard: invalid-schema
    let file = file_with_header(header_with(&[
        (b"avro.schema", b"{not json"),
        (b"avro.codec", b"null"),
    ]));
    assert_root!(error(&file), DecodeError::InvalidSchema { .. });
}

#[test]
fn a_field_name_outside_the_avro_grammar_is_refused() {
    // guard: invalid-schema. The schema matches by Parsing Canonical Form, which writes names
    // unescaped. A field name holding quotes could then forge the documented schema's canonical
    // text with five fields, and the fast path would decode a file its own schema does not
    // describe. apache-avro refuses such a name; this pins that refusal.
    let forged = concat!(
        r#"{"type":"record","name":"Microsoft.ServiceBus.Messaging.EventData","fields":["#,
        r#"{"name":"SequenceNumber\",\"type\":\"long\"},{\"name\":\"Offset","type":"string"},"#,
        r#"{"name":"EnqueuedTimeUtc","type":"string"},"#,
        r#"{"name":"SystemProperties","type":{"type":"map","values":["long","double","string","bytes"]}},"#,
        r#"{"name":"Properties","type":{"type":"map","values":["long","double","string","bytes"]}},"#,
        r#"{"name":"Body","type":["null","bytes"]}]}"#,
    );
    let file = file_with_header(header_with(&[
        (b"avro.schema", forged.as_bytes()),
        (b"avro.codec", b"null"),
    ]));
    assert_root!(error(&file), DecodeError::InvalidSchema { .. });
}

/// The documented schema with a `doc` attribute whose text holds the byte given.
fn schema_with_doc_byte(byte: u8) -> Vec<u8> {
    let schema = capture_schema_json(SchemaForm::Documented);
    let fields = schema.trim_start().strip_prefix('{').unwrap();
    [
        b"{\"doc\": \"a note: ".as_slice(),
        &[byte],
        b"\",",
        fields.as_bytes(),
    ]
    .concat()
}

fn file_with_schema(schema: &[u8]) -> Vec<u8> {
    file_with_header(header_with(&[
        (b"avro.schema", schema),
        (b"avro.codec", b"null"),
    ]))
}

#[test]
fn a_schema_with_a_doc_is_valid() {
    // The control for `schema_not_utf8`: with an ASCII byte in its doc, the schema is valid and
    // the file reads as the starting file does.
    let file = file_with_schema(&schema_with_doc_byte(b'e'));
    let written = [expected(&capture_like(1), SchemaForm::Documented)];
    check_against_library(&file, Some(&written), "schema with a doc");
}

#[test]
fn schema_not_utf8() {
    // guard: schema-utf8. The bad byte is inside the schema's doc text, so the schema's only
    // fault is its encoding. The offset is where the schema's bytes start: after the magic, the
    // count, the key and the value's length.
    let schema = schema_with_doc_byte(0xff);
    let file = file_with_schema(&schema);
    let schema_len = i64::try_from(schema.len()).unwrap();
    let start = 4 + long(2).len() + bytes(b"avro.schema").len() + long(schema_len).len();
    assert_root!(
        error(&file),
        DecodeError::InvalidUtf8 {
            what: "avro.schema",
            offset,
        } if *offset == start
    );
}

/// The starting file's header with a third metadata entry, `key`, which the reader skips.
fn with_extra_key(key: &[u8]) -> Vec<u8> {
    let schema = capture_schema_json(SchemaForm::Documented);
    file_with_header(header_with(&[
        (b"avro.schema", schema.as_bytes()),
        (b"avro.codec", b"null"),
        (key, b"value"),
    ]))
}

#[test]
fn metadata_key_not_utf8() {
    // guard: metadata-key-utf8. An unknown key is skipped, but it must still be a string. The
    // offset is where the key's bytes start.
    let schema = capture_schema_json(SchemaForm::Documented);
    let file = with_extra_key(b"x-k\xffy");
    let start = 4
        + long(3).len()
        + bytes(b"avro.schema").len()
        + bytes(schema.as_bytes()).len()
        + bytes(b"avro.codec").len()
        + bytes(b"null").len()
        + long(5).len();
    assert_root!(
        error(&file),
        DecodeError::InvalidUtf8 {
            what: "header metadata key",
            offset,
        } if *offset == start
    );
}

#[test]
fn malformed_header_is_not_sent_to_the_fallback() {
    let file = file_with_header(header_with(&[
        (b"avro.schema", b"{not json"),
        (b"avro.codec", b"null"),
    ]));
    assert!(matches!(
        read_file(&file, Limits::default()),
        Err(DecodeError::InvalidSchema { .. })
    ));
}

// ---- Block framing --------------------------------------------------------------------------

/// The starting file with its block's record count replaced.
fn with_block_count(count: &[u8]) -> Vec<u8> {
    splice(&valid_file(), block_start(), &long(1), count)
}

/// The starting file with its block's size replaced.
fn with_block_size(size: i64) -> Vec<u8> {
    let data_len = i64::try_from(parts().encode().len()).unwrap();
    splice(
        &valid_file(),
        block_start() + 1,
        &long(data_len),
        &long(size),
    )
}

#[test]
fn negative_block_count() {
    // guard: negative-block-count
    assert_root!(
        error(&with_block_count(&long(-1))),
        DecodeError::NegativeBlockCount { count: -1, .. }
    );
}

#[test]
fn negative_block_size() {
    // guard: negative-length (the block size)
    assert_root!(
        error(&with_block_size(-5)),
        DecodeError::NegativeLength {
            value: -5,
            what: "block size",
            ..
        }
    );
}

#[test]
fn block_size_past_the_end() {
    // guard: length-exceeds-input (the block size)
    assert_root!(
        error(&with_block_size(1000)),
        DecodeError::LengthExceedsInput {
            what: "block size",
            length: 1000,
            ..
        }
    );
}

#[test]
fn block_over_the_size_limit() {
    // guard: block-too-large
    let limits = Limits {
        max_block_bytes: 10,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&valid_file(), limits),
        DecodeError::BlockTooLarge { limit: 10, .. }
    );
}

#[test]
fn block_over_the_record_limit() {
    // guard: block-records-limit, in the specialised reader: the block's one record is over a
    // limit of none.
    let limits = Limits {
        max_block_records: 0,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&valid_file(), limits),
        DecodeError::BlockTooManyRecords {
            count: 1,
            limit: 0,
            ..
        }
    );
}

#[test]
fn bad_sync_marker() {
    // guard: sync-marker
    let mut file = valid_file();
    let last = file.len() - 1;
    file[last] ^= 0xff;
    assert_root!(error(&file), DecodeError::BadSyncMarker { .. });
}

#[test]
fn file_cut_inside_a_block_sync_marker() {
    // The cursor's own bound: `take` past the end.
    let file = valid_file();
    let (start, end) = (file.len() - 16, file.len() - 5);
    assert_root!(
        error(&file[..end]),
        DecodeError::Truncated {
            what: "block sync marker",
            offset,
            end: input_end,
        } if *offset == start && *input_end == end
    );
}

#[test]
fn block_count_beyond_its_data() {
    // guard: block-count-exceeds-data
    assert_root!(
        error(&with_block_count(&long(1000))),
        DecodeError::BlockCountExceedsData { count: 1000, .. }
    );
}

#[test]
fn block_count_one_more_than_its_records() {
    // The cursor's own bound: the second record starts at the end of the block's data.
    let error = error(&with_block_count(&long(2)));
    assert!(
        matches!(error, DecodeError::InRecord { record: 1, .. }),
        "{error:?}"
    );
    let data_len = parts().encode().len();
    assert_root!(
        error,
        DecodeError::Truncated {
            what: "SequenceNumber",
            offset,
            end,
        } if *offset == data_len && *end == data_len
    );
}

/// The starting file with three bytes after its record (the block's size grows to hold them).
fn with_trailing_bytes() -> Vec<u8> {
    let mut data = parts().encode();
    data.extend([0, 0, 0]);
    let mut file = header(SchemaForm::Documented, TestCodec::Null);
    file.extend(block(1, &data));
    file
}

#[test]
fn bytes_after_the_last_record() {
    // guard: block-trailing-bytes
    assert_root!(
        error(&with_trailing_bytes()),
        DecodeError::BlockTrailingBytes { extra: 3, .. }
    );
}

#[test]
fn reading_exactly_count_records_reports_bytes_after_the_last() {
    // guard: block-trailing-bytes. A caller that reads `count()` records and no further still
    // gets the error: it comes in place of the last record.
    let file = with_trailing_bytes();
    let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
    let block = reader.next_block().unwrap().unwrap();
    let count = usize::try_from(block.count()).unwrap();
    let items: Vec<_> = block.records().take(count).collect();
    assert_eq!(items.len(), 1);
    assert!(
        matches!(
            items[0],
            Err(DecodeError::BlockTrailingBytes { extra: 3, .. })
        ),
        "{:?}",
        items[0]
    );
}

#[test]
fn a_block_of_no_records_and_one_byte_of_data() {
    // guard: empty-block-data, at its boundary: one byte of decoded data, with either codec.
    // `next_block` refuses it; no record is read to find out. The lower side, a block of no
    // records and no data, is `valid::empty_window_file_is_a_header_and_one_block_of_zero_records`.
    for codec in [TestCodec::Null, TestCodec::Deflate] {
        let mut file = header(SchemaForm::Documented, codec);
        let data = match codec {
            TestCodec::Null => vec![1],
            TestCodec::Deflate => deflate_raw(&[1]),
        };
        file.extend(block(0, &data));
        let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
        let result = reader.next_block();
        assert!(
            matches!(
                result,
                Err(DecodeError::BlockTrailingBytes { extra: 1, .. })
            ),
            "{}: {result:?}",
            codec.name()
        );
    }
}

// ---- Records --------------------------------------------------------------------------------

/// `Offset` is "1000": a length of 4, then the digits.
fn with_offset_length(length: i64) -> Vec<u8> {
    let mut p = parts();
    assert_eq!(p.offset, bytes(b"1000"));
    p.offset = [long(length), b"1000".to_vec()].concat();
    file_of(&p)
}

#[test]
fn string_length_negative() {
    // guard: negative-length (a string)
    assert_root!(
        error(&with_offset_length(-2)),
        DecodeError::NegativeLength { what: "Offset", .. }
    );
}

#[test]
fn string_length_past_the_block() {
    // guard: length-exceeds-input (a string)
    assert_root!(
        error(&with_offset_length(100_000)),
        DecodeError::LengthExceedsInput { what: "Offset", .. }
    );
}

#[test]
fn string_not_utf8() {
    // guard: string-utf8. The same length, with a lead byte not followed by a continuation byte.
    let mut p = parts();
    p.offset = bytes(b"10\xc30");
    let start = p.sequence_number.len() + 1;
    assert_root!(
        error(&file_of(&p)),
        DecodeError::InvalidUtf8 { what: "Offset", offset } if *offset == start
    );
}

#[test]
fn the_records_iterator_stops_after_its_first_error() {
    // The `Records` contract: after a record's error, the iterator yields nothing more. The
    // block holds two records; the first has an `Offset` that is not UTF-8, the second is valid.
    let mut bad = parts();
    bad.offset = bytes(b"10\xc30");
    let file = file_with_records(&[bad.encode(), parts().encode()]);
    let mut reader = ContainerReader::open(&file, Limits::default()).unwrap();
    let mut records = reader.next_block().unwrap().unwrap().records();
    let first = records.next();
    assert!(
        matches!(
            &first,
            Some(Err(DecodeError::InRecord { record: 0, source, .. }))
                if matches!(**source, DecodeError::InvalidUtf8 { what: "Offset", .. })
        ),
        "{first:?}"
    );
    let second = records.next();
    assert!(second.is_none(), "{second:?}");
}

/// The starting record's `Properties` map, `{"p-kind": "plain"}`, with its count and the entry's
/// union branch given.
fn properties_with(count: &[u8], branch: &[u8]) -> Vec<u8> {
    [count, &bytes(b"p-kind"), branch, &bytes(b"plain"), &[0]].concat()
}

fn with_properties(properties: Vec<u8>) -> Vec<u8> {
    let mut p = parts();
    p.properties = properties;
    file_of(&p)
}

#[test]
fn the_property_map_pieces_rebuild_the_starting_map() {
    // A control: the pieces the tests below change are the starting record's own.
    assert_eq!(properties_with(&long(1), &long(2)), parts().properties);
}

#[test]
fn property_map_count_overflow() {
    // guard: map-count-overflow
    let file = with_properties(properties_with(&long(i64::MIN), &long(2)));
    assert_root!(error(&file), DecodeError::MapCountOverflow { .. });
}

#[test]
fn property_map_over_the_entry_limit() {
    // guard: map-too-large
    let limits = Limits {
        max_map_entries: 3,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&valid_file(), limits),
        DecodeError::MapTooLarge { limit: 3, .. }
    );
}

#[test]
fn map_blocks_together_over_the_entry_limit() {
    // guard: map-too-large, counted across a map's blocks. `SystemProperties` has two blocks of
    // two entries: each is under the limit of three, the two together are over it. The error is
    // at the second block.
    let p = two_entry_blocks();
    let entries = &capture_like(1).system_properties;
    let union = SchemaForm::Documented.system_properties_union();
    // The first block alone, without the map's end marker.
    let first_block = map(&entries[..2], union, MapStyle::SizedBlocks(2)).len() - 1;
    let second_block =
        p.sequence_number.len() + p.offset.len() + p.enqueued_time_utc.len() + first_block;
    let limits = Limits {
        max_map_entries: 3,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&file_of(&p), limits),
        DecodeError::MapTooLarge { limit: 3, offset } if *offset == second_block
    );
}

#[test]
fn property_map_count_beyond_the_block() {
    // guard: map-count-exceeds-data: 1000 entries, under the limit, in fewer than 2000 bytes.
    let file = with_properties(properties_with(&long(1000), &long(2)));
    assert_root!(
        error(&file),
        DecodeError::MapCountExceedsData { count: 1000, .. }
    );
}

/// The starting record with its maps in sized blocks (a negative count and a byte size).
fn sized_parts() -> RecordParts {
    RecordParts::new(
        &capture_like(1),
        SchemaForm::Documented,
        MapStyle::SizedBlocks(4),
    )
}

/// The `{"p-kind": "plain"}` entry: 14 bytes.
fn property_entry() -> Vec<u8> {
    [bytes(b"p-kind"), long(2), bytes(b"plain")].concat()
}

/// The sized starting record's `Properties` map, with its block's count and size given.
fn sized_properties(count: i64, size: i64) -> Vec<u8> {
    [long(count), long(size), property_entry(), vec![0]].concat()
}

/// A sized starting file whose `Properties` block has the count and size given.
fn with_sized_properties(count: i64, size: i64) -> Vec<u8> {
    let mut p = sized_parts();
    assert_eq!(p.properties, sized_properties(-1, 14), "the starting map");
    p.properties = sized_properties(count, size);
    file_of(&p)
}

#[test]
fn sized_map_block_declared_too_long() {
    // guard: map-block-size: the entry ends a byte before the declared end.
    assert_root!(
        error(&with_sized_properties(-1, 15)),
        DecodeError::MapBlockSizeMismatch { .. }
    );
}

#[test]
fn sized_map_block_declared_too_short() {
    // guard: map-block-bound: the entry's last string would run past the declared end, so it is
    // not read from the bytes after the block.
    assert_root!(
        error(&with_sized_properties(-1, 13)),
        DecodeError::LengthExceedsInput {
            what: "string property",
            length: 5,
            available: 4,
            ..
        }
    );
}

#[test]
fn sized_map_block_with_a_negative_size() {
    // guard: negative-length (a map block size)
    assert_root!(
        error(&with_sized_properties(-1, -4)),
        DecodeError::NegativeLength {
            what: "map block size",
            ..
        }
    );
}

/// `apache-avro` 0.23 reads these files, each of which the prototype refuses: the library returns
/// the starting file's one record, every field intact. The prototype is stricter on purpose; the
/// specification has to choose.
#[test]
fn the_library_reads_some_files_the_prototype_refuses() {
    let written = [expected(&capture_like(1), SchemaForm::Documented)];
    let mut deflate_trailing = deflate_raw(&parts().encode());
    deflate_trailing.extend([1, 2, 3]);
    let cases = [
        ("bytes after the last record", with_trailing_bytes()),
        (
            "a sized map block declared too long",
            with_sized_properties(-1, 15),
        ),
        (
            "bytes after the deflate stream",
            deflate_file(&[(1, deflate_trailing)]),
        ),
    ];
    for (what, file) in cases {
        assert!(decode_ours(&file, Limits::default()).is_err(), "{what}");
        assert_records_equal(&decode_avro(&file), &written, what);
    }
}

fn with_property_branch(index: i64) -> Vec<u8> {
    with_properties(properties_with(&long(1), &long(index)))
}

#[test]
fn property_union_index_past_the_union() {
    // guard: union-index-range. Branch 4 is `null` in the observed form, but this file is the
    // documented form, whose union has four branches.
    assert_root!(
        error(&with_property_branch(4)),
        DecodeError::UnionIndexOutOfRange {
            index: 4,
            branches: 4,
            ..
        }
    );
}

#[test]
fn property_union_index_beyond_32_bits() {
    // guard: union-index-range (the conversion): 2^32 + 2 is out of range, but a cast to 32 bits
    // would wrap it to 2, the entry's own branch, and the record would decode.
    let index = (1_i64 << 32) + 2;
    assert_root!(
        error(&with_property_branch(index)),
        DecodeError::UnionIndexOutOfRange { index: i, branches: 4, .. } if *i == index
    );
}

#[test]
fn property_union_index_negative() {
    // guard: union-index-range (a negative index)
    assert_root!(
        error(&with_property_branch(-1)),
        DecodeError::UnionIndexOutOfRange { index: -1, .. }
    );
}

#[test]
fn body_union_index_past_the_union() {
    // guard: union-index-range (the body). The body's bytes stay; only the branch changes.
    let mut p = parts();
    assert_eq!(p.body, [long(1), bytes(b"event 1")].concat());
    p.body = [long(2), bytes(b"event 1")].concat();
    assert_root!(
        error(&file_of(&p)),
        DecodeError::UnionIndexOutOfRange {
            index: 2,
            branches: 2,
            what: "Body union",
            ..
        }
    );
}

#[test]
fn block_ends_inside_a_double() {
    // The cursor's own bound, for an eight-byte value.
    let mut record = capture_like(1);
    record.properties = vec![("d".to_owned(), Gen::Double(1.5))];
    let p = RecordParts::new(&record, SchemaForm::Documented, MapStyle::OneBlock);
    let encoded = p.encode();
    let before_properties = encoded.len() - p.properties.len() - p.body.len();
    // Count, key, branch, then three of the double's eight bytes.
    let start = before_properties + 1 + 2 + 1;
    let cut = start + 3;
    let file = file_with_records(&[encoded[..cut].to_vec()]);
    assert_root!(
        error(&file),
        DecodeError::Truncated {
            what: "double property",
            offset,
            end,
        } if *offset == start && *end == cut
    );
}

// ---- Deflate --------------------------------------------------------------------------------

#[test]
fn deflate_data_corrupt() {
    // Reserved block type 3 in the first deflate block header.
    let file = deflate_file(&[(1, vec![0xff; 16])]);
    assert_root!(error(&file), DecodeError::DeflateCorrupt { .. });
}

#[test]
fn deflate_stream_cut_short() {
    // guard: inflate-stalled
    let data = deflate_raw(&parts().encode());
    let file = deflate_file(&[(1, data[..data.len() - 4].to_vec())]);
    assert_root!(error(&file), DecodeError::DeflateTruncated { .. });
}

#[test]
fn bytes_after_the_deflate_stream() {
    // guard: deflate-trailing-data
    let mut data = deflate_raw(&parts().encode());
    data.extend([1, 2, 3]);
    let file = deflate_file(&[(1, data)]);
    assert_root!(
        error(&file),
        DecodeError::DeflateTrailingData { extra: 3, .. }
    );
}

#[test]
fn deflate_block_over_the_decompressed_limit() {
    // guard: decompressed-limit
    let limits = Limits {
        max_decompressed_block_bytes: 32,
        ..Limits::default()
    };
    let file = deflate_file(&[(1, deflate_raw(&parts().encode()))]);
    assert_root!(
        decode_error(&file, limits),
        DecodeError::DecompressedTooLarge { limit: 32, .. }
    );
}

#[test]
fn deflate_block_one_byte_over_the_decompressed_limit() {
    // guard: decompressed-limit, where the stream ends exactly as the buffer fills.
    let encoded = parts().encode();
    let limits = Limits {
        max_decompressed_block_bytes: encoded.len() - 1,
        ..Limits::default()
    };
    let file = deflate_file(&[(1, deflate_raw(&encoded))]);
    assert_root!(
        decode_error(&file, limits),
        DecodeError::DecompressedTooLarge { .. }
    );
}

#[test]
fn deflate_block_exactly_at_the_decompressed_limit_is_read() {
    // The control for the test above.
    let encoded = parts().encode();
    let limits = Limits {
        max_decompressed_block_bytes: encoded.len(),
        ..Limits::default()
    };
    let file = deflate_file(&[(1, deflate_raw(&encoded))]);
    assert_eq!(decode_ours(&file, limits).unwrap().len(), 1);
}

#[test]
fn deflate_block_over_the_ratio_limit() {
    // guard: compression-ratio: 100,000 zero bytes compress by more than 256 times. The default
    // cap is deflate's own ceiling, which no valid stream exceeds, so the test sets a lower one.
    let mut record = capture_like(1);
    record.body = Some(vec![0; 100_000]);
    let encoded = RecordParts::new(&record, SchemaForm::Documented, MapStyle::OneBlock).encode();
    let file = deflate_file(&[(1, deflate_raw(&encoded))]);
    let limits = Limits {
        max_compression_ratio: 256,
        ..Limits::default()
    };
    assert_root!(
        decode_error(&file, limits),
        DecodeError::CompressionRatioExceeded { ratio: 256, .. }
    );
}

#[test]
fn deflate_blocks_over_the_file_budget() {
    // guard: file-budget: the first block fits, the second takes the file over.
    let encoded = parts().encode();
    let budget = u64::try_from(encoded.len() * 3 / 2).unwrap();
    let limits = Limits {
        max_file_decompressed_bytes: budget,
        ..Limits::default()
    };
    let data = deflate_raw(&encoded);
    let file = deflate_file(&[(1, data.clone()), (1, data)]);
    let error = decode_error(&file, limits);
    assert_root!(&error, DecodeError::FileBudgetExceeded { .. });
    let DecodeError::FileBudgetExceeded { offset, .. } = error else {
        unreachable!()
    };
    let first_block = header(SchemaForm::Documented, TestCodec::Deflate).len();
    assert!(
        offset > first_block,
        "the second block is refused, not the first"
    );
}

#[test]
fn the_library_and_the_hand_encoder_use_one_marker() {
    // A check on the test files: the header's marker and the block's marker, in a file the
    // library writes and in one the hand encoder writes, are all `MARKER`.
    let library_header = write_capture(SchemaForm::Documented, TestCodec::Null, &[], None);
    let library_file = write_capture(
        SchemaForm::Documented,
        TestCodec::Null,
        &[capture_like(1)],
        None,
    );
    let hand_header = header(SchemaForm::Documented, TestCodec::Null);
    let hand_file = valid_file();
    for (what, file) in [
        ("library header", &library_header),
        ("library block", &library_file),
        ("hand header", &hand_header),
        ("hand block", &hand_file),
    ] {
        assert_eq!(&file[file.len() - 16..], &MARKER, "{what}");
    }
}
