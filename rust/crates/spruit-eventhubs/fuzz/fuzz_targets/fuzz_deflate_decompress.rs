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

/// Random numbers from a seed (xorshift).
struct Random(u64);

impl Random {
    fn below(&mut self, limit: usize) -> usize {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        (self.0 >> 16) as usize % limit
    }
}

/// Writes bits, the lowest first.
#[derive(Default)]
struct Bits {
    bytes: Vec<u8>,
    used: usize,
}

impl Bits {
    fn put(&mut self, value: usize, count: usize) {
        for at in 0..count {
            if self.used % 8 == 0 {
                self.bytes.push(0);
            }
            *self.bytes.last_mut().unwrap() |= ((value >> at & 1) as u8) << (self.used % 8);
            self.used += 1;
        }
    }

    /// A code goes from its highest bit on.
    fn put_code(&mut self, (code, length): (usize, usize)) {
        for at in (0..length).rev() {
            self.put(code >> at & 1, 1);
        }
    }
}

/// The lengths of a complete code for some of `symbols` symbols, up to 15 bits, with `needed` among them. One in eight is
/// for a single symbol, of one bit, which is allowed although it is not complete.
fn lengths(random: &mut Random, symbols: usize, needed: Option<usize>) -> Vec<usize> {
    if random.below(8) == 0 {
        let mut all = vec![0; symbols];
        all[needed.unwrap_or(random.below(symbols))] = 1;
        return all;
    }
    let used = 2 + random.below(symbols - 1);
    let deep = random.below(3) == 0;
    let mut leaves = vec![1, 1];
    while leaves.len() < used {
        // Splits a leaf in two: the newest, for long codes, or any.
        let mut at = if deep && leaves.len() < 16 {
            leaves.len() - 1
        } else {
            random.below(leaves.len())
        };
        while leaves[at] == 15 {
            at = (at + 1) % leaves.len();
        }
        leaves[at] += 1;
        leaves.push(leaves[at]);
    }
    let mut order: Vec<usize> = (0..symbols).collect();
    for at in 0..used {
        let other = at + random.below(symbols - at);
        order.swap(at, other);
    }
    if let Some(needed) = needed {
        let at = order.iter().position(|&symbol| symbol == needed).unwrap();
        if at >= used {
            order.swap(0, at);
        }
    }
    let mut all = vec![0; symbols];
    for (symbol, leaf) in order.into_iter().zip(leaves) {
        all[symbol] = leaf;
    }
    all
}

/// The codes of these lengths (RFC 1951, section 3.2.2).
fn codes(lengths: &[usize]) -> Vec<(usize, usize)> {
    let mut codes = vec![(0, 0); lengths.len()];
    let mut code = 0;
    for length in 1..=15 {
        code <<= 1;
        for (symbol, _) in lengths.iter().enumerate().filter(|(_, l)| **l == length) {
            codes[symbol] = (code, length);
            code += 1;
        }
    }
    codes
}

/// The least length that a symbol stands for, and how many extra bits follow it (RFC 1951, section 3.2.5).
fn length_of(symbol: usize) -> (usize, usize) {
    match symbol {
        257..=264 => (symbol - 254, 0),
        265..=284 => {
            let extra = (symbol - 261) / 4;
            (3 + ((4 + (symbol - 265) % 4) << extra), extra)
        }
        _ => (258, 0),
    }
}

/// The same for a distance.
fn distance_of(symbol: usize) -> (usize, usize) {
    if symbol < 4 {
        (symbol + 1, 0)
    } else {
        let extra = symbol / 2 - 1;
        (1 + ((2 + symbol % 2) << extra), extra)
    }
}

/// Writes the lengths of a block's codes, with the codes for repeats here and there (RFC 1951, section 3.2.7).
fn put_lengths(random: &mut Random, bits: &mut Bits, all: &[usize]) {
    // A complete code for the 19 symbols: 13 of four bits and 6 of five, in any order.
    let mut own = [4; 19];
    own[13..].fill(5);
    for at in 0..19 {
        let other = at + random.below(19 - at);
        own.swap(at, other);
    }
    bits.put(19 - 4, 4);
    for symbol in [
        16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
    ] {
        bits.put(own[symbol], 3);
    }
    let own = codes(&own);
    let mut at = 0;
    while at < all.len() {
        let same = all[at..]
            .iter()
            .take_while(|&&length| length == all[at])
            .count();
        let zeros = all[at] == 0;
        // The symbol, the least and most that it repeats, and its extra bits.
        let repeat = if zeros && same >= 11 {
            Some((18, 11, 138, 7))
        } else if zeros && same >= 3 {
            Some((17, 3, 10, 3))
        } else if at > 0 && all[at - 1] == all[at] && same >= 3 {
            Some((16, 3, 6, 2))
        } else {
            None
        };
        match repeat {
            Some((symbol, least, most, extra)) if random.below(4) > 0 => {
                let times = least + random.below(same.min(most) - least + 1);
                bits.put_code(own[symbol]);
                bits.put(times - least, extra);
                at += times;
            }
            _ => {
                bits.put_code(own[all[at]]);
                at += 1;
            }
        }
    }
}

/// Writes a literal and then copies of it, `size` bytes in all, with the fixed codes.
fn put_run(bits: &mut Bits, literal: &[(usize, usize)], distance: &[(usize, usize)], size: usize) {
    bits.put_code(literal[usize::from(b'x')]);
    let mut rest = size - 1;
    while rest > 0 {
        // The shortest copy is of three bytes, so a rest of one or two must not come up.
        let length = if rest <= 258 { rest } else { 258.min(rest - 3) };
        let symbol = (257..=285)
            .rev()
            .find(|&symbol| length_of(symbol).0 <= length)
            .unwrap();
        bits.put_code(literal[symbol]);
        bits.put(length - length_of(symbol).0, length_of(symbol).1);
        bits.put_code(distance[0]);
        rest -= length;
    }
}

/// A stream of one to four blocks, each with the fixed codes or with random ones of its own. Now and then a distance
/// reaches too far, or the first block gives about as much as is followed.
fn build(random: &mut Random) -> Vec<u8> {
    let mut bits = Bits::default();
    let mut made = 0;
    let blocks = 1 + random.below(4);
    for block in 1..=blocks {
        bits.put(usize::from(block == blocks), 1);
        let own = random.below(3) > 0;
        let (literals, distances) = if own {
            let distances = if random.below(16) == 0 {
                vec![0; 30]
            } else {
                lengths(random, 30, None)
            };
            (lengths(random, 286, Some(256)), distances)
        } else {
            let mut literals = vec![8; 288];
            literals[144..256].fill(9);
            literals[256..280].fill(7);
            (literals, vec![5; 32])
        };
        bits.put(if own { 2 } else { 1 }, 2);
        if own {
            bits.put(286 - 257, 5);
            bits.put(30 - 1, 5);
            put_lengths(random, &mut bits, &[&literals[..], &distances].concat());
        }
        let (literal, distance) = (codes(&literals), codes(&distances));
        if block == 1 && !own && random.below(8) == 0 {
            made = MOST - 1 + random.below(3);
            put_run(&mut bits, &literal, &distance, made);
            if random.below(2) == 0 {
                bits.put_code(literal[256]);
                continue;
            }
        }
        let choose = |random: &mut Random, codes: &[(usize, usize)], most: usize| loop {
            let symbol = random.below(most);
            if codes[symbol].1 > 0 {
                return symbol;
            }
        };
        for _ in 0..random.below(200) {
            let symbol = choose(random, &literal, 286);
            if symbol == 256 {
                continue;
            }
            if symbol < 256 {
                bits.put_code(literal[symbol]);
                made += 1;
                continue;
            }
            // A block can have no code for a distance at all.
            if distance.iter().all(|code| code.1 == 0) {
                continue;
            }
            let (length, extra) = length_of(symbol);
            let more = random.below(1 << extra);
            let far = choose(random, &distance, 30);
            let (back, far_extra) = distance_of(far);
            let far_more = random.below(1 << far_extra);
            if back + far_more > made && random.below(64) > 0 {
                continue;
            }
            bits.put_code(literal[symbol]);
            bits.put(more, extra);
            bits.put_code(distance[far]);
            bits.put(far_more, far_extra);
            made += length + more;
        }
        bits.put_code(literal[256]);
    }
    bits.bytes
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
        let seed = stream.iter().fold(1_u64, |seed, &byte| {
            (seed ^ u64::from(byte)).wrapping_mul(0x100_0000_01b3)
        });
        let deflate = build(&mut Random(seed | 1));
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
