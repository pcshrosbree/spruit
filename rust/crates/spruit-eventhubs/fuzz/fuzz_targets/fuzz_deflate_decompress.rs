//! Decompresses any bytes with Spruit's decompressor, with the miniz_oxide commit it was copied from, and with zlib-rs.
//!
//! **Crash contract:** no panic, whatever the bytes are. Spruit's decompressor and upstream's give the same status, and
//! read and write the same number of bytes, at every call. After each of a stream's first calls, and after its last, their
//! whole buffers are the same. After the others, so are the bytes that the call wrote and a little beyond, since comparing
//! everything each time would be slow. zlib-rs gets the whole stream in one call. Where it reaches the end within the room for output, so does Spruit's, with the same output and
//! the same number of bytes read.
//!
//! The first two bytes of the input say how the calls go: how much input each one gets, how the room for output grows,
//! the most that one call may write, whether the output wraps around in a window of 32 KiB, and whether the stream has
//! zlib's header and checksum. Spruit's reader uses few of these, but the code is in the crate, so it is compared too.
//! The rest is the stream, or the seed of one: random bytes hardly ever make a block with codes of its own, and those are
//! what the tables are built for.
//!
//! **Not compared:** whether a wrong checksum is refused. The code, which is upstream's, leaves that out of a fuzzing
//! build.
//!
//! From this package's folder, for five minutes:
//!
//! ```sh
//! mkdir -p corpus/fuzz_deflate_decompress
//! cargo fuzz run --sanitizer none fuzz_deflate_decompress -- -max_total_time=300
//! ```
#![no_main]

use libfuzzer_sys::fuzz_target;
use spruit_eventhubs::FuzzDecompressor;
use spruit_eventhubs_fuzz::deflate_stream;
use upstream::inflate::TINFLStatus as Status;
use upstream::inflate::core::DecompressorOxide;
use upstream::inflate::core::inflate_flags::{
    TINFL_FLAG_HAS_MORE_INPUT, TINFL_FLAG_IGNORE_ADLER32, TINFL_FLAG_PARSE_ZLIB_HEADER,
    TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF,
};

const WINDOW: usize = 32 * 1024;
/// A run ends with the call that goes over this much output, so that it stays quick. A flat buffer has room for one byte
/// more, so that a stream of exactly this much still reaches its end.
const MOST: usize = 256 * 1024;
/// The whole buffers are compared after this many calls of a stream.
const WHOLE: usize = 32;
/// How far beyond a call's output the buffers are compared after a later one. It is more than the longest match, of 258
/// bytes.
const BEYOND: usize = 512;
/// What a buffer holds at first. It is not zero, so that a zero that is not written shows.
const FILL: u8 = 0xa5;

/// How the calls go.
#[derive(Clone, Copy)]
struct Calls {
    /// The most input that one call gets more than the last.
    piece: usize,
    /// How much the room for output grows by.
    room: usize,
    /// The most that one call may write.
    limit: usize,
    wraps: bool,
    /// Flags for every call.
    flags: u32,
}

impl Calls {
    fn buffer(self) -> Vec<u8> {
        vec![FILL; if self.wraps { WINDOW } else { MOST + 1 }]
    }
}

/// The last status, how much was read, and all the output.
struct Run {
    status: i8,
    read: usize,
    output: Vec<u8>,
}

/// Both decompressors, and a buffer for each.
struct Pair {
    ours: FuzzDecompressor,
    theirs: Box<DecompressorOxide>,
    our_buffer: Vec<u8>,
    their_buffer: Vec<u8>,
    /// How many calls the stream has had.
    calls: usize,
}

impl Pair {
    /// One call to each, with the same arguments. It panics if they differ.
    fn step(
        &mut self,
        input: &[u8],
        room: usize,
        position: usize,
        limit: usize,
        flags: u32,
    ) -> (i8, usize, usize) {
        let ours = self
            .ours
            .step(input, &mut self.our_buffer[..room], position, limit, flags);
        let (status, read, wrote) = upstream::inflate::core::decompress_with_limit(
            &mut self.theirs,
            input,
            &mut self.their_buffer[..room],
            position,
            limit,
            flags,
        );
        assert_eq!(ours, (status as i8, read, wrote));
        self.calls += 1;
        let compared = if self.calls <= WHOLE {
            0..self.our_buffer.len()
        } else {
            position..(position + wrote + BEYOND).min(self.our_buffer.len())
        };
        // Not `assert_eq!`, which would print all of it.
        assert!(
            self.our_buffer[compared.clone()] == self.their_buffer[compared],
            "a call wrote something else"
        );
        ours
    }
}

/// The buffers still hold what an earlier stream left there, as the reader's does.
fn run(input: &[u8], calls: Calls, pair: &mut Pair) -> Run {
    let size = pair.our_buffer.len();
    let mut room = if calls.wraps { size } else { calls.room };
    let (mut read, mut given, mut position) = (0, calls.piece.min(input.len()), 0);
    let mut output = Vec::new();
    loop {
        let more = if given < input.len() {
            TINFL_FLAG_HAS_MORE_INPUT
        } else {
            0
        };
        let flat = if calls.wraps {
            0
        } else {
            TINFL_FLAG_USING_NON_WRAPPING_OUTPUT_BUF
        };
        let (status, took, wrote) = pair.step(
            &input[read..given],
            room,
            position,
            calls.limit,
            calls.flags | more | flat,
        );
        output.extend_from_slice(&pair.our_buffer[position..position + wrote]);
        read += took;
        position += wrote;
        if status == Status::NeedsMoreInput as i8 && given < input.len() {
            given = (given + calls.piece).min(input.len());
        } else if status == Status::HasMoreOutput as i8 && output.len() <= MOST {
            if calls.wraps {
                position %= size;
            } else {
                room = (room + calls.room).min(size);
            }
        } else {
            assert!(
                pair.our_buffer == pair.their_buffer,
                "a call wrote somewhere else"
            );
            // Check that the most recent output bytes, up to one bufferful, still match at their positions in the buffer.
            for (at, &byte) in output.iter().enumerate().rev().take(size) {
                assert_eq!(pair.our_buffer[at % size], byte, "at {at}");
            }
            return Run {
                status,
                read,
                output,
            };
        }
    }
}

/// What zlib-rs makes of a stream, if it reaches the end: how much it read, and the output.
fn zlib(stream: &[u8], header: bool) -> Option<(u64, Vec<u8>)> {
    let mut output = vec![FILL; MOST];
    let mut state = zlib_rs::Inflate::new(header, 15);
    let status = state.decompress(stream, &mut output, zlib_rs::InflateFlush::Finish);
    matches!(status, Ok(zlib_rs::Status::StreamEnd)).then(|| {
        output.truncate(usize::try_from(state.total_out()).unwrap());
        (state.total_in(), output)
    })
}

/// Puts zlib's header before a stream and the checksum of its output after it (RFC 1950).
fn wrap(stream: &[u8]) -> Vec<u8> {
    let (mut a, mut b) = (1_u32, 0_u32);
    for byte in zlib(stream, false)
        .map(|(_, output)| output)
        .unwrap_or_default()
    {
        a = (a + u32::from(byte)) % 65_521;
        b = (b + a) % 65_521;
    }
    let sum = b << 16 | a;
    [&[0x78, 0x9c], stream, &sum.to_be_bytes()].concat()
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
        built = if header { wrap(&deflate) } else { deflate };
        &built
    };
    let calls = Calls {
        piece: [usize::MAX / 2, 1, 7, 300][usize::from(how & 3)],
        room: [MOST + 1, 1, 259, 64 * 1024][usize::from(how >> 2 & 3)],
        limit: [usize::MAX, 1, 259, 5000][usize::from(how_too & 3)],
        wraps: how & 16 != 0,
        flags: if header {
            TINFL_FLAG_PARSE_ZLIB_HEADER
        } else {
            0
        } | if how & 128 != 0 {
            TINFL_FLAG_IGNORE_ADLER32
        } else {
            0
        },
    };
    let mut pair = Pair {
        ours: FuzzDecompressor::default(),
        theirs: Box::default(),
        our_buffer: calls.buffer(),
        their_buffer: calls.buffer(),
        calls: 0,
    };
    // A second stream with the same state, as the reader does it: what the first left behind must not matter.
    for stream in [stream, &stream[stream.len() / 2..], stream] {
        pair.theirs.init();
        pair.ours.init();
        pair.calls = 0;
        let run = run(stream, calls, &mut pair);
        if let Some((length, output)) = zlib(stream, header) {
            assert_eq!(run.status, Status::Done as i8);
            assert!(run.output == output, "zlib-rs has another output");
            assert_eq!(run.read as u64, length);
        }
    }
});
