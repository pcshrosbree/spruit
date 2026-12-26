//! Decompresses any bytes with Spruit's decompressor alone.
//!
//! **Crash contract:** no panic, whatever the bytes are, and it keeps its promises at every call:
//!
//! - it reads no more than it is given, and writes no more than the call's limit and the room that is left;
//! - it asks for more input only when it has read all of it, and for more room only when it has filled the room or the
//!   limit, so a stream comes to an end;
//! - it changes no byte of the buffer but those that it says it wrote. That is checked for the whole buffer after a stream's
//!   first calls and its last, and after the others for a little beyond what the call wrote, since comparing everything
//!   each time would be slow.
//!
//! Whether the output is *right* is for `fuzz_deflate_decompress` to show, which compares it with two other
//! decompressors, and for the tests.
//!
//! The first two bytes of the input say how the calls go, as in `fuzz_deflate_decompress`. The rest is the stream, or the
//! seed of one.
//!
//! From this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_deflate_limits
//! cargo fuzz run --sanitizer none fuzz_deflate_limits -- -max_total_time=300
//! ```
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::FuzzDecompressor;
use spruit_eventhubs::fuzz_inflate_flags::{
    TINFL_FLAG_HAS_MORE_INPUT, TINFL_FLAG_IGNORE_ADLER32, TINFL_FLAG_PARSE_ZLIB_HEADER,
    TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF,
};
use spruit_eventhubs_fuzz::deflate_stream;

/// What a call says, as numbers: the decompressor's own `TINFLStatus`. The two that are not here are wrong for these calls:
/// one is for arguments that do not fit, and one for a checksum, which a fuzzing build does not compare.
const CANNOT_MAKE_PROGRESS: i8 = -4;
const FAILED: i8 = -1;
const DONE: i8 = 0;
const NEEDS_MORE_INPUT: i8 = 1;
const HAS_MORE_OUTPUT: i8 = 2;

const WINDOW: usize = 32 * 1024;
/// A run ends with the call that goes over this much output, so that it stays quick.
const MOST: usize = 3 * WINDOW;

/// The whole buffer is checked after this many calls of a stream.
const WHOLE: usize = 32;
/// How far beyond a call's output the buffer is checked after a later one. It is more than the longest match, of 258 bytes.
const BEYOND: usize = 512;

/// How the calls go.
struct Calls {
    /// The most input that one call gets more than the last.
    piece: usize,
    /// How much the room for output grows by.
    room: usize,
    /// The most that one call may write.
    limit: usize,
    /// Whether the output wraps around in a window, or goes into one flat buffer.
    wraps: bool,
    /// Flags for every call.
    flags: u32,
}

/// One stream, to its end or to the call that goes over `MOST` bytes of output.
fn run(input: &[u8], calls: &Calls, ours: &mut FuzzDecompressor, buffer: &mut [u8]) {
    ours.init();
    let size = buffer.len();
    let mut room = if calls.wraps {
        size
    } else {
        calls.room.min(size)
    };
    let (mut read, mut given, mut position) = (0, calls.piece.min(input.len()), 0);
    // What the buffer has to hold after each call.
    let mut expected = buffer.to_vec();
    let mut total = 0;
    for call in 1_usize.. {
        let has_more = given < input.len();
        let flags = calls.flags
            | if has_more {
                TINFL_FLAG_HAS_MORE_INPUT
            } else {
                0
            };
        let (status, took, wrote) = ours.step(
            &input[read..given],
            &mut buffer[..room],
            position,
            calls.limit,
            flags,
        );
        let most = calls.limit.min(room - position);
        assert!(took <= given - read, "it read more than it got");
        assert!(wrote <= most, "it wrote more than it may");
        let end = position + wrote;
        expected[position..end].copy_from_slice(&buffer[position..end]);
        let checked = if call <= WHOLE {
            0..size
        } else {
            end..(end + BEYOND).min(size)
        };
        // Not `assert_eq!`, which would print all of it.
        assert!(
            buffer[checked.clone()] == expected[checked],
            "it changed other bytes than it says"
        );
        read += took;
        position = end;
        total += wrote;
        match status {
            NEEDS_MORE_INPUT => {
                assert_eq!(read, given, "it asks for more input before it has read all");
                assert!(has_more, "it asks for more input where there is none");
                given = (given + calls.piece).min(input.len());
            }
            HAS_MORE_OUTPUT => {
                assert_eq!(
                    wrote, most,
                    "it asks for more room before it has filled this"
                );
                if calls.wraps {
                    position %= size;
                } else {
                    room = (room + calls.room).min(size);
                }
            }
            CANNOT_MAKE_PROGRESS => {
                assert!(!has_more, "it gives up although more input is to come");
                assert_eq!(read, given, "it gives up before it has read all");
                break;
            }
            DONE | FAILED => break,
            _ => panic!("status {status} for a call whose arguments fit"),
        }
        if total > MOST {
            break;
        }
    }
    assert!(
        buffer == &expected[..],
        "a call changed other bytes than it says"
    );
}

fuzz_target!(|input: &[u8]| {
    let Some((&[how, how_too], stream)) = input.split_first_chunk() else {
        return;
    };
    let header = how & 64 != 0;
    let built;
    let stream = if how & 32 == 0 {
        stream
    } else {
        let deflate = deflate_stream(stream, MOST);
        built = if header {
            // A fuzzing build does not compare the checksum, so any four bytes will do.
            [&[0x78, 0x9c], &deflate[..], &[0; 4]].concat()
        } else {
            deflate
        };
        &built
    };
    let wraps = how & 16 != 0;
    let calls = Calls {
        piece: [usize::MAX / 2, 1, 7, 300][usize::from(how & 3)],
        room: [MOST + 1, 1, 259, 64 * 1024][usize::from(how >> 2 & 3)],
        limit: [usize::MAX, 1, 259, 5000][usize::from(how_too & 3)],
        wraps,
        flags: if header {
            TINFL_FLAG_PARSE_ZLIB_HEADER
        } else {
            0
        } | if how & 128 != 0 {
            TINFL_FLAG_IGNORE_ADLER32
        } else {
            0
        } | if wraps {
            0
        } else {
            TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF
        },
    };
    let mut ours = FuzzDecompressor::default();
    let mut buffer = vec![0xa5; if wraps { WINDOW } else { MOST + 1 }];
    // A second stream with the same state, as the reader does it.
    for stream in [stream, &stream[stream.len() / 2..]] {
        run(stream, &calls, &mut ours, &mut buffer);
    }
});
