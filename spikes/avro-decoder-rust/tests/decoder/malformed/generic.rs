//! Malformed files of a schema the specialised reader does not handle, read by the generic
//! reader. Each starts from a hand-built file that `different_schema` checks is valid, and changes
//! one field, or the limits, so that it trips one guard; the comment on each test names it. The
//! generic reader must frame and bound these files exactly as the specialised reader does.

use avro_decoder_spike::{DecodeError, FileReader, GenericReader, Limits, read_file};

use crate::support::{
    CODECS, DEFAULT_RECORD_LIMIT, OTHER_SCHEMA, RECORD_LIMIT, TestCodec, block, bytes, deflate_raw,
    generic_error, generic_file, header_with, long, other_datum, other_file, other_value,
    read_generic, zero_byte_schemas,
};

#[test]
fn generic_zero_byte_records_over_the_default_record_limit() {
    // guard: block-records-limit, at its default, through `read_file` with `Limits::default()`:
    // one block of 1,048,577 `null`s. Only the first item is read: the error must come first.
    let count = DEFAULT_RECORD_LIMIT + 1;
    let file = generic_file(
        r#""null""#,
        TestCodec::Null,
        &[(i64::try_from(count).unwrap(), Vec::new())],
    );
    let Ok(FileReader::Generic(mut reader)) = read_file(&file, Limits::default()) else {
        panic!("expected the generic reader");
    };
    let first = reader.next();
    assert!(
        matches!(
            first,
            Some(Err(DecodeError::BlockTooManyRecords { count: c, limit: DEFAULT_RECORD_LIMIT, .. }))
                if c == count
        ),
        "{first:?}"
    );
}

#[test]
fn generic_reader_open_checks_the_header_under_the_limits() {
    // guard: metadata-entry-too-large, reached through `GenericReader::open`.
    let file = other_file(TestCodec::Null, &[(1, other_datum())]);
    let limits = Limits {
        max_metadata_entry_bytes: 16,
        ..Limits::default()
    };
    let opened = GenericReader::open(&file, limits);
    assert!(
        matches!(
            opened,
            Err(DecodeError::MetadataEntryTooLarge { limit: 16, .. })
        ),
        "{opened:?}"
    );
}

#[test]
fn generic_block_over_the_size_limit() {
    // guard: block-too-large
    let file = other_file(TestCodec::Null, &[(1, other_datum())]);
    let limits = Limits {
        max_block_bytes: 2,
        ..Limits::default()
    };
    let error = generic_error(&file, limits);
    assert!(
        matches!(error, DecodeError::BlockTooLarge { limit: 2, .. }),
        "{error:?}"
    );
}

#[test]
fn generic_block_over_the_decompressed_limit() {
    // guard: decompressed-limit
    let ten = other_datum().repeat(10);
    let file = other_file(TestCodec::Deflate, &[(10, ten)]);
    let limits = Limits {
        max_decompressed_block_bytes: 16,
        ..Limits::default()
    };
    let error = generic_error(&file, limits);
    assert!(
        matches!(error, DecodeError::DecompressedTooLarge { limit: 16, .. }),
        "{error:?}"
    );
}

#[test]
fn generic_block_over_the_ratio_limit() {
    // guard: compression-ratio: a string of 100,000 equal bytes, under a cap below the default.
    let datum = [long(1), bytes(&[b'a'; 100_000])].concat();
    let file = other_file(TestCodec::Deflate, &[(1, datum)]);
    let limits = Limits {
        max_compression_ratio: 256,
        ..Limits::default()
    };
    let error = generic_error(&file, limits);
    assert!(
        matches!(
            error,
            DecodeError::CompressionRatioExceeded { ratio: 256, .. }
        ),
        "{error:?}"
    );
}

#[test]
fn generic_blocks_over_the_file_budget() {
    // guard: file-budget: the first block's record is read, the second block takes the file over.
    let file = other_file(
        TestCodec::Deflate,
        &[(1, other_datum()), (1, other_datum())],
    );
    let limits = Limits {
        max_file_decompressed_bytes: 4,
        ..Limits::default()
    };
    let items = read_generic(&file, limits);
    assert_eq!(items.len(), 2, "{items:?}");
    assert_eq!(items[0].as_ref().unwrap(), &other_value());
    assert!(
        matches!(
            items[1],
            Err(DecodeError::FileBudgetExceeded { limit: 4, .. })
        ),
        "{:?}",
        items[1]
    );
}

#[test]
fn generic_bad_sync_marker() {
    // guard: sync-marker
    let mut file = other_file(TestCodec::Null, &[(1, other_datum())]);
    let last = file.len() - 1;
    file[last] ^= 0xff;
    let error = generic_error(&file, Limits::default());
    assert!(
        matches!(error, DecodeError::BadSyncMarker { .. }),
        "{error:?}"
    );
}

#[test]
fn generic_bytes_after_the_last_record() {
    // guard: generic-block-trailing-bytes. `apache-avro`'s own reader accepts this file.
    let file = other_file(
        TestCodec::Null,
        &[(1, [other_datum(), vec![0; 3]].concat())],
    );
    let error = generic_error(&file, Limits::default());
    assert!(
        matches!(error, DecodeError::BlockTrailingBytes { extra: 3, .. }),
        "{error:?}"
    );
}

#[test]
fn generic_bytes_after_the_deflate_stream() {
    // guard: deflate-trailing-data
    let mut file = header_with(&[
        (b"avro.schema", OTHER_SCHEMA.as_bytes()),
        (b"avro.codec", b"deflate"),
    ]);
    let mut data = deflate_raw(&other_datum());
    data.extend([1, 2, 3]);
    file.extend(block(1, &data));
    let error = generic_error(&file, Limits::default());
    assert!(
        matches!(error, DecodeError::DeflateTrailingData { extra: 3, .. }),
        "{error:?}"
    );
}

#[test]
fn generic_block_count_beyond_its_data() {
    // guard: block-count-exceeds-data: a datum of this schema takes at least two bytes.
    let file = other_file(TestCodec::Null, &[(1000, other_datum())]);
    let error = generic_error(&file, Limits::default());
    assert!(
        matches!(
            error,
            DecodeError::BlockCountExceedsData { count: 1000, .. }
        ),
        "{error:?}"
    );
}

#[test]
fn generic_block_of_no_records_and_one_byte_of_data() {
    // guard: empty-block-data, at its boundary: one byte of decoded data, with either codec.
    for codec in CODECS {
        let file = other_file(codec, &[(0, vec![0])]);
        let items = read_generic(&file, Limits::default());
        assert!(
            matches!(
                items.as_slice(),
                [Err(DecodeError::BlockTrailingBytes { extra: 1, .. })]
            ),
            "{}: {items:?}",
            codec.name()
        );
    }
}

#[test]
fn generic_zero_byte_records_over_the_record_limit() {
    // guard: block-records-limit: one record more than the limit, of a datum that takes no bytes,
    // so the count check against the data gives no bound. Nothing is yielded before the error.
    let limits = Limits {
        max_block_records: RECORD_LIMIT,
        ..Limits::default()
    };
    let count = RECORD_LIMIT + 1;
    for (schema, _) in zero_byte_schemas() {
        for codec in CODECS {
            let file = generic_file(
                schema,
                codec,
                &[(i64::try_from(count).unwrap(), Vec::new())],
            );
            let items = read_generic(&file, limits);
            assert!(
                matches!(
                    items.as_slice(),
                    [Err(DecodeError::BlockTooManyRecords { count: c, limit: RECORD_LIMIT, .. })]
                        if *c == count
                ),
                "{schema} ({}): {items:?}",
                codec.name()
            );
        }
    }
}

#[test]
fn generic_record_that_does_not_decode() {
    // `b` claims five bytes; one is left in the block. The library's error comes back as the
    // record's error, and reading stops.
    let datum = [long(1), long(5), b"x".to_vec()].concat();
    let file = other_file(TestCodec::Null, &[(1, datum)]);
    let items = read_generic(&file, Limits::default());
    assert_eq!(items.len(), 1, "{items:?}");
    let error = items[0].as_ref().unwrap_err();
    assert!(
        matches!(
            error,
            DecodeError::InRecord { record: 0, source, .. }
                if matches!(**source, DecodeError::Generic { .. })
        ),
        "{error:?}"
    );
}
