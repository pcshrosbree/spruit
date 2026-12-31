//! A block's framing and its limits, beside what the shared cases cover. The data here is not made of records.

use super::{MORE, block, count, deflate, file, long, sized};
use crate::capture::blocks::Blocks;
use crate::capture::error::DecodeError;
use crate::capture::header::Header;
use crate::capture::limits::{self, CaptureLimitName, DecompressedBlockBytes, Limits};
use crate::capture::window::Window;

/// Twelve bytes, room for two records.
const DATA: &[u8] = b"twelve bytes";

/// Each block's count and data.
type Found = Vec<(u64, Vec<u8>)>;

/// The blocks of a file, up to its end or the first fault.
fn read(input: &[u8], limits: Limits) -> (Found, Result<(), DecodeError>) {
    let input = Window::whole(input);
    let header = Header::read(input, &limits).unwrap();
    let mut blocks = Blocks::new(header.framing, limits);
    let mut found = Vec::new();
    loop {
        let after = match blocks.read(input) {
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
    let input = Window::whole(&input);
    let mut blocks = Blocks::new(Header::read(input, &limits).unwrap().framing, limits);
    for _ in 0..2 {
        assert_eq!(blocks.read(input).unwrap().unwrap().data, DATA);
    }
}

#[test]
fn a_block_starts_where_the_one_before_it_ends() {
    let input = file(b"null", &[block(2, DATA), block(1, b"sevenby")]);
    let limits = Limits::default();
    let input = Window::whole(&input);
    let mut blocks = Blocks::new(Header::read(input, &limits).unwrap().framing, limits);
    let first = blocks.read(input).unwrap().unwrap();
    assert_eq!(first.offset, first_block(b"null"));
    let after = first.after;
    blocks.pass(after);
    let second = blocks.read(input).unwrap().unwrap().offset;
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
    let refused = DecodeError::LimitExceeded {
        offset: first_block(b"null"),
        limit: CaptureLimitName::BlockRecords,
        value: 1,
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
    let refused = DecodeError::LimitExceeded {
        offset: first_block(b"null") + 1,
        limit: CaptureLimitName::BlockBytes,
        value: limits::to_u64(DATA.len() - 1),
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
        max_decompressed_block_bytes: DecompressedBlockBytes::new(1).unwrap(),
        max_decompressed_file_bytes: 1,
        ..Limits::default()
    };
    assert_eq!(read(&file(b"null", &[block(2, DATA)]), limits).1, Ok(()));
}

#[test]
fn a_block_may_be_as_long_as_its_limit_once_decompressed() {
    let limits = Limits {
        max_decompressed_block_bytes: DecompressedBlockBytes::new(DATA.len()).unwrap(),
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
        max_decompressed_block_bytes: DecompressedBlockBytes::new(DATA.len() - 1).unwrap(),
        ..Limits::default()
    };
    let refused = DecodeError::LimitExceeded {
        offset: first_block(b"deflate") + 2,
        limit: CaptureLimitName::DecompressedBlockBytes,
        value: limits::to_u64(DATA.len() - 1),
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
    let refused = DecodeError::LimitExceeded {
        offset: first_block(b"deflate") + 2 * packed.len() + 2,
        limit: CaptureLimitName::DecompressedFileBytes,
        value: 35,
    };
    assert_eq!(
        read(&input, limits),
        (vec![(2, DATA.to_vec()); 2], Err(refused))
    );
}

/// Four bytes that hold eight, an `a` and a copy of it seven times.
const EIGHT_FROM_FOUR: [u8; 4] = [0x4b, 0x84, 0x02, 0x00];

/// The limits are for the eight bytes. The smaller one names the error, and if they are the same, the block's.
#[test]
fn the_smaller_limit_on_decompressed_bytes_names_the_error() {
    let offset = first_block(b"deflate") + 2;
    for (block_bytes, file_bytes, limit, value) in [
        (6, 7, CaptureLimitName::DecompressedBlockBytes, 6),
        (7, 6, CaptureLimitName::DecompressedFileBytes, 6),
        (7, 7, CaptureLimitName::DecompressedBlockBytes, 7),
    ] {
        let limits = Limits {
            max_decompressed_block_bytes: DecompressedBlockBytes::new(block_bytes).unwrap(),
            max_decompressed_file_bytes: file_bytes,
            ..Limits::default()
        };
        let refused = DecodeError::LimitExceeded {
            offset,
            limit,
            value,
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
        // A size that is cut short.
        (
            [long(2), vec![MORE]].concat(),
            DecodeError::Truncated {
                offset: start + 1,
                end: start + 2,
                what: "block data",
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

/// The start of a last deflate block of type 3, which deflate does not define.
const RESERVED_TYPE: u8 = 0b111;

#[test]
fn a_fault_in_a_deflate_stream_says_where_it_is() {
    let offset = first_block(b"deflate") + 2;
    let stream = deflate(DATA);
    let longer = [stream.clone(), vec![0; 3]].concat();
    for (stored, refused) in [
        (vec![RESERVED_TYPE], DecodeError::DeflateCorrupt { offset }),
        (stream[..4].to_vec(), DecodeError::DeflateCorrupt { offset }),
        (longer, DecodeError::DeflateTrailingData { offset }),
    ] {
        let input = file(b"deflate", &[block(2, &stored)]);
        assert_eq!(refusal(&input, Limits::default()), refused);
    }
}

/// The smallest size that takes two bytes.
const TWO_BYTE_SIZE: usize = 64;

/// Behind a size of two bytes, the stream starts one byte later.
#[test]
fn a_fault_in_a_long_deflate_stream_is_placed_behind_its_longer_size() {
    let mut stored = vec![0; TWO_BYTE_SIZE];
    stored[0] = RESERVED_TYPE;
    let offset = first_block(b"deflate") + long(2).len() + long(count(TWO_BYTE_SIZE)).len();
    let input = file(b"deflate", &[block(2, &stored)]);
    let refused = refusal(&input, Limits::default());
    assert_eq!(refused, DecodeError::DeflateCorrupt { offset });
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
    let data = [long(2), sized(&[RESERVED_TYPE])].concat();
    let refused = DecodeError::BadSyncMarker {
        offset: first_block(b"deflate") + data.len(),
    };
    let bytes = [data, b"another-sync-mrk".to_vec()].concat();
    assert_eq!(
        refusal(&file(b"deflate", &[bytes]), Limits::default()),
        refused
    );
}
