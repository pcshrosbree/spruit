//! A block's framing and its limits, beside what the shared cases cover. The data here is not made of records.

use super::{MORE, block, deflate, file, long, sized};
use crate::capture::blocks::Blocks;
use crate::capture::error::DecodeError;
use crate::capture::header::Header;
use crate::capture::limits::Limits;

/// Twelve bytes, room for two records.
const DATA: &[u8] = b"twelve bytes";

/// Each block's count and data.
type Found = Vec<(u64, Vec<u8>)>;

/// The blocks of a file, up to its end or the first fault.
fn read(input: &[u8], limits: Limits) -> (Found, Result<(), DecodeError>) {
    let header = Header::read(input, &limits).unwrap();
    let mut blocks = Blocks::new(input, &header, limits);
    let mut found = Vec::new();
    loop {
        let after = match blocks.read() {
            Ok(None) => return (found, Ok(())),
            Err(error) => return (found, Err(error)),
            Ok(Some(block)) => {
                found.push((block.count, block.data.to_vec()));
                block.after
            }
        };
        blocks.pass(after);
    }
}

fn refusal(input: &[u8], limits: Limits) -> DecodeError {
    read(input, limits).1.expect_err("a fault")
}

fn first_block(codec: &[u8]) -> usize {
    file(codec, &[]).len()
}

#[test]
fn both_codecs_give_the_blocks_in_order() {
    let expected = vec![
        (2, DATA.to_vec()),
        (0, Vec::new()),
        (1, b"sevenby".to_vec()),
    ];
    let plain = [block(2, DATA), block(0, b""), block(1, b"sevenby")];
    let packed = [
        block(2, &deflate(DATA)),
        block(0, &deflate(b"")),
        block(1, &deflate(b"sevenby")),
    ];
    let limits = Limits::default();
    assert_eq!(
        read(&file(b"null", &plain), limits),
        (expected.clone(), Ok(()))
    );
    assert_eq!(read(&file(b"deflate", &packed), limits), (expected, Ok(())));
}

/// Until it is told to pass a block, it gives that block again.
#[test]
fn a_block_that_is_not_passed_comes_again() {
    let input = file(b"null", &[block(2, DATA), block(1, b"sevenby")]);
    let limits = Limits::default();
    let mut blocks = Blocks::new(&input, &Header::read(&input, &limits).unwrap(), limits);
    for _ in 0..2 {
        assert_eq!(blocks.read().unwrap().unwrap().data, DATA);
    }
}

#[test]
fn a_block_starts_where_the_one_before_it_ends() {
    let input = file(b"null", &[block(2, DATA), block(1, b"sevenby")]);
    let limits = Limits::default();
    let mut blocks = Blocks::new(&input, &Header::read(&input, &limits).unwrap(), limits);
    let first = blocks.read().unwrap().unwrap();
    assert_eq!(first.offset, first_block(b"null"));
    let after = first.after;
    blocks.pass(after);
    let second = blocks.read().unwrap().unwrap().offset;
    assert_eq!(second, first_block(b"null") + block(2, DATA).len());
}

#[test]
fn a_block_may_have_as_many_records_as_its_limit() {
    let limits = Limits {
        max_block_records: 2,
        ..Limits::default()
    };
    assert_eq!(read(&file(b"null", &[block(2, DATA)]), limits).1, Ok(()));
}

/// Order: the count is compared with its limit before the block's size is read, which here is a negative one.
#[test]
fn a_block_of_more_records_than_its_limit_is_refused_before_its_size() {
    let limits = Limits {
        max_block_records: 1,
        ..Limits::default()
    };
    let input = file(b"null", &[[long(2), long(-1)].concat()]);
    let refused = DecodeError::BlockTooManyRecords {
        offset: first_block(b"null"),
        count: 2,
        limit: 1,
    };
    assert_eq!(refusal(&input, limits), refused);
}

#[test]
fn a_block_may_be_as_long_as_its_limit() {
    let limits = Limits {
        max_block_bytes: DATA.len(),
        ..Limits::default()
    };
    assert_eq!(read(&file(b"null", &[block(2, DATA)]), limits).1, Ok(()));
}

#[test]
fn a_block_over_its_limit_is_refused_at_its_size() {
    let limits = Limits {
        max_block_bytes: DATA.len() - 1,
        ..Limits::default()
    };
    let refused = DecodeError::BlockTooLarge {
        offset: first_block(b"null") + 1,
        size: DATA.len(),
        limit: DATA.len() - 1,
    };
    assert_eq!(refusal(&file(b"null", &[block(2, DATA)]), limits), refused);
}

/// Order: a size is compared with the bytes that are left before it is compared with its limit.
#[test]
fn a_size_past_the_end_comes_before_its_limit() {
    let limits = Limits {
        max_block_bytes: 1,
        ..Limits::default()
    };
    let input = file(b"null", &[[long(2), long(9), vec![0; 3]].concat()]);
    let refused = DecodeError::LengthExceedsInput {
        offset: first_block(b"null") + 1,
        length: 9,
        available: 3,
        what: "block data",
    };
    assert_eq!(refusal(&input, limits), refused);
}

/// The limits on decompressed bytes are for decompression, and stored data has a limit of its own.
#[test]
fn the_limits_on_decompressed_bytes_leave_the_codec_null_alone() {
    let limits = Limits {
        max_decompressed_block_bytes: 1,
        max_decompressed_file_bytes: 1,
        ..Limits::default()
    };
    assert_eq!(read(&file(b"null", &[block(2, DATA)]), limits).1, Ok(()));
}

#[test]
fn a_block_may_be_as_long_as_its_limit_once_decompressed() {
    let limits = Limits {
        max_decompressed_block_bytes: DATA.len(),
        ..Limits::default()
    };
    let input = file(
        b"deflate",
        &[block(2, &deflate(DATA)), block(2, &deflate(DATA))],
    );
    assert_eq!(read(&input, limits).1, Ok(()));
}

#[test]
fn a_block_over_its_limit_once_decompressed_is_refused() {
    let limits = Limits {
        max_decompressed_block_bytes: DATA.len() - 1,
        ..Limits::default()
    };
    let refused = DecodeError::DecompressedBlockTooLarge {
        offset: first_block(b"deflate") + 2,
        limit: DATA.len() - 1,
    };
    let input = file(b"deflate", &[block(2, &deflate(DATA))]);
    assert_eq!(refusal(&input, limits), refused);
}

#[test]
fn a_file_may_be_as_long_as_its_limit_once_decompressed() {
    let limits = Limits {
        max_decompressed_file_bytes: 36,
        ..Limits::default()
    };
    let packed = block(2, &deflate(DATA));
    let input = file(b"deflate", &[packed.clone(), packed.clone(), packed]);
    assert_eq!(read(&input, limits).1, Ok(()));
}

/// All blocks before it count, not only the last one. They are within the limit, and are given.
#[test]
fn a_file_over_its_limit_once_decompressed_is_refused_at_that_block() {
    let limits = Limits {
        max_decompressed_file_bytes: 35,
        ..Limits::default()
    };
    let packed = block(2, &deflate(DATA));
    let input = file(
        b"deflate",
        &[packed.clone(), packed.clone(), packed.clone()],
    );
    let refused = DecodeError::DecompressedFileTooLarge {
        offset: first_block(b"deflate") + 2 * packed.len() + 2,
        limit: 35,
    };
    assert_eq!(
        read(&input, limits),
        (vec![(2, DATA.to_vec()); 2], Err(refused))
    );
}

/// Four bytes that hold eight, an `a` and a copy of it seven times.
const EIGHT_FROM_FOUR: [u8; 4] = [0x4b, 0x84, 0x02, 0x00];

#[test]
fn a_block_may_grow_as_much_as_its_limit() {
    let limits = Limits {
        max_compression_ratio: 2,
        ..Limits::default()
    };
    let input = file(b"deflate", &[block(1, &EIGHT_FROM_FOUR)]);
    let expected = vec![(1, b"aaaaaaaa".to_vec())];
    assert_eq!(read(&input, limits), (expected, Ok(())));
}

/// The limits are for eight bytes that come from four. Each row lowers one of them below the others, or makes two the same.
#[test]
fn the_smallest_limit_on_decompressed_bytes_names_the_error() {
    let offset = first_block(b"deflate") + 2;
    let block_limit = |limit| DecodeError::DecompressedBlockTooLarge { offset, limit };
    let ratio_limit = |limit| DecodeError::CompressionRatioExceeded { offset, limit };
    let file_limit = |limit| DecodeError::DecompressedFileTooLarge { offset, limit };
    for (block_bytes, ratio, file_bytes, refused) in [
        (3, 1, 4, block_limit(3)),
        (5, 1, 5, ratio_limit(1)),
        (4, 1, 3, file_limit(3)),
        (4, 1, 4, block_limit(4)),
        (5, 1, 4, ratio_limit(1)),
        (7, 2, 7, block_limit(7)),
        (7, 2, 6, file_limit(6)),
    ] {
        let limits = Limits {
            max_decompressed_block_bytes: block_bytes,
            max_compression_ratio: ratio,
            max_decompressed_file_bytes: file_bytes,
            ..Limits::default()
        };
        let input = file(b"deflate", &[block(1, &EIGHT_FROM_FOUR)]);
        assert_eq!(refusal(&input, limits), refused);
    }
}

#[test]
fn a_count_of_as_many_records_as_fit_is_accepted() {
    let input = file(b"null", &[block(2, &[0; 17])]);
    assert_eq!(read(&input, Limits::default()).1, Ok(()));
}

/// Seventeen bytes hold two whole pieces of six, not three.
#[test]
fn a_count_of_more_records_than_fit_is_refused() {
    let refused = DecodeError::BlockCountExceedsData {
        offset: first_block(b"null"),
        count: 3,
        available: 17,
    };
    let input = file(b"null", &[block(3, &[0; 17])]);
    assert_eq!(refusal(&input, Limits::default()), refused);
}

/// The shared cases have these faults, and do not check their places.
#[test]
fn a_fault_in_the_framing_says_where_it_is() {
    let start = first_block(b"null");
    let other_marker = [long(2), sized(DATA), b"another-sync-mrk".to_vec()].concat();
    let cut = |bytes: &[u8]| bytes[..bytes.len() - 1].to_vec();
    for (bytes, refused) in [
        (
            long(-2),
            DecodeError::NegativeBlockCount {
                offset: start,
                count: -2,
            },
        ),
        // A header with nothing after it.
        (
            Vec::new(),
            DecodeError::Truncated {
                offset: start,
                end: start,
                what: "block record count",
            },
        ),
        // A sound block, and then the start of a number.
        (
            [block(2, DATA), vec![MORE]].concat(),
            DecodeError::Truncated {
                offset: start + 30,
                end: start + 31,
                what: "block record count",
            },
        ),
        (
            [long(2), long(-1)].concat(),
            DecodeError::NegativeLength {
                offset: start + 1,
                value: -1,
                what: "block data",
            },
        ),
        (
            other_marker,
            DecodeError::BadSyncMarker { offset: start + 14 },
        ),
        (
            cut(&block(2, DATA)),
            DecodeError::Truncated {
                offset: start + 14,
                end: start + 29,
                what: "block sync marker",
            },
        ),
        (
            block(0, b"x"),
            DecodeError::BlockTrailingBytes {
                offset: start,
                extra: 1,
            },
        ),
    ] {
        let input = file(b"null", &[bytes]);
        assert_eq!(refusal(&input, Limits::default()), refused);
    }
}

#[test]
fn a_fault_in_a_deflate_stream_says_where_it_is() {
    let offset = first_block(b"deflate") + 2;
    let stream = deflate(DATA);
    let longer = [stream.clone(), vec![0; 3]].concat();
    for (stored, refused) in [
        (vec![0b111], DecodeError::DeflateCorrupt { offset }),
        (
            stream[..4].to_vec(),
            DecodeError::DeflateTruncated { offset },
        ),
        (longer, DecodeError::DeflateTrailingData { offset }),
    ] {
        let input = file(b"deflate", &[block(2, &stored)]);
        assert_eq!(refusal(&input, Limits::default()), refused);
    }
}

/// Each file differs from a sound one in one byte of the block's marker, the first or the last.
#[test]
fn a_marker_that_differs_in_one_byte_is_refused() {
    let sound = file(b"null", &[block(2, DATA)]);
    let offset = first_block(b"null") + 14;
    for place in [offset, sound.len() - 1] {
        let mut input = sound.clone();
        input[place] ^= 1;
        let refused = DecodeError::BadSyncMarker { offset };
        assert_eq!(refusal(&input, Limits::default()), refused);
    }
}

/// Order: the marker is checked before the count is compared with the data.
#[test]
fn a_wrong_marker_comes_before_a_count_that_does_not_fit() {
    let bytes = [long(3), sized(DATA), b"another-sync-mrk".to_vec()].concat();
    let refused = DecodeError::BadSyncMarker {
        offset: first_block(b"null") + 14,
    };
    assert_eq!(
        refusal(&file(b"null", &[bytes]), Limits::default()),
        refused
    );
}

/// Order: the marker is checked before the data is decompressed.
#[test]
fn a_wrong_marker_comes_before_a_corrupt_stream() {
    let bytes = [long(2), sized(&[0b111]), b"another-sync-mrk".to_vec()].concat();
    let result = refusal(&file(b"deflate", &[bytes]), Limits::default());
    assert!(
        matches!(result, DecodeError::BadSyncMarker { .. }),
        "{result:?}"
    );
}
